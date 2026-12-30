namespace OppoCloudAlbumDownloader.Core.Services;

public sealed class SessionCookie
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Path { get; set; } = "/";
    public bool HttpOnly { get; set; }
    public bool Secure { get; set; }
    public bool Session { get; set; } = true;
    public double Expires { get; set; } = -1;
}

/// <summary>内存中的登录会话 Cookie 快照（来自本应用专用 WebView2 配置）。不写入磁盘。</summary>
public sealed class OppoSession
{
    private readonly object _gate = new();
    private readonly List<SessionCookie> _cookies = new();

    public IReadOnlyList<SessionCookie> Cookies
    {
        get { lock (_gate) return _cookies.ToArray(); }
    }

    public void ReplaceAll(IEnumerable<SessionCookie> cookies)
    {
        lock (_gate)
        {
            _cookies.Clear();
            _cookies.AddRange(cookies);
        }
    }

    /// <summary>按浏览器 document.cookie 的语义返回值（百分比解码）。</summary>
    public string GetCookie(string name)
    {
        lock (_gate)
        {
            var c = _cookies.LastOrDefault(x => x.Name == name);
            if (c == null) return "";
            try { return Uri.UnescapeDataString(c.Value); } catch { return c.Value; }
        }
    }

    public string CookieHeader(string host)
    {
        host = host.Split(':')[0].ToLowerInvariant();
        lock (_gate)
        {
            var parts = new List<string>();
            foreach (var c in _cookies)
            {
                var dom = (c.Domain ?? "").TrimStart('.').ToLowerInvariant();
                if (dom.Length == 0) continue;
                if (host == dom || host.EndsWith("." + dom))
                    parts.Add($"{c.Name}={c.Value}");
            }
            return string.Join("; ", parts);
        }
    }

    /// <summary>更新登录态刷新接口返回的 Set-Cookie（同名同域替换，否则追加）。</summary>
    public void UpsertCookie(string name, string value, string? domain, string? path)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_gate)
        {
            var existing = _cookies.FirstOrDefault(c => c.Name == name &&
                (string.IsNullOrWhiteSpace(domain) ||
                 string.Equals((c.Domain ?? "").TrimStart('.'), domain!.TrimStart('.'), StringComparison.OrdinalIgnoreCase)));
            if (existing != null)
            {
                existing.Value = value;
                if (!string.IsNullOrWhiteSpace(path)) existing.Path = path!;
                return;
            }
            // 没有现成同名 Cookie 时保留服务端下发的域；缺省域按站点根域处理。
            var dom = string.IsNullOrWhiteSpace(domain) ? "ck-rest-cn.oppo.com" : domain!;
            _cookies.Add(new SessionCookie { Name = name, Value = value, Domain = dom, Path = string.IsNullOrWhiteSpace(path) ? "/" : path! });
        }
    }

    public bool HasValidLogin =>
        GetCookie("HASLOGIN") == "YES" && !string.IsNullOrEmpty(GetCookie("TOKENKEY"));
}
