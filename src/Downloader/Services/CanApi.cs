using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Downloader.ViewModels;

namespace Downloader.Services;

/// <summary>
/// CAN API（https://api.ceruleanavi.net）客户端：客户端发布信息、下载中转，以及 OAuth 登录用到的请求（<see cref="OAuthLogin"/>）。
/// </summary>
public sealed class CanApi
{
    public const string ApiHost = "api.ceruleanavi.net";
    private static readonly Uri OfficialUri = new($"https://{ApiHost}/");
    /// <summary>
    /// API 地址。环境变量 CAN_API_URL 可以指向本地运行的 can-api，仅供开发测试；
    /// 必须是 https，只有本机（环回地址）可以用 http，否则忽略。
    /// </summary>
    public static readonly Uri BaseUri =
        Environment.GetEnvironmentVariable("CAN_API_URL") is { Length: > 0 } custom
        && Uri.TryCreate(custom.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || IsLoopbackHttp(uri))
            ? uri
            : OfficialUri;
    /// <summary>正在使用 CAN_API_URL 指定的 API，而不是线上的。</summary>
    public static bool IsCustom => !SameOrigin(BaseUri, OfficialUri);
    public static readonly Uri WebsiteUri = new("https://ceruleanavi.net/");

    private static bool IsLoopbackHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;

    private static bool SameOrigin(Uri a, Uri b) =>
        Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>可以把令牌发到这个地址：线上 API 或当前使用的 API；联调时本机的 can-api 也算（localhost 与 127.0.0.1 可能混用）。</summary>
    public static bool IsTrustedApi(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (SameOrigin(uri, OfficialUri) || SameOrigin(uri, BaseUri) || IsCustom && IsLoopbackHttp(uri));

    /// <summary>可以在浏览器里打开的授权页：CAN 网站及其子域名（https），联调时还有本机和当前使用的 API。</summary>
    public static bool IsTrustedWebsite(string url) =>
        IsTrustedApi(url)
        || Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && (uri.Host == WebsiteUri.Host || uri.Host.EndsWith("." + WebsiteUri.Host, StringComparison.Ordinal));
    public static string SignUpUrl => new Uri(WebsiteUri, "signup").ToString();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CanApi Shared { get; } = new();

    private string _configKey = "";
    private HttpClient _http;
    private HttpClient _downloads;
    private HttpClient _oauth;

    private CanApi() => (_http, _downloads, _oauth) = CreateClients(ProxyMode.System, null, TimeSpan.FromSeconds(15));

    /// <summary>按设置里的代理与超时重建连接；设置没变时什么都不做。进行中的下载继续使用旧连接。</summary>
    public void Configure(SettingsViewModel settings)
    {
        var mode = settings.ProxyMode switch
        {
            "不使用代理" => ProxyMode.None,
            "自定义 HTTP 代理" => ProxyMode.Custom,
            _ => ProxyMode.System
        };
        var proxy = mode == ProxyMode.Custom ? ProxyUri(settings.ProxyHost, (int)settings.ProxyPort) : null;
        var timeout = TimeSpan.FromSeconds(Math.Clamp((double)settings.TimeoutSeconds, 5, 120));
        var key = $"{mode}|{settings.ProxyHost.Trim()}|{proxy}|{timeout}";
        if (key == _configKey)
            return;
        _configKey = key;
        // 自定义代理地址无效时不能悄悄改用系统代理或直连：之后的请求都报错，提示检查设置
        _configError = mode == ProxyMode.Custom && proxy is null
            ? $"自定义代理地址“{settings.ProxyHost.Trim()}”无效，请在设置的“网络”中修改。"
            : null;
        (_http, _downloads, _oauth) = CreateClients(mode, proxy, timeout);
        if (_configError is not null)
            Log.Warn($"网络设置：{_configError}");
        else
            Log.Info($"网络设置：代理 {mode}{(proxy is null ? "" : " " + proxy)}，超时 {timeout.TotalSeconds} 秒");
    }

    /// <summary>
    /// 由设置里分开填写的地址和端口组成代理地址。地址可以是主机名、IPv4、IPv6（带不带方括号都行），
    /// 也可以带 http:// 前缀；无效时返回 null。
    /// </summary>
    public static Uri? ProxyUri(string host, int port)
    {
        host = host.Trim();
        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            host = host[7..];
        host = host.TrimEnd('/');
        if (host.Length == 0 || port is < 1 or > 65535)
            return null;
        // 不带方括号的 IPv6（::1、fe80::1）要加上方括号才能放进地址
        if (!host.StartsWith('[') && System.Net.IPAddress.TryParse(host, out var ip)
            && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            host = $"[{ip}]";
        return Uri.TryCreate($"http://{host}:{port}/", UriKind.Absolute, out var uri)
               && uri.Port == port && uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : null;
    }

    private string? _configError;

    private enum ProxyMode { None, System, Custom }

    private (HttpClient Api, HttpClient Downloads, HttpClient OAuth) CreateClients(ProxyMode mode, Uri? proxy, TimeSpan timeout)
    {
        SocketsHttpHandler Handler(bool decompress, bool redirect = true)
        {
            var handler = new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = redirect,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = timeout,
                AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None
            };
            switch (mode)
            {
                case ProxyMode.None:
                    handler.UseProxy = false;
                    break;
                case ProxyMode.Custom when proxy is not null:
                    handler.Proxy = new WebProxy(proxy);
                    break;
                case ProxyMode.Custom:
                    // 地址无效：请求在 Send 里直接报错，这里也不使用系统代理
                    handler.UseProxy = false;
                    break;
            }
            return handler;
        }

        var userAgent = new ProductInfoHeaderValue("CAN-Downloader", AppInfo.Version);
        var api = new HttpClient(Handler(decompress: true)) { BaseAddress = BaseUri, Timeout = timeout };
        api.DefaultRequestHeaders.UserAgent.Add(userAgent);
        // 下载可能持续很久，不设整体超时；连接超时由 ConnectTimeout 控制
        var downloads = new HttpClient(Handler(decompress: false)) { BaseAddress = BaseUri, Timeout = Timeout.InfiniteTimeSpan };
        downloads.DefaultRequestHeaders.UserAgent.Add(userAgent);
        // 登录请求不跟随重定向：307 / 308 会把请求里的令牌原样发到另一个地址
        var oauth = new HttpClient(Handler(decompress: true, redirect: false)) { BaseAddress = BaseUri, Timeout = timeout };
        oauth.DefaultRequestHeaders.UserAgent.Add(userAgent);
        return (api, downloads, oauth);
    }

    // ========== 发布信息 ==========

    public Task<ClientsLatest> GetLatestClientsAsync(CancellationToken ct = default) =>
        SendAsync<ClientsLatest>(new HttpRequestMessage(HttpMethod.Get, "api/v1/clients/latest"), ct);

    /// <summary>下载请求，<paramref name="offset"/> 大于 0 时用 Range 续传。只读取响应头，调用方负责读取内容并释放响应。</summary>
    public Task<HttpResponseMessage> GetDownloadAsync(Uri url, long offset, CancellationToken ct) =>
        GetDownloadAsync(url, offset, null, ct);

    /// <summary>续传时 <paramref name="ifRange"/> 是已下载部分对应的服务器文件标识：文件变了的话服务器返回完整内容（200）而不是后半段。</summary>
    public async Task<HttpResponseMessage> GetDownloadAsync(Uri url, long offset, RangeConditionHeaderValue? ifRange, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            request.Headers.IfRange = ifRange;
        }

        var response = await Send(_downloads, request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            return response;
        using (response)
            throw await ToApiExceptionAsync(response, ct);
    }

    // ========== 登录（OAuth，见 OAuthLogin） ==========

    /// <summary>发送登录请求并返回原始响应（不检查状态码，不跟随重定向），网络错误与超时转换成 <see cref="ApiException"/>。调用方释放响应。</summary>
    public Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, CancellationToken ct) =>
        Send(_oauth, request, HttpCompletionOption.ResponseContentRead, ct);

    // ========== 请求 ==========

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await Send(_http, request, HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode)
            throw await ToApiExceptionAsync(response, ct);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                   ?? throw new ApiException("invalid_response", "服务器返回了空响应。");
        }
        catch (JsonException)
        {
            throw new ApiException("invalid_response", "无法解析服务器的响应。");
        }
    }

    /// <summary>发送请求，把网络错误与超时转换成 <see cref="ApiException"/>。每个请求记一行日志（不含请求内容）。</summary>
    private async Task<HttpResponseMessage> Send(HttpClient client, HttpRequestMessage request, HttpCompletionOption option, CancellationToken ct)
    {
        using (request)
        {
            if (_configError is { } configError)
                throw new ApiException("proxy", configError);
            var target = request.RequestUri is { IsAbsoluteUri: true } uri ? uri.ToString() : $"{BaseUri}{request.RequestUri}";
            var range = request.Headers.Range is { } r ? $" Range {r}" : "";
            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var response = await client.SendAsync(request, option, ct);
                Log.Info($"{request.Method} {target}{range} → {(int)response.StatusCode}（{started.ElapsedMilliseconds} ms）");
                return response;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Warn($"{request.Method} {target} 超时（{started.ElapsedMilliseconds} ms）");
                throw new ApiException("timeout", $"连接 {ApiHost} 超时，请检查网络或代理设置。");
            }
            catch (HttpRequestException ex)
            {
                Log.Warn($"{request.Method} {target} 失败：{ex.Message}");
                throw new ApiException("network", $"无法连接 {request.RequestUri?.Host ?? ApiHost}：{ex.Message}");
            }
        }
    }

    private sealed class ErrorBody
    {
        public string? Error { get; set; }
        public string? Message { get; set; }
    }

    private static async Task<ApiException> ToApiExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ErrorBody? body = null;
        try
        {
            body = await response.Content.ReadFromJsonAsync<ErrorBody>(Json, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException)
        {
            // 不是 JSON（例如网关错误页）
        }

        var code = body?.Error ?? "http_" + (int)response.StatusCode;
        var retryAfter = response.Headers.RetryAfter?.Delta;
        var message = code switch
        {
            "rate_limited" => retryAfter is { } wait
                ? $"操作过于频繁，请 {Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))} 秒后再试。"
                : "操作过于频繁，请稍后再试。",
            "unavailable" => "暂时无法获取发布信息，请稍后再试。",
            "internal_error" => "服务器暂时不可用，请稍后再试。",
            "no_asset" or "unknown_client" => "服务器上没有这个软件的安装包。",
            "upstream_error" or "upstream_too_large" => "服务器无法从 GitHub 获取安装包，请稍后再试。",
            "checksum_mismatch" => "服务器校验安装包失败，请稍后再试。",
            _ => body?.Message is { Length: > 0 } text
                ? $"{text}（HTTP {(int)response.StatusCode}）"
                : $"服务器返回错误 HTTP {(int)response.StatusCode}。"
        };
        Log.Warn($"API 错误 HTTP {(int)response.StatusCode}");
        return new ApiException(code, message, response.StatusCode);
    }
}
