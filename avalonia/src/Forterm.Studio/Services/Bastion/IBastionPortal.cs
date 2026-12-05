using System.Text.RegularExpressions;

namespace Forterm.Studio.Services.Bastion;

/// <summary>Known bastion vendors, their account kinds, and the allow-list for starting a vendor's local desktop client.
/// Production knows <see cref="Fort"/> (<c>""</c>) and <see cref="Yab"/> (<c>"yab"</c>); tests register synthetic vendors
/// through <see cref="RegisterForTest"/>.</summary>
public static class BastionVendor
{
    public const string Fort = "";
    public const string Yab = "yab";

    public sealed record DesktopClientSpec(string ClientName, string Scheme, Regex AddressPattern, int MaxAddressLength, string WindowsRegistrySubKey);

    static readonly DesktopClientSpec FortClient = new("IsompSSO", "isomp", new(@"^isomp://[A-Za-z0-9+/=]{1,4096}\z", RegexOptions.CultureInvariant), 4096, @"isomp\shell\open\command");
    static readonly DesktopClientSpec YabClient = new("ssotool", "ssodb", new(@"^ssodb://[A-Za-z0-9+/=_-]{24,8192}\z", RegexOptions.CultureInvariant), 8192, @"ssodb\shell\open\command");

    sealed record Entry(string Vendor, Library.BastionKind Kind, DesktopClientSpec? DesktopClient, Func<Library.BastionAccount, Uri, string?, IBastionPortal>? Connect);
    static readonly object Gate = new();
    static readonly List<Entry> Entries = [];

    public static bool IsKnown(string? vendor)
    {
        if (vendor == null || vendor.Length > 64 || vendor.Any(char.IsControl)) return false;
        if (vendor is Fort or Yab) return true;
        lock (Gate) return Entries.Any(e => e.Vendor == vendor);
    }

    public static Library.BastionKind[] Kinds
    {
        get
        {
            lock (Gate) return Entries.Count == 0
                ? [Library.BastionKind.WithTenant, Library.BastionKind.WithoutTenant, Library.BastionKind.Yab]
                : [Library.BastionKind.WithTenant, Library.BastionKind.WithoutTenant, Library.BastionKind.Yab, .. Entries.Select(e => e.Kind)];
        }
    }

    public static Library.BastionKind? FindKind(Library.BastionAccount account)
    {
        bool hasTenant = account.TenantName.Trim().Length > 0;
        if (account.Vendor == Fort) return hasTenant ? Library.BastionKind.WithTenant : Library.BastionKind.WithoutTenant;
        if (account.Vendor == Yab) return Library.BastionKind.Yab;
        lock (Gate) return Entries.FirstOrDefault(e => e.Vendor == account.Vendor && e.Kind.NeedsTenant == hasTenant)?.Kind
            ?? Entries.FirstOrDefault(e => e.Vendor == account.Vendor)?.Kind;
    }

    public static DesktopClientSpec? DesktopClient(string vendor)
    {
        if (vendor == Fort) return FortClient;
        if (vendor == Yab) return YabClient;
        lock (Gate) return Entries.FirstOrDefault(e => e.Vendor == vendor && e.DesktopClient != null)?.DesktopClient;
    }

    public static string? ClientName(string vendor) => DesktopClient(vendor)?.ClientName;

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
}

public static class BastionPortals
{
    public static IBastionPortal Connect(Library.BastionAccount account, Uri portal, string? pinnedFingerprint) =>
        account.Vendor == BastionVendor.Fort ? new FortPortal(portal, pinnedFingerprint)
        : account.Vendor == BastionVendor.Yab ? new YabPortal(portal, pinnedFingerprint)
        : BastionVendor.ConnectFactory(account.Vendor) is { } factory ? factory(account, portal, pinnedFingerprint)
        : throw new FortPortalException("不支持的堡垒机厂商");
}
