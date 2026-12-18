using System.Text.Json.Serialization;

namespace MaterialManagementApp.Models;

/// <summary>
/// 图片归档状态取值（数据库存字符串常量，不用枚举：
/// 通用反射映射无法把列里的字符串安全转成枚举，存字符串可避免读取时静默丢值）。
/// </summary>
public static class PhotoArchiveStates
{
    /// <summary>已入库，尚未打包归档。</summary>
    public const string Pending = "Pending";

    /// <summary>已写入归档包，但尚未做过哈希校验。</summary>
    public const string Archived = "Archived";

    /// <summary>归档包内条目哈希与原图哈希一致，允许清理原图。</summary>
    public const string Verified = "Verified";

    /// <summary>归档或校验失败，原图必须保留。</summary>
    public const string Failed = "Failed";
}

/// <summary>
/// 水印照片索引，对应数据库 WatermarkPhoto 表。
/// 只存元数据与文件路径，绝不存图片二进制：缩略图、压缩图、原图归档包都在磁盘上，
/// 业务页面按 <see cref="Id"/> 取 <see cref="ThumbPath"/> / <see cref="WebPath"/> 加载。
/// </summary>
public sealed class WatermarkPhoto
{
    /// <summary>主键，自增；业务页面用它作为图片 ID。</summary>
    public int Id { get; set; }

    /// <summary>原图 SHA256（小写十六进制），全库唯一，用于去重与归档校验。</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>原图文件名（不含目录）。</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>原图完整路径；原图被清理后该路径可能已不存在。</summary>
    public string OriginalPath { get; set; } = string.Empty;

    /// <summary>原图字节数。</summary>
    public long OriginalSize { get; set; }

    /// <summary>原图像素宽度（拍摄尺寸，未缩放）。</summary>
    public int Width { get; set; }

    /// <summary>原图像素高度（拍摄尺寸，未缩放）。</summary>
    public int Height { get; set; }

    /// <summary>拍摄时间（水印识别值；识别不到时回退文件修改时间），格式 yyyy-MM-dd HH:mm。</summary>
    public string ShotAt { get; set; } = string.Empty;

    /// <summary>工点名，与 SiteProgressDaily.SiteName 一致。</summary>
    public string SiteName { get; set; } = string.Empty;

    /// <summary>业务类别（枚举名，与 SiteProgressDaily.Category 一致）。</summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>关联的业务记录 ID：指向 SiteProgressDaily.Id；0 表示未关联。</summary>
    public int SiteProgressId { get; set; }

    /// <summary>OCR 识别出的水印全文（超长截断，仅用于排查与检索）。</summary>
    public string OcrText { get; set; } = string.Empty;

    /// <summary>缩略图路径（长边约 384px 的 JPEG）。</summary>
    public string ThumbPath { get; set; } = string.Empty;

    /// <summary>Web 压缩图路径（长边约 2200px 的 JPEG，保证水印文字可读）。</summary>
    public string WebPath { get; set; } = string.Empty;

    /// <summary>所属归档包路径（zip / 加密包）；空表示尚未归档。</summary>
    public string ArchivePath { get; set; } = string.Empty;

    /// <summary>归档包内条目名（用于校验与按需恢复）。</summary>
    public string ArchiveEntry { get; set; } = string.Empty;

    /// <summary>归档状态，取值见 <see cref="PhotoArchiveStates"/>。</summary>
    public string ArchiveState { get; set; } = PhotoArchiveStates.Pending;

    /// <summary>原图是否已清理（1=已删除本地原图，仅凭归档包恢复）。</summary>
    public bool IsOriginalDeleted { get; set; }

    /// <summary>入库时间，格式 yyyy-MM-dd HH:mm:ss。</summary>
    public string CreatedAt { get; set; } = string.Empty;

    /// <summary>最后更新时间，格式 yyyy-MM-dd HH:mm:ss。</summary>
    public string UpdatedAt { get; set; } = string.Empty;

    /// <summary>原图当前是否仍在磁盘上（派生属性，不落库）。</summary>
    [JsonIgnore]
    public bool HasOriginal => !IsOriginalDeleted
                               && !string.IsNullOrWhiteSpace(OriginalPath)
                               && System.IO.File.Exists(OriginalPath);

    /// <summary>列表展示用的拍摄时间文本；缺失时退回创建时间。</summary>
    [JsonIgnore]
    public string ShotAtText => string.IsNullOrWhiteSpace(ShotAt) ? CreatedAt : ShotAt;

    /// <summary>尺寸展示文本，如「4000 × 3000」；未知时给出占位。</summary>
    [JsonIgnore]
    public string SizeText => Width > 0 && Height > 0 ? $"{Width} × {Height}" : "尺寸未知";

    /// <summary>归档状态中文说明。</summary>
    [JsonIgnore]
    public string ArchiveStateText => ArchiveState switch
    {
        PhotoArchiveStates.Verified => "已校验",
        PhotoArchiveStates.Archived => "已归档",
        PhotoArchiveStates.Failed => "归档失败",
        _ => "待归档"
    };
}

/// <summary>
/// 图片存储占用统计快照（只统计文件体积与数量，不含内容）。
/// </summary>
/// <param name="PhotoCount">索引中的照片总数。</param>
/// <param name="OriginalCount">原图仍在磁盘上的张数。</param>
/// <param name="OriginalBytes">原图占用字节数。</param>
/// <param name="ThumbCount">缩略图文件数。</param>
/// <param name="ThumbBytes">缩略图占用字节数。</param>
/// <param name="WebCount">压缩图文件数。</param>
/// <param name="WebBytes">压缩图占用字节数。</param>
/// <param name="ArchivePackageCount">归档包文件数。</param>
/// <param name="ArchiveBytes">归档包占用字节数。</param>
/// <param name="PendingArchiveCount">待归档张数。</param>
/// <param name="VerifiedCount">已校验张数。</param>
/// <param name="FailedCount">归档失败张数。</param>
public sealed record PhotoStorageStats(
    int PhotoCount,
    int OriginalCount,
    long OriginalBytes,
    int ThumbCount,
    long ThumbBytes,
    int WebCount,
    long WebBytes,
    int ArchivePackageCount,
    long ArchiveBytes,
    int PendingArchiveCount,
    int VerifiedCount,
    int FailedCount);
