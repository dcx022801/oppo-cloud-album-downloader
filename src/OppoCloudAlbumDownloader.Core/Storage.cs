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
    public static string AccountCacheDir => Path.Combine(AppDataDir, "accounts");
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

    /// <summary>只更新内存，不立即写盘。批量改动后由调用方统一调用一次 Save。</summary>
    public void SetDeferred(DownloadRecord rec)
    {
        rec.UpdatedAt = DateTime.Now;
        _map[rec.GlobalUniqId] = rec;
    }

    public void Remove(string globalUniqId)
    {
        if (_map.Remove(globalUniqId)) Save();
    }
}

/// <summary>下载索引的批量维护。避免在启动时逐条写盘导致界面长时间卡住。</summary>
public static class IndexMaintenance
{
    /// <summary>清理上次会话的未完成记录，并把确认完整的文件改回 Completed。只在最后写盘一次。</summary>
    /// <param name="verifyCompleted">是否逐条检查 Completed 的磁盘文件。启动为提速可关闭，条目加载时仍会按需复核。</param>
    public static int CleanupIncomplete(IndexStore index, bool verifyCompleted = true)
    {
        int changed = 0;
        foreach (var rec in index.All.ToList())
        {
            try
            {
                if (rec.Status == "Completed")
                {
                    if (!verifyCompleted) continue;
                    if (!PathService.IsCompleteOnDisk(rec.FinalPath, rec.FileSize))
                    {
                        rec.Status = "Interrupted";
                        rec.Error = "本地文件不完整，请重试";
                        index.SetDeferred(rec);
                        changed++;
                    }
                    continue;
                }
                if (!string.IsNullOrEmpty(rec.FinalPath))
                {
                    if (File.Exists(rec.FinalPath) && rec.FileSize > 0 && new FileInfo(rec.FinalPath).Length == rec.FileSize && !File.Exists(rec.FinalPath + ".aria2"))
                    {
                        rec.Status = "Completed";
                        rec.Error = null;
                        index.SetDeferred(rec);
                        changed++;
                        continue;
                    }
                    if (File.Exists(rec.FinalPath)) File.Delete(rec.FinalPath);
                    if (File.Exists(rec.FinalPath + ".aria2")) File.Delete(rec.FinalPath + ".aria2");
                }
                rec.Status = "Interrupted";
                rec.Error = "上次会话未完成，请重试";
                index.SetDeferred(rec);
                changed++;
            }
            catch (Exception ex)
            {
                Logger.Info("清理未完成下载失败：" + ex.GetType().Name);
            }
        }
        if (changed > 0) index.Save();
        return changed;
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
