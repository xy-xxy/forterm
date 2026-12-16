using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Forterm.Studio.Services.Bastion;

/// <summary>A resource (asset) the portal lists, with the accounts it may be opened with and the capabilities offered on its row.</summary>
public sealed record FortAsset(string Id, string Name, string Ip, string TypeId, string TypeName, IReadOnlyList<FortAccount> Accounts,
    bool CanSsh = true, bool CanSftp = true, bool CanDesktop = false, bool CanVnc = false);

/// <summary>An account of a resource. <see cref="AsksForCredentials"/> means: the user names the target's account and password
/// when opening (for the fort portal's SSH and SFTP only <c>$user</c> is marked so; any other account may still need a password,
/// see <see cref="FortPortal.OpenAsync"/>).</summary>
public record FortAccount(string Id, string Name, bool AsksForCredentials = false, int LoginType = 0)
{
    /// <summary>What this account opens; null: what its machine offers (<see cref="FortAsset.CanSsh"/> and the others), as
    /// on the portals whose accounts are not tied to a protocol.</summary>
    public virtual BastionAccess? Access => null;
    /// <summary>How the account list of a machine names it, and what is remembered of it.</summary>
    public virtual string ChoiceLabel => Name;
    public virtual string ChoiceKey => Name;
    /// <summary>Whether a login of "目标主机凭据" can be of use with it; false where the bastion always logs in by itself.</summary>
    public virtual bool TakesLogin => true;
}

/// <summary>What the user typed for the target host: its account and password (they go to the portal, as the page sends
/// them, and are not kept).</summary>
public sealed record FortCredentials(string User, string Password);

public sealed record FortPage(IReadOnlyList<FortAsset> Assets, int Total, int Pages);

/// <summary>What opens a session: the bastion's own SSH service, with <see cref="Sid"/> as the login user name and
/// <see cref="Password"/> (two apostrophes on the fort portal, as its client passes them).</summary>
public sealed record FortTicket(string Sid, string Host, int Port, string Target, string Password = "''");

/// <summary>What opens a remote desktop: the bastion's remote desktop service (<see cref="Host"/> and its <c>rdp_port</c>),
/// the one-time sid and the machine's address as the portal gave them, for the vendor's client. <see cref="Protocol"/> is
/// the page's name of the session's protocol: "rdp", or "vnc" for a VNC session, which the page hands over the same way.</summary>
public sealed record FortDesktop(string Sid, string Host, int Port, string Target, string Protocol = "rdp", string? Address = null)
{
    /// <summary>What the portal's page opens for its local client: <see cref="Address"/> when supplied by another vendor's
    /// portal, else the tenantless fort portal's <c>getSsoClient</c> ("isomp://" and the Base64 of "host port mstsc sid
    /// protocol target", for IsompSSO).</summary>
    public string ClientAddress => Address ?? "isomp://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(
        $"{Host} {Port.ToString(System.Globalization.CultureInfo.InvariantCulture)} mstsc {Sid} {Protocol} {Target}"));

    /// <summary>The trial on macOS (alpha.29, user 2026-12-04 "先做试验版"; the vendor has no client there): Windows App
    /// connects to the bastion's remote desktop service itself, given as the legacy <c>rdp://</c> address Microsoft's Mac
    /// client takes, with the one-time sid as the user name. That the service takes the sid so is a guess from its SSH
    /// service, which does (nothing recorded shows how the vendor's client hands it to mstsc). The colons of the values are
    /// escaped: open(1) refuses the address with plain ones ("Unable to interpret … as a path or URL"), and with %3A Windows
    /// App 11.4.4 connected to that host and port (tried on 127.0.0.1, 2026-12-04). Null when the host cannot be written
    /// there plainly (an IPv6 address, or anything but letters, digits, dots and hyphens once IDN-encoded).</summary>
    public string? WindowsAppAddress
    {
        get
        {
            string host;
            try { host = new System.Globalization.IdnMapping().GetAscii(Host); }
            catch (ArgumentException) { return null; }
            if (!IsPlainHost(host) || !Regex.IsMatch(Sid, "^[0-9A-Fa-f-]{32,36}$") || Port is < 1 or > 65535) return null;
            return $"rdp://full%20address=s%3A{host}%3A{Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}&username=s%3A{Sid}";
        }
    }

    /// <summary>What <see cref="WindowsAppAddress"/> makes, and nothing else.</summary>
    public static bool IsWindowsAppAddress(string address)
    {
        var match = Regex.Match(address, @"^rdp://full%20address=s%3A([A-Za-z0-9.-]{1,253})%3A([0-9]{1,5})&username=s%3A[0-9A-Fa-f-]{32,36}\z");
        return match.Success && IsPlainHost(match.Groups[1].Value) && int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) is >= 1 and <= 65535;
    }

    static bool IsPlainHost(string host) => Regex.IsMatch(host, @"^[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z");
}

/// <summary>Something the portal refused or said; the message is ours or the portal's own, never a secret.
/// <see cref="SignedOut"/>: the portal no longer knows this login (it sent the login page or a redirect). <see cref="Status"/>:
/// the HTTP status of a page that was not there or failed, 0 otherwise.</summary>
public sealed class FortPortalException(string message, Exception? inner = null, bool signedOut = false, int status = 0) : Exception(message, inner)
{
    public bool SignedOut { get; } = signedOut;
    public int Status { get; } = status;
}

/// <summary>The portal's TLS certificate is not the one the user trusted (or none has been yet).</summary>
public sealed class FortCertificateException(string fingerprint, string subject, DateTime notAfter, SslPolicyErrors errors, bool changed)
    : Exception(changed ? "堡垒机网页的证书和上次确认的不同" : "还没有确认过堡垒机网页的证书")
{
    public string Fingerprint { get; } = fingerprint;
    public string Subject { get; } = subject;
    public DateTime NotAfter { get; } = notAfter;
    public SslPolicyErrors Errors { get; } = errors;
    public bool Changed { get; } = changed;
}

/// <summary>A Sangfor-style "fort" bastion portal, as its own pages talk to it (see docs/STUDIO-ALPHA13-DELIVERY.md and the
/// 2026-11-27 recording): log in with user name, SM3 of the password and the app's one-time code (method 34), list the
/// resources, and get a one-time sid for SSH or SFTP, which the bastion's own SSH service takes as the user name (the
/// password is two apostrophes, as the vendor's client passes it). One instance is one login; nothing is kept on disk.
/// One call at a time: the portal's session (its cookie, its tokens, the action token that rotates with every session
/// that is registered) is one, so every public operation waits for the one before it.
/// <para>Two versions of the portal are spoken, chosen by the tenant: with a tenant, the one recorded 2026-11-27 (its login
/// page asks for "租户名称"); without one, the one recorded 2026-11-30, whose login page has no tenant
/// (<see cref="SignInWithoutTenantAsync"/>). That one signs every call in the headers instead of the address, asks the
/// portal how the user logs in (<c>login/getUserCode</c>), and sends the target's account encoded and the portal's
/// <c>vip</c> when opening.</para></summary>
public sealed class FortPortal : IBastionPortal
{
    public const string LoginMethod = "34";
    /// <summary>"用户名+密码(默认方式)": user name and password alone.</summary>
    public const string PasswordMethod = "2";
    /// <summary>The tenantless portal's authentication code of "用户名+密码", for which its page sends SM3 of the password.</summary>
    public const string PasswordAuthentication = "2-";
    const string SshProtocol = "1000000000002", SftpProtocol = "1000000000005", XshellClient = "1000000000002", XftpClient = "1000000000032";
    /// <summary>The portal's type of Windows machines, whose protocols are RDP and FTP and whose client is "rdp" (recorded
    /// 2026-12-01).</summary>
    public const string WindowsType = "1000000000024";
    static readonly HashSet<string> WindowsTypes = new(
        ["1000000000005", WindowsType, "1000000000025", "1000000000026", "1000000000027", "1000000000028", "1000000000048", "1000000000049", "1000000000050", "1000000000075"],
        StringComparer.Ordinal);
    const string RdpProtocol = "1000000000008", RdpClient = "1000000000007";
    /// <summary>VNC: the protocol, and the page's "vnc" client (<c>IsVnc</c>; as recorded 2026-12-02).</summary>
    const string VncProtocol = "1000000000007", VncClient = "1000000000023";

    readonly HttpClient http;
    readonly Uri context;
    readonly string origin, refererBase;
    readonly string? pinned;
    readonly TimeProvider time;
    readonly SemaphoreSlim gate = new(1, 1);
    string accessToken = "null", actionToken = "", refererPath = "login";
    bool signedIn;
    /// <summary>The portal whose login page has no tenant (recorded 2026-11-30): set when such a login starts.</summary>
    bool tenantless;
    string fortIp = "";
    int sshPort;
    /// <summary>The port of the bastion's remote desktop service (<c>rdp_port</c> of <c>sso/get_sshd_port</c>, 12025 where
    /// it gives none, as the page's default); 0 where it gave one that is not a port.</summary>
    int rdpPort;
    X509Certificate2? seen;
    SslPolicyErrors seenErrors;

    /// <param name="portal">The address of the portal as the user gave it (any page of it).</param>
    /// <param name="pinnedFingerprint">SHA-256 of the certificate the user trusted, hex; null: none yet.</param>
    public FortPortal(Uri portal, string? pinnedFingerprint, TimeProvider? time = null)
        : this(portal, pinnedFingerprint, time, null) { }

    internal FortPortal(Uri portal, string? pinnedFingerprint, TimeProvider? time, Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect)
    {
        if (portal.Scheme != Uri.UriSchemeHttps) throw new FortPortalException("堡垒机网页地址必须是 https://");
        context = new UriBuilder(portal.Scheme, portal.Host, portal.Port, "/fort/").Uri;
        (origin, refererBase) = HeaderEndpoints(portal);
        pinned = pinnedFingerprint?.Trim().ToLowerInvariant();
        this.time = time ?? TimeProvider.System;
        var handler = new SocketsHttpHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ConnectCallback = connect,
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = Check },
        };
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Forterm-Studio", StudioPaths.Version.Replace(' ', '-')));
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
    }

    internal static (string Origin, string RefererBase) HeaderEndpoints(Uri portal)
    {
        var asciiContext = new UriBuilder(portal.Scheme, portal.IdnHost, portal.Port, "/fort/").Uri;
        return (asciiContext.GetLeftPart(UriPartial.Authority), asciiContext.AbsoluteUri);
    }

    internal string OriginHeader => origin;
    internal string RefererBase => refererBase;
    internal string CurrentReferer => refererBase + refererPath;

    /// <summary>Whether a resource row is a Windows desktop resource on the Sangfor fort catalog (by <c>fortResourceTypeCode</c>
    /// or any of the 10 Windows resource type IDs under <c>1000000000005</c>).</summary>
    internal static bool IsWindowsResource(string typeId, string typeCode = "") =>
        string.Equals(typeCode, "Windows", StringComparison.OrdinalIgnoreCase) || WindowsTypes.Contains(typeId);

    /// <summary>The bastion's host as the portal's pages use it for sessions (window.location.hostname).</summary>
    public string Host => context.Host;
    public int SshPort => sshPort;
    /// <summary>Remote desktops are done for this portal: the tenantless one, whose opening of one was recorded.</summary>
    public bool HasDesktops => tenantless;

    /// <summary>Trust only the certificate the user confirmed: its SHA-256. A certificate a public authority vouches for is
    /// still shown once, so that a change is noticed.</summary>
    bool Check(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate == null) return false;
        var cert = new X509Certificate2(certificate);
        var before = Interlocked.Exchange(ref seen, cert);
        if (before != null && !ReferenceEquals(before, certificate)) before.Dispose();
        seenErrors = errors;
        return pinned != null && string.Equals(Fingerprint(cert), pinned, StringComparison.Ordinal);
    }

    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexStringLower(SHA256.HashData(cert.RawData));

    // ---------- requests as the portal's script sends them ----------

    /// <summary>The address of a call; <paramref name="signed"/>: with rd1/rd2 in it, as every call of the tenant portal and
    /// the pages both portals open (<c>operation/sso/sso</c>) have them.</summary>
    Uri Call(string path, bool signed = true)
    {
        string url = context + path;
        if (!signed) return new Uri(url);
        string rd = "rd1=" + FortCrypto.Rd1(time.GetUtcNow()) + "&rd2=" + FortCrypto.Rd2();
        return new Uri(url + (url.Contains('?') ? "&" : "?") + rd);
    }

    /// <summary>jQuery's $.param of an object: each value encoded.</summary>
    static string Form(params (string Name, string Value)[] fields) =>
        string.Join("&", fields.Select(f => Uri.EscapeDataString(f.Name) + "=" + Uri.EscapeDataString(f.Value).Replace("%20", "+")));

    /// <summary>A string the portal's script puts together itself: sent as it is (hex, digits, ids of the portal).</summary>
    static string Raw(params (string Name, string Value)[] fields) => string.Join("&", fields.Select(f => f.Name + "=" + f.Value));

    /// <summary>What the user types goes into such a string unencoded, as the page does: whatever would add or change a
    /// parameter there is refused instead.</summary>
    static void Plain(string value, string what)
    {
        if (value.IndexOfAny(['&', '=', '%', '+', '#', '\r', '\n']) >= 0 || value.Any(char.IsControl))
            throw new FortPortalException($"{what}里有 & = % + # 或控制字符，堡垒机网页不能这样提交");
    }

    /// <summary>A call as the page's <c>$.ajax</c> makes it. The tenant portal's script (<c>myajax.js</c>) puts rd1/rd2 into the
    /// address and the access token into a header of every call; the tenantless one's puts all three into headers, and
    /// nothing at all on <c>login/abc</c> (<paramref name="signed"/> false).</summary>
    async Task<string> PostForTextAsync(string path, string body, CancellationToken ct, bool signed = true, string? action = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Call(path, signed && !tenantless)) { Content = new StringContent(body, Encoding.UTF8) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded") { CharSet = "UTF-8" };
        request.Headers.TryAddWithoutValidation("Accept", "text/plain, */*; q=0.01");
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Referer", CurrentReferer);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        if (signed || !tenantless) request.Headers.TryAddWithoutValidation("access_token", accessToken);
        if (signed && tenantless)
        {
            request.Headers.TryAddWithoutValidation("rd1", FortCrypto.Rd1(time.GetUtcNow()));
            request.Headers.TryAddWithoutValidation("rd2", FortCrypto.Rd2());
        }
        if (action != null) request.Headers.TryAddWithoutValidation("action_token", action);
        using var response = await SendAsync(request, ct);
        if (response.Headers.TryGetValues("action_token", out var rotated) && rotated.FirstOrDefault() is { Length: > 0 } next) actionToken = next;
        string text = await ReadAsync(response, ct);
        if ((int)response.StatusCode is >= 300 and < 400) throw new FortPortalException("堡垒机要求重新登录（会话已过期或被注销）", signedOut: true);
        if (!response.IsSuccessStatusCode) throw new FortPortalException($"堡垒机网页返回 {(int)response.StatusCode}（{path.Split('?')[0]}）", status: (int)response.StatusCode);
        return text;
    }

    async Task<JsonElement> PostAsync(string path, string body, CancellationToken ct, bool signed = true, string? action = null)
    {
        string text = await PostForTextAsync(path, body, ct, signed, action);
        string trimmed = text.TrimStart('\uFEFF');
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(trimmed) ? "{}" : trimmed, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
            var root = document.RootElement.Clone();
            Remember(root);
            return root;
        }
        catch (JsonException e)
        {
            if (text.Contains("<html", StringComparison.OrdinalIgnoreCase)) throw new FortPortalException("堡垒机要求重新登录（返回了网页而不是数据）", e, signedOut: true);
            throw new FortPortalException("堡垒机网页返回了无法识别的内容（" + path.Split('?')[0] + "）", e);
        }
    }

    async Task<string> GetPageAsync(string path, CancellationToken ct, bool signed = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Call(path, signed));
        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        if (path != "login") request.Headers.TryAddWithoutValidation("Referer", CurrentReferer);
        using var response = await SendAsync(request, ct);
        if ((int)response.StatusCode is >= 300 and < 400) throw new FortPortalException("堡垒机要求重新登录（会话已过期或被注销）", signedOut: true);
        if (!response.IsSuccessStatusCode) throw new FortPortalException($"堡垒机网页返回 {(int)response.StatusCode}（{path.Split('?')[0]}）", status: (int)response.StatusCode);
        return await ReadAsync(response, ct);
    }

    async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) when (seen != null && (pinned == null || !string.Equals(Fingerprint(seen), pinned, StringComparison.Ordinal)))
        {
            _ = e;
            throw new FortCertificateException(Fingerprint(seen), seen.Subject, seen.NotAfter, seenErrors, changed: pinned != null);
        }
        catch (HttpRequestException e) { throw new FortPortalException("连不上堡垒机网页：" + e.Message, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new FortPortalException("堡垒机网页没有在 30 秒内回应", e); }
    }

    /// <summary>At most 4 MiB: a list page is a few KiB.</summary>
    static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > 4 * 1024 * 1024) throw new FortPortalException("堡垒机网页返回的内容超过 4 MiB，没有读取");
            buffer.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>The tokens the portal hands out (kept in the browser's localStorage): the access token goes with every call.</summary>
    void Remember(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        if (Text(root, "accessToken") is { Length: > 0 } access) accessToken = access;
        if (Text(root, "actionToken") is { Length: > 0 } action) actionToken = action;
    }

    static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), JsonValueKind.True => "true", JsonValueKind.False => "false", _ => "" } : "";

    static string Errors(JsonElement root)
    {
        if (Text(root, "errorMessage") is { Length: > 0 } message) return Short(message);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errorList", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
            return Short(Text(list[0], "error") is { Length: > 0 } e ? e : "登录被拒绝");
        return "";
    }

    /// <summary>Text from the portal as it may be shown: no control or format characters, at most 200.</summary>
    static string Short(string text)
    {
        var kept = new StringBuilder();
        foreach (char c in text)
        {
            if (char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.PrivateUse) continue;
            if (kept.Length >= 200) { kept.Append('…'); break; }
            kept.Append(c);
        }
        return kept.ToString().Trim();
    }

    /// <summary>JavaScript's <c>null != x</c> on a field of an answer: there, and not null.</summary>
    static bool Present(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    /// <summary>JavaScript's truth of a field: what the page's <c>if (x)</c> takes as true.</summary>
    static bool Truthy(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.Object or JsonValueKind.Array => true,
            JsonValueKind.String => (v.GetString() ?? "").Length > 0,
            JsonValueKind.Number => v.TryGetDouble(out double d) && d != 0 && !double.IsNaN(d),
            _ => false,
        };

    /// <summary>JavaScript's <c>Number(x)</c> of a field, as its comparisons use it: missing is NaN, null 0, "" 0.</summary>
    static double Num(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return double.NaN;
        return v.ValueKind switch
        {
            JsonValueKind.Null => 0,
            JsonValueKind.True => 1,
            JsonValueKind.False => 0,
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String => JsNumber(v.GetString() ?? ""),
            _ => double.NaN,
        };
    }

    /// <summary>JavaScript's <c>Number("…")</c>: decimal (with exponent), 0x/0o/0b, "Infinity"; "" is 0; anything else NaN.</summary>
    static double JsNumber(string text)
    {
        string s = text.Trim();
        if (s.Length == 0) return 0;
        if (s.Length > 2 && s[0] == '0' && (s[1] | 0x20) is 'x' or 'o' or 'b')
        {
            int radix = (s[1] | 0x20) switch { 'x' => 16, 'o' => 8, _ => 2 };
            double value = 0;
            foreach (char ch in s[2..])
            {
                int digit = char.IsAsciiDigit(ch) ? ch - '0' : char.IsAsciiLetter(ch) ? (ch | 0x20) - 'a' + 10 : 99;
                if (digit >= radix) return double.NaN;
                value = value * radix + digit;
            }
            return value;
        }
        if (s is "Infinity" or "+Infinity") return double.PositiveInfinity;
        if (s == "-Infinity") return double.NegativeInfinity;
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^[+-]?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?$")) return double.NaN;
        return double.Parse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>JavaScript's <c>"text" == x</c> of a field (a number compares as a number, true as 1).</summary>
    static bool Loose(JsonElement e, string name, string text)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() == text,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => Num(e, name) == JsNumber(text),
            _ => false,
        };
    }

    async Task<T> OneAtATimeAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    // ---------- login ----------

    /// <summary>Logs in as the page does: with method 34, user name, password (sent as SM3) and the 6-digit code of the phone
    /// app, which <paramref name="code"/> gives only when the page would ask for it (after the portal was asked to expect it);
    /// or, where the tenant offers it, with method 2, user name and password alone: when <paramref name="code"/> gives ""
    /// (left empty), or when the tenant offers no code at all. <paramref name="code"/> giving null is a cancel.
    /// <para>Without a tenant (""), the portal whose login page has none (<see cref="SignInWithoutTenantAsync"/>); it asks
    /// for no code.</para></summary>
    public Task LoginAsync(string tenant, string user, string password, Func<CancellationToken, Task<string?>> code, CancellationToken ct) =>
        OneAtATimeAsync(async () =>
        {
            if (tenant.Length == 0) await SignInWithoutTenantAsync(user, password, ct);
            else await SignInAsync(tenant, user, password, code, ct);
            return true;
        }, ct);

    /// <summary>The hidden <c>r</c> of the login page.</summary>
    static string PageRandom(string page) =>
        Regex.Match(page, @"id=[""']r[""'][^>]{0,400}value=[""'](\d{1,10})[""']|value=[""'](\d{1,10})[""'][^>]{0,400}id=[""']r[""']") is { Success: true } m ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : "";

    /// <summary>The page's <c>setsctime()</c>: the time, its random number and where it is. The tenant portal's page encodes
    /// its address as plain base64, the tenantless one's with its encode64 (the recorded lengths say so). Its <c>$.ajax</c>
    /// uses <c>dataType: "text"</c> and may receive an empty body.</summary>
    async Task AbcAsync(string r, CancellationToken ct)
    {
        string ms = time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        string where = tenantless ? FortCrypto.Encode64(context.ToString()) : Convert.ToBase64String(Encoding.UTF8.GetBytes(context.ToString()));
        string text = await PostForTextAsync("login/abc", Form(("abc", ms.Substring(2, 8)), ("r", r), ("haref", where)), ct, signed: false);
        string trimmed = text.TrimStart('\uFEFF').Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
                Remember(document.RootElement);
            }
            catch (JsonException) { }
        }
    }

    async Task SignInAsync(string tenant, string user, string password, Func<CancellationToken, Task<string?>> code, CancellationToken ct)
    {
        if (signedIn) throw new FortPortalException("已经登录");
        if (tenant.Length == 0) throw new FortPortalException("没有填租户名称");
        if (user.Length == 0 || password.Length == 0) throw new FortPortalException("没有账号或密码");
        Plain(user, "用户名");
        Plain(tenant, "租户名称");
        tenantless = false;
        refererPath = "login";
        string page = await GetPageAsync("login", ct);
        string r = PageRandom(page);
        // What the page sends when it opens (login/abc is not signed).
        await AbcAsync(r, ct);

        var t = await PostAsync("login/login_tenant", Form(("fortTenantName", tenant)), ct);
        if (Text(t, "checkTenantName") != "1") throw new FortPortalException("租户名称不对（堡垒机网页这样说）");
        string tenantName = Text(t, "fortTenantName"), tenantId = Text(t, "fortTenantId"), tenantReal = Text(t, "fortTenantIdReal");

        var auth = await PostAsync("login/get_auth", Form(("fortTenantId", tenantReal)), ct);
        var methods = auth.ValueKind == JsonValueKind.Object && auth.TryGetProperty("contentsAuths", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.GetRawText()).ToList() : [];
        // "值-名称"; none listed, the page offers "2-用户名+密码(默认方式)" alone.
        var offered = methods.Count == 0 ? [PasswordMethod] : methods.Select(x => x.Split('-', 2)[0]).ToHashSet(StringComparer.Ordinal);
        bool withPassword = offered.Contains(PasswordMethod), withCode = offered.Contains(LoginMethod);
        if (!withPassword && !withCode)
            throw new FortPortalException("这个租户不提供“用户名+密码”或“用户名+密码+手机APP动态口令”登录；可用的是：" + Short(string.Join("、", methods.Select(x => x.Contains('-') ? x[(x.IndexOf('-') + 1)..] : x))));
        string answer = "";
        if (withCode)
        {
            await PostAsync("login/get_code", Form(("code", LoginMethod), ("fortTenantId", tenantReal)), ct);
            // Asked only now, as on the page: a code typed before the certificate was confirmed would have run out.
            answer = (await code(ct) ?? throw new FortPortalException("没有输入动态口令，没有登录")).Trim();
            if (answer.Length == 0 && !withPassword) throw new FortPortalException("这个租户要求手机APP动态口令，没有输入，没有登录");
            if (answer.Length > 0 && (answer.Length != 6 || !answer.All(char.IsAsciiDigit))) throw new FortPortalException("动态口令应是 6 位数字");
        }
        string method = answer.Length > 0 ? LoginMethod : PasswordMethod;
        // As the page does when the password alone is chosen: the portal is told of that method too.
        if (method == PasswordMethod) await PostAsync("login/get_code", Form(("code", PasswordMethod), ("fortTenantId", tenantReal)), ct);

        string random = (Random.Shared.NextDouble() * 100).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        // The fields of the page's makeQuery() for the method, then the tenant's.
        (string, string)[] fields = method == LoginMethod
            ? [("loginRandom", random), ("loginMethod", method), ("username", user), ("pwd", FortCrypto.Sm3Hex(password)), ("cellPhonePwd", FortCrypto.Encode64(answer)), ("fortTenantName", tenantName), ("fortTenantId", tenantId), ("fortTenantIdReal", tenantReal)]
            : [("loginRandom", random), ("loginMethod", method), ("username", user), ("pwd", FortCrypto.Sm3Hex(password)), ("fortTenantName", tenantName), ("fortTenantId", tenantId), ("fortTenantIdReal", tenantReal)];
        // Once sent, the login is waited for (within the 30 s of every call) even when the window closes meanwhile: a login
        // the portal let in must be known, so that it can be left again.
        var login = await PostAsync("login/do_login", Raw(fields), CancellationToken.None);
        if (Errors(login) is { Length: > 0 } refused) throw new FortPortalException("登录失败：" + refused);
        if (Text(login, "success") != "success") throw new FortPortalException("登录失败（堡垒机网页没有说明原因）");
        signedIn = true;
        // From here on the portal has a login: whatever ends this (a refusal, a failure, the window closing) leaves it again.
        try { ct.ThrowIfCancellationRequested(); await AfterLoginAsync(login, ct); }
        catch { await LeaveAsync(); throw; }
    }

    async Task AfterLoginAsync(JsonElement login, CancellationToken ct)
    {
        // What the page does with the answer, in its order; where it stops, Studio stops too.
        bool admin = Text(login, "isAdmin") == "1";
        string? stop = (Present(login, "fortInitializePassword") || Text(login, "fortPeriod") == "1") && !admin ? "堡垒机要求先修改密码（首次登录），请在网页上登录一次改好"
            : Text(login, "fortPeriod") == "2" && !admin ? "堡垒机要求先修改密码（密码超过有效期），请在网页上登录一次改好"
            : Text(login, "fortAdmin") == "1" && !admin ? "堡垒机要求先修改密码（初始化用户），请在网页上登录一次改好"
            : Present(login, "fortAdminIp") ? "堡垒机没有让这次登录继续：" + (Short(Text(login, "fortAdminIp")) is { Length: > 0 } said ? said : "（没有说明）")
            : Text(login, "changePasswordStrategy") == "1" && !admin ? "堡垒机要求先修改密码（不符合当前密码策略），请在网页上登录一次改好"
            : null;
        if (stop != null) throw new FortPortalException(stop);

        // The page hands its answer to isWarn; "msg"/"delMsg" opens "用户会话信息" there instead of going on.
        var warn = await PostAsync("login/isWarn", login.GetRawText(), ct);
        if (Text(warn, "isWarn") is "msg" or "delMsg")
            throw new FortPortalException("堡垒机要先处理这个账号的其他登录会话（网页上会弹出“用户会话信息”），本程序不代为处理。请在浏览器里登录一次处理后再试");
        await PostAsync("login/setReload2", "", ct);
        await EnterAsync(ct);
    }

    /// <summary>Where the page goes once logged in: the portal's frame, its "运维" page (the address its sessions are opened
    /// from, <c>fort_ip</c>) and the port of its SSH service.</summary>
    async Task EnterAsync(CancellationToken ct)
    {
        await GetPageAsync("", ct);
        refererPath = "";
        string sso = await GetPageAsync("operation/sso/sso?checkInit=1", ct, signed: true);
        refererPath = "operation/sso/sso";
        fortIp = Regex.Match(sso, @"fort_ip\s*=\s*[""']([0-9A-Za-z.:\[\]_-]{1,255})[""']") is { Success: true } ip ? ip.Groups[1].Value : Host;
        var port = await PostAsync("sso/get_sshd_port", "", ct);
        sshPort = int.TryParse(Text(port, "sshd_port"), out int p) && p is > 0 and < 65536 ? p : 0;
        if (sshPort == 0) throw new FortPortalException("堡垒机网页没有给出 SSH 端口");
        // The page keeps its 12025 unless the answer has one ("" and null are none).
        rdpPort = Text(port, "rdp_port") is not { Length: > 0 } rdp ? 12025 : Regex.IsMatch(rdp, @"^\d{1,5}$") && int.Parse(rdp, System.Globalization.CultureInfo.InvariantCulture) is > 0 and < 65536 and var r ? r : 0;
    }

    /// <summary>Whether the tenantless portal's <c>fortAuthenticationCode</c> allows user name + SM3 password (<c>flag=2</c>):
    /// plain password (<c>2-</c> / <c>2</c>), or optional USB Key (<c>128</c>) paired with password (<c>2</c>) when USB Key is
    /// not forced (<paramref name="mode2Code"/> != <c>"4"</c>) and no mandatory third factor follows.</summary>
    internal static bool IsPasswordAuthentication(string how, string mode2Code = "") =>
        how is PasswordAuthentication or PasswordMethod
        || (mode2Code != "4" && how is "128-2-" or "128-2" or "2-128-" or "2-128");

    /// <summary>Logs in as that portal's page (<c>login.js</c>) does: it asks the portal how the user logs in
    /// (<c>login/getUserCode</c>) and, for "用户名+密码" (<see cref="PasswordAuthentication"/>, the only one recorded), sends
    /// the user name and SM3 of the password. Any other way (a second step, a USB key) is said and not attempted.</summary>
    async Task SignInWithoutTenantAsync(string user, string password, CancellationToken ct)
    {
        if (signedIn) throw new FortPortalException("已经登录");
        if (user.Length == 0 || password.Length == 0) throw new FortPortalException("没有账号或密码");
        Plain(user, "用户名");
        tenantless = true;
        refererPath = "login";
        string page = await GetPageAsync("login", ct);
        string r = PageRandom(page);
        // What the page does as it opens: a cluster that is on sends it to another address.
        // The page has no error handler there: a failed answer is passed over.
        JsonElement cluster = default;
        try { cluster = await PostAsync("login/equipment/cluster_start_and_mode", "", ct); }
        catch (FortPortalException) { }
        if (Num(cluster, "start") == 1 && Num(cluster, "mode") == 1 && Text(cluster, "hostname") is not ("fort1" or "fort2"))
            throw new FortPortalException("这个堡垒机是集群部署，登录页会转到集群的另一个地址；本程序还没有适配这种登录，请在浏览器里登录");
        await AbcAsync(r, ct);

        // What the page asks when the user name is filled in.
        JsonElement known;
        try { known = await PostAsync("login/getUserCode", Form(("username", user)), ct); }
        catch (FortPortalException e) when (e.Status == 404 || e.SignedOut)
        {
            throw new FortPortalException("这个堡垒机网页不按用户名查认证方式（没有 login/getUserCode），应是登录页有“租户名称”的那一种：请在账户里填写租户", e);
        }
        if (Text(known, "SVSInit") == "fail") throw new FortPortalException("堡垒机说认证服务器初始化失败，没有登录");
        var fortUser = known.ValueKind == JsonValueKind.Object && known.TryGetProperty("fortUser", out var u) ? u : default;
        string how = Text(fortUser, "fortAuthenticationCode"), mode2 = Text(known, "mode2Code");
        if (how.Length == 0) throw new FortPortalException("堡垒机网页没有给出这个账号的认证方式，没有登录。用户名对吗？登录页有“租户名称”的堡垒机要在账户里填写租户");
        if (how.Split('-').Contains("128", StringComparer.Ordinal) && mode2 == "4") throw new FortPortalException("这个账号要用 USB Key 证书登录，本程序不支持");
        if (!IsPasswordAuthentication(how, mode2)) throw new FortPortalException("这个账号在堡垒机上的认证方式（代码 " + Short(how) + "）还没有适配；已适配的是“用户名+密码”");

        // The page's save(): setsctime() again, then the fields of its getLoginData() for "2-".
        await AbcAsync(r, ct);
        string random = (Random.Shared.NextDouble() * 100).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        string form = Raw(("loginRandom", random), ("username", user), ("pwd", FortCrypto.Sm3Hex(password)), ("flag", "2"), ("codeInclude", ""));
        // The page sends nothing that has "false" in it.
        if (form.Contains("false", StringComparison.Ordinal)) throw new FortPortalException("用户名里有“false”，堡垒机网页不会提交这样的登录");
        var login = await PostAsync("login/do_login", form, CancellationToken.None);
        if (Text(login, "success") != "success") throw new FortPortalException("登录失败（堡垒机网页没有说明原因）");
        if (!(login.ValueKind == JsonValueKind.Object && login.TryGetProperty("errorList", out var errors) && errors.ValueKind == JsonValueKind.Array))
        {
            // The page stops there with a script error; the portal may have let the login in all the same.
            signedIn = true;
            await LeaveAsync();
            throw new FortPortalException("登录没有完成（堡垒机网页的回答里没有 errorList）");
        }
        if (errors.GetArrayLength() > 0)
        {
            // As the page does (outside Firefox) before it shows the refusal.
            try { await PostAsync("login/setSeesionPwd", "", ct); }
            catch (FortPortalException) { }
            throw new FortPortalException("登录失败：" + (Short(Text(errors[0], "error")) is { Length: > 0 } said ? said : "（堡垒机网页没有说明原因）"));
        }
        signedIn = true;
        // From here on the portal has a login (or the half of one that waits for a second step): it is left again whenever
        // Studio does not go on.
        try { ct.ThrowIfCancellationRequested(); await AfterTenantlessLoginAsync(login, form, user, password, ct); }
        catch { await LeaveAsync(); throw; }
    }

    async Task AfterTenantlessLoginAsync(JsonElement login, string form, string user, string password, CancellationToken ct)
    {
        // What the page's save() does with the answer, in its order.
        if (Loose(login, "codeInclude1", "2"))
        {
            if (PasswordPolicyStop(login, user, password) is { } stop) throw new FortPortalException(stop);
            if (IsWeak(password, await WeakPasswordsAsync(ct))) throw new FortPortalException("堡垒机要求先修改密码（密码过于简单），请在网页上登录一次改好");
        }
        else if (Present(login, "codeInclude") && (Text(login, "codeInclude") is { Length: > 0 } || login.GetProperty("codeInclude").ValueKind is JsonValueKind.Object or JsonValueKind.Array))
        {
            string step = Text(login, "codeInclude");
            string what = step switch { "64" => "短信验证码", "32" => "扫码登录", "4" => "数字证书", "256" => "指纹", _ => "二步验证码" };
            throw new FortPortalException($"堡垒机要求第二步验证（{what}），本程序还没有适配；请在浏览器里登录");
        }
        // The page hands the login's own fields to isWarn; "msg"/"delMsg" opens "用户会话信息" there instead of going on.
        var warn = await PostAsync("login/isWarn", form, ct);
        if (Text(warn, "isWarn") is "msg" or "delMsg")
            throw new FortPortalException("堡垒机要先处理这个账号的其他登录会话（网页上会弹出“用户会话信息”），本程序不代为处理。请在浏览器里登录一次处理后再试");
        await PostAsync("login/setReload2", "", ct);
        await EnterAsync(ct);
    }

    const string ChangePassword = "堡垒机要求先修改密码（{0}），请在网页上登录一次改好";

    /// <summary>The checks of the page's <c>openEditPWD()</c> (when the answer has <c>codeInclude1</c> "2"), in its order, with
    /// JavaScript's comparisons: where the page asks for a new password or stops, what it says; null where it goes on (to its
    /// last check, the list of passwords that are too simple, <see cref="IsWeak"/>).</summary>
    internal static string? PasswordPolicyStop(JsonElement login, string user, string password)
    {
        static string Change(string why) => string.Format(System.Globalization.CultureInfo.InvariantCulture, ChangePassword, why);
        // What the page reads before it decides anything: without these it stops with a script error.
        if (!(login.ValueKind == JsonValueKind.Object && login.TryGetProperty("fortPasswordStrategy", out var policy) && policy.ValueKind == JsonValueKind.Object))
            return "堡垒机网页的回答里没有密码策略，网页在这里会停下；没有登录";
        bool forbidden = false;
        if (login.TryGetProperty("fortForbiddenCharacter", out var banned) && banned.ValueKind == JsonValueKind.String && (banned.GetString() ?? "").Length > 0)
            return "堡垒机网页的回答里禁用字符不完整，网页在这里会停下；没有登录";
        if (banned.ValueKind == JsonValueKind.Array)
            foreach (var item in banned.EnumerateArray())
            {
                if (!(item.ValueKind == JsonValueKind.Object && item.TryGetProperty("fortForbiddenCharacterValue", out var value) && value.ValueKind == JsonValueKind.String))
                    return "堡垒机网页的回答里禁用字符不完整，网页在这里会停下；没有登录";
                if (password.Contains((value.GetString() ?? "").Trim(), StringComparison.Ordinal)) forbidden = true;
            }
        int length = password.Length, upper = password.Count(char.IsAsciiLetterUpper), lower = password.Count(char.IsAsciiLetterLower),
            digits = password.Count(char.IsAsciiDigit), special = password.Count(c => !char.IsAsciiLetterOrDigit(c)), run = LongestRun(password);

        if (Present(login, "fortInitializePassword") || Loose(login, "fortPeriod", "1")) return Change("首次登录");
        if (Loose(login, "fortPeriod", "2")) return Change("密码超过有效期");
        if (Loose(login, "fortAdmin", "1")) return Change("初始化用户");
        if (login.TryGetProperty("fortAdminIp", out var refusal))
            return "堡垒机没有让这次登录继续：" + (Short(refusal.ValueKind == JsonValueKind.String ? refusal.GetString() ?? "" : "") is { Length: > 0 } said ? said : "（没有说明）");
        if (length < Num(policy, "fortPasswordLengthMin") || Num(policy, "fortPasswordLengthMax") < length) return Change("密码长度不符合当前密码策略");
        if (upper < Num(policy, "fortCapitalLetterLength")) return Change("密码大写字母长度不符合当前密码策略");
        if (lower > 0 && lower < Num(policy, "fortLowercaseLetterLength")) return Change("密码小写字母长度不符合当前密码策略");
        if (digits < Num(policy, "fortDigitalLength")) return Change("密码数字长度不符合当前密码策略");
        if (forbidden) return Change("密码含有禁用关键字不符合当前密码策略");
        if (special < Num(policy, "fortSpecialCharactersLength")) return Change("密码特殊符号长度不符合当前密码策略");
        // consecutiveNum < longest && 0 != consecutiveNum: null counts as 0 in the first and as not 0 in the second.
        double consecutive = Num(policy, "fortConsecutiveNum");
        bool notZero = !(policy.TryGetProperty("fortConsecutiveNum", out var c) && c.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) || consecutive != 0;
        if (consecutive < run && notZero) return Change("同一字符连续出现的次数不符合当前密码策略");
        string pl = password.ToLowerInvariant(), ul = user.ToLowerInvariant();
        if (pl == ul || pl.Contains(ul, StringComparison.Ordinal)) return Change("密码与账号相同或包含账号不符合当前密码策略");
        if (pl.Contains("sangfor", StringComparison.Ordinal) || pl.Contains("sinfor", StringComparison.Ordinal) || pl.Contains("dlrecover", StringComparison.Ordinal))
            return Change("密码中不允许包含sangfor、sinfor、dlrecover");
        return null;
    }

    /// <summary>The page's getStrNum(): the longest run of one ASCII word character.</summary>
    static int LongestRun(string text)
    {
        int best = 0, current = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            bool word = char.IsAsciiLetterOrDigit(ch) || ch == '_';
            current = word && i > 0 && text[i - 1] == ch ? current + 1 : word ? 1 : 0;
            best = Math.Max(best, current);
        }
        return best;
    }

    /// <summary>The page's getPassword(): the password, rewritten as its list is (";:;" for "@", ";ooo;" for any character
    /// and "com"), is one of the list.</summary>
    internal static bool IsWeak(string password, IReadOnlySet<string> list)
    {
        string t = password.Replace(";:;", "aaaaa", StringComparison.Ordinal).Replace(";ooo;", "abcde", StringComparison.Ordinal).Replace("@", ";:;", StringComparison.Ordinal);
        t = Regex.Replace(t, "[^\n\r\u2028\u2029]com", ";ooo;", RegexOptions.CultureInvariant);
        // The page's Map keeps its entries in a plain object, which has these of its own.
        return list.Contains(t) || ObjectsOwn.Contains(t);
    }

    static readonly HashSet<string> ObjectsOwn = new(["constructor", "__proto__", "hasOwnProperty", "isPrototypeOf", "propertyIsEnumerable", "toLocaleString", "toString", "valueOf",
        "__defineGetter__", "__defineSetter__", "__lookupGetter__", "__lookupSetter__"], StringComparer.Ordinal);

    static readonly Regex Listed = new(@"\.put\(""((?:[^""\\]|\\.){0,200})"",\s*""""\)", RegexOptions.CultureInvariant);

    /// <summary>The list of passwords that are too simple, as the login page loads it (<c>trust/js/common/mapUtil.js</c>,
    /// its getPassword()).</summary>
    async Task<IReadOnlySet<string>> WeakPasswordsAsync(CancellationToken ct)
    {
        const string Unread = "没能读出堡垒机网页的弱密码表（trust/js/common/mapUtil.js），网页登录时用它检查密码；没有登录";
        string script;
        try { script = await GetPageAsync("trust/js/common/mapUtil.js", ct); }
        catch (FortPortalException e) when (!e.SignedOut) { throw new FortPortalException(Unread, e); }
        var list = WeakList(script);
        return list.Count > 0 ? list : throw new FortPortalException(Unread);
    }

    /// <summary>The entries of getPassword() in the script (nothing of any other function); empty when there is none.</summary>
    internal static IReadOnlySet<string> WeakList(string script)
    {
        var list = new HashSet<string>(StringComparer.Ordinal);
        int start = script.IndexOf("function getPassword(", StringComparison.Ordinal);
        if (start < 0) return list;
        int end = script.IndexOf("function ", start + 20, StringComparison.Ordinal);
        foreach (Match m in Listed.Matches(script[start..(end < 0 ? script.Length : end)]))
            if (Unescape(m.Groups[1].Value) is { } entry) list.Add(entry);
        return list;
    }

    /// <summary>A JavaScript string literal's text; null for an escape it does not know.</summary>
    static string? Unescape(string literal)
    {
        if (!literal.Contains('\\')) return literal;
        var text = new StringBuilder(literal.Length);
        for (int i = 0; i < literal.Length; i++)
        {
            if (literal[i] != '\\') { text.Append(literal[i]); continue; }
            if (++i >= literal.Length) return null;
            char e = literal[i];
            if (e is 'u' or 'x')
            {
                int digits = e == 'u' ? 4 : 2;
                if (i + digits >= literal.Length || !int.TryParse(literal.AsSpan(i + 1, digits), System.Globalization.NumberStyles.HexNumber, null, out int code)) return null;
                text.Append((char)code); i += digits; continue;
            }
            text.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'b' => '\b', 'f' => '\f', 'v' => '\v', '0' => '\0', _ => e });
        }
        return text.ToString();
    }

    /// <summary>The page's logout, best effort, for a login Studio does not go on with.</summary>
    async Task LeaveAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await PostAsync("login/do_logout", "", limit.Token); }
        catch (Exception e) when (e is FortPortalException or OperationCanceledException or FortCertificateException or ObjectDisposedException or HttpRequestException) { }
        signedIn = false;
        refererPath = "login";
        sshPort = 0;
        rdpPort = 0;
    }

    // ---------- resources ----------

    public Task<FortPage> ListAsync(string query, int page, int size, CancellationToken ct) => OneAtATimeAsync(() => FindAsync(query, page, size, ct), ct);

    async Task<FortPage> FindAsync(string query, int page, int size, CancellationToken ct)
    {
        if (sshPort == 0) throw new FortPortalException("还没有登录堡垒机");
        var tree = await PostAsync("sso/list_department_tree", "", ct);
        var ids = tree.ValueKind == JsonValueKind.Object && tree.TryGetProperty("fortTree", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            ? nodes.EnumerateArray().Select(n => Text(n, "id")).Where(id => id.Length > 0).ToList() : [];
        string path = "sso/list_sso?" + Form(("fortSsoQuery.fortResourceNameOrIp", query.Trim()), ("fortSsoQuery.fortResourceType", "-1"),
            ("fortSsoQuery.fortDepartmentsize", Math.Max(1, ids.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("fortSsoQuery.fortDepartmentIds", string.Join(",", ids)), ("isQuickQuery", query.Trim().Length > 0 ? "1" : "0"))
            // The tenantless portal's page adds its page size at the end.
            + (tenantless ? "&page_size=" + size.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
        var listed = await PostAsync(path, Form(("pagination.pageIndex", page.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("pagination.pageSize", size.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("example.orderByClause", "fort_resource_name asc")), ct);
        if (Errors(listed) is { Length: > 0 } refused) throw new FortPortalException("读取资产失败：" + refused);
        if (!(listed.ValueKind == JsonValueKind.Object && listed.TryGetProperty("pagination", out var pagination) && pagination.ValueKind == JsonValueKind.Object))
            throw new FortPortalException("堡垒机网页没有返回资产列表");
        var assets = new List<FortAsset>();
        if (pagination.TryGetProperty("list", out var rows) && rows.ValueKind == JsonValueKind.Array)
            foreach (var row in rows.EnumerateArray().Take(500))
            {
                string typeId = Text(row, "fortResourceTypeId");
                bool desktop = tenantless && IsWindowsResource(typeId, Text(row, "fortResourceTypeCode"));
                assets.Add(new FortAsset(Text(row, "fortResourceId"), Short(Text(row, "fortResourceName")), Short(Text(row, "fortResourceIp")), typeId, Short(Text(row, "fortResourceTypeName")), Accounts(Text(row, "fortAccounts"), tenantless),
                    CanSsh: !desktop, CanSftp: !desktop, CanDesktop: desktop, CanVnc: tenantless && !desktop));
            }
        int total = int.TryParse(Text(pagination, "recondSum"), out int n) ? n : assets.Count;
        int pages = int.TryParse(Text(pagination, "pageSum"), out int s) ? s : 1;
        return new FortPage(assets, total, Math.Max(1, pages));
    }

    /// <summary>The accounts of a resource as its page reads <c>fortAccounts</c>: <c>id:name|id:name</c> on the portal with
    /// a tenant; <c>id|:|name|;|id|:|name</c> on the tenantless one (its <c>sso-list.js</c> splits at "|;|" and "|:|"; read
    /// the old way, every account had an empty id and name, and the portal opened nothing: "协议代理异常", 2026-12-01).
    /// An entry without an id is left out.</summary>
    internal static IReadOnlyList<FortAccount> Accounts(string text, bool tenantless) => tenantless
        ? text.Split("|;|").Select(a => a.Split("|:|")).Where(a => a.Length >= 2 && a[0].Length > 0).Select(a => new FortAccount(a[0], a[1], a[1] == "$user")).ToList()
        : text.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(a => a.Split(':', 2)).Where(a => a.Length == 2).Select(a => new FortAccount(a[0], a[1], a[1] == "$user")).ToList();

    // ---------- sessions ----------

    static readonly Regex SidShape = new(@"^(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$", RegexOptions.CultureInvariant);

    /// <summary>A one-time sid for SSH (<paramref name="files"/> false) or SFTP of <paramref name="asset"/> as
    /// <paramref name="account"/>. As the page does: a <c>$user</c> account asks for the target's account and password; any
    /// other one is first checked with <c>sso/is_no_pass</c>, and where the portal keeps no password for it, its password is
    /// asked (<paramref name="ask"/> with the account's own name). <paramref name="ask"/> returning null opens nothing.
    /// <para>The tenantless portal's page sends the target's account as it sends the password (encode64, encoded twice), a
    /// preset account's name with its first "/" as a backslash, and the portal's <c>vip</c>, which it asks for first
    /// (<c>equipment/get_super_ip</c>): "127.0.0.1" means the portal's own address, anything else is where the session is
    /// opened.</para></summary>
    public Task<FortTicket> OpenAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync(() => TicketAsync(asset, account, files, ask, ct), ct);

    async Task<FortTicket> TicketAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct)
    {
        if (sshPort == 0) throw new FortPortalException("还没有登录堡垒机");
        if (account.Id.Length == 0) throw new FortPortalException("堡垒机没有给出这个账号的编号，无法打开会话");
        var tools = await PostAsync("sso/get_operator_client_by_resource", Raw(("fortSsoClientToolQuery.fortResoureceId", asset.Id), ("fortSsoClientToolQuery.fortResourceTypeId", asset.TypeId), ("fortSsoClientToolQuery.fortAccountId", account.Id)), ct);
        var client = tools.ValueKind == JsonValueKind.Object && tools.TryGetProperty("client", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0 ? c[0] : default;
        string clients = Text(client, "fortProtocolClient"), protocols = Text(client, "fortOperationsProtocol");
        string protocol = files ? SftpProtocol : SshProtocol, tool = files ? XftpClient : XshellClient;
        if (protocols.Length > 0 && !protocols.Split('|').Any(x => x.Split(':') is [_, var id, ..] && id == protocol))
            throw new FortPortalException(files ? "这台资产没有开放 SFTP" : "这台资产没有开放 SSH");
        if (clients.Length > 0 && !clients.Split('|').Any(x => x.Split(':')[0] == tool))
            throw new FortPortalException(files ? "堡垒机没有为这台资产配置 Xftp 客户端" : "堡垒机没有为这台资产配置 Xshell 客户端");

        // The page's getSsoCmdData/getSsoFtpData with what its question returned, or with nothing: then it sends the
        // literal "undefined" for both (func[0] of an empty string), and so does Studio.
        string targetUser = "undefined", pw = "undefined";
        bool asksUser = account.AsksForCredentials || account.Name == "$user";
        bool asks = asksUser;
        if (!asks)
        {
            var noPass = await PostAsync("sso/is_no_pass", Form(("fortIp", fortIp), ("accountId", account.Id)), ct);
            asks = Truthy(noPass, "isNoPass");
        }
        if (asks)
        {
            var typed = await ask(account, !asksUser, ct);
            if (typed == null) throw new FortPortalException("没有打开（没有填写目标主机的账号和密码）");
            if (typed.Password.Length == 0) throw new FortPortalException("密码不能为空");
            targetUser = asksUser ? typed.User : account.Name;
            if (targetUser.Length == 0) throw new FortPortalException("没有填写目标主机的账号");
            if (tenantless)
            {
                if (!asksUser && targetUser.IndexOf('/') is var slash and >= 0) targetUser = targetUser[..slash] + "\\" + targetUser[(slash + 1)..];
                targetUser = Uri.EscapeDataString(Uri.EscapeDataString(FortCrypto.Encode64(targetUser)));
            }
            else Plain(targetUser, "目标主机的账号");
            pw = Uri.EscapeDataString(Uri.EscapeDataString(FortCrypto.Encode64(typed.Password)));
        }
        string body, host = Host;
        if (tenantless)
        {
            (string vip, host) = await VipAsync(ct);
            body = files
                ? Raw(("fortSsoVoQuery.fortResoureceId", asset.Id), ("fortSsoVoQuery.fortAccountId", account.Id), ("fortSsoVoQuery.fortOperationsProtocolId", protocol), ("fortSsoVoQuery.fortIp", fortIp), ("selectResourceIp", asset.Ip), ("fortSsoVoQuery.fortClientToolId", tool), ("ssoPwd", pw), ("ssoAccount", targetUser), ("vip", vip))
                : Raw(("fortSsoVoQuery.fortResoureceId", asset.Id), ("fortSsoVoQuery.fortAccountId", account.Id), ("fortSsoVoQuery.fortIp", fortIp), ("fortSsoVoQuery.fortOperationsProtocolId", protocol), ("selectResourceIp", asset.Ip), ("fortSsoVoQuery.clientId", tool), ("ssoPwd", pw), ("ssoAccount", targetUser), ("vip", vip));
        }
        else body = files
            ? Raw(("fortSsoVoQuery.fortResoureceId", asset.Id), ("fortSsoVoQuery.fortAccountId", account.Id), ("fortSsoVoQuery.fortOperationsProtocolId", protocol), ("fortSsoVoQuery.fortIp", fortIp), ("selectResourceIp", asset.Ip), ("fortSsoVoQuery.fortClientToolId", tool), ("ssoAccount", targetUser), ("ssoPwd", pw))
            : Raw(("fortSsoVoQuery.fortResoureceId", asset.Id), ("fortSsoVoQuery.fortAccountId", account.Id), ("fortSsoVoQuery.fortIp", fortIp), ("fortSsoVoQuery.fortOperationsProtocolId", protocol), ("selectResourceIp", asset.Ip), ("fortSsoVoQuery.clientId", tool), ("ssoAccount", targetUser), ("ssoPwd", pw));
        var answer = await PostAsync(files ? "sso/get_sso_ftp" : "sso/get_sso_cmd", body, ct);
        if (Errors(answer) is { Length: > 0 } refused) throw new FortPortalException("堡垒机没有给出会话：" + refused);
        // That page stops at any errorMessage, also an empty one.
        if (tenantless && Present(answer, "errorMessage")) throw new FortPortalException("堡垒机没有给出会话（没有说明原因）");
        if (!(answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("fortSsoVoQuery", out var vo)) || vo.ValueKind != JsonValueKind.Object) throw new FortPortalException("堡垒机没有给出会话（协议代理异常）");
        string sid = Text(vo, "sid");
        if (!SidShape.IsMatch(sid)) throw new FortPortalException("堡垒机给出的会话编号不是预期的格式，没有打开");
        // The tenant portal's page sends its rotating action token with it; the tenantless one's only keeps what comes back.
        var registered = await PostAsync("process/set_double_approval_sid", Form(("sid", sid), ("fortAccountId", Text(vo, "fortAccountId") is { Length: > 0 } a ? a : account.Id)), ct, action: tenantless ? null : actionToken);
        if (Errors(registered) is { Length: > 0 } notRegistered) throw new FortPortalException("堡垒机没有登记这次会话：" + notRegistered);
        return new FortTicket(sid, host, sshPort, asset.Ip.Length > 0 ? asset.Ip : asset.Name);
    }

    /// <summary>The page's <c>getVip()</c> before every session of the tenantless portal (<c>equipment/get_super_ip</c>):
    /// "127.0.0.1" means the portal's own address, an IP address is where the session is opened, anything else is refused.</summary>
    async Task<(string Vip, string Host)> VipAsync(CancellationToken ct)
    {
        string vip = (await PostForTextAsync("equipment/get_super_ip", "", ct)).TrimStart('\uFEFF').Trim();
        if (vip.Contains("<html", StringComparison.OrdinalIgnoreCase)) throw new FortPortalException("堡垒机要求重新登录（返回了网页而不是数据）", signedOut: true);
        if (vip == "127.0.0.1") return (vip, Host);
        // Digits, dots and colons only: IPAddress.TryParse also takes an IPv6 scope, which may be any text.
        if (!(IPAddress.TryParse(vip, out var address) && (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? vip.Contains(':') && vip.All(ch => char.IsAsciiHexDigit(ch) || ch is ':' or '.')
                : Regex.IsMatch(vip, @"^\d{1,3}(?:\.\d{1,3}){3}$"))))
            throw new FortPortalException("堡垒机给出的会话地址（vip）不是 IP 地址，没有打开");
        return (vip, vip);
    }

    // ---------- remote desktops (the tenantless portal, recorded 2026-12-01) ----------

    /// <summary>The names <c>ssoHandler</c> asks the target's account and password for, as its <c>$user</c>.</summary>
    static readonly string[] TypedAccounts = ["$user", "$user(local)", "$anonymous"];

    static readonly Regex TargetShape = new(@"^[0-9A-Za-z.:\[\]_-]{1,255}$", RegexOptions.CultureInvariant);

    /// <summary>A one-time sid for the remote desktop of <paramref name="asset"/> as <paramref name="account"/>, as the
    /// tenantless portal's page gets one when its "rdp" client is clicked (<c>sso-list.js</c>: <c>ssoHandler</c> with the
    /// client's id, 1000000000007, as the protocol too; recorded 2026-12-01 and checked against the script). In its order:
    /// <c>get_rdp_version</c> (the page asks it as it opens; "0" is an older way that first asks for access controls, not
    /// done), the machine's clients, its RDP settings (<c>resource/select_resource</c>, <c>resource/get_saved_rdp</c>), the
    /// account: <c>$user</c>, <c>$user(local)</c> and <c>$anonymous</c> ask the target's account and password; any other is
    /// checked with <c>sso/is_no_pass</c>, and where that is 1 its password is asked (the name filled in as the page fills
    /// it, <see cref="PageFill"/>); then the vip and <c>sso/get_sso_graphic</c>, with the fields of the page's
    /// <c>getSsoVncData</c> after a question (what the recording shows) or of its <c>getSsoGraphicData</c> without one
    /// (only in the script), and the sid is registered. <paramref name="screen"/> is the screen's size as the page's
    /// <c>window.screen</c> gives it ("1920*1080"). The portal with a tenant is not done: no recording of it.</summary>
    public Task<FortDesktop> OpenDesktopAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync(() => DesktopAsync(asset, account, screen, ask, ct), ct);

    async Task<FortDesktop> DesktopAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct)
    {
        if (sshPort == 0) throw new FortPortalException("还没有登录堡垒机");
        if (!tenantless) throw new FortPortalException("填了租户的这一版堡垒机门户还没有适配远程桌面（还没有它打开远程桌面的录制）");
        if (account.Id.Length == 0) throw new FortPortalException("堡垒机没有给出这个账号的编号，无法打开会话");
        if (rdpPort == 0) throw new FortPortalException("堡垒机网页给出的远程桌面端口不对，没有打开");
        if (!Regex.IsMatch(screen, @"^[1-9]\d{0,4}\*[1-9]\d{0,4}$")) throw new ArgumentException("屏幕大小应当是“宽*高”", nameof(screen));

        var version = await PostAsync("sso/get_rdp_version", "", ct);
        if (Loose(version, "fortRDPVersion", "0")) throw new FortPortalException("这台堡垒机的远程桌面要先在网页上选择访问控制（旧的方式），本程序没有适配");
        await ClientOfferedAsync(asset, account, RdpProtocol, RdpClient, "这台资产没有开放远程桌面（RDP）", "堡垒机没有为这台资产配置远程桌面客户端", listed: false, ct);

        // getRdpCode: the machine's RDP code (null or "null" is "0"); getRdpCodes: what it allows, the part of each before
        // "-", joined with "-" (a refusal there is only shown by the page, which goes on without them).
        var resource = await PostAsync("resource/select_resource", Form(("fortResourceId", asset.Id)), ct);
        if (Errors(resource) is { Length: > 0 } notFound) throw new FortPortalException("堡垒机没有给出这台资产的信息：" + notFound);
        if (!(resource.ValueKind == JsonValueKind.Object && resource.TryGetProperty("fortResource", out var details) && details.ValueKind == JsonValueKind.Object))
            throw new FortPortalException("堡垒机没有给出这台资产的信息");
        string code = !Present(details, "fortRdpCode") || Text(details, "fortRdpCode") == "null" ? "0" : Text(details, "fortRdpCode");
        var saved = await PostAsync("resource/get_saved_rdp", Form(("code", code)), ct);
        string codes = Text(saved, "success") == "success" && saved.TryGetProperty("rdps", out var rdps) && rdps.ValueKind == JsonValueKind.Array
            ? string.Join("-", rdps.EnumerateArray().Take(64).Select(r => r.ValueKind == JsonValueKind.String ? (r.GetString() ?? "").Split('-')[0] : ""))
            : "";

        // The account, as ssoHandler's branch for graphical clients picks it.
        bool typing = TypedAccounts.Contains(account.Name), fixedName = false;
        if (!typing)
        {
            var noPass = await PostAsync("sso/is_no_pass", Form(("fortIp", fortIp), ("accountId", account.Id)), ct);
            // "1 == s": true, 1 and "1"; not "true".
            fixedName = typing = Num(noPass, "isNoPass") == 1;
            if (!typing && account.Name == "$aduser" && !(Text(noPass, "userLoginMethod").Split('-') is var way && (way[0] == "8" || way[0] == "128" && way.Skip(1).Take(2).Contains("8"))))
                throw new FortPortalException("必须使用AD域认证登录后才可以使用$aduser进行单点登录。");
        }
        string targetUser = "", pw = "";
        if (typing)
        {
            // The question shows the name as the page's does (and as it is sent).
            var typed = await ask(fixedName ? account with { Name = PageFill(account.Name) } : account, fixedName, ct);
            if (typed == null) throw new FortPortalException("没有打开（没有填写目标主机的账号和密码）");
            if (typed.Password.Length == 0) throw new FortPortalException("密码不能为空");
            targetUser = fixedName ? PageFill(account.Name) : typed.User;
            if (targetUser.Length == 0) throw new FortPortalException("没有填写目标主机的账号");
            targetUser = Uri.EscapeDataString(Uri.EscapeDataString(FortCrypto.Encode64(targetUser)));
            pw = Uri.EscapeDataString(Uri.EscapeDataString(FortCrypto.Encode64(typed.Password)));
        }
        var (vip, host) = await VipAsync(ct);
        string body = typing
            // getSsoVncData (the question's answer goes there, because the client's id is VNC's protocol id).
            ? Raw(("fortSsoVoQuery.fortResoureceId", asset.Id), ("fortSsoVoQuery.fortAccountId", account.Id), ("fortSsoVoQuery.fortIp", fortIp), ("fortSsoVoQuery.fortClientToolId", RdpClient), ("fortSsoVoQuery.clientId", RdpClient),
                ("ssoPwd", pw), ("ssoAccount", targetUser), ("selectResourceIp", asset.Ip), ("isConsole", "0"), ("vip", vip), ("fortSsoVoQuery.resolution", screen))
            // getSsoGraphicData with "": func[0] and func[1] are undefined, its resolution choice and Console box as they first are.
            : Raw(("fortSsoVoQuery.fortResoureceId", asset.Id), ("fortSsoVoQuery.fortAccountId", account.Id), ("fortSsoVoQuery.fortIp", fortIp), ("fortSsoVoQuery.fortClientToolId", RdpClient), ("fortSsoVoQuery.clientId", RdpClient),
                ("ssoMethod", ""), ("selectResourceIp", asset.Ip), ("ssoAccount", "undefined"), ("ssoPwd", "undefined"), ("codes", codes), ("fortSsoVoQuery.fortRdpConsole", "0"),
                ("func", "undefined%252Cundefined"), ("fortSsoVoQuery.resolution", "adap"), ("vip", vip));
        return await GraphicSessionAsync(body, account, host, RdpProtocol, "rdp", "远程桌面会话", ct);
    }

    /// <summary>The names whose VNC the page asks the target's account and password for (<c>ssoHandler</c>'s <c>IsVnc</c>
    /// branch; <c>$anonymous</c> is not among them there).</summary>
    static readonly string[] VncTypedAccounts = ["$user", "$user(local)"];

    /// <summary>A one-time sid for the VNC of <paramref name="asset"/> as <paramref name="account"/>, as the tenantless
    /// portal's page gets one when its "vnc" client (1000000000023) is clicked (recorded 2026-12-02 on a Linux machine;
    /// <c>sso-list.js</c>: <c>ssoHandler</c>'s <c>IsVnc</c> branch, <c>getSsoVncData</c>, <c>getSsoClient</c>). In its
    /// order: <c>get_rdp_version</c> (what the page asks as it opens; its "0" is an older way in which the page sends the
    /// answers otherwise, not done), the machine's clients, the account: <c>$user</c> and <c>$user(local)</c> ask the
    /// target's account and password (the page's question wants the password only, an empty account is sent empty), any
    /// other account goes without a question and without <c>is_no_pass</c> (the literal "undefined" for both, which the
    /// page's <c>fun[0]</c> of "" gives); then the vip, <c>sso/get_sso_graphic</c> with the fields of <c>getSsoVncData</c>
    /// as recorded, and the sid is registered. The page's <c>getSsoClient</c> hands a VNC session to the vendor's client as
    /// it hands a remote desktop (the bastion's remote desktop port, "mstsc"), only with "vnc" for the protocol; so the
    /// client most likely opens it with the remote desktop program (what it does with "vnc" is inside the packed client).
    /// Studio does not show it itself. The portal with a tenant is not done: no recording of it.</summary>
    public Task<FortDesktop> OpenVncAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        OneAtATimeAsync(() => VncAsync(asset, account, screen, ask, ct), ct);

    async Task<FortDesktop> VncAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct)
    {
        if (sshPort == 0) throw new FortPortalException("还没有登录堡垒机");
        if (!tenantless) throw new FortPortalException("填了租户的这一版堡垒机门户还没有适配 VNC（还没有它打开 VNC 的录制）");
        if (account.Id.Length == 0) throw new FortPortalException("堡垒机没有给出这个账号的编号，无法打开会话");
        if (rdpPort == 0) throw new FortPortalException("堡垒机网页给出的远程桌面端口不对，没有打开");
        if (!Regex.IsMatch(screen, @"^[1-9]\d{0,4}\*[1-9]\d{0,4}$")) throw new ArgumentException("屏幕大小应当是“宽*高”", nameof(screen));

        var version = await PostAsync("sso/get_rdp_version", "", ct);
        if (Loose(version, "fortRDPVersion", "0")) throw new FortPortalException("这台堡垒机的图形会话用的是旧的方式，本程序没有适配 VNC");
        // Every row but a Windows machine's has the button: only a machine whose list names VNC and its client goes on (the
        // page shows the "vnc" client only then).
        await ClientOfferedAsync(asset, account, VncProtocol, VncClient, "这台资产没有开放 VNC", "堡垒机没有为这台资产配置 VNC 客户端", listed: true, ct);

        // getSsoVncData: what the question returned, or "" (func[0] and func[1] undefined, sent as "undefined").
        string targetUser = "undefined", pw = "undefined";
        if (VncTypedAccounts.Contains(account.Name))
        {
            var typed = await ask(account, false, ct);
            if (typed == null) throw new FortPortalException("没有打开（没有填写目标主机的账号和密码）");
            if (typed.Password.Length == 0) throw new FortPortalException("密码不能为空");
            // The page encodes only what is not "": an empty account goes empty.
            targetUser = typed.User.Length == 0 ? "" : Uri.EscapeDataString(Uri.EscapeDataString(FortCrypto.Encode64(typed.User)));
            pw = Uri.EscapeDataString(Uri.EscapeDataString(FortCrypto.Encode64(typed.Password)));
        }
        var (vip, host) = await VipAsync(ct);
        string body = Raw(("fortSsoVoQuery.fortResoureceId", asset.Id), ("fortSsoVoQuery.fortAccountId", account.Id), ("fortSsoVoQuery.fortIp", fortIp), ("fortSsoVoQuery.fortClientToolId", VncClient), ("fortSsoVoQuery.clientId", VncClient),
            ("ssoPwd", pw), ("ssoAccount", targetUser), ("selectResourceIp", asset.Ip), ("isConsole", "0"), ("vip", vip), ("fortSsoVoQuery.resolution", screen));
        // Spaced as a Latin word is in the messages.
        return await GraphicSessionAsync(body, account, host, VncProtocol, "vnc", " VNC 会话", ct);
    }

    /// <summary>The machine's clients (<c>sso/get_operator_client_by_resource</c>, as the page asks them when a row opens):
    /// a list that leaves out <paramref name="protocol"/> or <paramref name="client"/> stops with what is said. A list the
    /// portal does not give is passed over, unless <paramref name="listed"/>: then both must be in it.</summary>
    async Task ClientOfferedAsync(FortAsset asset, FortAccount account, string protocol, string client, string noProtocol, string noClient, bool listed, CancellationToken ct)
    {
        var tools = await PostAsync("sso/get_operator_client_by_resource", Raw(("fortSsoClientToolQuery.fortResoureceId", asset.Id), ("fortSsoClientToolQuery.fortResourceTypeId", asset.TypeId), ("fortSsoClientToolQuery.fortAccountId", account.Id)), ct);
        var first = tools.ValueKind == JsonValueKind.Object && tools.TryGetProperty("client", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0 ? c[0] : default;
        string clients = Text(first, "fortProtocolClient"), protocols = Text(first, "fortOperationsProtocol");
        if ((listed || protocols.Length > 0) && !protocols.Split('|').Any(x => x.Split(':') is [_, var id, ..] && id == protocol)) throw new FortPortalException(noProtocol);
        if ((listed || clients.Length > 0) && !clients.Split('|').Any(x => x.Split(':')[0] == client)) throw new FortPortalException(noClient);
    }

    /// <summary><c>sso/get_sso_graphic</c> with <paramref name="body"/>, and the sid it hands out registered
    /// (<c>process/set_double_approval_sid</c>, without an action token), for the vendor's client. The session must be of
    /// <paramref name="protocol"/> (<c>getSsoClient</c> hands RDP and VNC to "mstsc" alike, the client takes the fields at
    /// spaces). <paramref name="noun"/> names the session in what is said.</summary>
    async Task<FortDesktop> GraphicSessionAsync(string body, FortAccount account, string host, string protocol, string protocolName, string noun, CancellationToken ct)
    {
        var answer = await PostAsync("sso/get_sso_graphic", body, ct);
        if (Errors(answer) is { Length: > 0 } refused) throw new FortPortalException($"堡垒机没有给出{noun}：" + refused);
        if (Present(answer, "errorMessage")) throw new FortPortalException($"堡垒机没有给出{noun}（没有说明原因）");
        if (!(answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("fortSsoVoQuery", out var vo)) || vo.ValueKind != JsonValueKind.Object) throw new FortPortalException($"堡垒机没有给出{noun}（协议代理异常）");
        string sid = Text(vo, "sid"), target = Text(vo, "fortResourceIp");
        if (!SidShape.IsMatch(sid)) throw new FortPortalException("堡垒机给出的会话编号不是预期的格式，没有打开");
        if (Text(vo, "fortOperationsProtocolId") != protocol) throw new FortPortalException($"堡垒机给出的不是{noun}，没有打开");
        if (!TargetShape.IsMatch(target)) throw new FortPortalException("堡垒机给出的目标地址不是预期的格式，没有打开");
        var registered = await PostAsync("process/set_double_approval_sid", Form(("sid", sid), ("fortAccountId", Text(vo, "fortAccountId") is { Length: > 0 } a ? a : account.Id)), ct);
        if (Errors(registered) is { Length: > 0 } notRegistered) throw new FortPortalException("堡垒机没有登记这次会话：" + notRegistered);
        return new FortDesktop(sid, host, rdpPort, target, protocolName);
    }

    /// <summary>The name the page puts into its question for a preset account: its first "\" made "/" (ssoHandler), then
    /// its first "/" made "\" (openIframeRDP2PwdFill), as JavaScript's replace with a string does.</summary>
    internal static string PageFill(string name)
    {
        static string First(string text, char from, char to) => text.IndexOf(from) is var i and >= 0 ? text[..i] + to + text[(i + 1)..] : text;
        return First(First(name, '\\', '/'), '/', '\\');
    }

    /// <summary>Leaves the portal (its logout), when this instance is logged in; waits for a call that is still running.</summary>
    public Task LogoutAsync(CancellationToken ct) => OneAtATimeAsync(async () => { if (signedIn) await LeaveAsync(); return true; }, ct);

    public bool IsSignedIn => signedIn;

    public void Dispose() { http.Dispose(); seen?.Dispose(); }
}
