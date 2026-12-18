using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaterialManagementApp.Models;
using Microsoft.Extensions.Logging;

namespace MaterialManagementApp.Services;

/// <summary>归档运行参数快照：每次运行从设置读取一次，避免长任务期间配置变化造成前后不一致。</summary>
/// <param name="PackageRoot">归档包根目录（可指向外置盘 / 云同步目录）。</param>
/// <param name="MirrorRoot">镜像目录（云盘私有目录 / 外置盘）；为空表示不做镜像。</param>
/// <param name="KeepOriginalDays">本地原图保留天数。</param>
/// <param name="KeepOriginalAlways">安全开关：为 true 时永不自动删除原图。</param>
/// <param name="Encrypt">归档包是否加密。</param>
/// <param name="Password">归档包加密口令；为空时不加密。</param>
public sealed record PhotoArchiveOptions(
    string PackageRoot,
    string MirrorRoot,
    int KeepOriginalDays,
    bool KeepOriginalAlways,
    bool Encrypt,
    string Password)
{
    /// <summary>是否真的需要加密（开关打开且口令非空）。</summary>
    public bool EffectiveEncrypt => Encrypt && !string.IsNullOrWhiteSpace(Password);
}

/// <summary>一次归档运行的结果。</summary>
/// <param name="Scanned">本次取出的待归档照片数。</param>
/// <param name="Packaged">成功写入归档包的照片数。</param>
/// <param name="Verified">包内哈希校验通过的照片数。</param>
/// <param name="Failed">归档或校验失败的照片数。</param>
/// <param name="Packages">新生成的归档包数。</param>
/// <param name="Bytes">新生成归档包的字节数。</param>
/// <param name="Error">整体失败原因；成功时为 null。</param>
/// <param name="Messages">逐条可读提示（失败明细、镜像结果等）。</param>
public sealed record PhotoArchiveRunResult(
    int Scanned,
    int Packaged,
    int Verified,
    int Failed,
    int Packages,
    long Bytes,
    string? Error,
    IReadOnlyList<string> Messages);

/// <summary>一次清理运行的结果。</summary>
/// <param name="Candidates">达到保留期的候选照片数。</param>
/// <param name="Deleted">实际删除原图的张数。</param>
/// <param name="FreedBytes">释放的字节数。</param>
/// <param name="Skipped">因安全开关或校验不通过而保留的张数。</param>
/// <param name="Error">整体失败原因；成功时为 null。</param>
/// <param name="Messages">逐条可读提示。</param>
public sealed record PhotoCleanupResult(
    int Candidates,
    int Deleted,
    long FreedBytes,
    int Skipped,
    string? Error,
    IReadOnlyList<string> Messages);

/// <summary>一次归档校验的结果。</summary>
/// <param name="Checked">校验的照片数。</param>
/// <param name="Ok">校验通过数。</param>
/// <param name="Failed">校验不通过数。</param>
/// <param name="Error">整体失败原因；成功时为 null。</param>
/// <param name="Issues">不通过明细（照片 ID、期望哈希、实际哈希或缺失原因）。</param>
public sealed record PhotoVerifyResult(
    int Checked,
    int Ok,
    int Failed,
    string? Error,
    IReadOnlyList<string> Issues);

/// <summary>
/// 水印照片归档与生命周期服务（单例）。
///
/// 职责：
/// 1. 归档：把「待归档」的原图按月 + 按工点打包成 zip（可选 AES-256 加密），
///    打包后立刻重读包内条目做 SHA256 校验，只有校验通过才标记 Verified；
/// 2. 镜像：把归档包复制到配置的云盘/外置盘目录（该目录应放在私有桶/私有目录中）；
/// 3. 清理：只删除「已校验 + 超过保留天数 + 未开启安全开关」的本地原图，删除前再校验一次包内哈希；
/// 4. 统计与告警：统计各目录占用，失败逐条记 Error/Warning 日志并通过返回值反馈给界面；
/// 5. 按需恢复：查看原图时从归档包解出到临时目录，不重建原图目录。
///
/// 缩略图、压缩图与数据库索引永不参与清理——它们才是长期可用的展示与检索依据。
/// </summary>
public sealed class PhotoArchiveService
{
    /// <summary>加密包头部标识（4 字节 ASCII），用于识别本项目生成的加密归档包。</summary>
    private static readonly byte[] EncryptedMagic = "MSA1"u8.ToArray();

    /// <summary>PBKDF2 迭代次数。</summary>
    private const int Pbkdf2Iterations = 120_000;

    /// <summary>自动归档/清理的执行周期。</summary>
    private static readonly TimeSpan AutoRunInterval = TimeSpan.FromHours(6);

    /// <summary>启动后首次自动归档的延迟，避开启动高峰。</summary>
    private static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(3);

    private static readonly ILogger Logger = AppLog.CreateLogger<PhotoArchiveService>();

    private static readonly Lazy<PhotoArchiveService> LazyInstance = new(() => new PhotoArchiveService());

    private CancellationTokenSource? _autoCts;

    private PhotoArchiveService()
    {
    }

    /// <summary>全局唯一实例。</summary>
    public static PhotoArchiveService Instance => LazyInstance.Value;

    /// <summary>归档失败（含校验失败）时触发，供界面做失败告警；事件在后台线程触发。</summary>
    public event EventHandler<string>? ArchiveFailed;

    /// <summary>当前生效的归档包根目录：设置值优先，为空时落在归档根下的 Photos\archive。</summary>
    public string CurrentPackageRoot
    {
        get
        {
            var configured = (SettingsService.Instance.Settings.PhotoArchiveRootPath ?? string.Empty).Trim();
            return configured.Length > 0
                ? configured
                : AppPaths.PhotoArchiveDir(FileStorageService.Instance.CurrentArchiveRoot);
        }
    }

    /// <summary>缩略图根目录（跟随文件归档根，长期保留）。</summary>
    public string ThumbsRoot => AppPaths.PhotoThumbsDir(FileStorageService.Instance.CurrentArchiveRoot);

    /// <summary>Web 压缩图根目录（跟随文件归档根，长期保留）。</summary>
    public string WebRoot => AppPaths.PhotoWebDir(FileStorageService.Instance.CurrentArchiveRoot);

    /// <summary>读取一次当前设置，形成本次运行使用的参数快照。</summary>
    /// <returns>归档参数。</returns>
    public PhotoArchiveOptions ReadOptions()
    {
        var settings = SettingsService.Instance.Settings;
        return new PhotoArchiveOptions(
            CurrentPackageRoot,
            (settings.PhotoCloudMirrorPath ?? string.Empty).Trim(),
            settings.PhotoKeepOriginalDays <= 0 ? 90 : settings.PhotoKeepOriginalDays,
            settings.PhotoKeepOriginalAlways,
            settings.PhotoArchiveEncryptEnabled,
            settings.PhotoArchivePassword ?? string.Empty);
    }

    /// <summary>
    /// 立即归档：把所有待归档（含上次失败）的原图按月 + 工点打包，并做包内哈希校验。
    /// 单张失败只影响该张，不中断整批；失败张数通过返回值与 <see cref="ArchiveFailed"/> 反馈。
    /// </summary>
    /// <param name="token">取消令牌。</param>
    /// <returns>本次归档结果。</returns>
    public async Task<PhotoArchiveRunResult> ArchivePendingAsync(CancellationToken token = default)
    {
        var options = ReadOptions();
        var db = DatabaseService.Instance;
        var messages = new List<string>();

        var pending = db.GetWatermarkPhotosByArchiveState(PhotoArchiveStates.Pending, 500);
        // 上次失败的重试：失败件原图仍在，重新打包不会丢数据
        pending.AddRange(db.GetWatermarkPhotosByArchiveState(PhotoArchiveStates.Failed, 200));

        var scanned = pending.Count;
        if (scanned == 0)
        {
            return new PhotoArchiveRunResult(0, 0, 0, 0, 0, 0, null, messages);
        }

        var packaged = 0;
        var verified = 0;
        var failed = 0;
        var packages = 0;
        long bytes = 0;

        try
        {
            Directory.CreateDirectory(options.PackageRoot);

            // 按「月份 + 工点」分组：每月每工点一个包，便于按项目和月份定位
            var groups = pending
                .Where(photo => !string.IsNullOrWhiteSpace(photo.OriginalPath))
                .GroupBy(photo => new
                {
                    Month = ResolveMonth(photo),
                    Site = SanitizeSiteName(photo.SiteName)
                });

            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();

                var monthDir = Path.Combine(options.PackageRoot, group.Key.Month);
                Directory.CreateDirectory(monthDir);

                var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var baseName = $"{group.Key.Site}_{stamp}";
                var extension = options.EffectiveEncrypt ? ".zip.aes" : ".zip";
                var packagePath = BuildUniquePath(monthDir, baseName, extension);
                var tempZip = Path.Combine(
                    EnsureTempDir(), $"photoarchive_{Guid.NewGuid():N}.zip");

                var groupPhotos = new List<(WatermarkPhoto Photo, string EntryName)>();
                string? encryptedCandidate = null;
                try
                {
                    using (var zipStream = new FileStream(tempZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
                    {
                        foreach (var photo in group)
                        {
                            token.ThrowIfCancellationRequested();

                            if (!File.Exists(photo.OriginalPath))
                            {
                                // 原图已被外部删除且没有归档：明确记为失败，绝不谎报归档成功
                                db.UpdateWatermarkPhotoArchive(
                                    photo.Id, string.Empty, string.Empty, PhotoArchiveStates.Failed);
                                failed++;
                                messages.Add($"照片 {photo.Id}（{photo.FileName}）原图不存在，无法归档。");
                                continue;
                            }

                            var entryName = $"{SafeShaPrefix(photo.Sha256)}_{photo.FileName}";
                            if (string.IsNullOrWhiteSpace(photo.FileName))
                            {
                                entryName = $"{SafeShaPrefix(photo.Sha256)}.jpg";
                            }

                            var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                            await using (var entryStream = entry.Open())
                            await using (var sourceStream = new FileStream(
                                             photo.OriginalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                             81920, useAsync: true))
                            {
                                await sourceStream.CopyToAsync(entryStream, token).ConfigureAwait(false);
                            }

                            groupPhotos.Add((photo, entryName));
                        }
                    }

                    if (groupPhotos.Count == 0)
                    {
                        TryDeleteFile(tempZip);
                        continue;
                    }

                    // 加密：先校验明文包，再加密成最终文件，避免密钥问题把未校验数据当成功
                    var finalPath = tempZip;
                    if (options.EffectiveEncrypt)
                    {
                        finalPath = Path.Combine(
                            EnsureTempDir(), $"photoarchive_{Guid.NewGuid():N}.zip.aes");
                        await EncryptFileAsync(tempZip, finalPath, options.Password, token).ConfigureAwait(false);
                        encryptedCandidate = finalPath;
                        TryDeleteFile(tempZip);
                    }

                    // 包内逐条校验：条目哈希必须与原图哈希一致
                    var groupVerified = await VerifyPackageAsync(finalPath, options, groupPhotos, token)
                        .ConfigureAwait(false);

                    var okPhotos = new List<(WatermarkPhoto Photo, string EntryName)>();
                    int bad = 0;
                    foreach (var (photo, entryName) in groupPhotos)
                    {
                        if (groupVerified.TryGetValue(photo.Id, out var problem))
                        {
                            bad++;
                            db.UpdateWatermarkPhotoArchive(
                                photo.Id, string.Empty, string.Empty, PhotoArchiveStates.Failed);
                            messages.Add($"照片 {photo.Id} 归档校验失败：{problem}");
                            Logger.LogError(
                                "归档校验失败：照片={PhotoId}，包={Package}，原因={Reason}",
                                photo.Id, finalPath, problem);
                        }
                        else
                        {
                            okPhotos.Add((photo, entryName));
                        }
                    }

                    if (okPhotos.Count == 0)
                    {
                        // 一条都没校验通过：包作废，原图全部保留
                        TryDeleteFile(finalPath);
                        failed += bad;
                        continue;
                    }

                    // 先落到最终路径，再写库：数据库里必须记录真实可用的归档包路径
                    MoveIntoPlace(finalPath, packagePath);

                    foreach (var (photo, entryName) in okPhotos)
                    {
                        db.UpdateWatermarkPhotoArchive(
                            photo.Id, packagePath, entryName, PhotoArchiveStates.Verified);
                    }

                    packages++;
                    packaged += okPhotos.Count;
                    verified += okPhotos.Count;
                    failed += bad;

                    var size = new FileInfo(packagePath).Length;
                    bytes += size;

                    await MirrorPackageAsync(packagePath, options, messages, token).ConfigureAwait(false);

                    Logger.LogInformation(
                        "归档包生成：{Package}（成功 {Ok} 张，失败 {Bad} 张，{Size} 字节，加密={Encrypted}）。",
                        packagePath, okPhotos.Count, bad, size, options.EffectiveEncrypt);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed += groupPhotos.Count;
                    messages.Add($"归档包 {packagePath} 生成失败：{ex.Message}");
                    Logger.LogError(ex, "归档包生成失败：{Package}", packagePath);
                    TryDeleteFile(tempZip);
                    TryDeleteFile(encryptedCandidate ?? string.Empty);

                    // 包没生成成功：这些照片一律回到待归档，原图保留，下次自动重试
                    foreach (var (photo, _) in groupPhotos)
                    {
                        db.UpdateWatermarkPhotoArchive(
                            photo.Id, string.Empty, string.Empty, PhotoArchiveStates.Failed);
                    }
                }
            }

            if (failed > 0)
            {
                ArchiveFailed?.Invoke(this, $"本次归档有 {failed} 张照片失败，原图已全部保留，详见日志。");
            }

            return new PhotoArchiveRunResult(
                scanned, packaged, verified, failed, packages, bytes, null, messages);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "归档任务整体失败。");
            ArchiveFailed?.Invoke(this, $"归档失败：{ex.Message}");
            return new PhotoArchiveRunResult(
                scanned, packaged, verified, failed, packages, bytes, ex.Message, messages);
        }
    }

    /// <summary>
    /// 清理过期原图：仅处理「已校验 + 超过保留天数 + 未开启安全开关」的照片；
    /// 删除前逐张重读归档包条目校验哈希，校验不过一律保留。
    /// </summary>
    /// <param name="token">取消令牌。</param>
    /// <returns>清理结果。</returns>
    public async Task<PhotoCleanupResult> CleanupExpiredOriginalsAsync(CancellationToken token = default)
    {
        var options = ReadOptions();
        var messages = new List<string>();

        if (options.KeepOriginalAlways)
        {
            return new PhotoCleanupResult(
                0, 0, 0, 0, null, new[] { "已开启「不自动删除原图」安全开关，本次未删除任何文件。" });
        }

        var cutoff = DateTime.Today.AddDays(-options.KeepOriginalDays).ToString("yyyy-MM-dd");
        var candidates = DatabaseService.Instance.GetExpiredArchivedPhotos(cutoff, 500);
        if (candidates.Count == 0)
        {
            return new PhotoCleanupResult(0, 0, 0, 0, null, messages);
        }

        var deleted = 0;
        var skipped = 0;
        long freed = 0;

        foreach (var photo in candidates)
        {
            token.ThrowIfCancellationRequested();

            if (!File.Exists(photo.OriginalPath))
            {
                // 原图已不在磁盘：只修正索引，不计入删除量
                DatabaseService.Instance.MarkWatermarkPhotoOriginalDeleted(photo.Id);
                skipped++;
                continue;
            }

            var problem = await VerifyPhotoEntryAsync(photo, options, token).ConfigureAwait(false);
            if (problem is not null)
            {
                skipped++;
                messages.Add($"照片 {photo.Id} 保留原图：{problem}");
                Logger.LogWarning("清理前校验未通过，保留原图：照片={PhotoId}，原因={Reason}", photo.Id, problem);
                DatabaseService.Instance.UpdateWatermarkPhotoArchive(
                    photo.Id, photo.ArchivePath, photo.ArchiveEntry, PhotoArchiveStates.Failed);
                continue;
            }

            try
            {
                var size = new FileInfo(photo.OriginalPath).Length;
                File.Delete(photo.OriginalPath);
                DatabaseService.Instance.MarkWatermarkPhotoOriginalDeleted(photo.Id);
                deleted++;
                freed += size;
            }
            catch (Exception ex)
            {
                skipped++;
                messages.Add($"照片 {photo.Id} 原图删除失败：{ex.Message}");
                Logger.LogWarning(ex, "删除原图失败：{File}", photo.OriginalPath);
            }
        }

        Logger.LogInformation(
            "原图清理完成：候选 {Candidates} 张，删除 {Deleted} 张，释放 {Freed} 字节，保留 {Skipped} 张。",
            candidates.Count, deleted, freed, skipped);

        return new PhotoCleanupResult(candidates.Count, deleted, freed, skipped, null, messages);
    }

    /// <summary>校验全部已归档照片的包内哈希，用于人工核对与失败告警。</summary>
    /// <param name="token">取消令牌。</param>
    /// <returns>校验结果。</returns>
    public async Task<PhotoVerifyResult> VerifyArchivesAsync(CancellationToken token = default)
    {
        var options = ReadOptions();
        var issues = new List<string>();

        var photos = new List<WatermarkPhoto>();
        photos.AddRange(DatabaseService.Instance.GetWatermarkPhotosByArchiveState(PhotoArchiveStates.Verified, 2000));
        photos.AddRange(DatabaseService.Instance.GetWatermarkPhotosByArchiveState(PhotoArchiveStates.Archived, 2000));

        if (photos.Count == 0)
        {
            return new PhotoVerifyResult(0, 0, 0, null, issues);
        }

        var ok = 0;
        var failed = 0;
        foreach (var photo in photos)
        {
            token.ThrowIfCancellationRequested();

            var problem = await VerifyPhotoEntryAsync(photo, options, token).ConfigureAwait(false);
            if (problem is null)
            {
                ok++;
                if (!string.Equals(photo.ArchiveState, PhotoArchiveStates.Verified, StringComparison.Ordinal))
                {
                    DatabaseService.Instance.UpdateWatermarkPhotoArchive(
                        photo.Id, photo.ArchivePath, photo.ArchiveEntry, PhotoArchiveStates.Verified);
                }
            }
            else
            {
                failed++;
                issues.Add($"照片 {photo.Id}：{problem}");
                DatabaseService.Instance.UpdateWatermarkPhotoArchive(
                    photo.Id, photo.ArchivePath, photo.ArchiveEntry, PhotoArchiveStates.Failed);
            }
        }

        if (failed > 0)
        {
            Logger.LogError("归档校验发现 {Count} 张照片异常。", failed);
            ArchiveFailed?.Invoke(this, $"归档校验发现 {failed} 张异常，原图不会被清理。");
        }

        return new PhotoVerifyResult(photos.Count, ok, failed, null, issues);
    }

    /// <summary>
    /// 按需恢复原图：把归档包内对应条目解出到临时目录并返回文件路径，供「查看原图」使用。
    /// </summary>
    /// <param name="photoId">照片主键。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>恢复后的文件路径；原图仍在或恢复失败时返回 null（原图仍在时调用方应直接用原路径）。</returns>
    public async Task<string?> RestoreOriginalAsync(int photoId, CancellationToken token = default)
    {
        var photos = DatabaseService.Instance.Query<WatermarkPhoto>(
            "SELECT * FROM WatermarkPhoto WHERE Id = @id LIMIT 1;",
            new Dictionary<string, object?> { ["@id"] = photoId });
        var photo = photos.FirstOrDefault();
        if (photo is null || string.IsNullOrWhiteSpace(photo.ArchivePath) || !File.Exists(photo.ArchivePath))
        {
            return null;
        }

        var options = ReadOptions();
        var restoreDir = Path.Combine(EnsureTempDir(), "PhotoRestore");
        Directory.CreateDirectory(restoreDir);

        var target = Path.Combine(restoreDir, $"{photo.Id}_{photo.FileName}");
        if (File.Exists(target))
        {
            return target;
        }

        var plainPackage = photo.ArchivePath;
        string? decrypted = null;
        try
        {
            if (IsEncryptedPackage(photo.ArchivePath))
            {
                decrypted = Path.Combine(EnsureTempDir(), $"restore_{Guid.NewGuid():N}.zip");
                await DecryptFileAsync(photo.ArchivePath, decrypted, options.Password, token).ConfigureAwait(false);
                plainPackage = decrypted;
            }

            using var archive = ZipFile.OpenRead(plainPackage);
            var entry = archive.GetEntry(photo.ArchiveEntry);
            if (entry is null)
            {
                Logger.LogWarning("归档包内找不到条目：照片={PhotoId}，条目={Entry}", photo.Id, photo.ArchiveEntry);
                return null;
            }

            await using var source = entry.Open();
            await using var destination = new FileStream(
                target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await source.CopyToAsync(destination, token).ConfigureAwait(false);
            return target;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "从归档包恢复原图失败：照片={PhotoId}", photo.Id);
            return null;
        }
        finally
        {
            if (decrypted is not null)
            {
                TryDeleteFile(decrypted);
            }
        }
    }

    /// <summary>统计缩略图、压缩图、归档包与原图四类占用，供设置页展示。</summary>
    /// <returns>占用快照。</returns>
    public PhotoStorageStats GetStorageStats()
    {
        var (thumbs, thumbBytes) = MeasureDirectory(ThumbsRoot);
        var (web, webBytes) = MeasureDirectory(WebRoot);
        var (packages, packageBytes) = MeasureDirectory(CurrentPackageRoot);
        var (originalCount, originalBytes) = DatabaseService.Instance.GetOriginalFootprint();

        return new PhotoStorageStats(
            (int)DatabaseService.Instance.CountWatermarkPhotos(),
            originalCount,
            originalBytes,
            thumbs,
            thumbBytes,
            web,
            webBytes,
            packages,
            packageBytes,
            (int)DatabaseService.Instance.CountWatermarkPhotos(PhotoArchiveStates.Pending),
            (int)DatabaseService.Instance.CountWatermarkPhotos(PhotoArchiveStates.Verified),
            (int)DatabaseService.Instance.CountWatermarkPhotos(PhotoArchiveStates.Failed));
    }

    /// <summary>启动定时归档/清理（每 6 小时一次，启动后 3 分钟首次执行）。重复调用无副作用。</summary>
    public void StartAutoSchedule()
    {
        if (_autoCts is not null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _autoCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(FirstRunDelay, cts.Token).ConfigureAwait(false);

                using var timer = new PeriodicTimer(AutoRunInterval);
                do
                {
                    await RunOnceAsync(cts.Token).ConfigureAwait(false);
                }
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // 应用退出
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "照片自动归档任务异常退出。");
            }
        }, cts.Token);
    }

    /// <summary>停止定时任务。重复调用无副作用。</summary>
    public void StopAutoSchedule()
    {
        var cts = _autoCts;
        _autoCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch
        {
            // 忽略取消期间异常
        }

        cts.Dispose();
    }

    /// <summary>自动任务单轮：先归档，再清理；异常各自兜底，互不影响。</summary>
    private async Task RunOnceAsync(CancellationToken token)
    {
        try
        {
            var result = await ArchivePendingAsync(token).ConfigureAwait(false);
            Logger.LogInformation(
                "自动归档完成：待处理 {Scanned} 张，成功 {Packaged} 张，失败 {Failed} 张。",
                result.Scanned, result.Packaged, result.Failed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "自动归档失败。");
        }

        try
        {
            var cleanup = await CleanupExpiredOriginalsAsync(token).ConfigureAwait(false);
            Logger.LogInformation(
                "自动清理完成：候选 {Candidates} 张，删除 {Deleted} 张。",
                cleanup.Candidates, cleanup.Deleted);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "自动清理失败。");
        }
    }

    /// <summary>校验一个归档包内若干照片条目，返回「照片 ID → 失败原因」；通过的条目不出现在结果里。</summary>
    private async Task<Dictionary<int, string>> VerifyPackageAsync(
        string packagePath,
        PhotoArchiveOptions options,
        List<(WatermarkPhoto Photo, string EntryName)> photos,
        CancellationToken token)
    {
        var problems = new Dictionary<int, string>();
        var plain = packagePath;
        string? decrypted = null;

        try
        {
            if (IsEncryptedPackage(packagePath))
            {
                decrypted = Path.Combine(EnsureTempDir(), $"verify_{Guid.NewGuid():N}.zip");
                await DecryptFileAsync(packagePath, decrypted, options.Password, token).ConfigureAwait(false);
                plain = decrypted;
            }

            using var archive = ZipFile.OpenRead(plain);
            foreach (var (photo, entryName) in photos)
            {
                token.ThrowIfCancellationRequested();

                var entry = archive.GetEntry(entryName);
                if (entry is null)
                {
                    problems[photo.Id] = $"包内缺少条目 {entryName}";
                    continue;
                }

                await using var stream = entry.Open();
                var actual = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                var actualHex = Convert.ToHexString(actual).ToLowerInvariant();
                if (!string.Equals(actualHex, photo.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    problems[photo.Id] = $"哈希不一致（期望 {Short(photo.Sha256)}，实际 {Short(actualHex)}）";
                }
            }
        }
        finally
        {
            if (decrypted is not null)
            {
                TryDeleteFile(decrypted);
            }
        }

        return problems;
    }

    /// <summary>校验单张照片的归档条目，返回 null 表示通过。</summary>
    private async Task<string?> VerifyPhotoEntryAsync(
        WatermarkPhoto photo, PhotoArchiveOptions options, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(photo.ArchivePath) || !File.Exists(photo.ArchivePath))
        {
            return "归档包不存在";
        }

        if (string.IsNullOrWhiteSpace(photo.ArchiveEntry))
        {
            return "缺少包内条目名";
        }

        var problems = await VerifyPackageAsync(
            photo.ArchivePath, options, new List<(WatermarkPhoto, string)> { (photo, photo.ArchiveEntry) }, token)
            .ConfigureAwait(false);

        return problems.TryGetValue(photo.Id, out var problem) ? problem : null;
    }

    /// <summary>把归档包复制到镜像目录（云盘私有目录 / 外置盘），保持「月份」子目录结构。</summary>
    private static async Task MirrorPackageAsync(
        string packagePath, PhotoArchiveOptions options, List<string> messages, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(options.MirrorRoot))
        {
            return;
        }

        try
        {
            var monthFolder = Path.GetFileName(Path.GetDirectoryName(packagePath)) ?? string.Empty;
            var mirrorDir = Path.Combine(options.MirrorRoot, monthFolder);
            Directory.CreateDirectory(mirrorDir);

            var target = Path.Combine(mirrorDir, Path.GetFileName(packagePath));
            await using var source = new FileStream(
                packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await using var destination = new FileStream(
                target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await source.CopyToAsync(destination, token).ConfigureAwait(false);

            Logger.LogInformation("归档包已镜像到：{Target}", target);
        }
        catch (Exception ex)
        {
            // 镜像失败不影响本地归档结果，但必须提示：云端/外置盘没有副本
            messages.Add($"归档包镜像失败（本地归档已完成）：{ex.Message}");
            Logger.LogWarning(ex, "归档包镜像失败：{Package} → {Mirror}", packagePath, options.MirrorRoot);
        }
    }

    /// <summary>加密文件：输出「MSA1 + 盐 + IV + AES-256-CBC 密文」。</summary>
    private static async Task EncryptFileAsync(
        string sourcePath, string targetPath, string password, CancellationToken token)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(16);
        using var aes = Aes.Create();
        aes.Key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password ?? string.Empty), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        await using var output = new FileStream(
            targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await output.WriteAsync(EncryptedMagic, token).ConfigureAwait(false);
        await output.WriteAsync(salt, token).ConfigureAwait(false);
        await output.WriteAsync(iv, token).ConfigureAwait(false);

        await using var input = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        await using var crypto = new CryptoStream(output, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true);
        await input.CopyToAsync(crypto, token).ConfigureAwait(false);
        await crypto.FlushFinalBlockAsync(token).ConfigureAwait(false);
    }

    /// <summary>解密加密归档包到目标明文 zip。</summary>
    private static async Task DecryptFileAsync(
        string sourcePath, string targetPath, string password, CancellationToken token)
    {
        await using var input = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);

        var header = new byte[4];
        await ReadExactlyAsync(input, header, token).ConfigureAwait(false);
        if (!header.AsSpan().SequenceEqual(EncryptedMagic))
        {
            throw new InvalidDataException("该文件不是本项目生成的加密归档包。");
        }

        var salt = new byte[16];
        var iv = new byte[16];
        await ReadExactlyAsync(input, salt, token).ConfigureAwait(false);
        await ReadExactlyAsync(input, iv, token).ConfigureAwait(false);

        using var aes = Aes.Create();
        aes.Key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password ?? string.Empty), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        await using var output = new FileStream(
            targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await using var crypto = new CryptoStream(input, aes.CreateDecryptor(), CryptoStreamMode.Read, leaveOpen: true);
        await crypto.CopyToAsync(output, token).ConfigureAwait(false);
    }

    /// <summary>按需把流读满指定字节数（FileStream 不保证一次读满）。</summary>
    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                throw new EndOfStreamException("加密归档包头不完整。");
            }

            offset += read;
        }
    }

    /// <summary>
    /// 判断归档包是否为加密包：只看文件头 4 字节标识，不看扩展名。
    /// （加密过程中使用的是临时文件名，扩展名不一定是 .aes，按扩展名判断会把加密包当明文 zip 打开。）
    /// </summary>
    private static bool IsEncryptedPackage(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var header = new byte[4];
            var read = stream.Read(header, 0, 4);
            return read == 4 && header.AsSpan().SequenceEqual(EncryptedMagic);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>按文件拍摄时间归入月份目录；无法解析时归入「未分类」。</summary>
    private static string ResolveMonth(WatermarkPhoto photo)
    {
        var source = string.IsNullOrWhiteSpace(photo.ShotAt) ? photo.CreatedAt : photo.ShotAt;
        return DateTime.TryParse(source, out var time)
            ? time.ToString("yyyy-MM")
            : "未分类";
    }

    /// <summary>工点名转成合法目录名，空值归为「未命名工点」。</summary>
    private static string SanitizeSiteName(string siteName)
    {
        var name = (siteName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return "未命名工点";
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        return name.Length > 40 ? name[..40] : name;
    }

    /// <summary>生成不重名的包路径：同名时追加 _2、_3。</summary>
    private static string BuildUniquePath(string directory, string baseName, string extension)
    {
        var path = Path.Combine(directory, baseName + extension);
        var index = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(directory, $"{baseName}_{index}{extension}");
            index++;
        }

        return path;
    }

    /// <summary>把临时包移动为最终包；跨卷时退化为复制后删除。</summary>
    private static void MoveIntoPlace(string sourcePath, string targetPath)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Move(sourcePath, targetPath, overwrite: true);
        }
        catch (IOException)
        {
            File.Copy(sourcePath, targetPath, overwrite: true);
            TryDeleteFile(sourcePath);
        }
    }

    /// <summary>统计目录下的文件数与总字节数；目录不存在或不可读时按 0 处理。</summary>
    private static (int Count, long Bytes) MeasureDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return (0, 0);
        }

        var count = 0;
        long bytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    count++;
                }
                catch
                {
                    // 单个文件被占用/已删除：跳过，不影响整体统计
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "统计目录占用失败：{Directory}", directory);
        }

        return (count, bytes);
    }

    /// <summary>确保临时目录存在。</summary>
    private static string EnsureTempDir()
    {
        Directory.CreateDirectory(AppPaths.TempDir);
        return AppPaths.TempDir;
    }

    /// <summary>哈希前 8 位（用于包内条目名），空哈希给占位值。</summary>
    private static string SafeShaPrefix(string sha256) =>
        string.IsNullOrWhiteSpace(sha256)
            ? "nohash"
            : sha256.Length >= 8 ? sha256[..8] : sha256;

    /// <summary>日志与提示里只展示哈希前 12 位。</summary>
    private static string Short(string sha256) =>
        string.IsNullOrWhiteSpace(sha256) ? "(空)" : sha256.Length > 12 ? sha256[..12] : sha256;

    /// <summary>尽力删除临时文件。</summary>
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件残留不影响业务
        }
    }
}
