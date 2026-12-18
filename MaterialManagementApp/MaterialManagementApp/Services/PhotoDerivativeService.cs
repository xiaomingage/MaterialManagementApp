using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MaterialManagementApp.Services;

/// <summary>派生图生成结果：缩略图、Web 压缩图路径与原图像素尺寸。</summary>
/// <param name="ThumbPath">缩略图绝对路径。</param>
/// <param name="WebPath">Web 压缩图绝对路径。</param>
/// <param name="Width">原图像素宽度（未缩放）。</param>
/// <param name="Height">原图像素高度（未缩放）。</param>
public sealed record PhotoDerivativeResult(string ThumbPath, string WebPath, int Width, int Height);

/// <summary>
/// 水印照片派生图服务：计算 SHA256、读取拍摄尺寸，并生成两档压缩图。
///
/// 产物约定（都以原图哈希命名，天然去重、可重复生成且不覆盖他人文件）：
///   thumbs/&lt;哈希前两位&gt;/&lt;sha256&gt;.jpg　长边 384px（落在 256~512 区间），用于列表与气泡缩略图；
///   web/&lt;哈希前两位&gt;/&lt;sha256&gt;.jpg　　长边 2200px、质量 82（落在 1920~2560 / 75~85 区间），用于详情预览。
/// 两档均输出 JPEG：WIC 无 WebP 编码器，JPEG 是有损压缩里唯一能保证水印文字可读且全平台可解码的选择。
/// </summary>
public sealed class PhotoDerivativeService
{
    /// <summary>缩略图长边上限（像素）。</summary>
    public const uint ThumbMaxEdge = 384;

    /// <summary>Web 压缩图长边上限（像素）。</summary>
    public const uint WebMaxEdge = 2200;

    /// <summary>Web 压缩图 JPEG 质量（0~1，对应 82）。</summary>
    public const float WebQuality = 0.82f;

    /// <summary>缩略图 JPEG 质量（0~1，对应 80）。</summary>
    public const float ThumbQuality = 0.80f;

    private static readonly ILogger Logger = AppLog.CreateLogger<PhotoDerivativeService>();

    private static readonly Lazy<PhotoDerivativeService> LazyInstance = new(() => new PhotoDerivativeService());

    private PhotoDerivativeService()
    {
    }

    /// <summary>全局唯一实例。</summary>
    public static PhotoDerivativeService Instance => LazyInstance.Value;

    /// <summary>分块计算文件 SHA256（小写十六进制），大图也不一次性读入内存。</summary>
    /// <param name="filePath">文件绝对路径。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>64 位小写十六进制哈希。</returns>
    public async Task<string> ComputeSha256Async(string filePath, CancellationToken token)
    {
        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>读取原图像素尺寸（不生成任何文件）。</summary>
    /// <param name="filePath">图片绝对路径。</param>
    /// <returns>宽高；解码失败时返回 (0, 0)。</returns>
    public async Task<(int Width, int Height)> ReadDimensionsAsync(string filePath)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath);
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            return ((int)decoder.PixelWidth, (int)decoder.PixelHeight);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "读取图片尺寸失败：{File}", filePath);
            return (0, 0);
        }
    }

    /// <summary>
    /// 生成缩略图与 Web 压缩图。任一步失败都返回 null 并写 Warning 日志，
    /// 调用方仍应入库照片索引（业务页面回退到原图路径展示），不能因为压缩失败丢照片。
    /// </summary>
    /// <param name="sourcePath">原图绝对路径。</param>
    /// <param name="sha256">原图哈希（用作文件名）。</param>
    /// <param name="thumbsRoot">缩略图根目录。</param>
    /// <param name="webRoot">Web 压缩图根目录。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>生成结果；失败时返回 null。</returns>
    public async Task<PhotoDerivativeResult?> CreateDerivativesAsync(
        string sourcePath, string sha256, string thumbsRoot, string webRoot, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(sha256) || sha256.Length < 2)
        {
            Logger.LogWarning("派生图生成跳过：哈希为空，文件={File}", sourcePath);
            return null;
        }

        try
        {
            var thumbPath = Path.Combine(AppPaths.PhotoBucketDir(thumbsRoot, sha256), $"{sha256}.jpg");
            var webPath = Path.Combine(AppPaths.PhotoBucketDir(webRoot, sha256), $"{sha256}.jpg");

            Directory.CreateDirectory(Path.GetDirectoryName(thumbPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(webPath)!);

            var (width, height) = await EncodeAsync(sourcePath, thumbPath, ThumbMaxEdge, ThumbQuality, token)
                .ConfigureAwait(false);
            await EncodeAsync(sourcePath, webPath, WebMaxEdge, WebQuality, token).ConfigureAwait(false);

            return new PhotoDerivativeResult(thumbPath, webPath, width, height);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "生成缩略图/压缩图失败，原图仍保留：{File}", sourcePath);
            return null;
        }
    }

    /// <summary>
    /// 解码 → 等比缩放到长边上限 → 编码为 JPEG 落盘。
    /// 返回原图（未缩放）的像素宽高，供索引记录拍摄尺寸。
    /// </summary>
    private static async Task<(int Width, int Height)> EncodeAsync(
        string sourcePath, string targetPath, uint maxEdge, float quality, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var file = await StorageFile.GetFileFromPathAsync(sourcePath);
        using var input = await file.OpenAsync(FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(input);

        var originalWidth = decoder.PixelWidth;
        var originalHeight = decoder.PixelHeight;

        var scale = Math.Min(1.0, (double)maxEdge / Math.Max(originalWidth, originalHeight));
        var targetWidth = (uint)Math.Max(1, Math.Round(originalWidth * scale));
        var targetHeight = (uint)Math.Max(1, Math.Round(originalHeight * scale));

        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = targetWidth, ScaledHeight = targetHeight },
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);

        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output);

        var properties = new BitmapPropertySet
        {
            { "ImageQuality", new BitmapTypedValue(quality, PropertyType.Single) }
        };
        await encoder.BitmapProperties.SetPropertiesAsync(properties);

        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();

        token.ThrowIfCancellationRequested();

        output.Seek(0);
        var bytes = new byte[output.Size];
        using (var reader = new DataReader(output.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)bytes.Length);
            reader.ReadBytes(bytes);
        }

        await File.WriteAllBytesAsync(targetPath, bytes, token).ConfigureAwait(false);

        return ((int)originalWidth, (int)originalHeight);
    }
}
