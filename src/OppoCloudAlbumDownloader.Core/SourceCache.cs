using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OppoCloudAlbumDownloader.Core.Models;

namespace OppoCloudAlbumDownloader.Core.Services;

/// <summary>某个账户某个来源的已加载快照（仅保存在本机数据目录）。</summary>
public sealed class SourceCacheSnapshot
{
    public int Version { get; set; } = 1;
    public List<AlbumItem> Items { get; set; } = new();
    public string TimelineCursor { get; set; } = "";
    public bool FirstTimelinePage { get; set; } = true;
    public bool TimelineFinal { get; set; } = true;
    public string AlbumCursor { get; set; } = "";
    public bool AlbumHasMore { get; set; }
    public DateTime SavedAt { get; set; }
}

/// <summary>
/// 按登录账户隔离的来源加载缓存。账户标识与来源标识只以哈希形式落盘，不保存 Cookie、令牌或原始账户号。
/// </summary>
public static class AccountLoadCache
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public static string GetAccountKey(OppoSession session, string fallbackUserId = "")
    {
        var digest = session.GetCookie("USER_ID_DIGEST");
        var raw = !string.IsNullOrWhiteSpace(digest) ? "digest:" + digest :
            !string.IsNullOrWhiteSpace(fallbackUserId) ? "user:" + fallbackUserId : "";
        return raw.Length == 0 ? "" : Hash("oppo-account:" + raw);
    }

    public static string GetSourceKey(SourceOption source)
    {
        var album = source.IsTimeline ? "timeline" : (source.Album?.AlbumId ?? "");
        var raw = $"mode={source.Device.ModeType}\ndevice={source.Device.DeviceId}\nalbum={album}";
        return Hash("oppo-source:" + raw);
    }

    public static string GetFilePath(string accountKey, string sourceKey)
    {
        if (string.IsNullOrWhiteSpace(accountKey) || string.IsNullOrWhiteSpace(sourceKey)) return "";
        return Path.Combine(AppPaths.AccountCacheDir, accountKey, "sources", sourceKey + ".json");
    }

    public static SourceCacheSnapshot? Load(string accountKey, string sourceKey)
    {
        try
        {
            var path = GetFilePath(accountKey, sourceKey);
            if (path.Length == 0 || !File.Exists(path)) return null;
            var snap = JsonSerializer.Deserialize<SourceCacheSnapshot>(File.ReadAllText(path), JsonOpts);
            return snap?.Version == 1 ? snap : null;
        }
        catch { return null; }
    }

    public static void Save(string accountKey, string sourceKey, SourceCacheSnapshot snapshot)
    {
        try
        {
            var path = GetFilePath(accountKey, sourceKey);
            if (path.Length == 0) return;
            snapshot.Version = 1;
            snapshot.SavedAt = DateTime.Now;
            // 条目不保存账户号；缓存只在本机使用。
            foreach (var item in snapshot.Items) item.UserId = null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts));
            File.Move(tmp, path, true);
        }
        catch { }
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..32];
}
