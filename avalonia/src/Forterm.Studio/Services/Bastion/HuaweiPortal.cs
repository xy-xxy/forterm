using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Forterm.Studio.Services.Bastion;

/// <summary>One entry of a machine's accounts as the Huawei portal lists them (one per protocol). <see cref="AuthMode"/>
/// "10": the bastion logs in by itself; anything else: the account and its password are typed. Protocol "0" ("SYSDEF"):
/// the protocol is chosen when opening.</summary>
public sealed record HuaweiEntry(string AccountId, string ProtocolId, string Protocol, string AuthMode, string? Type, string Service, string Role, string LoginAttribute)
{
    public const string AutomaticLogin = "10", AnyProtocol = "0";
    /// <summary>The page opens it without a question of its own.</summary>
    public bool IsAutomatic => AuthMode == AutomaticLogin && ProtocolId != AnyProtocol;
}

/// <summary>An account of a machine on the Huawei portal with what it opens: the entries of one name, by protocol.</summary>
public sealed record HuaweiAccount(string Id, string Name, bool AsksForCredentials, string Key, string Label, IReadOnlyDictionary<BastionAccess, HuaweiEntry> Entries)
    : FortAccount(Id, Name, AsksForCredentials)
{
    public override BastionAccess? Access => Entries.Keys.Aggregate(BastionAccess.None, (all, one) => all | one);
    public override string ChoiceLabel => Label;
    public override string ChoiceKey => Key;
    public override bool TakesLogin => AsksForCredentials || Entries.Values.Any(e => e.AuthMode != HuaweiEntry.AutomaticLogin);
}

/// <summary>Client for the Huawei bastion portal (<c>/index.php/…</c>), built from its static scripts and a redacted
/// recording (2026-12-16, see docs/STUDIO-ALPHA36-DELIVERY.md): user name, password (<see cref="HuaweiCrypto"/>) and the
/// picture captcha the user types at every login, the machines with their accounts, and the one-time <c>sso://</c> address
/// that the page hands to Huawei's local client for SSH, SFTP, remote desktops and VNC alike. One instance is one login;
/// the certificate is pinned by SHA-256 and checked before the user is asked anything; one call at a time.</summary>
public sealed class HuaweiPortal : IBastionPortal
{
    const int MaxResponseBytes = 8 * 1024 * 1024;
    internal const int MaxPictureBytes = 256 * 1024;
    /// <summary>How often a wrong captcha may be typed again before the login stops.</summary>
    internal const int CaptchaAttempts = 3;
    const int MaxSearch = 50, MaxNote = 256, MaxTargetName = 128, MaxTargetPassword = 256;
    const string LoginPath = "/index.php/login", MachinesPath = "/index.php/om", EmptyAccount = "[EMPTY]", SelfAccount = "[SELF]";
    const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    const int MostTag = 4096;
    const RegexOptions Linear = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    static readonly Regex CurrentUser = new(@"\sid\s*=\s*[""']cur-user[""'][^<>]*>([^<>]*)<", Linear);
    static readonly Regex IdAttribute = Attribute("id"), ValueAttribute = Attribute("value"), SourceAttribute = Attribute("src"), ClassAttribute = Attribute("class");
    static readonly Regex PageToken = new(@"^[A-Za-z0-9_-]{16,128}\z", RegexOptions.CultureInvariant);

    static Regex Attribute(string name) => new($@"\s{name}\s*=\s*(?:""([^""]*)""|'([^']*)')", Linear);

    sealed record SeenCertificate(string Fingerprint, string Subject, DateTime NotAfter, SslPolicyErrors Errors);
    sealed record Answer(int Status, Uri? Location, string Text);

    readonly CookieContainer cookies = new();
    readonly HttpClient http;
    readonly Uri baseUri;
    readonly string? pinned;
    readonly SemaphoreSlim gate = new(1, 1);
    volatile SeenCertificate? seen;
    volatile bool signedIn;
    /// <summary>The page's anti-forgery token (its hidden <c>ctoken</c>): the same before and after the login, a new one
    /// after leaving. Every page says it again, and the latest is sent.</summary>
    string token = "";
    string referer = "";
    string self = "";
    string listed = "";
    int listedTotal;
    int disposed;

    public HuaweiPortal(Uri portal, string? pinnedFingerprint)
    {
        ArgumentNullException.ThrowIfNull(portal);
        if (portal.Scheme != Uri.UriSchemeHttps) throw new FortPortalException("堡垒机网页地址必须是 https://");
        baseUri = new UriBuilder(portal.Scheme, portal.IdnHost, portal.Port, "/").Uri;
        pinned = string.IsNullOrWhiteSpace(pinnedFingerprint) ? null : pinnedFingerprint.Trim().ToLowerInvariant();
        http = new HttpClient(new SocketsHttpHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Check },
        }) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
    }

    public bool IsSignedIn => signedIn;
    public IBastionQuestions? Questions { get; set; }

    bool Check(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate == null) return false;
        using var owned = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        var cert = (certificate as X509Certificate2) ?? owned!;
        string fingerprint = FortPortal.Fingerprint(cert);
        seen = new SeenCertificate(fingerprint, cert.Subject, cert.NotAfter, errors);
        return pinned != null && string.Equals(fingerprint, pinned, StringComparison.Ordinal);
    }

    async Task<T> OneAtATimeAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { try { gate.Release(); } catch (ObjectDisposedException) { } }
    }

    // ---------- requests as the portal's pages send them ----------

    async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) when (seen is { } s && (pinned == null || !string.Equals(s.Fingerprint, pinned, StringComparison.Ordinal)))
        {
            throw new FortCertificateException(s.Fingerprint, s.Subject, s.NotAfter, s.Errors, changed: pinned != null);
        }
        // Its own text names the address; the reason is enough.
        catch (HttpRequestException e) { throw new FortPortalException("连不上堡垒机网页" + (YabPortal.CleanHttpHint(e.InnerException?.Message ?? e.Message) is { Length: > 0 } why ? "：" + why : ""), e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new FortPortalException("堡垒机网页没有在 30 秒内回应", e); }
    }

    static async Task<byte[]> ReadAsync(HttpResponseMessage response, int most, string tooMuch, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } length && length > most) throw new FortPortalException(tooMuch);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + n > most) throw new FortPortalException(tooMuch);
                buffer.Write(chunk, 0, n);
            }
            return buffer.ToArray();
        }
        catch (Exception e) when (e is IOException or HttpRequestException) { throw new FortPortalException("堡垒机网页的回应没有收完", e); }
    }

    /// <summary>A page or a script's call; a redirect is an answer here, anything else but 200 is an error.</summary>
    async Task<Answer> CallAsync(HttpMethod method, string path, string? form, bool script, string step, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(baseUri, path));
        request.Headers.TryAddWithoutValidation("Accept", script ? "*/*" : "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        if (script) request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        if (referer.Length > 0) request.Headers.TryAddWithoutValidation("Referer", referer);
        if (method == HttpMethod.Post)
        {
            request.Headers.TryAddWithoutValidation("Origin", baseUri.GetLeftPart(UriPartial.Authority));
            request.Content = new ByteArrayContent(Encoding.ASCII.GetBytes(form ?? ""));
            if (form != null) request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded; charset=UTF-8");
        }
        using var response = await SendAsync(request, ct);
        int status = (int)response.StatusCode;
        if (status is 301 or 302 or 303 or 307 or 308)
            return new Answer(status, response.Headers.Location is { } to
                ? (to.IsAbsoluteUri ? (to.Scheme != Uri.UriSchemeFile ? to : null) : (Uri.TryCreate(baseUri, to.OriginalString, out var resolved) && resolved.Scheme != Uri.UriSchemeFile ? resolved : null))
                : null, "");
        if (status != 200)
        {
            if (signedIn && status == 401) throw Expired();
            string reason = YabPortal.ExtractHttpReason(await YabPortal.ReadErrorSnippetAsync(response, ct));
            throw new FortPortalException($"堡垒机网页返回 HTTP {status.ToString(CultureInfo.InvariantCulture)}（{step}{(reason.Length > 0 ? "：" + reason : "")}）", status: status);
        }
        return new Answer(status, null, Encoding.UTF8.GetString(await ReadAsync(response, MaxResponseBytes, "堡垒机网页返回的内容超过 8 MiB，没有读取", ct)));
    }

    /// <summary><c>AC.ajax</c>: a POST, or a GET with jQuery's time stamp at its end. The answers every script checks
    /// first (<c>ajaxCallback</c>) are errors here.</summary>
    async Task<string> ScriptAsync(HttpMethod method, string path, IEnumerable<KeyValuePair<string, string>>? fields, string step, CancellationToken ct)
    {
        string? form = fields == null ? null : HuaweiCrypto.Form(fields, token);
        Answer answer;
        if (method == HttpMethod.Get)
        {
            string query = (form == null ? "" : form + "&") + "_=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            answer = await CallAsync(method, path + "?" + query, null, script: true, step, ct);
        }
        else answer = await CallAsync(method, path, form, script: true, step, ct);
        // A script's call is sent elsewhere only when the portal no longer knows the login.
        if (answer.Status != 200) throw signedIn ? Expired() : new FortPortalException($"堡垒机网页转到了别的页面（{step}），请重新登录");
        if (Json(answer.Text) is { ValueKind: JsonValueKind.Object } root)
        {
            switch (YabPortal.Text(root, "errcode"))
            {
                case "-2": throw Expired();
                case "-3": throw new FortPortalException($"堡垒机拒绝了请求：参数错误（{step}）");
                case "-5": throw new FortPortalException($"堡垒机拒绝了请求：请求无效，请重新登录后再试（{step}）");
            }
        }
        else if (signedIn && answer.Text.Contains("captcha-status", StringComparison.Ordinal)) throw Expired();
        return answer.Text;
    }

    static JsonElement? Json(string text)
    {
        if (text.AsSpan().TrimStart() is not ['{' or '[', ..]) return null;
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    FortPortalException Expired()
    {
        Forget();
        return new FortPortalException("堡垒机登录已过期，请重新登录", signedOut: true);
    }

    void Forget()
    {
        foreach (Cookie c in cookies.GetAllCookies()) c.Expired = true;
        signedIn = false;
        token = referer = self = listed = "";
        listedTotal = 0;
    }

    // ---------- what is read from the portal's pages ----------

    static string? Value(Regex attribute, string tag) =>
        attribute.Match(tag) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;

    /// <summary>The tags of one name, each with the place after it; one longer than any of the portal's is passed over.</summary>
    static IEnumerable<(string Tag, int After)> Tags(string html, string name, int from = 0)
    {
        for (int at = from; (at = html.IndexOf("<" + name, at, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            int next = at + 1 + name.Length, end = html.AsSpan(next).IndexOfAny('<', '>');
            if (end < 0) yield break;
            if (html[next + end] == '>' && end <= MostTag && !char.IsAsciiLetterOrDigit(html[next])) yield return (html[at..(next + end)], next + end + 1);
            at = next + end;
        }
    }

    /// <summary>The value of a page's hidden <c>&lt;input id="ctoken"&gt;</c>; null when the page has none.</summary>
    internal static string? TokenOf(string html) =>
        Tags(html, "input").FirstOrDefault(t => Value(IdAttribute, t.Tag) == "ctoken").Tag is { } input && Value(ValueAttribute, input) is { } value && PageToken.IsMatch(value) ? value : null;

    /// <summary>The address of the captcha's picture: the first one in the page's <c>div.capimg</c> (every way of logging
    /// in shows the same one; null when the page has none), or the one in the piece of HTML <c>get_captcha</c> answers with
    /// (<paramref name="piece"/>).</summary>
    internal static string? PictureOf(string html, bool piece = false)
    {
        int from = piece ? 0 : Tags(html, "div").FirstOrDefault(t => Value(ClassAttribute, t.Tag)?.Split(' ').Contains("capimg") == true).After;
        if (!piece && from == 0) return null;
        return Tags(html, "img", from).FirstOrDefault().Tag is { } image && Value(SourceAttribute, image) is { Length: > 0 } source ? source : null;
    }

    bool IsOurs(Uri address) => address.IsAbsoluteUri && address.Scheme == baseUri.Scheme && address.Port == baseUri.Port && address.UserInfo.Length == 0
        && string.Equals(address.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase);

    async Task<byte[]> PictureAsync(string source, CancellationToken ct)
    {
        Uri address;
        try { address = new Uri(baseUri, source); }
        catch (UriFormatException) { throw new FortPortalException("没有读到图形验证码的图片地址"); }
        if (!IsOurs(address)) throw new FortPortalException("图形验证码的图片不在堡垒机网页上，没有读取");
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
        request.Headers.TryAddWithoutValidation("Referer", referer);
        using var response = await SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new FortPortalException($"没有读到图形验证码的图片（HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}）", status: (int)response.StatusCode);
        byte[] picture = await ReadAsync(response, MaxPictureBytes, "图形验证码的图片太大，没有读取", ct);
        if (!CaptchaPicture.LooksLikePicture(picture)) throw new FortPortalException("堡垒机给的图形验证码不是能识别的图片");
        return picture;
    }

    /// <summary>"换一张", as clicking the picture does on the page: the portal makes a new captcha for this session, and the
    /// one before is no longer valid.</summary>
    async Task<byte[]> AnotherPictureAsync(CancellationToken ct)
    {
        string random = Random.Shared.NextDouble().ToString("0.################", CultureInfo.InvariantCulture);
        string piece = await ScriptAsync(HttpMethod.Post, "/index.php/login/get_captcha?" + random, null, "换一张验证码", ct);
        return await PictureAsync(PictureOf(piece, piece: true) ?? throw new FortPortalException("堡垒机没有给出图形验证码的图片"), ct);
    }

    // ---------- login ----------

    public Task LoginAsync(string tenant, string user, string password, Func<CancellationToken, Task<string?>> code, CancellationToken ct) =>
        OneAtATimeAsync(async () =>
        {
            if (signedIn) throw new FortPortalException("已经登录");
            // The page reads both fields without the spaces around them.
            user = user.Trim();
            password = password.Trim();
            if (user.Length == 0 || password.Length == 0) throw new FortPortalException("用户名和密码不能为空");
            if (!HuaweiCrypto.CanEncode(password)) throw new FortPortalException("密码里有堡垒机网页无法发送的字符（只支持英文字母、数字和常见符号）");
            if (Questions is not { } questions) throw new FortPortalException("这家堡垒机每次登录都要输入图形验证码，这里没有可以输入的界面");
            Forget();

            // The certificate is checked by this first call: nothing is asked of the user before it is trusted.
            var page = await CallAsync(HttpMethod.Get, LoginPath, null, script: false, "打开登录页", ct);
            token = page.Status == 200 ? TokenOf(page.Text) ?? "" : "";
            if (token.Length == 0) throw new FortPortalException("没有认出堡垒机的登录页，请核对门户地址和堡垒机类型");
            referer = new Uri(baseUri, LoginPath).AbsoluteUri;
            await CheckSingleSignOnAsync(ct);

            // Shown to the user and typed by them, every time; the program never reads it.
            byte[] picture = PictureOf(page.Text) is { } source ? await PictureAsync(source, ct) : await AnotherPictureAsync(ct);
            string? notice = null;
            for (int attempt = 1; ; attempt++)
            {
                string typed = (await questions.CaptchaAsync(picture, notice, AnotherPictureAsync, ct))?.Trim() ?? "";
                ct.ThrowIfCancellationRequested();
                if (typed.Length == 0) throw new FortPortalException("没有登录（没有输入图形验证码）");
                if (typed.Length > 32 || typed.Any(char.IsControl)) throw new FortPortalException("图形验证码过长或有无效字符");
                var (kind, code, said) = await AuthenticateAsync(user, password, typed);
                if (kind == "0") break;
                if (kind == "1")
                {
                    if (attempt >= CaptchaAttempts) throw new FortPortalException($"图形验证码连续 {CaptchaAttempts} 次不正确，没有登录");
                    notice = said.Length > 0 ? said : "验证码不正确，请重新输入";
                    picture = await AnotherPictureAsync(ct);
                    continue;
                }
                if (code == "ga-2") throw new FortPortalException("堡垒机要求先绑定手机令牌（动态口令），请在浏览器里登录一次完成绑定");
                throw new FortPortalException("登录失败：" + (said.Length > 0 ? said : "堡垒机没有说明原因"));
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                await EnterAsync(user, ct);
                signedIn = true;
            }
            catch
            {
                await LeaveAsync();
                throw;
            }
            return true;
        }, ct);

    /// <summary><c>login.authSend</c> for "用户名 + 密码". Sent to its end once it is sent (a login that came about is always
    /// known, and left again); when its answer is lost, the portal is left in case it did come about. Type "0": in, "1":
    /// the captcha was wrong, anything else: refused.</summary>
    async Task<(string Kind, string Code, string Said)> AuthenticateAsync(string user, string password, string captcha)
    {
        try
        {
            string text = await ScriptAsync(HttpMethod.Post, "/index.php/login/auth3", new Dictionary<string, string>
            {
                ["username"] = user,
                ["pwd"] = HuaweiCrypto.EncodePassword(password),
                ["captcha"] = captcha,
                ["method"] = "pwd",
                // What the page makes of a field this way of logging in does not have.
                ["thirdinfo"] = "undefined",
            }, "提交登录", CancellationToken.None);
            if (Json(text) is not { ValueKind: JsonValueKind.Object } root) throw new FortPortalException("堡垒机网页返回了无法识别的数据（提交登录）");
            return (YabPortal.Text(root, "type"), YabPortal.Text(root, "errcode"), YabPortal.CleanHttpHint(YabPortal.Text(root, "errmsg")));
        }
        catch
        {
            await LeaveAsync();
            throw;
        }
    }

    /// <summary>As the login page does before anything else: a portal that logs in through CAS by itself would have left
    /// this page. Any other answer, or none, changes nothing there.</summary>
    async Task CheckSingleSignOnAsync(CancellationToken ct)
    {
        string text;
        try { text = await ScriptAsync(HttpMethod.Get, "/index.php/login/cas_conf", [new("client_platform", "web")], "读取登录方式", ct); }
        catch (FortPortalException e) when (!e.SignedOut) { return; }
        if (Json(text) is { ValueKind: JsonValueKind.Object } cas && YabPortal.Text(cas, "status") == "1" && YabPortal.Text(cas, "default_login") == "1" && YabPortal.Text(cas, "err_msg").Length == 0)
            throw new FortPortalException("这个堡垒机用统一身份认证（CAS）登录，请在浏览器里登录");
    }

    /// <summary>What the browser does after a login: <c>login_redirect</c>, the page it leads to, then "主机运维".</summary>
    async Task EnterAsync(string user, CancellationToken ct)
    {
        string path = "/index.php/login/login_redirect";
        for (int hop = 0; ; hop++)
        {
            var answer = await CallAsync(HttpMethod.Get, path, null, script: false, "登录后的跳转", ct);
            if (answer.Status == 200)
            {
                if (TokenOf(answer.Text) is { } next) token = next;
                break;
            }
            if (answer.Location is not { } to || !IsOurs(to) || hop >= 4) throw new FortPortalException("登录后堡垒机转到了别的地址，没有继续，请在浏览器里登录一次看看");
            if (to.AbsolutePath.TrimEnd('/') is "" or LoginPath or "/index.php") throw new FortPortalException("登录没有成功（堡垒机又回到了登录页）");
            path = to.PathAndQuery;
        }
        var machines = await CallAsync(HttpMethod.Get, MachinesPath, null, script: false, "打开主机运维页", ct);
        if (machines.Status != 200 || TokenOf(machines.Text) is not { } last)
            throw new FortPortalException("登录后没能打开“主机运维”页（可能要先修改密码，或这个账户没有运维权限），请在浏览器里登录一次看看");
        token = last;
        referer = new Uri(baseUri, MachinesPath).AbsoluteUri;
        string shown = CurrentUser.Match(machines.Text) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : "";
        self = shown.Length is > 0 and <= 128 && !shown.Any(char.IsControl) ? shown : user;
    }

    public Task LogoutAsync(CancellationToken ct) => OneAtATimeAsync(async () => { if (signedIn) await LeaveAsync(); return true; }, ct);

    async Task LeaveAsync()
    {
        try
        {
            signedIn = false;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await CallAsync(HttpMethod.Get, "/index.php/login/logout", null, script: false, "退出登录", limit.Token);
        }
        catch { }
        finally { Forget(); }
    }

    // ---------- machines ----------

    public Task<FortPage> ListAsync(string query, int page, int size, CancellationToken ct) =>
        OneAtATimeAsync(async () =>
        {
            if (!signedIn) throw new FortPortalException("还没有登录堡垒机");
            page = Math.Max(1, page);
            size = Math.Max(1, size);
            string search = (query ?? "").Trim();
            if (search.Length > MaxSearch) throw new FortPortalException($"搜索内容最长 {MaxSearch} 个字符");
            // The page sends the total it knows with the next pages of the same list, and nothing with a new one.
            bool same = page > 1 && listedTotal > 0 && search == listed;
            string text = await ScriptAsync(HttpMethod.Get, "/index.php/om/get_authed_assets", new Dictionary<string, string>
            {
                ["asset_search"] = search,
                // "1" is the page's "模糊匹配"; its first list comes before its search box is there.
                ["asset_search_type"] = search.Length > 0 || page > 1 ? "1" : "",
                ["ruleid"] = "",
                ["vpcid"] = "",
                ["osid"] = "",
                ["encoding"] = "",
                ["astgroup_id"] = "",
                ["offset"] = ((long)(page - 1) * size).ToString(CultureInfo.InvariantCulture),
                ["limit"] = size.ToString(CultureInfo.InvariantCulture),
                ["count"] = same ? listedTotal.ToString(CultureInfo.InvariantCulture) : "",
            }, "读取资产列表", ct);
            if (Json(text) is not { ValueKind: JsonValueKind.Array } root || root.GetArrayLength() < 1 || root[0].ValueKind != JsonValueKind.Array)
                throw new FortPortalException("堡垒机网页没有返回能识别的资产列表");
            var assets = new List<FortAsset>();
            foreach (var row in root[0].EnumerateArray().Take(500))
                if (AssetOf(row) is { } asset) assets.Add(asset);
            int total = root.GetArrayLength() > 1 && int.TryParse(root[1].ValueKind switch { JsonValueKind.Number => root[1].GetRawText(), JsonValueKind.String => root[1].GetString(), _ => "" }, NumberStyles.None, CultureInfo.InvariantCulture, out int said)
                ? said : (page - 1) * size + assets.Count;
            (listed, listedTotal) = (search, total);
            return new FortPage(assets, total, total <= 0 ? 1 : (int)Math.Min(int.MaxValue, ((long)total + size - 1) / size));
        }, ct);

    static FortAsset? AssetOf(JsonElement row)
    {
        string id = YabPortal.RawId(row, "id"), ip = YabPortal.Text(row, "ip").Trim();
        // The address goes back to the portal when opening: only as it was given.
        if (id.Length == 0 || ip.Length is 0 or > 255 || ip.Any(char.IsControl)) return null;
        var accounts = AccountsOf(row);
        var all = accounts.Aggregate(BastionAccess.None, (sum, a) => sum | a.Access!.Value);
        return new FortAsset(id, YabPortal.Short(YabPortal.Text(row, "astname")), ip, "", YabPortal.Short(YabPortal.Text(row, "minor")), accounts,
            all.HasFlag(BastionAccess.Ssh), all.HasFlag(BastionAccess.Sftp), all.HasFlag(BastionAccess.Desktop), all.HasFlag(BastionAccess.Vnc));
    }

    static readonly (string Id, string Name, BastionAccess Access)[] Protocols =
        [("2", "SSH", BastionAccess.Ssh), ("4", "SFTP", BastionAccess.Sftp), ("5", "RDP", BastionAccess.Desktop), ("6", "VNC", BastionAccess.Vnc)];
    static string ProtocolName(BastionAccess access) => Protocols.First(p => p.Access == access).Name;

    sealed class Group(string name, bool asks, bool shared, string? port, string? tag = null)
    {
        public string Name { get; } = name;
        public bool Asks { get; } = asks;
        public bool Shared { get; } = shared;
        public string? Port { get; } = port;
        public string? Tag { get; } = tag;
        public string Id = "";
        public Dictionary<BastionAccess, HuaweiEntry> Entries { get; } = new();
        /// <summary>The protocols of its entries as the portal names them, also those Studio does not open.</summary>
        public List<string> Protocols { get; } = [];
        public Dictionary<string, string> ProtocolPorts { get; } = new(StringComparer.Ordinal);
        public string AnyPort = "";
        public bool Any;

        public bool MatchesOwner(bool asks, string name, bool shared) => Asks ? asks : !Asks && Name == name && Shared == shared;
        public bool HasProtocol(bool any, string label) => any ? Any : Any || Protocols.Contains(label);
        public string PortOf(bool any, string label) => any ? AnyPort : ProtocolPorts.GetValueOrDefault(label, "");
    }

    /// <summary>The page lists one entry per protocol and account ("[SSH] root", "[SFTP] root"). Here the entries of one
    /// name are one choice, whose buttons are what its protocols open; a second entry of the same protocol (another port,
    /// or another rule on the same port) and a shared account of the same name stay apart with distinct keys. An entry
    /// without a protocol ("SYSDEF") and a machine without any account open whichever is clicked.</summary>
    internal static List<HuaweiAccount> AccountsOf(JsonElement row)
    {
        var entries = new List<(HuaweiEntry Entry, string Name, string Port)>();
        if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("accounts", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var a in list.EnumerateArray().Take(400))
            {
                string id = YabPortal.RawId(a, "id"), protocol = YabPortal.RawId(a, "protid"), name = YabPortal.Text(a, "acctname");
                if (id.Length == 0 || protocol.Length == 0 || name.Length > 128 || name.Any(char.IsControl)) continue;
                string Field(string key) => YabPortal.Text(a, key) is { Length: <= 256 } text && !text.Any(char.IsControl) ? text : "";
                entries.Add((new HuaweiEntry(id, protocol, Field("prot"), YabPortal.RawId(a, "authmode"), Field("account_type"), Field("servicename"), Field("role"), Field("loginattr")), name, YabPortal.RawId(a, "portno")));
            }
        else if (row.ValueKind != JsonValueKind.Object) return [];
        // "按主机组授权，主机又没有创建帐户": the page then asks for everything.
        if (entries.Count == 0)
            entries.Add((new HuaweiEntry("", HuaweiEntry.AnyProtocol, "", "20", null, "", "", ""), EmptyAccount, ""));

        // In the page's order: entries without a protocol last, then by protocol, name, own before shared, port and id.
        var sorted = entries.OrderBy(e => e.Entry.ProtocolId == HuaweiEntry.AnyProtocol)
            .ThenBy(e => int.TryParse(e.Entry.ProtocolId, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue)
            .ThenBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Entry.Type == "shared")
            .ThenBy(e => int.TryParse(e.Port, NumberStyles.None, CultureInfo.InvariantCulture, out int p) ? p : int.MaxValue)
            .ThenBy(e => e.Port, StringComparer.Ordinal)
            .ThenBy(e => int.TryParse(e.Entry.AccountId, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : int.MaxValue)
            .ThenBy(e => e.Entry.AccountId, StringComparer.Ordinal);
        var groups = new List<Group>();
        foreach (var (entry, name, port) in sorted)
        {
            bool asks = name is "" or EmptyAccount, shared = !asks && entry.Type == "shared", any = entry.ProtocolId == HuaweiEntry.AnyProtocol;
            var access = any ? BastionAccess.None : Protocols.FirstOrDefault(p => p.Id == entry.ProtocolId).Access;
            string label = any ? "" : entry.Protocol.Length > 0 ? entry.Protocol : "协议 " + entry.ProtocolId;
            var primary = groups.FirstOrDefault(g => g.MatchesOwner(asks, name, shared) && g.Port == null && g.Tag == null);
            Group? group;
            if (primary == null)
            {
                groups.Add(group = new Group(name, asks, shared, null));
            }
            else if (!asks && port.Length > 0
                && groups.FirstOrDefault(g => g.MatchesOwner(asks, name, shared) && g.Port == port && g.Tag == null && !g.HasProtocol(any, label)) is { } matchingPort)
            {
                group = matchingPort;
            }
            else if (!primary.HasProtocol(any, label))
            {
                group = primary;
            }
            else
            {
                // Where the account is typed anyway, the first one already opens it.
                if (asks) continue;
                string? portKey = port.Length > 0 && port != primary.PortOf(any, label) ? port : null;
                if (portKey != null && groups.FirstOrDefault(g => g.MatchesOwner(asks, name, shared) && g.Port == portKey && g.Tag == null && !g.HasProtocol(any, label)) is { } altGroup)
                {
                    group = altGroup;
                }
                else if (portKey != null && !groups.Any(g => g.MatchesOwner(asks, name, shared) && g.Port == portKey))
                {
                    groups.Add(group = new Group(name, asks, shared, portKey));
                }
                else
                {
                    string baseTag = entry.AccountId.Length > 0 ? "#" + entry.AccountId : "#2";
                    string tag = baseTag;
                    for (int n = 2; groups.Any(g => g.MatchesOwner(asks, name, shared) && g.Port == portKey && g.Tag == tag); n++)
                        tag = $"{baseTag}-{n.ToString(CultureInfo.InvariantCulture)}";
                    groups.Add(group = new Group(name, asks, shared, portKey, tag));
                }
            }
            if (group.Id.Length == 0) group.Id = entry.AccountId;
            if (any)
            {
                group.Any = true;
                group.AnyPort = port;
                foreach (var p in Protocols) group.Entries.TryAdd(p.Access, entry);
            }
            else
            {
                group.Protocols.Add(label);
                group.ProtocolPorts[label] = port;
                if (access != BastionAccess.None) group.Entries[access] = entry;
            }
        }
        // What Studio cannot open comes last: the first one is what a machine starts with.
        return groups.OrderBy(g => g.Entries.Count == 0).Select(g =>
        {
            var marks = new List<string>();
            if (g.Shared) marks.Add("共享");
            if (g.Port != null) marks.Add("端口 " + g.Port);
            if (g.Tag != null) marks.Add(g.Tag);
            string mark = marks.Count == 0 ? "" : $"（{string.Join("，", marks)}）";
            string shown = g.Asks ? "自填账号" : g.Name == SelfAccount ? "本人账号" : YabPortal.Short(g.Name);
            string protocols = g.Any ? "任意协议" : string.Join("/", g.Protocols);
            // The page says "[SSH] root"; the name comes first here, because the list is narrow.
            return new HuaweiAccount(g.Id, g.Asks ? EmptyAccount : g.Name, g.Asks, (g.Asks ? EmptyAccount : g.Name) + mark, g.Asks ? shown : $"{shown}{mark} [{protocols}]", g.Entries);
        }).ToList();
    }

    // ---------- opening ----------

    public Task<FortTicket> OpenAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        throw new FortPortalException("这家堡垒机的 SSH 和 SFTP 由它自己的客户端打开");

    public Task<FortDesktop> OpenByClientAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync(() => SignOnAsync(asset, account, files ? BastionAccess.Sftp : BastionAccess.Ssh, ask, ct), ct);

    public Task<FortDesktop> OpenDesktopAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync(() => SignOnAsync(asset, account, BastionAccess.Desktop, ask, ct), ct);

    public Task<FortDesktop> OpenVncAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync(() => SignOnAsync(asset, account, BastionAccess.Vnc, ask, ct), ct);

    /// <summary><c>om.login</c>: the portal is asked whether it wants a note ("运维备注"). An account it logs in by itself
    /// goes on at once when it wants none; otherwise the page's dialog, whose questions are asked here, and
    /// <c>manualLogin</c>, which sends fewer fields.</summary>
    async Task<FortDesktop> SignOnAsync(FortAsset asset, FortAccount account, BastionAccess access, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct)
    {
        if (!signedIn) throw new FortPortalException("还没有登录堡垒机");
        string protocol = ProtocolName(access);
        if (account is not HuaweiAccount chosen || !chosen.Entries.TryGetValue(access, out var entry)) throw new FortPortalException($"这个账号没有开放 {protocol}");
        string target = $"{asset.Name}（{asset.Ip}）";
        string name = chosen.AsksForCredentials ? "" : chosen.Name;

        var fields = new List<KeyValuePair<string, string>>
        {
            new("dip", asset.Ip), new("authmode", entry.AuthMode), new("astid", asset.Id), new("protid", entry.ProtocolId), new("acctid", entry.AccountId),
            new("protocol", entry.Protocol), new("dport", ""), new("acctname", name), new("pwd", ""), new("description", ""), new("description_stat", ""),
            new("ruleid", ""), new("request_id", ""), new("servicename", entry.Service), new("role", entry.Role), new("loginattr", entry.LoginAttribute), new("batch", "0"),
        };
        if (entry.Type != null) fields.Add(new("account_type", entry.Type));
        string wants = (await ScriptAsync(HttpMethod.Post, "/index.php/om/get_description_stat", fields, "询问是否要填写运维备注", ct)).Trim();
        bool note = wants == "1";
        // Anything but a flag is not an answer to go on with.
        if (wants.Length > 8) throw new FortPortalException("堡垒机网页返回了无法识别的数据（询问是否要填写运维备注）");

        if (entry.IsAutomatic && !note)
            fields[fields.FindIndex(f => f.Key == "description_stat")] = new("description_stat", wants);
        else
        {
            string password = "";
            // The portal user's own account: the page fills in its name and wants no password.
            if (name == SelfAccount) name = await SelfNameAsync(ct);
            else if (entry.AuthMode == HuaweiEntry.AutomaticLogin)
            {
                // No protocol of its own, but a password the bastion keeps: the page asks for the name only, where there is none.
                if (name.Length == 0 && !entry.IsAutomatic) name = await TextAsync($"{target}的登录名（密码由堡垒机代填）", "登录名", MaxTargetName, "没有打开（没有填写登录名）", ct);
            }
            else
            {
                var typed = await ask(chosen, name.Length > 0, ct) ?? throw new FortPortalException("没有打开（没有填写目标主机的账号和密码）");
                if (name.Length == 0) name = typed.User.Trim();
                password = typed.Password;
                if (name.Length > MaxTargetName || name.Any(char.IsControl)) throw new FortPortalException("目标主机的账号过长或包含无效字符");
                if (password.Length > MaxTargetPassword) throw new FortPortalException($"目标主机的密码最长 {MaxTargetPassword} 个字符");
            }
            string description = note ? await TextAsync($"堡垒机要求填写运维备注，才能打开 {target}的 {protocol}", "运维备注", MaxNote, "没有打开（没有填写运维备注）", ct) : "";
            fields =
            [
                new("dip", asset.Ip), new("authmode", entry.AuthMode), new("astid", asset.Id),
                new("protid", entry.ProtocolId == HuaweiEntry.AnyProtocol ? Protocols.First(p => p.Access == access).Id : entry.ProtocolId),
                new("protocol", entry.ProtocolId == HuaweiEntry.AnyProtocol ? protocol : entry.Protocol),
                new("acctid", entry.AccountId), new("acctname", name), new("pwd", password), new("description", description), new("ruleid", ""),
                new("servicename", entry.Service), new("role", entry.Role), new("loginattr", entry.LoginAttribute),
            ];
        }
        // window.location.hostname
        fields.Add(new("url_host", baseUri.HostNameType == UriHostNameType.IPv6 ? baseUri.Host : baseUri.IdnHost));

        string text = await ScriptAsync(HttpMethod.Post, "/index.php/om/sso", fields, $"申请 {protocol} 会话", ct);
        if (Json(text) is not { ValueKind: JsonValueKind.Object } root) throw new FortPortalException("堡垒机网页返回了无法识别的数据（申请会话）");
        string result = YabPortal.Text(root, "RetCode");
        if (result != "0") throw new FortPortalException("堡垒机没有给出会话：" + Refusal(result, root));
        string address = YabPortal.Text(root, "url");
        if (BastionVendor.ValidateDesktopAddress(BastionVendor.Huawei, address) != null) throw new FortPortalException("堡垒机给的会话地址不是能交给客户端的 sso:// 地址");
        return new FortDesktop("", baseUri.Host, baseUri.Port, asset.Ip, protocol.ToLowerInvariant(), Address: address);
    }

    async Task<string> TextAsync(string instruction, string label, int most, string cancelled, CancellationToken ct)
    {
        if (Questions is not { } questions) throw new FortPortalException(cancelled);
        string typed = (await questions.TextAsync(instruction, label, ct))?.Trim() ?? "";
        ct.ThrowIfCancellationRequested();
        if (typed.Length == 0) throw new FortPortalException(cancelled);
        if (typed.Length > most) throw new FortPortalException($"{label}最长 {most} 个字符");
        if (typed.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw new FortPortalException($"{label}里有无效字符");
        return typed;
    }

    /// <summary>"[SELF]": the portal user's own name, with the domain the portal gives for it.</summary>
    async Task<string> SelfNameAsync(CancellationToken ct)
    {
        string domain = (await ScriptAsync(HttpMethod.Post, "/index.php/om/get_ad_domain", null, "读取账号所在的域", ct)).Trim();
        if (domain.Length > 255 || domain.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or '{' or '"')) throw new FortPortalException("堡垒机没有给出能识别的域");
        return domain.Length > 0 ? domain + "\\" + self : self;
    }

    /// <summary>What the page says for the portal's answers (<c>om.sso</c>).</summary>
    static string Refusal(string code, JsonElement answer) => code switch
    {
        "SSO_LICENSE_EXPIRED" => "许可证已过期",
        "SSO_LICENSE_NOT_ACTIVATED" => "许可证未激活",
        "SSO_CONNECTIONS_DENIED" => "运维连接数已达到许可限制",
        "SSO_TIME_DENIED" => "当前时间不允许运维",
        "SSO_SIP_DENIED" => "当前源 IP 不允许运维",
        "SSO_RULE_DATE_INVALID" => "运维规则已过期",
        "SSO_RULE_DISABLED" => "运维规则已禁用",
        "SSO_ASSET_DISABLED" => "主机已禁用",
        "SSO_REQUEST_CREATED" => "运维申请已创建，请等管理员审批后，在堡垒机网页的“运维审批”里登录",
        "SSO_REQUEST_EXISTS" => "运维申请已存在，请等管理员审批后，在堡垒机网页的“运维审批”里登录",
        _ => new[] { "RetMsg", "RetError" }.Select(f => YabPortal.CleanHttpHint(YabPortal.Text(answer, f))).FirstOrDefault(s => s.Length > 0) ?? "堡垒机没有说明原因",
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        http.Dispose();
        gate.Dispose();
    }
}
