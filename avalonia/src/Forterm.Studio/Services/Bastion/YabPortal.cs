using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Forterm.Studio.Services.Bastion;

/// <summary>Client for the Yab (<c>/3.0/</c>) cloud bastion portal, implementing only the recorded login, asset listing/search,
/// logout, and RDP launch (<c>ssodb://</c> for <c>ssotool</c> when Web ops RDP is set to MSTSC). One instance is one session;
/// TLS certificates are pinned by SHA-256; all public operations are serialized on one semaphore.</summary>
public sealed class YabPortal : IBastionPortal
{
    const int MaxResponseBytes = 8 * 1024 * 1024;
    static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    sealed record SeenCertificate(string Fingerprint, string Subject, DateTime NotAfter, SslPolicyErrors Errors);

    readonly CookieContainer cookies = new();
    readonly HttpClient http;
    readonly Uri baseUri;
    readonly string? pinned;
    readonly TimeProvider time;
    readonly SemaphoreSlim gate = new(1, 1);
    volatile SeenCertificate? seen;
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
        baseUri = new UriBuilder(portal.Scheme, portal.Host, portal.Port, "/").Uri;
        pinned = string.IsNullOrWhiteSpace(pinnedFingerprint) ? null : pinnedFingerprint.Trim().ToLowerInvariant();
        this.time = time ?? TimeProvider.System;
        var handler = new SocketsHttpHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Check },
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Forterm-Studio", StudioPaths.Version.Replace(' ', '-')));
    }

    public bool IsSignedIn => signedIn;

    bool Check(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate == null) return false;
        using var owned = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        var cert = (certificate as X509Certificate2) ?? owned!;
        string fp = FortPortal.Fingerprint(cert);
        seen = new SeenCertificate(fp, cert.Subject, cert.NotAfter, errors);
        return pinned != null && string.Equals(fp, pinned, StringComparison.Ordinal);
    }

    bool HasCookies() => cookies.GetCookies(baseUri).Count > 0 || cookies.GetAllCookies().Any(c => !c.Expired);

    void ExpireCookies()
    {
        foreach (Cookie c in cookies.GetCookies(baseUri)) c.Expired = true;
        foreach (Cookie c in cookies.GetAllCookies()) c.Expired = true;
    }

    async Task<T> OneAtATimeAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { try { gate.Release(); } catch (ObjectDisposedException) { } }
    }

    async Task<JsonElement> PostAsync(string path, object body, bool encrypt, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(new { c = new { }, b = body }, WireJson);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, path));
        if (hasTimestamp)
        {
            long ts = serverTimestampMs + (time.GetUtcNow().ToUnixTimeMilliseconds() - localTimestampMs);
            request.Headers.TryAddWithoutValidation("timestamp", ts.ToString(CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation("nonce", YabCrypto.Nonce(YabCrypto.RandomString(16), ts));
        }
        string payload = encrypt && encryptEnabled && sessionKey.Length == 16
            ? YabCrypto.Encrypt(json, sessionKey)
            : json;
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await SendAsync(request, ct);
        int status = (int)response.StatusCode;
        if (signedIn && status is 401 or 301 or 302 or 303 or 307 or 308)
        {
            ExpireCookies();
            signedIn = false;
            sessionKey = "";
            throw new FortPortalException("堡垒机登录已过期，请重新登录", signedOut: true, status: status);
        }
        if (status != 200) throw new FortPortalException($"堡垒机网页返回 HTTP {status}", status: status);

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

            var cfg = await PostAsync("/3.0/authService/config", new { }, encrypt: false, ct);
            if (Code(cfg) != 0) throw new FortPortalException("读取堡垒机登录配置失败：" + CleanMsg(cfg));
            var constant = TryObject(cfg, "data", out var cfgData) && TryObject(cfgData, "constant", out var c) ? c : default;
            encryptEnabled = !IsFlag(constant, "encrpt", 0);
            if (IsFlag(constant, "isNeedVCode", 1))
                throw new FortPortalException("堡垒机开启了图形验证码，本程序暂不支持；请在浏览器里登录");
            if (!hasTimestamp) throw new FortPortalException("堡垒机没有返回服务器时间戳");

            var login = await PostAsync("/3.0/authService/login", new { username = user, pwd = YabCrypto.Encrypt(password) }, encrypt: false, CancellationToken.None);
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
                var cfgAfter = await PostAsync("/3.0/authService/config", new { }, encrypt: false, ct);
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
            var res = await PostAsync("/3.0/hostOpsService/hostOpsList", reqBody, encrypt: true, ct);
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

            var cfg = await PostAsync("/3.0/hostOpsService/hostWebOpsConfigLoadDetail", new { }, encrypt: true, ct);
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
            var opened = await PostAsync("/3.0/hostOpsService/loginResource", requestAccount, encrypt: true, ct);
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
                opened = await PostAsync("/3.0/hostOpsService/loginResource", requestAccount, encrypt: true, ct);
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
            await PostAsync("/3.0/profileService/logout", new { }, encrypt: sessionKey.Length == 16, cts.Token);
        }
        catch
        {
        }
        finally
        {
            ExpireCookies();
            signedIn = false;
            sessionKey = "";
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

    static string RawId(JsonElement e, string name)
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

    static string Text(JsonElement e, string name) =>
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

    static string Short(string text)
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
