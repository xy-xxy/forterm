using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Forterm.Studio.Services.Bastion;

/// <summary>Client for the Yab (<c>/3.0/</c>) cloud bastion portal, implementing only the recorded login, asset listing/search,
/// logout, and RDP launch (<c>ssodb://</c> for <c>ssotool</c> when Web ops RDP is set to MSTSC). One instance is one session;
/// TLS certificates are pinned by SHA-256; all public operations are serialized on one semaphore.</summary>
public sealed class YabPortal : IBastionPortal
{
    const int MaxResponseBytes = 8 * 1024 * 1024;
    const int MaxErrorBytes = 8192;
    const int MaxHintInputChars = 4096;
    const string LanguageCookieName = "YAB_LANGUAGE";
    const string AuthTokenCookieName = "YAB_AUTH_TOKEN";
    const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    static readonly TimeSpan RegexBudget = TimeSpan.FromMilliseconds(250);
    static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly Regex HtmlTitleRegex = new(@"<title\b[^<>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexBudget);
    static readonly Regex HtmlTagRegex = new(@"<[^<>]*>", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexBudget);
    static readonly Regex UriSchemeRegex = new(@"[a-zA-Z][a-zA-Z0-9+.-]{1,15}://\S+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexBudget);
    static readonly Regex BracketedIpv6Regex = new(@"\[[0-9a-fA-F:%._-]{2,64}\](?::\d{1,5})?", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexBudget);
    static readonly Regex PlainIpv6Regex = new(
        @"(?:(?:[0-9a-fA-F]{1,4}:){6}(?:[0-9a-fA-F]{1,4}:[0-9a-fA-F]{1,4}|(?:\d{1,3}\.){3}\d{1,3})|[0-9a-fA-F]{1,4}(?::[0-9a-fA-F]{1,4}){0,6}::(?:[0-9a-fA-F]{1,4}(?::[0-9a-fA-F]{1,4}){0,6})?|::(?:[fF]{4}:(?:\d{1,3}\.){3}\d{1,3}|[0-9a-fA-F]{1,4}(?::[0-9a-fA-F]{1,4}){0,6}))(?:%[0-9a-zA-Z._-]{1,16})?",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexBudget);
    static readonly Regex Ipv4Regex = new(@"(?<!\d)(?:\d{1,3}\.){3}\d{1,3}(?::\d{1,5})?(?!\d)", RegexOptions.CultureInvariant, RegexBudget);
    static readonly Regex KvSecretRegex = new(
        @"(?<prefix>^|[^A-Za-z0-9_])(?:pwd|pass(?:word)?|secret|token|ticket|sid|cookie|auth(?:orization)?|session(?:id)?|key|code|vcode|nonce)\s*[:=]\s*(?:Bearer\s+)?\S+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexBudget);
    static readonly Regex BearerRegex = new(@"(?<prefix>^|[^A-Za-z0-9_])Bearer\s+\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexBudget);
    static readonly Regex LongTokenRegex = new(@"[A-Za-z0-9+/=_-]{16,}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexBudget);
    static readonly Regex MultiEllipsisRegex = new(@"…{2,}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexBudget);

    sealed record SeenCertificate(string Fingerprint, string Subject, DateTime NotAfter, SslPolicyErrors Errors);

    readonly CookieContainer cookies = new();
    readonly HttpClient http;
    readonly Uri baseUri;
    readonly string? pinned;
    readonly TimeProvider time;
    readonly SemaphoreSlim gate = new(1, 1);
    volatile SeenCertificate? seen;
    DateTimeOffset? lastResponseDate;
    long serverTimestampMs, localTimestampMs;
    bool hasTimestamp;
    bool encryptEnabled = true;
    bool signedIn;
    string sessionKey = "";
    int disposed;

    public YabPortal(Uri portal, string? pinnedFingerprint, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(portal);
        if (portal.Scheme != Uri.UriSchemeHttps) throw new FortPortalException("堡垒机网页地址必须是 https://");
        baseUri = new UriBuilder(portal.Scheme, portal.IdnHost, portal.Port, "/").Uri;
        string origin = baseUri.GetLeftPart(UriPartial.Authority);
        string referer = baseUri.AbsoluteUri;
        pinned = string.IsNullOrWhiteSpace(pinnedFingerprint) ? null : pinnedFingerprint.Trim().ToLowerInvariant();
        this.time = time ?? TimeProvider.System;
        EnsureLanguageCookie();
        var handler = new SocketsHttpHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Check },
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", origin);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", referer);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
    }

    public bool IsSignedIn => signedIn;
    internal bool HasServerTimestamp => hasTimestamp;
    internal string OriginHeader => http.DefaultRequestHeaders.TryGetValues("Origin", out var v) ? v.Single() : "";
    internal string RefererHeader => http.DefaultRequestHeaders.TryGetValues("Referer", out var v) ? v.Single() : "";

    bool Check(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate == null) return false;
        using var owned = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        var cert = (certificate as X509Certificate2) ?? owned!;
        string fp = FortPortal.Fingerprint(cert);
        seen = new SeenCertificate(fp, cert.Subject, cert.NotAfter, errors);
        return pinned != null && string.Equals(fp, pinned, StringComparison.Ordinal);
    }

    static bool IsSessionCookie(Cookie c) =>
        !c.Expired && !string.Equals(c.Name, LanguageCookieName, StringComparison.OrdinalIgnoreCase);

    void EnsureLanguageCookie()
    {
        var existing = cookies.GetCookies(baseUri)[LanguageCookieName];
        if (existing is { Expired: false, Value: "1" }) return;
        cookies.Add(baseUri, new Cookie(LanguageCookieName, "1") { Path = "/" });
    }

    bool HasCookies() =>
        cookies.GetCookies(baseUri).Any(IsSessionCookie) || cookies.GetAllCookies().Any(IsSessionCookie);

    void ExpireCookies()
    {
        foreach (Cookie c in cookies.GetCookies(baseUri))
            if (!string.Equals(c.Name, LanguageCookieName, StringComparison.OrdinalIgnoreCase))
                c.Expired = true;
        foreach (Cookie c in cookies.GetAllCookies())
            if (!string.Equals(c.Name, LanguageCookieName, StringComparison.OrdinalIgnoreCase))
                c.Expired = true;
        EnsureLanguageCookie();
    }

    static bool CoversPortalApiPath(string? path) => path is "/" or "/3.0" or "/3.0/";

    void ExpireAuthCookies()
    {
        foreach (Cookie c in cookies.GetAllCookies())
            if (string.Equals(c.Name, AuthTokenCookieName, StringComparison.OrdinalIgnoreCase))
                c.Expired = true;
    }

    void CaptureAuthCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies)) return;
        var now = time.GetUtcNow();
        foreach (string raw in setCookies)
        {
            ReadOnlySpan<char> first = raw.AsSpan();
            int semi = first.IndexOf(';');
            if (semi >= 0) first = first[..semi];
            first = first.Trim();
            const string Prefix = AuthTokenCookieName + "=";
            if (!first.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            string val = first[Prefix.Length..].Trim().ToString();
            if (val.Length == 0 || val == "\"\"" || IsCookieDeletion(raw, now))
            {
                ExpireAuthCookies();
                continue;
            }
            if (val.Length > 4096 || val.Any(ch => char.IsControl(ch) || ch is ';' or ',' or '"')) continue;

            var active = cookies.GetAllCookies()
                .Where(c => !c.Expired && string.Equals(c.Name, AuthTokenCookieName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (active.Count == 1
                && string.Equals(active[0].Value, val, StringComparison.Ordinal)
                && CoversPortalApiPath(active[0].Path))
                continue;

            ExpireAuthCookies();
            try
            {
                cookies.Add(baseUri, new Cookie(AuthTokenCookieName, val) { Path = "/", Secure = true, HttpOnly = true });
            }
            catch (CookieException)
            {
            }
        }
    }

    static bool IsCookieDeletion(string setCookie, DateTimeOffset now)
    {
        foreach (string part in setCookie.Split(';').Skip(1))
        {
            ReadOnlySpan<char> attr = part.AsSpan().Trim();
            if (attr.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(attr["Max-Age=".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long maxAge)
                && maxAge <= 0)
                return true;
            if (attr.StartsWith("Expires=", StringComparison.OrdinalIgnoreCase))
            {
                string rawExp = attr["Expires=".Length..].Trim().ToString();
                if (TryParseCookieExpires(rawExp, out var expiresAt) && expiresAt <= now)
                    return true;
            }
        }
        return false;
    }

    static bool TryParseCookieExpires(string raw, out DateTimeOffset expiresAt)
    {
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out expiresAt))
            return true;
        if (raw.Contains('-', StringComparison.Ordinal)
            && DateTimeOffset.TryParse(raw.Replace('-', ' '), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out expiresAt))
            return true;
        expiresAt = default;
        return false;
    }

    static bool TryGetResponseDate(HttpResponseMessage response, out DateTimeOffset date)
    {
        if (response.Headers.Date is { } headerDate)
        {
            date = headerDate;
            return true;
        }
        if (response.Headers.TryGetValues("Date", out var values))
        {
            foreach (string raw in values)
                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date))
                    return true;
        }
        date = default;
        return false;
    }

    async Task<T> OneAtATimeAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { try { gate.Release(); } catch (ObjectDisposedException) { } }
    }

    async Task<JsonElement> PostAsync(string path, object body, bool encrypt, string step, CancellationToken ct, long? provisionalTimestampMs = null)
    {
        EnsureLanguageCookie();
        string json = JsonSerializer.Serialize(new { c = new { }, b = body }, WireJson);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, path));
        long? requestTs = hasTimestamp
            ? serverTimestampMs + (time.GetUtcNow().ToUnixTimeMilliseconds() - localTimestampMs)
            : provisionalTimestampMs;
        if (requestTs is { } ts)
        {
            request.Headers.TryAddWithoutValidation("timestamp", ts.ToString(CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation("nonce", YabCrypto.Nonce(YabCrypto.RandomString(16), ts));
        }
        string payload = encrypt && encryptEnabled && sessionKey.Length == 16
            ? YabCrypto.Encrypt(json, sessionKey)
            : json;
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload));
        content.Headers.TryAddWithoutValidation("Content-Type", "application/json;charset=UTF-8");
        request.Content = content;

        using var response = await SendAsync(request, ct);
        CaptureAuthCookie(response);
        if (!hasTimestamp && TryGetResponseDate(response, out var respDate))
            lastResponseDate = respDate;

        int status = (int)response.StatusCode;
        if (signedIn && status is 401 or 301 or 302 or 303 or 307 or 308)
        {
            ExpireCookies();
            signedIn = false;
            sessionKey = "";
            hasTimestamp = false;
            lastResponseDate = null;
            throw new FortPortalException("堡垒机登录已过期，请重新登录", signedOut: true, status: status);
        }
        if (status != 200)
        {
            string reason = ExtractHttpReason(await ReadErrorSnippetAsync(response, ct));
            string statusText = status.ToString(CultureInfo.InvariantCulture);
            throw new FortPortalException(
                reason.Length > 0
                    ? $"堡垒机网页返回 HTTP {statusText}（{step}：{reason}）"
                    : $"堡垒机网页返回 HTTP {statusText}（{step}）",
                status: status);
        }

        string text = await ReadAsync(response, ct);
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
            root = document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new FortPortalException("堡垒机网页返回了无法识别的数据", e);
        }
        if (root.ValueKind != JsonValueKind.Object)
            throw new FortPortalException("堡垒机网页返回了无法识别的数据");

        if (TryObject(root, "heartCount", out var hc) && hc.TryGetProperty("timestamp", out var tsElem) && TryLong(tsElem, out long serverTs))
        {
            serverTimestampMs = serverTs;
            localTimestampMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            hasTimestamp = true;
        }
        if (signedIn && Code(root) is 1000 or -3 or -302 or -303 or -304)
        {
            ExpireCookies();
            signedIn = false;
            sessionKey = "";
            hasTimestamp = false;
            lastResponseDate = null;
            throw new FortPortalException("堡垒机登录已过期，请重新登录", signedOut: true);
        }
        return root;
    }

    async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) when (seen is { } s && (pinned == null || !string.Equals(s.Fingerprint, pinned, StringComparison.Ordinal)))
        {
            throw new FortCertificateException(s.Fingerprint, s.Subject, s.NotAfter, s.Errors, changed: pinned != null);
        }
        catch (HttpRequestException e) { throw new FortPortalException("连不上堡垒机网页：" + e.Message, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new FortPortalException("堡垒机网页没有在 30 秒内回应", e); }
    }

    static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > MaxResponseBytes) throw new FortPortalException("堡垒机网页返回的内容超过 8 MiB，没有读取");
            buffer.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    internal static async Task<string> ReadErrorSnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[MaxErrorBytes];
            int total = 0;
            while (total < MaxErrorBytes)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(total, MaxErrorBytes - total), cts.Token);
                if (n <= 0) break;
                total += n;
            }
            return total == 0 ? "" : Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return "";
        }
    }

    internal static string ExtractHttpReason(string snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet)) return "";
        if (snippet.Length > MaxErrorBytes) snippet = snippet[..MaxErrorBytes];
        string trimmed = snippet.AsSpan().TrimStart().TrimStart('\uFEFF').TrimStart().ToString();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 16 });
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (string field in new[] { "msg", "message", "errorMsg", "error" })
                    {
                        if (doc.RootElement.TryGetProperty(field, out var prop) && prop.ValueKind == JsonValueKind.String)
                        {
                            string cleaned = CleanHttpHint(prop.GetString() ?? "");
                            if (cleaned.Length > 0) return cleaned;
                        }
                    }
                    return "";
                }
            }
            catch (JsonException)
            {
            }
        }

        try
        {
            var match = HtmlTitleRegex.Match(trimmed);
            if (match.Success)
                return CleanHttpHint(match.Groups[1].Value);
        }
        catch (RegexMatchTimeoutException)
        {
        }
        return "";
    }

    internal static string CleanHttpHint(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        int take = Math.Min(raw.Length, MaxHintInputChars);
        if (take < raw.Length && take > 0 && char.IsHighSurrogate(raw[take - 1]))
            take--;
        string text = take == raw.Length ? raw : raw[..take];

        try
        {
            text = WebUtility.HtmlDecode(text);
            text = HtmlTagRegex.Replace(text, " ");

            var normalized = new StringBuilder(Math.Min(text.Length, 512));
            bool prevSpace = true;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    if (!prevSpace)
                    {
                        normalized.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        var pairCategory = CharUnicodeInfo.GetUnicodeCategory(text, i);
                        if (pairCategory is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned))
                        {
                            normalized.Append(c);
                            normalized.Append(text[i + 1]);
                            prevSpace = false;
                        }
                        i++;
                    }
                    continue;
                }
                if (char.IsLowSurrogate(c) || char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.PrivateUse)
                    continue;
                normalized.Append(c);
                prevSpace = false;
            }

            text = normalized.ToString().Trim();
            if (text.Length == 0) return "";

            text = UriSchemeRegex.Replace(text, "…");
            text = BracketedIpv6Regex.Replace(text, "…");
            text = PlainIpv6Regex.Replace(text, "…");
            text = Ipv4Regex.Replace(text, "…");
            text = KvSecretRegex.Replace(text, "${prefix}…");
            text = BearerRegex.Replace(text, "${prefix}…");
            text = LongTokenRegex.Replace(text, "…");
            text = MultiEllipsisRegex.Replace(text, "…").Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return "";
        }

        if (text.Length > 80)
        {
            int cut = 79;
            if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
                cut--;
            text = text[..cut].TrimEnd() + "…";
        }
        return text;
    }

    public Task LoginAsync(string tenant, string user, string password, Func<CancellationToken, Task<string?>> code, CancellationToken ct) =>
        OneAtATimeAsync(async () =>
        {
            if (signedIn) throw new FortPortalException("已经登录");
            if (user.Length == 0 || password.Length == 0) throw new FortPortalException("用户名和密码不能为空");
            ExpireCookies();
            signedIn = false;
            sessionKey = "";
            encryptEnabled = true;
            hasTimestamp = false;
            lastResponseDate = null;

            JsonElement cfg;
            try
            {
                cfg = await PostAsync("/3.0/authService/config", new { }, encrypt: false, "读取登录配置", ct);
            }
            catch (FortPortalException ex) when (ex.Status == 400 && !hasTimestamp && !ct.IsCancellationRequested)
            {
                long provisionalTs = (lastResponseDate ?? time.GetUtcNow()).ToUnixTimeMilliseconds();
                cfg = await PostAsync("/3.0/authService/config", new { }, encrypt: false, "读取登录配置", ct, provisionalTimestampMs: provisionalTs);
            }
            if (Code(cfg) != 0) throw new FortPortalException("读取堡垒机登录配置失败：" + CleanMsg(cfg));
            var constant = TryObject(cfg, "data", out var cfgData) && TryObject(cfgData, "constant", out var c) ? c : default;
            encryptEnabled = !IsFlag(constant, "encrpt", 0);
            if (IsFlag(constant, "isNeedVCode", 1))
                throw new FortPortalException("堡垒机开启了图形验证码，本程序暂不支持；请在浏览器里登录");
            if (!hasTimestamp) throw new FortPortalException("堡垒机没有返回服务器时间戳");

            var login = await PostAsync("/3.0/authService/login", new { username = user, pwd = YabCrypto.Encrypt(password) }, encrypt: false, "提交登录", CancellationToken.None);
            int loginCode = Code(login);
            if (TryObject(login, "data", out var loginData)
                && Text(loginData, "token") is { Length: >= 24 and <= 4096 } token
                && token.All(ch => ch is >= '!' and <= '~'))
            {
                sessionKey = token.Substring(8, 16);
                signedIn = true;
            }

            switch (loginCode)
            {
                case 304:
                    if (signedIn || HasCookies()) await LeaveAsync();
                    throw new FortPortalException("堡垒机要求输入图形验证码，请在浏览器里登录");
                case 324:
                    if (signedIn || HasCookies()) await LeaveAsync();
                    throw new FortPortalException("堡垒机要求先修改密码，请在浏览器里登录一次改好");
                case 345 or 346:
                    if (signedIn || HasCookies()) await LeaveAsync();
                    throw new FortPortalException("堡垒机要求先绑定动态口令（或修改密码），请在浏览器里登录一次处理");
                case 40 or 6011:
                    if (signedIn || HasCookies()) await LeaveAsync();
                    throw new FortPortalException("堡垒机要求通过域客户端或统一网关登录，请在浏览器里登录");
                case 0 or 347 or 348:
                    break;
                default:
                    if (signedIn || HasCookies()) await LeaveAsync();
                    throw new FortPortalException("登录失败：" + CleanMsg(login));
            }
            if (!signedIn)
            {
                if (HasCookies()) await LeaveAsync();
                throw new FortPortalException("登录失败（堡垒机没有返回有效会话令牌）");
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                var cfgAfter = await PostAsync("/3.0/authService/config", new { }, encrypt: false, "复核登录配置", ct);
                if (Code(cfgAfter) != 0) throw new FortPortalException("读取堡垒机登录配置失败：" + CleanMsg(cfgAfter));
            }
            catch
            {
                await LeaveAsync();
                throw;
            }
            return true;
        }, ct);

    public Task<FortPage> ListAsync(string query, int page, int size, CancellationToken ct) =>
        OneAtATimeAsync(async () =>
        {
            if (!signedIn) throw new FortPortalException("还没有登录堡垒机");
            page = Math.Max(1, page);
            size = Math.Max(1, size);
            string trimmed = (query ?? "").Trim();
            object reqBody = trimmed.Length > 0
                ? new { page, pageSize = size, sKey = "", sValue = trimmed }
                : new { page, pageSize = size };
            var res = await PostAsync("/3.0/hostOpsService/hostOpsList", reqBody, encrypt: true, "读取资产列表", ct);
            if (Code(res) != 0) throw new FortPortalException("读取资产失败：" + CleanMsg(res));
            if (!TryObject(res, "data", out var data)) throw new FortPortalException("堡垒机网页没有返回资产列表");

            int total = Math.Max(0, Int(data, "total", 0));
            int pages = total <= 0 ? 1 : (int)Math.Min(int.MaxValue, ((long)total + size - 1) / size);
            var assets = new List<FortAsset>();
            if (data.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rows.EnumerateArray().Take(500))
                {
                    string id = RawId(row, "id");
                    if (id.Length == 0) continue;
                    string name = Short(Text(row, "name"));
                    string ip = Short(Text(row, "address"));
                    int protocol = Int(row, "protocol", 0);
                    string typeId = protocol.ToString(CultureInfo.InvariantCulture);
                    string typeName = protocol switch
                    {
                        1 => "SSH",
                        2 => "RDP",
                        3 => "Telnet",
                        4 => "FTP",
                        5 => "SFTP",
                        6 => "VNC",
                        _ => typeId,
                    };
                    var accounts = new List<FortAccount>();
                    if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("accounts", out var accs) && accs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in accs.EnumerateArray().Take(200))
                        {
                            string accId = RawId(a, "id");
                            if (accId.Length == 0) continue;
                            string accName = Short(Text(a, "name"));
                            if (accName.Length == 0) accName = "[Empty]";
                            bool asks = accName == "[Empty]";
                            int loginType = Int(a, "loginType", 2);
                            accounts.Add(new FortAccount(accId, accName, AsksForCredentials: asks, LoginType: loginType));
                        }
                    }
                    assets.Add(new FortAsset(id, name, ip, typeId, typeName, accounts,
                        CanSsh: false, CanSftp: false, CanDesktop: protocol == 2, CanVnc: false));
                }
            }
            return new FortPage(assets, total, pages);
        }, ct);

    public Task<FortDesktop> OpenDesktopAsync(FortAsset asset, FortAccount account, string screenSize, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync(async () =>
        {
            if (!signedIn) throw new FortPortalException("还没有登录堡垒机");
            if (!asset.CanDesktop || asset.TypeId != "2") throw new FortPortalException("这台资产没有开放远程桌面（RDP）");
            if (asset.Id.Length == 0 || account.Id.Length == 0) throw new FortPortalException("堡垒机没有给出这个账号的编号，无法打开会话");

            var cfg = await PostAsync("/3.0/hostOpsService/hostWebOpsConfigLoadDetail", new { }, encrypt: true, "读取运维配置", ct);
            if (Code(cfg) != 0) throw new FortPortalException("读取堡垒机运维配置失败：" + CleanMsg(cfg));
            int opsMethod = TryObject(cfg, "data", out var cfgData) && TryObject(cfgData, "rdp", out var rdpCfg)
                ? Int(rdpCfg, "opsMethod", -1)
                : -1;
            if (opsMethod != 2)
                throw new FortPortalException("请先在堡垒机网页「主机运维 → Web运维配置」中将 RDP 运维方式改为 MSTSC");

            var requestAccount = new Dictionary<string, object>
            {
                ["ids"] = new object[] { JsonId(account.Id) },
                ["relAccountsInfo"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["resourceId"] = JsonId(asset.Id),
                        ["loginType"] = account.LoginType > 0 ? account.LoginType : 2,
                        ["accountId"] = JsonId(account.Id),
                    },
                },
            };
            var opened = await PostAsync("/3.0/hostOpsService/loginResource", requestAccount, encrypt: true, "申请远程桌面会话", ct);
            int code = Code(opened);
            if (code == 912)
            {
                bool fixedName = !account.AsksForCredentials && account.Name != "[Empty]";
                var typed = await ask(account, fixedName, ct);
                if (typed == null) throw new FortPortalException("没有打开（没有填写目标主机的账号和密码）");
                string targetUser = fixedName ? account.Name : typed.User.Trim();
                if (targetUser.Length == 0) throw new FortPortalException("没有填写目标主机的账号");
                if (targetUser.Length > 128 || targetUser.Any(char.IsControl))
                    throw new FortPortalException("目标主机的账号过长或包含无效字符");
                if (typed.Password.Length == 0) throw new FortPortalException("密码不能为空");
                requestAccount["account"] = targetUser;
                requestAccount["isReleaseResLogin"] = 1;
                requestAccount["pwd"] = YabCrypto.Encrypt(typed.Password);
                opened = await PostAsync("/3.0/hostOpsService/loginResource", requestAccount, encrypt: true, "申请远程桌面会话", ct);
                code = Code(opened);
            }
            if (code == 911) throw new FortPortalException("堡垒机要求双人授权审批，请在浏览器里操作");
            if (code != 0) throw new FortPortalException("堡垒机没有给出远程桌面会话：" + CleanMsg(opened));

            string rdpClient = TryObject(opened, "data", out var openData) && openData.TryGetProperty("rdpClient", out var rc) && rc.ValueKind == JsonValueKind.String
                ? rc.GetString() ?? ""
                : "";
            if (rdpClient.Length is 0 or > 4096 || !rdpClient.All(ch => ch is >= '!' and <= '~'))
                throw new FortPortalException("堡垒机没有返回远程桌面客户端参数（请检查网页「Web运维配置」是否已设为 MSTSC）");

            string webPort = baseUri.IsDefaultPort ? "443" : baseUri.Port.ToString(CultureInfo.InvariantCulture);
            string launchJson = JsonSerializer.Serialize(new { yxzIp = baseUri.Host, webPort, action = "rdp", rdp = rdpClient }, WireJson);
            string clientAddress = "ssodb://" + YabCrypto.Encrypt(launchJson, YabCrypto.DefaultKey);
            return new FortDesktop("", baseUri.Host, baseUri.Port, asset.Ip, "rdp", Address: clientAddress);
        }, ct);

    public Task<FortTicket> OpenAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync<FortTicket>(() => throw new FortPortalException("这家堡垒机目前只录制并适配了远程桌面（RDP）"), ct);

    public Task<FortDesktop> OpenVncAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync<FortDesktop>(() => throw new FortPortalException("这家堡垒机目前只录制并适配了远程桌面（RDP）"), ct);

    public Task LogoutAsync(CancellationToken ct) =>
        OneAtATimeAsync(async () =>
        {
            if (signedIn || HasCookies()) await LeaveAsync();
            return true;
        }, ct);

    async Task LeaveAsync()
    {
        if (!signedIn && !HasCookies()) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await PostAsync("/3.0/profileService/logout", new { }, encrypt: sessionKey.Length == 16, "退出登录", cts.Token);
        }
        catch
        {
        }
        finally
        {
            ExpireCookies();
            signedIn = false;
            sessionKey = "";
            hasTimestamp = false;
            lastResponseDate = null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        http.Dispose();
        gate.Dispose();
    }

    static bool TryObject(JsonElement e, string name, out JsonElement obj)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out obj) && obj.ValueKind == JsonValueKind.Object) return true;
        obj = default;
        return false;
    }

    static bool TryLong(JsonElement v, out long value)
    {
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out value)) return true;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        value = 0;
        return false;
    }

    static int Code(JsonElement root) => Int(root, "code", int.MinValue);

    static int Int(JsonElement e, string name, int fallback = 0)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
        return fallback;
    }

    static bool IsFlag(JsonElement e, string name, int expected)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt32(out int n) && n == expected,
            JsonValueKind.String => int.TryParse(v.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) && s == expected,
            JsonValueKind.True => expected == 1,
            JsonValueKind.False => expected == 0,
            _ => false,
        };
    }

    internal static string RawId(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return "";
        string raw = v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? "").Trim(),
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };
        return raw.Length is > 0 and <= 64 && !raw.Any(char.IsControl) ? raw : "";
    }

    static object JsonId(string id) =>
        (id == "0" || id.Length > 0 && id[0] != '0') && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : id;

    internal static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => "",
            }
            : "";

    static string CleanMsg(JsonElement root)
    {
        foreach (string field in new[] { "msg", "message", "errorMsg" })
            if (Short(Text(root, field)) is { Length: > 0 } s) return s;
        int code = Code(root);
        return code != int.MinValue ? $"错误码 {code.ToString(CultureInfo.InvariantCulture)}" : "堡垒机没有说明原因";
    }

    internal static string Short(string text)
    {
        var kept = new StringBuilder();
        foreach (char c in text)
        {
            if (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.PrivateUse) continue;
            if (kept.Length >= 200) { kept.Append('…'); break; }
            kept.Append(c);
        }
        return kept.ToString().Trim();
    }
}
