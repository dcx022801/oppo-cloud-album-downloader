using System.Text.Json;
using System.Text.Json.Serialization;

namespace OppoCloudAlbumDownloader.Core.Models;

/// <summary>应用设置，保存在 %LOCALAPPDATA%\OppoCloudAlbumDownloader\settings.json。</summary>
public sealed class AppSettings
{
    public string DownloadRoot { get; set; } = "";
    public bool SkipStartupDirectoryPrompt { get; set; }
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int ConnectionsPerFile { get; set; } = 1;
    public int MaxRetries { get; set; } = 5;
    /// <summary>识别登录账户并记住每个来源的加载位置，默认开启。</summary>
    public bool RememberLoadedContent { get; set; } = true;
}

public sealed class DeviceOption
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string ModeType { get; set; } = "sync";
    public long Amount { get; set; }

    public string DisplayName =>
        ModeType == "sync" ? "同步数据" :
        string.IsNullOrWhiteSpace(DeviceName) ? "备份设备" :
        DeviceName == "all" ? "备份：全部" : $"备份：{DeviceName}";
}

public sealed class SignResponse
{
    public int ErrorCode { get; set; }
    public string Errmsg { get; set; } = "";
    public string Token { get; set; } = "";
    public string UploadToken { get; set; } = "";
}

public sealed class RouteResponse
{
    public int ErrorCode { get; set; }
    public string Errmsg { get; set; } = "";
    public RouteInfo? Route { get; set; }
    public bool PlayVideo { get; set; }
}

public sealed class RouteInfo
{
    public string UserId { get; set; } = "";
    public int Manufacturer { get; set; }
    public string Bucket { get; set; } = "";
    public List<string> Address { get; set; } = new();
    public bool IoLimit { get; set; }
    public long ServerTime { get; set; }
    public long RetryTime { get; set; }
}

public sealed class DeviceViewResponse
{
    public int Code { get; set; }
    public DeviceViewData? Data { get; set; }
}

public sealed class DeviceViewData
{
    public long SyncAmount { get; set; }
    public JsonElement? CurrentDevice { get; set; }
    public List<BackupDevice>? BackupDatas { get; set; }
}

public sealed class BackupDevice
{
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public long BackupAmount { get; set; }
}

public sealed class AlbumCountResponse
{
    public int Code { get; set; }
    public AlbumCountData? Data { get; set; }
}

public sealed class AlbumCountData
{
    public int ErrorCode { get; set; }
    public string? Errmsg { get; set; }
    public FileCount? FileCount { get; set; }
}

public sealed class FileCount
{
    public long Photo { get; set; }
    public long Album { get; set; }
    public long Recycle { get; set; }
}

public sealed class DayViewResponse
{
    public int Code { get; set; }
    public DayViewData? Data { get; set; }
}

public sealed class DayViewData
{
    public List<DayGroup> Items { get; set; } = new();
    public string? Transparent { get; set; }
    public bool Final { get; set; }
}

public sealed class DayGroup
{
    public string? Date { get; set; }
    public bool CurrentHasDate { get; set; }
    public List<AlbumItem> CloudAlbumItemList { get; set; } = new();
}

public sealed class AlbumDirListResponse
{
    public int Code { get; set; }
    public AlbumDirListData? Data { get; set; }
}

public sealed class AlbumDirListData
{
    public bool HasMore { get; set; }
    public string? Last { get; set; }
    public List<AlbumDirItem> AlbumContents { get; set; } = new();
}

public sealed class AlbumDirItem
{
    public string? AlbumName { get; set; }
    public string? AlbumPath { get; set; }
    public long AlbumCount { get; set; }
    public int AlbumType { get; set; }
    public string? AlbumId { get; set; }
    public string? RouteSN { get; set; }
    public int FileType { get; set; }
    public string? OosId { get; set; }
    public string? GlobalUniqueId { get; set; }
    public string? FileName { get; set; }
    public int Orientation { get; set; }
}

public sealed class AlbumDirDetailResponse
{
    public int Code { get; set; }
    public AlbumDirDetailData? Data { get; set; }
}

public sealed class AlbumDirDetailData
{
    public List<AlbumDetailGroup> Items { get; set; } = new();
    public bool HasMore { get; set; }
    public long TotalCount { get; set; }
    public string? Transparent { get; set; }
}

public sealed class AlbumDetailGroup
{
    public string? Date { get; set; }
    public bool CurrentHasMore { get; set; }
    public List<AlbumItem> AlbumH5ItemList { get; set; } = new();
}

/// <summary>相册条目（时间线与相册明细共用）。未知字段被忽略。</summary>
public sealed class AlbumItem
{
    public string GlobalUniqId { get; set; } = "";
    public string OosId { get; set; } = "";
    public int FileMediaType { get; set; }
    public string FileName { get; set; } = "";
    public long Datetaken { get; set; }
    public int Orientation { get; set; }
    public int Height { get; set; }
    public int Width { get; set; }
    public string? Transparent { get; set; }
    public long FileSize { get; set; }
    public string? FileMD5 { get; set; }
    public long FileModifyTime { get; set; }
    public long CreateTime { get; set; }
    public long UpdateTime { get; set; }
    public long UploadTime { get; set; }
    public int RemainDeleteDays { get; set; }
    public string? AlbumId { get; set; }
    public string? ExistAlbumIds { get; set; }
    public string? UserId { get; set; }

    [JsonIgnore] public bool IsVideo => FileMediaType == 3;

    /// <summary>transparent 是 JSON 字符串（如 {"isOlive":0}），解析失败按非实况处理。</summary>
    [JsonIgnore]
    public bool IsOlive
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Transparent)) return false;
            try
            {
                using var doc = JsonDocument.Parse(Transparent);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("isOlive", out var el))
                {
                    return el.ValueKind == JsonValueKind.Number ? el.GetInt32() != 0 :
                           el.ValueKind == JsonValueKind.True || (el.ValueKind == JsonValueKind.String && el.GetString() == "1");
                }
            }
            catch { }
            return false;
        }
    }
}

/// <summary>来源下拉项：某设备的时间线或某个相册。</summary>
public sealed class SourceOption
{
    public DeviceOption Device { get; set; } = new();
    public AlbumDirItem? Album { get; set; }
    public string Display { get; set; } = "";
    public bool IsTimeline => Album == null;
    public override string ToString() => Display;
}

/// <summary>下载索引记录（index.json）。</summary>
public sealed class DownloadRecord
{
    public string GlobalUniqId { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }
    public string FinalPath { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Error { get; set; }
    public DateTime UpdatedAt { get; set; }
}
