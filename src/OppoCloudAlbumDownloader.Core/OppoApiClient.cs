using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OppoCloudAlbumDownloader.Core.Models;

namespace OppoCloudAlbumDownloader.Core.Services;

public sealed class ApiException : Exception
{
    public int Code { get; }
    public ApiException(string message, int code = -1) : base(message) { Code = code; }
}

/// <summary>
/// OPPO 云相册 API 客户端：只调用登录、设备/列表、缩略图、临时签名与原件下载读取接口。
/// V2 信封、ctoken、nonce、requestId 均按公开前端 bundle 复现（见 docs/research-actual.md）。
/// 不记录或暴露含 sign/令牌的 URL 查询串。
/// </summary>
public sealed class OppoApiClient : IDisposable
{
    public const string BaseUrl = "https://ck-rest-cn.oppo.com";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36";
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly OppoSession _session;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _authGate = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private string _token = "";
    private string _uploadToken = "";
    private string _bucket = "";
    private string _mediaHost = "";
    private DateTime _tokenFetchedAt = DateTime.MinValue;
    private DateTime _lastLoginRefreshUtc = DateTime.MinValue;
    private DateTime _lastRefreshFailureUtc = DateTime.MinValue;

    public bool PlayVideo { get; private set; }
    public OppoSession Session => _session;
    public string RouteHost => _mediaHost;
    public string AccountUserId { get; private set; } = "";

    public OppoApiClient(OppoSession session)
    {
        _session = session;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.None,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
    }

    private void AddCommonHeaders(HttpRequestMessage req, string host)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN");
        req.Headers.TryAddWithoutValidation("Origin", "https://cloud.oppo.com");
        req.Headers.TryAddWithoutValidation("Referer", "https://cloud.oppo.com/");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("OCLOUD-AUTH-TERMINAL", "web");
        var cookie = _session.CookieHeader(host);
        if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
    }

    private HttpRequestMessage CreateFormRequest(string path, Dictionary<string, string> fields)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path);
        AddCommonHeaders(req, "ck-rest-cn.oppo.com");
        req.Content = new FormUrlEncodedContent(fields);
        return req;
    }

    private HttpRequestMessage CreateJsonRequest(string path, string body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path);
        AddCommonHeaders(req, "ck-rest-cn.oppo.com");
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Content = content;
        req.Headers.TryAddWithoutValidation("OCLOUD-DIGITAL-ENVELOPE", "V2");
        return req;
    }

    private HttpRequestMessage CreateGetRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddCommonHeaders(req, new Uri(url).Host);
        return req;
    }

    /// <summary>带退避的网络重试：仅重试连接错误/超时/5xx；401/403 交给调用方刷新登录态。</summary>
    private async Task<HttpResponseMessage> SendRetryAsync(Func<HttpRequestMessage> factory, CancellationToken ct, int maxAttempts = 3)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var req = factory();
                var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)resp.StatusCode >= 500 && attempt < maxAttempts - 1)
                {
                    resp.Dispose();
                    await Task.Delay(900 * (attempt + 1), ct);
                    continue;
                }
                return resp;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new TimeoutException();
            }
            catch (HttpRequestException ex)
            {
                last = ex;
            }
            if (attempt < maxAttempts - 1) await Task.Delay(900 * (attempt + 1), ct);
        }
        Logger.Info("网络请求失败：" + (last?.GetType().Name ?? "unknown"));
        throw new ApiException("网络请求失败：无法连接 OPPO 服务器，请检查网络后重试。");
    }

    private async Task<T> PostFormAsync<T>(string path, Dictionary<string, object?>? data, CancellationToken ct)
    {
        var tok = _session.GetCookie("TOKENKEY");
        var payload = new Dictionary<string, object?>(data ?? new());
        payload["TOKENKEY"] = tok;
        payload["ctoken"] = OppoEnvelope.ComputeCToken(tok);
        var fields = new Dictionary<string, string>();
        foreach (var kv in payload)
            fields[kv.Key] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? "";

        using var resp = await SendRetryAsync(() => CreateFormRequest(path, fields), ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ApiException("登录状态已失效，请重新登录。", (int)resp.StatusCode);
            throw new ApiException($"服务器返回 HTTP {(int)resp.StatusCode}。");
        }
        try
        {
            return JsonSerializer.Deserialize<T>(text, JsonOpts) ?? throw new ApiException("响应解析失败。");
        }
        catch (JsonException)
        {
            throw new ApiException("响应解析失败。");
        }
    }

    private void InvalidateAuth()
    {
        _token = "";
        _tokenFetchedAt = DateTime.MinValue;
    }

    /// <summary>登录态变化后清空缓存的临时签名/路由，下次调用重新获取。</summary>
    public void ClearAuth() => InvalidateAuth();

    /// <summary>媒体直链被拒绝（HTTP 401/403）时续期登录态并丢弃缓存的临时签名/路由。</summary>
    public async Task RefreshDownloadAuthAsync(CancellationToken ct = default)
    {
        await RefreshLoginAsync(ct, force: true);
        InvalidateAuth();
    }

    /// <summary>
    /// 调用站点登录态刷新接口（POST /ucweb/token/v1/refresh）续期当前会话。
    /// 成功时若响应携带 Set-Cookie 则更新内存中的 Cookie；不抛出认证异常，失败返回 false。
    /// </summary>
    public async Task<bool> RefreshLoginAsync(CancellationToken ct = default, bool force = false)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            if (!force && DateTime.UtcNow - _lastLoginRefreshUtc < TimeSpan.FromSeconds(90)) return true;
            if (!force && DateTime.UtcNow - _lastRefreshFailureUtc < TimeSpan.FromSeconds(20)) return false;
            var tok = _session.GetCookie("TOKENKEY");
            if (string.IsNullOrEmpty(tok))
            {
                _lastRefreshFailureUtc = DateTime.UtcNow;
                Logger.Info("登录态自动刷新失败：无令牌");
                return false;
            }
            var body = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["nonce"] = Random.Shared.Next(0, 1000000),
                ["ctoken"] = OppoEnvelope.ComputeCToken(tok),
                ["TOKENKEY"] = tok,
            }, OppoEnvelope.RequestJsonOptions);
            using var resp = await SendRetryAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/ucweb/token/v1/refresh");
                AddCommonHeaders(req, "ck-rest-cn.oppo.com");
                var content = new StringContent(body, Encoding.UTF8);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                req.Content = content;
                return req;
            }, ct, maxAttempts: 2);
            if (!resp.IsSuccessStatusCode)
            {
                _lastRefreshFailureUtc = DateTime.UtcNow;
                Logger.Info("登录态自动刷新失败：HTTP " + (int)resp.StatusCode);
                return false;
            }
            var text = await resp.Content.ReadAsStringAsync(ct);
            int code = 0;
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("code", out var el) && el.ValueKind == JsonValueKind.Number)
                    code = el.GetInt32();
            }
            catch { }
            if (code != 200)
            {
                _lastRefreshFailureUtc = DateTime.UtcNow;
                Logger.Info("登录态自动刷新失败：code " + code);
                return false;
            }
            if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var sc in setCookies) ApplySetCookie(sc);
            }
            _lastLoginRefreshUtc = DateTime.UtcNow;
            _lastRefreshFailureUtc = DateTime.MinValue;
            Logger.Info("登录态自动刷新成功");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastRefreshFailureUtc = DateTime.UtcNow;
            Logger.Info("登录态自动刷新失败：" + ex.GetType().Name);
            return false;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void ApplySetCookie(string setCookie)
    {
        try
        {
            var parts = setCookie.Split(';');
            var first = parts[0];
            int eq = first.IndexOf('=');
            if (eq <= 0) return;
            string name = first[..eq].Trim();
            string value = first[(eq + 1)..].Trim();
            string? domain = null, path = null;
            foreach (var attr in parts.Skip(1))
            {
                var kv = attr.Trim().Split('=', 2);
                if (kv.Length < 2) continue;
                var key = kv[0].Trim().ToLowerInvariant();
                if (key == "domain") domain = kv[1].Trim();
                else if (key == "path") path = kv[1].Trim();
            }
            _session.UpsertCookie(name, value, domain, path);
        }
        catch { }
    }

    private async Task EnsureAuthAsync(bool force, CancellationToken ct)
    {
        if (!force && !string.IsNullOrEmpty(_token) && !string.IsNullOrEmpty(_bucket) &&
            DateTime.UtcNow - _tokenFetchedAt < TimeSpan.FromMinutes(8)) return;
        await _authGate.WaitAsync(ct);
        try
        {
            if (!force && !string.IsNullOrEmpty(_token) && !string.IsNullOrEmpty(_bucket) &&
                DateTime.UtcNow - _tokenFetchedAt < TimeSpan.FromMinutes(8)) return;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var sign = await PostFormAsync<SignResponse>("/albumpc/v1/sign", null, ct);
                    if (sign.ErrorCode is 401 or 403)
                    {
                        if (attempt == 0 && await RefreshLoginAsync(ct, force: true)) continue;
                        throw new ApiException("登录状态已失效，请重新登录。", sign.ErrorCode);
                    }
                    if (sign.ErrorCode != 0 || string.IsNullOrEmpty(sign.Token))
                        throw new ApiException($"获取临时签名失败（{sign.ErrorCode}）。", sign.ErrorCode);

                    var route = await PostFormAsync<RouteResponse>("/albumpc/v1/getRoute", null, ct);
                    if (route.ErrorCode is 401 or 403)
                    {
                        if (attempt == 0 && await RefreshLoginAsync(ct, force: true)) continue;
                        throw new ApiException("登录状态已失效，请重新登录。", route.ErrorCode);
                    }
                    if (route.ErrorCode != 0 || route.Route == null || route.Route.Address.Count == 0 || string.IsNullOrEmpty(route.Route.Bucket))
                        throw new ApiException($"获取临时路由失败（{route.ErrorCode}）。", route.ErrorCode);

                    _token = sign.Token;
                    _uploadToken = sign.UploadToken;
                    _bucket = route.Route.Bucket;
                    _mediaHost = route.Route.Address[0].TrimEnd('/');
                    AccountUserId = route.Route.UserId ?? "";
                    PlayVideo = route.PlayVideo;
                    _tokenFetchedAt = DateTime.UtcNow;
                    return;
                }
                catch (ApiException ex) when (ex.Code is 401 or 403 && attempt == 0)
                {
                    if (await RefreshLoginAsync(ct, force: true)) continue;
                    throw;
                }
            }
            throw new ApiException("登录状态已失效，请重新登录。", 401);
        }
        finally
        {
            _authGate.Release();
        }
    }

    private static int ReadInt(string json, string prop)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number)
                return el.GetInt32();
        }
        catch { }
        return 0;
    }

    private static string? ReadMessage(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            foreach (var prop in new[] { "message", "errmsg", "msg" })
                if (d.RootElement.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                    return el.GetString();
        }
        catch { }
        return null;
    }

    private async Task<T> PostEnvelopeAsync<T>(string path, Dictionary<string, object?> data, CancellationToken ct)
    {
        for (int authAttempt = 0; authAttempt < 2; authAttempt++)
        {
            await EnsureAuthAsync(false, ct);
            var tok = _session.GetCookie("TOKENKEY");
            var payload = new Dictionary<string, object?>(data);
            payload["ctoken"] = OppoEnvelope.ComputeCToken(tok);
            payload["TOKENKEY"] = tok;
            payload["nonce"] = Random.Shared.Next(0, 100000000);
            payload["requestId"] = OppoEnvelope.NewRequestId();
            var json = JsonSerializer.Serialize(payload, OppoEnvelope.RequestJsonOptions);
            var (reqData, key, iv) = OppoEnvelope.EncryptV2(json);

            using var resp = await SendRetryAsync(() => CreateJsonRequest(path, reqData), ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)resp.StatusCode == 222)
                {
                    if (authAttempt == 0)
                    {
                        await RefreshLoginAsync(ct, force: true);
                        InvalidateAuth();
                        continue;
                    }
                    throw new ApiException("登录状态已失效，请重新登录。", (int)resp.StatusCode);
                }
                throw new ApiException($"服务器返回 HTTP {(int)resp.StatusCode}。");
            }

            string plain;
            try
            {
                plain = Encoding.UTF8.GetString(OppoEnvelope.DecryptV2(text, key, iv));
            }
            catch
            {
                throw new ApiException("服务器响应解密失败。");
            }

            int code = ReadInt(plain, "code");
            if (code is 401 or 403)
            {
                if (authAttempt == 0)
                {
                    await RefreshLoginAsync(ct, force: true);
                    InvalidateAuth();
                    continue;
                }
                throw new ApiException("登录状态已失效，请重新登录。", code);
            }
            if (code != 200)
                throw new ApiException(ReadMessage(plain) ?? $"接口返回错误（{code}）。", code);

            try
            {
                return JsonSerializer.Deserialize<T>(plain, JsonOpts) ?? throw new ApiException("响应解析失败。");
            }
            catch (JsonException)
            {
                throw new ApiException("响应解析失败。");
            }
        }
        throw new ApiException("登录状态已失效，请重新登录。", 401);
    }

    // ---------------- 只读业务接口 ----------------

    public async Task<DeviceViewData> GetDeviceViewAsync(CancellationToken ct = default)
    {
        var r = await PostEnvelopeAsync<DeviceViewResponse>("/portal/h5/album/v1/deviceView", new() , ct);
        return r.Data ?? new DeviceViewData();
    }

    public async Task<List<DeviceOption>> GetDevicesAsync(CancellationToken ct = default)
    {
        var data = await GetDeviceViewAsync(ct);
        var list = new List<DeviceOption>();
        if (data.SyncAmount > 0)
            list.Add(new DeviceOption { DeviceId = "syncAll", DeviceName = "同步数据", ModeType = "sync", Amount = data.SyncAmount });
        if (data.BackupDatas != null)
            foreach (var b in data.BackupDatas)
                if (!string.IsNullOrEmpty(b.DeviceId))
                    list.Add(new DeviceOption { DeviceId = b.DeviceId!, DeviceName = b.DeviceName ?? "", ModeType = "backup", Amount = b.BackupAmount });
        if (list.Count == 0)
            list.Add(new DeviceOption { DeviceId = "syncAll", DeviceName = "同步数据", ModeType = "sync", Amount = 0 });
        return list;
    }

    public async Task<FileCount?> GetAlbumCountAsync(string modeType, string deviceId, CancellationToken ct = default)
    {
        var r = await PostEnvelopeAsync<AlbumCountResponse>("/portal/h5/album/v1/getAlbumCount",
            new() { ["businessType"] = modeType, ["deviceId"] = deviceId }, ct);
        return r.Data?.FileCount;
    }

    public async Task<DayViewData> GetDayViewAsync(string transparent, bool firstPage, string modeType, string deviceId, CancellationToken ct = default)
    {
        var r = await PostEnvelopeAsync<DayViewResponse>("/albumpc/v4/dayView",
            new() { ["transparent"] = transparent, ["firstPage"] = firstPage, ["businessType"] = modeType, ["deviceId"] = deviceId }, ct);
        return r.Data ?? new DayViewData();
    }

    public async Task<AlbumDirListData> GetAlbumDirListAsync(string last, int type, string modeType, string deviceId, CancellationToken ct = default)
    {
        var r = await PostEnvelopeAsync<AlbumDirListResponse>("/portal/h5/album/v1/albumDirList",
            new() { ["last"] = last, ["type"] = type, ["businessType"] = modeType, ["deviceId"] = deviceId }, ct);
        return r.Data ?? new AlbumDirListData();
    }

    public async Task<AlbumDirDetailData> GetAlbumDirDetailAsync(string albumId, string transparent, string modeType, string deviceId, CancellationToken ct = default)
    {
        var r = await PostEnvelopeAsync<AlbumDirDetailResponse>("/portal/h5/album/v1/albumDirDetail",
            new() { ["transparent"] = transparent, ["expectMinSize"] = 200, ["albumId"] = albumId, ["mediaTypeDesc"] = "all", ["businessType"] = modeType, ["deviceId"] = deviceId }, ct);
        return r.Data ?? new AlbumDirDetailData();
    }

    /// <summary>加载 250×250 缩略图字节；跟随 302 到临时媒体地址。</summary>
    public async Task<byte[]> GetThumbnailAsync(AlbumItem item, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await EnsureAuthAsync(false, ct);
            var tok = _session.GetCookie("TOKENKEY");
            var url = $"{BaseUrl}/albumpc/v2/getThumbnail?sign={Uri.EscapeDataString(_token)}&fileId={Uri.EscapeDataString(item.OosId)}&fileName={Uri.EscapeDataString(item.FileName)}&fileType={item.FileMediaType}&bucket={Uri.EscapeDataString(_bucket)}&w=250&h=250&r=0&ctoken={OppoEnvelope.ComputeCToken(tok)}&globalId={Uri.EscapeDataString(item.GlobalUniqId)}";
            var current = url;
            for (int hop = 0; hop < 5; hop++)
            {
                using var resp = await SendRetryAsync(() => CreateGetRequest(current), ct);
                if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    var loc = resp.Headers.Location;
                    if (loc == null) throw new ApiException("缩略图跳转缺少地址。");
                    current = (loc.IsAbsoluteUri ? loc : new Uri(new Uri(BaseUrl), loc)).ToString();
                    continue;
                }
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    if (attempt == 0)
                    {
                        await RefreshLoginAsync(ct, force: true);
                        InvalidateAuth();
                    }
                    break;
                }
                if (!resp.IsSuccessStatusCode) throw new ApiException($"加载缩略图失败（HTTP {(int)resp.StatusCode}）。");
                return await resp.Content.ReadAsByteArrayAsync(ct);
            }
        }
        throw new ApiException("加载缩略图失败。");
    }

    /// <summary>
    /// 解析单文件原件下载地址：GET download_file 得到 302 的自包含签名媒体地址（无需 Cookie）。
    /// 若服务端直接 200，则返回原请求地址。401/403/222 时刷新签名并重试一次。
    /// </summary>
    /// <summary>对文件名做 URL 编码。默认单次编码；个别历史版本的请求使用双重编码，作为兼容回退。</summary>
    public static string EncodeDownloadFileName(string fileName, bool doubleEncode = false) =>
        doubleEncode ? Uri.EscapeDataString(Uri.EscapeDataString(fileName)) : Uri.EscapeDataString(fileName);

    public async Task<string> ResolveDownloadUrlAsync(AlbumItem item, string modeType, string deviceId, CancellationToken ct = default, bool doubleEncodeFileName = false)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await EnsureAuthAsync(false, ct);
            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // 实测：文件名含中文、空格、&、括号时，双重编码会让媒体服务器返回 403；单次编码才是正确的 GET 参数形式。
            var fileName = EncodeDownloadFileName(item.FileName, doubleEncodeFileName);
            var url = $"{BaseUrl}/albumpc/v4/download_file?businessType={Uri.EscapeDataString(modeType)}&deviceId={Uri.EscapeDataString(deviceId)}&sign={Uri.EscapeDataString(_token)}&fileId={Uri.EscapeDataString(item.OosId)}&fileName={fileName}&bucket={Uri.EscapeDataString(_bucket)}&globalUniqId={Uri.EscapeDataString(item.GlobalUniqId)}&ts={ts}";
            using var resp = await SendRetryAsync(() => CreateGetRequest(url), ct);
            if (resp.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var loc = resp.Headers.Location;
                if (loc == null) throw new ApiException("获取下载地址失败：跳转缺少地址。");
                return (loc.IsAbsoluteUri ? loc : new Uri(new Uri(BaseUrl), loc)).ToString();
            }
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)resp.StatusCode == 222)
            {
                if (attempt == 0)
                {
                    await RefreshLoginAsync(ct, force: true);
                    InvalidateAuth();
                }
                continue;
            }
            if (!resp.IsSuccessStatusCode) throw new ApiException($"获取下载地址失败（HTTP {(int)resp.StatusCode}）。");
            return url;
        }
        throw new ApiException("获取下载地址失败，请重新登录后重试。", 403);
    }

    public void Dispose()
    {
        _http.Dispose();
        _authGate.Dispose();
        _refreshGate.Dispose();
    }
}
