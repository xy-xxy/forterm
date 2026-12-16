using System.Text.RegularExpressions;

namespace Forterm.Studio.Services.Bastion;

/// <summary>Known bastion vendors, their account kinds, and the allow-list for starting a vendor's local desktop client.
/// Production knows <see cref="Fort"/> (<c>""</c>), <see cref="Yab"/> (<c>"yab"</c>) and <see cref="Huawei"/>
/// (<c>"huawei"</c>); tests register synthetic vendors through <see cref="RegisterForTest"/>.</summary>
public static class BastionVendor
{
    public const string Fort = "";
    public const string Yab = "yab";
    public const string Huawei = "huawei";

    /// <summary><paramref name="OpensSessions"/>: the portal's page hands SSH and SFTP to its local client too, as it does
    /// with remote desktops (that client starts Xshell or Xftp itself).</summary>
    public sealed record DesktopClientSpec(string ClientName, string Scheme, Regex AddressPattern, int MaxAddressLength, string WindowsRegistrySubKey, bool OpensSessions = false);

    static readonly DesktopClientSpec FortClient = new("IsompSSO", "isomp", new(@"^isomp://[A-Za-z0-9+/=]{1,4096}\z", RegexOptions.CultureInvariant), 4096, @"isomp\shell\open\command");
    static readonly DesktopClientSpec YabClient = new("ssotool", "ssodb", new(@"^ssodb://[A-Za-z0-9+/=_-]{24,8192}\z", RegexOptions.CultureInvariant), 8192, @"ssodb\shell\open\command");
    // Base64 of a JSON object; the page's own code takes a "/" at its end off (recorded: letters, digits and "/").
    static readonly DesktopClientSpec HuaweiClient = new("华为单点登录客户端", "sso", new(@"^sso://[A-Za-z0-9+/=_-]{24,8192}\z", RegexOptions.CultureInvariant), 8192, @"sso\shell\open\command", OpensSessions: true);

    sealed record Entry(string Vendor, Library.BastionKind Kind, DesktopClientSpec? DesktopClient, Func<Library.BastionAccount, Uri, string?, IBastionPortal>? Connect);
    static readonly object Gate = new();
    static readonly List<Entry> Entries = [];

    public static bool IsKnown(string? vendor)
    {
        if (vendor == null || vendor.Length > 64 || vendor.Any(char.IsControl)) return false;
        if (vendor is Fort or Yab or Huawei) return true;
        lock (Gate) return Entries.Any(e => e.Vendor == vendor);
    }

    public static Library.BastionKind[] Kinds
    {
        get
        {
            lock (Gate) return [Library.BastionKind.Sangfor, Library.BastionKind.Yab, Library.BastionKind.Huawei, .. Entries.Select(e => e.Kind)];
        }
    }

    public static Library.BastionKind? FindKind(Library.BastionAccount account)
    {
        if (account.Vendor == Fort) return Library.BastionKind.Sangfor;
        if (account.Vendor == Yab) return Library.BastionKind.Yab;
        if (account.Vendor == Huawei) return Library.BastionKind.Huawei;
        bool hasTenant = account.TenantName.Trim().Length > 0;
        lock (Gate) return Entries.FirstOrDefault(e => e.Vendor == account.Vendor && e.Kind.SupportsTenant == hasTenant)?.Kind
            ?? Entries.FirstOrDefault(e => e.Vendor == account.Vendor)?.Kind;
    }

    public static DesktopClientSpec? DesktopClient(string vendor)
    {
        if (vendor == Fort) return FortClient;
        if (vendor == Yab) return YabClient;
        if (vendor == Huawei) return HuaweiClient;
        lock (Gate) return Entries.FirstOrDefault(e => e.Vendor == vendor && e.DesktopClient != null)?.DesktopClient;
    }

    public static string? ClientName(string vendor) => DesktopClient(vendor)?.ClientName;

    /// <summary>SSH and SFTP of this vendor go to its local client, not into Studio itself.</summary>
    public static bool SessionsByClient(string vendor) => DesktopClient(vendor)?.OpensSessions == true;

    /// <summary>Validates an address before handing it to the OS shell for <paramref name="vendor"/>'s desktop client.
    /// Returns null when allowed, or a static Chinese reason that never echoes <paramref name="address"/>.</summary>
    public static string? ValidateDesktopAddress(string vendor, string address)
    {
        if (DesktopClient(vendor) is not { } spec) return "当前堡垒机类型不支持启动本地客户端";
        if (string.IsNullOrEmpty(address) || address.Length > spec.MaxAddressLength || address.Any(char.IsControl) || !spec.AddressPattern.IsMatch(address))
            return $"地址不是 {spec.Scheme}://";
        return null;
    }

    internal static Func<Library.BastionAccount, Uri, string?, IBastionPortal>? ConnectFactory(string vendor)
    {
        lock (Gate) return Entries.FirstOrDefault(e => e.Vendor == vendor && e.Connect != null)?.Connect;
    }

    internal static IDisposable RegisterForTest(string vendor, Library.BastionKind kind, DesktopClientSpec? desktopClient = null,
        Func<Library.BastionAccount, Uri, string?, IBastionPortal>? connect = null)
    {
        if (string.IsNullOrEmpty(vendor) || vendor.Length > 64 || vendor.Any(char.IsControl))
            throw new ArgumentException("测试堡垒机厂商标识无效", nameof(vendor));
        var entry = new Entry(vendor, kind.Vendor == vendor ? kind : kind with { Vendor = vendor }, desktopClient, connect);
        lock (Gate) Entries.Add(entry);
        return new Scope(entry);
    }

    sealed class Scope(Entry entry) : IDisposable
    {
        int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) lock (Gate) Entries.Remove(entry);
        }
    }
}

/// <summary>What can be opened on a machine.</summary>
[Flags]
public enum BastionAccess { None = 0, Ssh = 1, Sftp = 2, Desktop = 4, Vnc = 8 }

/// <summary>What only the user can answer while a portal is used, beyond the target's account and password: the picture of
/// a captcha (always shown, never read by the program) and a line of text (a note the portal wants). Null: cancelled.</summary>
public interface IBastionQuestions
{
    /// <param name="notice">What was wrong with the answer before, or null.</param>
    /// <param name="another">"换一张": asks the portal for a new picture; the one before is no longer valid.</param>
    Task<string?> CaptchaAsync(byte[] picture, string? notice, Func<CancellationToken, Task<byte[]>> another, CancellationToken ct);
    Task<string?> TextAsync(string instruction, string label, CancellationToken ct);
}

/// <summary>One logged-in session to a bastion portal. Method signatures mirror what <see cref="ViewModels.BastionAssetsViewModel"/>
/// calls today and may be refined inside Studio once a recording of another vendor's portal can be read; <see cref="FortPortal"/>
/// keeps its existing behaviour unchanged.</summary>
public interface IBastionPortal : IDisposable
{
    Task LoginAsync(string tenant, string user, string password, Func<CancellationToken, Task<string?>> code, CancellationToken ct);
    Task<FortPage> ListAsync(string query, int page, int size, CancellationToken ct);
    Task<FortTicket> OpenAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct);
    Task<FortDesktop> OpenDesktopAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct);
    Task<FortDesktop> OpenVncAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct);
    Task LogoutAsync(CancellationToken ct);

    /// <summary>Set before <see cref="LoginAsync"/> by whoever can ask the user; a portal that asks nothing more ignores it.</summary>
    IBastionQuestions? Questions { get => null; set { } }

    /// <summary>SSH, or SFTP with <paramref name="files"/>, on a portal that hands them to its local client
    /// (<see cref="BastionVendor.SessionsByClient"/>): the address for that client instead of a <see cref="FortTicket"/>.</summary>
    Task<FortDesktop> OpenByClientAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
        throw new FortPortalException("这家堡垒机的 SSH 和 SFTP 不经过本地客户端");
}

public static class BastionPortals
{
    public static IBastionPortal Connect(Library.BastionAccount account, Uri portal, string? pinnedFingerprint) =>
        account.Vendor == BastionVendor.Fort ? new FortPortal(portal, pinnedFingerprint)
        : account.Vendor == BastionVendor.Yab ? new YabPortal(portal, pinnedFingerprint)
        : account.Vendor == BastionVendor.Huawei ? new HuaweiPortal(portal, pinnedFingerprint)
        : BastionVendor.ConnectFactory(account.Vendor) is { } factory ? factory(account, portal, pinnedFingerprint)
        : throw new FortPortalException("不支持的堡垒机厂商");
}
