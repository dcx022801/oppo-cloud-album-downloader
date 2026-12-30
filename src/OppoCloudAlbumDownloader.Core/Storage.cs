using System.Text.Json;
using OppoCloudAlbumDownloader.Core.Models;

namespace OppoCloudAlbumDownloader.Core.Services;

/// <summary>本机数据目录：%LOCALAPPDATA%\OppoCloudAlbumDownloader。</summary>
public static class AppPaths
{
    /// <summary>本机数据目录；测试可用环境变量 OPPO_CLOUD_DATA_DIR 重定向到临时目录。</summary>
    public static string AppDataDir
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("OPPO_CLOUD_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(overridden)) return overridden!;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OppoCloudAlbumDownloader");
        }
    }
    public static string SettingsFile => Path.Combine(AppDataDir, "settings.json");
    public static string IndexFile => Path.Combine(AppDataDir, "index.json");
    public static string LogsDir => Path.Combine(AppDataDir, "logs");
    public static string ThumbnailCacheDir => Path.Combine(AppDataDir, "cache", "thumbnails");
    public static string WebView2Dir => Path.Combine(AppDataDir, "webview2");
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    public AppSettings Settings { get; private set; } = new();

    public void Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                Settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOpts) ?? new AppSettings();
            else
                Settings = new AppSettings();
        }
        catch
        {
            Settings = new AppSettings();
        }
        Clamp();
    }

    public void Save()
    {
        Clamp();
        try
        {
            Directory.CreateDirectory(AppPaths.AppDataDir);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(Settings, JsonOpts));
        }
        catch (Exception ex)
        {
            Logger.Info("保存设置失败：" + ex.GetType().Name);
        }
    }

    private void Clamp()
    {
        Settings.MaxConcurrentDownloads = Math.Clamp(Settings.MaxConcurrentDownloads, 1, 8);
        Settings.ConnectionsPerFile = Math.Clamp(Settings.ConnectionsPerFile, 1, 16);
        Settings.MaxRetries = Math.Clamp(Settings.MaxRetries, 0, 10);
        Settings.DownloadRoot ??= "";
    }
}

public sealed class IndexStore
{
    private readonly Dictionary<string, DownloadRecord> _map = new(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public void Load()
    {
        _map.Clear();
        try
        {
            if (File.Exists(AppPaths.IndexFile))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, DownloadRecord>>(File.ReadAllText(AppPaths.IndexFile), JsonOpts);
                if (data != null)
                    foreach (var kv in data) _map[kv.Key] = kv.Value;
            }
        }
        catch (Exception ex)
        {
            Logger.Info("读取下载索引失败：" + ex.GetType().Name);
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.AppDataDir);
            File.WriteAllText(AppPaths.IndexFile, JsonSerializer.Serialize(_map, JsonOpts));
        }
        catch (Exception ex)
        {
            Logger.Info("保存下载索引失败：" + ex.GetType().Name);
        }
    }

    public DownloadRecord? Get(string globalUniqId) =>
        _map.TryGetValue(globalUniqId, out var rec) ? rec : null;

    public IEnumerable<DownloadRecord> All => _map.Values;

    public void Set(DownloadRecord rec)
    {
        rec.UpdatedAt = DateTime.Now;
        _map[rec.GlobalUniqId] = rec;
        Save();
    }

    public void Remove(string globalUniqId)
    {
        if (_map.Remove(globalUniqId)) Save();
    }
}

/// <summary>脱敏日志：只写操作类别、数量、错误类型；不写 URL 查询串、Cookie、令牌、文件名。</summary>
public static class Logger
{
    private static readonly object Gate = new();

    public static void Info(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\n";
            lock (Gate) File.AppendAllText(Path.Combine(AppPaths.LogsDir, "app.log"), line);
        }
        catch { }
    }
}
