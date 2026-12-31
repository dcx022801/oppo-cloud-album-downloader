using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OppoCloudAlbumDownloader.Core.Services;

public sealed class Aria2Status
{
    public string Gid { get; set; } = "";
    public string Status { get; set; } = ""; // active / waiting / paused / complete / error / removed
    public long TotalLength { get; set; }
    public long CompletedLength { get; set; }
    public long DownloadSpeed { get; set; }
    public int ErrorCode { get; set; }
    public string ErrorMessage { get; set; } = "";
    public string Dir { get; set; } = "";
    public string FilePath { get; set; } = "";
}

/// <summary>内置 aria2c 子进程 + 本地 JSON-RPC（仅绑定 127.0.0.1，每次启动随机 rpc-secret）。</summary>
public sealed class Aria2Client : IAsyncDisposable
{
    private Process? _process;
    private HttpClient? _rpc;
    private string _secret = "";
    private int _port;
    private int _rpcId;

    public bool IsRunning => _process is { HasExited: false };

    public static string? FindExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "aria2", "aria2c.exe"),
            Path.Combine(AppContext.BaseDirectory, "aria2c.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>接管已经在跑的 aria2，不再另起进程。进程退出后 IsRunning 变为 false。</summary>
    public void Adopt(int port, string secret, int processId)
    {
        _port = port;
        _secret = secret;
        try { _process = Process.GetProcessById(processId); }
        catch { _process = null; }
        _rpc?.Dispose();
        _rpc = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(25) };
    }

    /// <summary>探测失败时松开接管，不关闭对方进程，以便另起一个 aria2。</summary>
    public void ReleaseAdopted()
    {
        try { _rpc?.Dispose(); } catch { }
        _rpc = null;
        _process = null;
        _secret = "";
        _port = 0;
    }

    public async Task<bool> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            await RpcAsync("aria2.getVersion", Array.Empty<object>(), ct);
            return true;
        }
        catch { return false; }
    }

    public async Task StartAsync(string aria2Exe, string downloadRoot, int maxConcurrent, CancellationToken ct = default)
    {
        if (IsRunning) return;
        _port = GetFreePort();
        _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        var psi = new ProcessStartInfo
        {
            FileName = aria2Exe,
            WorkingDirectory = Path.GetDirectoryName(aria2Exe) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var arg in new[]
        {
            "--enable-rpc=true",
            "--rpc-listen-all=false",
            "--rpc-listen-port=" + _port,
            "--rpc-secret=" + _secret,
            "--no-conf=true",
            "--quiet=true",
            "--max-concurrent-downloads=" + Math.Clamp(maxConcurrent, 1, 8),
            "--split=1",
            "--max-connection-per-server=1",
            "--max-tries=1",
            "--retry-wait=2",
            "--connect-timeout=30",
            "--timeout=60",
            "--continue=false",
            "--auto-file-renaming=false",
            "--allow-overwrite=false",
            "--file-allocation=none",
            "--max-download-result=1000",
            "--console-log-level=error",
            "--summary-interval=0",
            "--dir=" + downloadRoot,
        })
            psi.ArgumentList.Add(arg);

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!_process.Start()) throw new ApiException("aria2 启动失败。");

        _rpc?.Dispose();
        _rpc = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(25) };
        var deadline = DateTime.UtcNow.AddSeconds(15);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsRunning) break;
            try
            {
                await RpcAsync("aria2.getVersion", Array.Empty<object>(), ct);
                Logger.Info("aria2 已启动（单连接，随机端口与密钥）");
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(250, ct);
            }
        }
        Logger.Info("aria2 启动等待失败：" + (last?.GetType().Name ?? "exited"));
        throw new ApiException("aria2 启动失败，请检查 aria2c.exe 是否完整。");
    }

    private async Task<JsonElement> RpcAsync(string method, object[] parameters, CancellationToken ct)
    {
        if (_rpc == null) throw new ApiException("aria2 尚未启动。");
        var rpcParams = new List<object?> { "token:" + _secret };
        rpcParams.AddRange(parameters);
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Interlocked.Increment(ref _rpcId).ToString(),
            ["method"] = method,
            ["params"] = rpcParams,
        });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await _rpc.PostAsync($"http://127.0.0.1:{_port}/jsonrpc", content, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m) ? m.GetString() : "未知错误";
            throw new ApiException("aria2 操作失败：" + msg);
        }
        return doc.RootElement.TryGetProperty("result", out var result) ? result.Clone() : default;
    }

    public async Task<string> AddUriAsync(string url, string outFileName, string dir, CancellationToken ct = default)
    {
        var options = new Dictionary<string, string>
        {
            ["out"] = outFileName,
            ["dir"] = dir,
            ["split"] = "1",
            ["max-connection-per-server"] = "1",
            ["continue"] = "false",
            ["auto-file-renaming"] = "false",
            ["allow-overwrite"] = "false",
        };
        var result = await RpcAsync("aria2.addUri", new object[] { new[] { url }, options }, ct);
        return result.GetString() ?? "";
    }

    private static string Str(JsonElement el, string name)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p))
        {
            if (p.ValueKind == JsonValueKind.String) return p.GetString() ?? "";
            if (p.ValueKind == JsonValueKind.Number) return p.GetRawText();
        }
        return "";
    }

    public async Task<Aria2Status> TellStatusAsync(string gid, CancellationToken ct = default)
    {
        var keys = new[] { "gid", "status", "totalLength", "completedLength", "downloadSpeed", "errorCode", "errorMessage", "dir", "files" };
        var el = await RpcAsync("aria2.tellStatus", new object[] { gid, keys }, ct);
        var st = new Aria2Status
        {
            Gid = Str(el, "gid"),
            Status = Str(el, "status"),
            TotalLength = long.TryParse(Str(el, "totalLength"), out var tl) ? tl : 0,
            CompletedLength = long.TryParse(Str(el, "completedLength"), out var cl) ? cl : 0,
            DownloadSpeed = long.TryParse(Str(el, "downloadSpeed"), out var ds) ? ds : 0,
            ErrorCode = int.TryParse(Str(el, "errorCode"), out var ec) ? ec : 0,
            ErrorMessage = Str(el, "errorMessage"),
            Dir = Str(el, "dir"),
        };
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array && files.GetArrayLength() > 0)
            st.FilePath = Str(files[0], "path");
        return st;
    }

    public async Task PauseAsync(string gid, CancellationToken ct = default) => await RpcAsync("aria2.pause", new object[] { gid }, ct);
    public async Task UnpauseAsync(string gid, CancellationToken ct = default) => await RpcAsync("aria2.unpause", new object[] { gid }, ct);
    public async Task ForceRemoveAsync(string gid, CancellationToken ct = default) => await RpcAsync("aria2.forceRemove", new object[] { gid }, ct);
    public async Task ChangeMaxConcurrentAsync(int maxConcurrent, CancellationToken ct = default) =>
        await RpcAsync("aria2.changeGlobalOption", new object[] { new Dictionary<string, string> { ["max-concurrent-downloads"] = Math.Clamp(maxConcurrent, 1, 8).ToString() } }, ct);

    public async Task ShutdownAsync()
    {
        Process? p = _process;
        if (p != null && !p.HasExited)
        {
            try { await RpcAsync("aria2.shutdown", Array.Empty<object>(), CancellationToken.None); } catch { }
            try { await p.WaitForExitAsync(new CancellationTokenSource(4000).Token); } catch { }
            if (!p.HasExited)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
            }
        }
        try { _rpc?.Dispose(); } catch { }
        _rpc = null;
        _process = null;
        Logger.Info("aria2 已停止");
    }

    public async ValueTask DisposeAsync() => await ShutdownAsync();
}
