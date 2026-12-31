using System.Runtime.InteropServices;
using OppoCloudAlbumDownloader.Core.Models;

namespace OppoCloudAlbumDownloader.Core.Services;

public sealed record TargetPathResult(string Path, bool AlreadyComplete);

/// <summary>下载目录、文件名与归档路径规则。全部为纯本地计算，便于单元测试。</summary>
public static class PathService
{
    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    /// <summary>通过 Known Folder API 获取真实「下载」文件夹（可能被重定向到网络共享）。</summary>
    public static string GetDownloadsFolder()
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            var id = DownloadsFolderId;
            int hr = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out p);
            if (hr == 0 && p != IntPtr.Zero)
            {
                var s = Marshal.PtrToStringUni(p);
                if (!string.IsNullOrWhiteSpace(s)) return s!;
            }
        }
        catch { }
        finally
        {
            if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public static string GetDefaultDownloadRoot() => Path.Combine(GetDownloadsFolder(), "oppo");

    /// <summary>把用户输入解析为绝对路径；空或空白表示「系统下载文件夹\oppo」。</summary>
    public static string ResolveRoot(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return Path.GetFullPath(GetDefaultDownloadRoot());
        var p = Environment.ExpandEnvironmentVariables(input.Trim().Trim('"'));
        return Path.GetFullPath(p);
    }

    /// <summary>创建目录并验证可写；失败返回 false 与中文原因。</summary>
    public static bool TryPrepareDirectory(string dir, out string error)
    {
        error = "";
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".oppo-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>优先拍摄时间，其次创建时间、上传时间、修改时间、更新时间。</summary>
    public static long PickTimestamp(AlbumItem item)
    {
        foreach (var ms in new[] { item.Datetaken, item.CreateTime, item.UploadTime, item.FileModifyTime, item.UpdateTime })
            if (ms > 0) return ms;
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public static DateTimeOffset TimestampToLocal(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();

    public static string BuildDirectory(string root, long timestampMs)
    {
        var local = TimestampToLocal(timestampMs);
        return Path.Combine(root, local.ToString("yyyy"), local.ToString("yyyy-MM"));
    }

    /// <summary>按原文件名规则清洗：非法字符替换、去除尾随点/空格、规避 Windows 保留名。</summary>
    public static string SanitizeFileName(string? name)
    {
        var s = (name ?? "").Trim();
        if (s.Length == 0) return "未命名文件";
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var ch in invalid)
            s = s.Replace(ch, '_');
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s) sb.Append(ch < 32 ? '_' : ch);
        s = sb.ToString().TrimEnd('.', ' ');
        if (s.Length == 0) return "未命名文件";

        var dot = s.IndexOf('.');
        var stem = dot > 0 ? s[..dot] : s;
        var upper = stem.Trim().ToUpperInvariant();
        var reserved = new HashSet<string> { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(upper)) s = "_" + s;

        if (s.Length > 180)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = "";
            s = s[..(180 - ext.Length)] + ext;
        }
        return s;
    }

    public static string BuildBaseName(AlbumItem item)
    {
        var name = string.IsNullOrWhiteSpace(item.FileName)
            ? $"IMG{PickTimestamp(item)}{(item.IsVideo ? ".mp4" : ".jpg")}"
            : item.FileName;
        return SanitizeFileName(name);
    }

    public static string SuffixName(string fileName, int index)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        return $"{stem} ({index}){ext}";
    }

    public static bool IsCompleteOnDisk(string path, long expectedSize)
    {
        try
        {
            return File.Exists(path) && !File.Exists(path + ".aria2") && new FileInfo(path).Length == expectedSize;
        }
        catch { return false; }
    }

    /// <summary>决定最终落点：完整同名文件跳过；同名不同大小/残留文件或并发任务已预留的路径不覆盖，改用 (1)、(2)… 后缀。</summary>
    public static TargetPathResult ChooseTargetPath(string root, AlbumItem item, ISet<string>? reserved = null)
    {
        var dir = BuildDirectory(root, PickTimestamp(item));
        var baseName = BuildBaseName(item);
        var candidate = Path.Combine(dir, baseName);
        bool IsReserved(string path) => reserved != null && reserved.Contains(path);
        if (!IsReserved(candidate) && IsCompleteOnDisk(candidate, item.FileSize))
            return new TargetPathResult(candidate, true);
        if (!IsReserved(candidate) && !File.Exists(candidate) && !File.Exists(candidate + ".aria2"))
            return new TargetPathResult(candidate, false);
        for (int i = 1; i < 100000; i++)
        {
            var c = Path.Combine(dir, SuffixName(baseName, i));
            if (!IsReserved(c) && !File.Exists(c) && !File.Exists(c + ".aria2"))
                return new TargetPathResult(c, false);
        }
        throw new IOException("无法为文件生成不冲突的名称");
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes / 1024.0;
        if (v < 1024) return $"{v:0.#} KB";
        v /= 1024.0;
        if (v < 1024) return $"{v:0.##} MB";
        v /= 1024.0;
        return $"{v:0.##} GB";
    }

    public static string FormatTime(long ms)
    {
        if (ms <= 0) return "—";
        return TimestampToLocal(ms).ToString("yyyy-MM-dd HH:mm:ss");
    }
}
