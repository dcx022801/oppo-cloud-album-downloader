using System.Text.Json;
using OppoCloudAlbumDownloader.Core.Models;

namespace OppoCloudAlbumDownloader.Core.Services;

/// <summary>把正在运行的下载队列和登录态交给新进程。文件含会话信息，只放在本机数据目录，读完即删。</summary>
public sealed class RuntimeHandoff
{
    public int Aria2Port { get; set; }
    public string Aria2Secret { get; set; } = "";
    public int Aria2Pid { get; set; }
    public string DownloadRoot { get; set; } = "";
    public List<SessionCookie> Cookies { get; set; } = new();
    public List<HandoffTask> Tasks { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
    }

    public static RuntimeHandoff Load(string path)
    {
        var text = File.ReadAllText(path);
        return JsonSerializer.Deserialize<RuntimeHandoff>(text, JsonOpts) ?? new RuntimeHandoff();
    }

    public static string DefaultPath => Path.Combine(AppPaths.AppDataDir, "handoff.json");
    public static string ReadyPath => Path.Combine(AppPaths.AppDataDir, "handoff.ready");
}

/// <summary>一条待恢复的下载任务。状态用枚举名，避免和界面数字绑定。</summary>
public sealed class HandoffTask
{
    public string State { get; set; } = "Queued";
    public string Gid { get; set; } = "";
    public string Dir { get; set; } = "";
    public string OutFileName { get; set; } = "";
    public string FinalPath { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string ModeType { get; set; } = "sync";
    public int Attempt { get; set; }
    public double Progress { get; set; }
    public AlbumItem Item { get; set; } = new();
}
