#pragma warning disable xUnit1051
using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.Services.Bastion;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>Multi-vendor bastion seams before a second vendor's portal recording is read: backward-compatible account
/// storage, vendor-switch cleanup and logout, capability and credential flags on assets/accounts, per-vendor desktop
/// client allow-lists, and percent-encoded SSH/SFTP launch URLs. All network tests bind 127.0.0.1 only.</summary>
public sealed class BastionVendorSeamTests
{
    const string Vendor2 = "synthetic-v2";

    static readonly BastionKind Kind2 = new(false, "合成第二厂商（测试）", "测试专用厂商提示。", Vendor2);

    static readonly BastionVendor.DesktopClientSpec Spec2 = new(
        "SyntheticSSO",
        "synthsso",
        new Regex(@"^synthsso://[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant),
        80,
        @"synthsso\shell\open\command");

    static async Task Pump(Func<bool> until, int seconds = 15)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
    }

    sealed class FakePortal : IBastionPortal
    {
        public IReadOnlyList<FortAsset> Assets { get; init; } = [];
        public Func<FortAsset, FortAccount, bool, FortTicket>? OnOpen { get; set; }
        public Func<FortAsset, FortAccount, string, FortDesktop>? OnDesktop { get; set; }
        public Func<FortAsset, FortAccount, string, FortDesktop>? OnVnc { get; set; }
        public Func<CancellationToken, Task>? OnLogout { get; set; }
        public int Logins { get; private set; }
        public int Logouts { get; private set; }
        public bool Disposed { get; private set; }
        public string LastUser { get; private set; } = "";
        public string LastTenant { get; private set; } = "";

        public Task LoginAsync(string tenant, string user, string password, Func<CancellationToken, Task<string?>> code, CancellationToken ct)
        {
            LastTenant = tenant;
            LastUser = user;
            Logins++;
            return Task.CompletedTask;
        }

        public Task<FortPage> ListAsync(string query, int page, int size, CancellationToken ct)
        {
            var matched = string.IsNullOrWhiteSpace(query)
                ? Assets
                : Assets.Where(a => a.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) || a.Ip.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            return Task.FromResult(new FortPage(matched, matched.Count, 1));
        }

        public Task<FortTicket> OpenAsync(FortAsset asset, FortAccount account, bool files, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
            Task.FromResult(OnOpen != null ? OnOpen(asset, account, files) : new FortTicket("synthetic-sid", "127.0.0.1", 22, asset.Ip));

        public Task<FortDesktop> OpenDesktopAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
            Task.FromResult(OnDesktop != null ? OnDesktop(asset, account, screen) : new FortDesktop("0f8fad5b-d9cb-469f-a165-70867728950e", "127.0.0.1", 13389, asset.Ip, "rdp", "synthsso://rdp_ticket_01"));

        public Task<FortDesktop> OpenVncAsync(FortAsset asset, FortAccount account, string screen, Func<FortAccount, bool, CancellationToken, Task<FortCredentials?>> ask, CancellationToken ct) =>
            Task.FromResult(OnVnc != null ? OnVnc(asset, account, screen) : new FortDesktop("0f8fad5b-d9cb-469f-a165-70867728950e", "127.0.0.1", 15900, asset.Ip, "vnc", "synthsso://vnc_ticket_01"));

        public async Task LogoutAsync(CancellationToken ct)
        {
            Logouts++;
            if (OnLogout != null) await OnLogout(ct);
        }

        public void Dispose() => Disposed = true;
    }

    [AvaloniaFact]
    public void OldAccountsDefaultToFortAndUnknownVendorsAreRejected()
    {
        Assert.Equal([BastionKind.Sangfor, BastionKind.Yab, BastionKind.Huawei], BastionKind.All);
        Assert.True(BastionVendor.IsKnown(""));
        foreach (string? bad in new[] { null, "unknown", Vendor2, "\n", "fort\0", "\t", new string('a', 65) })
            Assert.False(BastionVendor.IsKnown(bad));

        string dir = Paths.TempDirectory();
        try
        {
            string path = Path.Combine(dir, "accounts.json");
            // Older accounts.json written before Vendor existed, plus a saved yab account.
            File.WriteAllText(path, """
            [
              {
                "id": "acc1",
                "name": "旧无租户账户",
                "portalUrl": "https://127.0.0.1:8443/fort/login",
                "username": "synthetic-user",
                "tenantName": ""
              },
              {
                "id": "acc2",
                "name": "旧有租户账户",
                "portalUrl": "https://127.0.0.1:8443/fort/login",
                "username": "synthetic-user",
                "tenantName": "synthetic-tenant"
              },
              {
                "id": "acc3",
                "vendor": "yab",
                "name": "云安宝账户",
                "portalUrl": "https://127.0.0.1:9443/",
                "username": "synthetic-user",
                "tenantName": ""
              }
            ]
            """);
            var store = new AccountStore(dir);
            Assert.Equal(3, store.Accounts.Count);
            Assert.Equal(BastionVendor.Fort, store.Find("acc1")!.Vendor);
            Assert.Equal(BastionVendor.Fort, store.Find("acc2")!.Vendor);
            Assert.Equal(BastionVendor.Yab, store.Find("acc3")!.Vendor);
            Assert.Same(BastionKind.Sangfor, BastionKind.Of(store.Find("acc1")!));
            Assert.Same(BastionKind.Sangfor, BastionKind.Of(store.Find("acc2")!));
            Assert.Same(BastionKind.Yab, BastionKind.Of(store.Find("acc3")!));

            using (var h = new StudioHarness())
            using (var vm = new AccountsViewModel(store, h.Credentials, h.Interaction, startTimer: false))
            {
                vm.Selected = vm.Accounts.Single(a => a.Id == "acc1");
                vm.EditCommand.Execute(null);
                Assert.Same(BastionKind.Sangfor, vm.EditKind);
                Assert.True(vm.EditSupportsTenant);
                Assert.False(vm.EditUseTenant);
                Assert.False(vm.EditNeedsTenant);
                vm.CancelEditCommand.Execute(null);

                vm.Selected = vm.Accounts.Single(a => a.Id == "acc2");
                vm.EditCommand.Execute(null);
                Assert.Same(BastionKind.Sangfor, vm.EditKind);
                Assert.True(vm.EditSupportsTenant);
                Assert.True(vm.EditUseTenant);
                Assert.True(vm.EditNeedsTenant);
                Assert.Equal("synthetic-tenant", vm.EditTenant);
                vm.CancelEditCommand.Execute(null);

                vm.Selected = vm.Accounts.Single(a => a.Id == "acc3");
                vm.EditCommand.Execute(null);
                Assert.Same(BastionKind.Yab, vm.EditKind);
                Assert.False(vm.EditSupportsTenant);
                Assert.False(vm.EditUseTenant);
                Assert.False(vm.EditNeedsTenant);
                vm.CancelEditCommand.Execute(null);
            }

            var valid = store.Find("acc1")!;
            foreach (string? bad in new[] { null, "other-vendor", "v\n1", "v\r1", "v\01", "\x1b" })
            {
                var ex = Assert.Throws<InvalidDataException>(() => AccountStore.Validate(valid with { Vendor = bad! }));
                Assert.Equal("不支持的堡垒机厂商", ex.Message);
            }

            File.WriteAllText(path, """[{"id":"acc1","vendor":"unknown","name":"未知厂商","portalUrl":"https://127.0.0.1:8443","username":"u"}]""");
            Assert.Throws<InvalidDataException>(() => new AccountStore(dir));

            File.WriteAllText(path, """[{"id":"acc1","vendor":null,"name":"空厂商","portalUrl":"https://127.0.0.1:8443","username":"u"}]""");
            Assert.Throws<InvalidDataException>(() => new AccountStore(dir));

            Assert.Throws<FortPortalException>(() => BastionPortals.Connect(valid with { Vendor = "unknown" }, new Uri("https://127.0.0.1:8443"), null));

            using (BastionVendor.RegisterForTest(Vendor2, Kind2))
            {
                Assert.True(BastionVendor.IsKnown(Vendor2));
                Assert.Contains(Kind2, BastionKind.All);
                Assert.Same(Kind2, BastionKind.Of(valid with { Vendor = Vendor2 }));
            }
            Assert.False(BastionVendor.IsKnown(Vendor2));
            Assert.Equal([BastionKind.Sangfor, BastionKind.Yab, BastionKind.Huawei], BastionKind.All);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [AvaloniaFact]
    public async Task SwitchingVendorClearsChoicesKeepsLoginsAndKeepsPinOnlyForSameUrl()
    {
        using var scope = BastionVendor.RegisterForTest(Vendor2, Kind2);
        using var h = new StudioHarness();
        var store = new AccountStore(h.Data);
        string pin = new('b', 64);
        var keptLogin = new BastionLogin { Name = "运维", User = "root" };
        var initial = new BastionAccount
        {
            Name = "合成堡垒机",
            PortalUrl = "https://127.0.0.1:8443/fort/login",
            TenantName = "synthetic-tenant",
            Username = "synthetic-user",
            CertificatePin = pin,
            Logins = [keptLogin],
            Choices = new Dictionary<string, string> { ["res-1"] = "account:root", ["*"] = "account:root" },
        };
        store.Upsert(initial);

        using var accounts = new AccountsViewModel(store, h.Credentials, h.Interaction, startTimer: false);
        Assert.Contains(Kind2, accounts.KindChoices);
        accounts.Selected = Assert.Single(accounts.Accounts);

        // Same portal origin, switched vendor: Choices cleared, CertificatePin kept, Logins kept.
        accounts.EditCommand.Execute(null);
        Assert.Same(BastionKind.Sangfor, accounts.EditKind);
        Assert.True(accounts.EditUseTenant);
        accounts.EditKind = Kind2;
        Assert.False(accounts.EditUseTenant);
        Assert.False(accounts.EditNeedsTenant);
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);

        var switchedSameUrl = store.Find(initial.Id)!;
        Assert.Equal(Vendor2, switchedSameUrl.Vendor);
        Assert.Equal("", switchedSameUrl.TenantName);
        Assert.Empty(switchedSameUrl.Choices);
        Assert.Equal(pin, switchedSameUrl.CertificatePin);
        Assert.Equal([keptLogin], switchedSameUrl.Logins);
        Assert.Equal(Kind2.Label, accounts.SelectedKind);

        // Switched vendor AND changed portal URL: both Choices and CertificatePin cleared, Logins still kept.
        store.Upsert(switchedSameUrl with { Choices = new Dictionary<string, string> { ["v2-asset"] = "ask", ["*"] = "ask" } });
        Dispatcher.UIThread.RunJobs();
        accounts.EditCommand.Execute(null);
        Assert.Same(Kind2, accounts.EditKind);
        Assert.False(accounts.EditUseTenant);
        accounts.EditKind = BastionKind.Sangfor;
        Assert.False(accounts.EditUseTenant);
        accounts.EditUrl = "https://127.0.0.1:9443/fort/login";
        accounts.SaveCommand.Execute(null);
        await Pump(() => !accounts.IsEditing);

        var switchedDifferentUrl = store.Find(initial.Id)!;
        Assert.Equal(BastionVendor.Fort, switchedDifferentUrl.Vendor);
        Assert.Empty(switchedDifferentUrl.Choices);
        Assert.Equal("", switchedDifferentUrl.CertificatePin);
        Assert.Equal([keptLogin], switchedDifferentUrl.Logins);
    }

    [AvaloniaFact]
    public async Task SwitchingVendorInHubLogsOutOldPortalAndRebuildsSession()
    {
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1" });
        var fakePortal = new FakePortal
        {
            Assets = [new FortAsset("v2-1", "v2-node-01", "127.0.0.1", "linux", "Linux", [new FortAccount("a1", "ops")])],
        };
        var logoutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logoutGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowPortal = new FakePortal
        {
            Assets = [new FortAsset("v2-bg", "v2-bg-node", "127.0.0.1", "linux", "Linux", [new FortAccount("b1", "ops")])],
            OnLogout = async _ => { logoutEntered.TrySetResult(); await logoutGate.Task; },
        };
        var throwingPortal = new FakePortal
        {
            Assets = [new FortAsset("v2-err", "v2-err-node", "127.0.0.1", "linux", "Linux", [new FortAccount("e1", "ops")])],
            OnLogout = _ => throw new FortPortalException("合成注销网络异常"),
        };
        using var scope = BastionVendor.RegisterForTest(Vendor2, Kind2, Spec2, (acc, _, _) =>
            acc.Name == "后台账户" ? slowPortal : acc.Name == "异常注销账户" ? throwingPortal : fakePortal);
        using var h = new StudioHarness();

        var account = new BastionAccount
        {
            Name = "可切换堡垒机",
            PortalUrl = $"https://127.0.0.1:{fort.Port}/fort/login",
            Username = "synthetic-user",
            HasPassword = true,
            CertificatePin = fort.Fingerprint,
        };
        var bgAccount = new BastionAccount
        {
            Vendor = Vendor2,
            Name = "后台账户",
            PortalUrl = "https://127.0.0.1:18443/login",
            Username = "synthetic-user",
            HasPassword = true,
        };
        var errAccount = new BastionAccount
        {
            Vendor = Vendor2,
            Name = "异常注销账户",
            PortalUrl = "https://127.0.0.1:18444/login",
            Username = "synthetic-user",
            HasPassword = true,
        };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "password", "synthetic-password", CancellationToken.None);
        await h.Credentials.SaveAccountSecretAsync(bgAccount.Id, "password", "synthetic-password", CancellationToken.None);
        await h.Credentials.SaveAccountSecretAsync(errAccount.Id, "password", "synthetic-password", CancellationToken.None);
        h.Model.Accounts.Upsert(account);
        h.Model.Accounts.Upsert(bgAccount);
        h.Model.Accounts.Upsert(errAccount);
        Dispatcher.UIThread.RunJobs();

        var hub = h.Model.Bastions;
        var item = hub.Items.Single(i => i.Id == account.Id);
        var bgItem = hub.Items.Single(i => i.Id == bgAccount.Id);
        var errItem = hub.Items.Single(i => i.Id == errAccount.Id);
        hub.Selected = item;
        Assert.Equal("无（登录页没有租户一栏）", item.Tenant);
        var oldSession = hub.Current!;
        oldSession.LoginCommand.Execute(null);
        await Pump(() => oldSession.IsLoggedIn && oldSession.Assets.Count > 0 && !oldSession.IsBusy);
        Assert.True(item.IsLoggedIn);
        Assert.Equal(0, fort.Stats().GetProperty("logouts").GetInt32());

        // Switch the selected logged-in account to Vendor2: old Fort session is left, and Current is rebuilt logged-out.
        h.Model.Accounts.Upsert(h.Model.Accounts.Find(account.Id)! with { Vendor = Vendor2 });
        await Pump(() => fort.Stats().GetProperty("logouts").GetInt32() == 1);

        Assert.Equal(1, fort.Stats().GetProperty("logouts").GetInt32());
        Assert.False(oldSession.IsLoggedIn);
        Assert.False(item.IsLoggedIn);
        Assert.Equal(Kind2.Label, item.Kind);
        Assert.Equal("无", item.Tenant);
        var newSession = hub.Current!;
        Assert.NotSame(oldSession, newSession);
        Assert.True(newSession.IsLoggedOut);
        Assert.Equal(0, fakePortal.Logins);

        // The rebuilt session logs into the newly registered vendor's portal.
        newSession.LoginCommand.Execute(null);
        await Pump(() => newSession.IsLoggedIn && newSession.Assets.Count == 1 && !newSession.IsBusy);
        Assert.Equal(1, fakePortal.Logins);
        Assert.Equal("v2-node-01", Assert.Single(newSession.Assets).Name);
        newSession.LogoutCommand.Execute(null);
        await Pump(() => newSession.IsLoggedOut && !newSession.IsBusy);
        Assert.Equal(1, fakePortal.Logouts);

        // Log into bgItem and errItem, then select `item` so bgItem and errItem are unselected while logged in.
        hub.Selected = errItem;
        hub.Current!.LoginCommand.Execute(null);
        await Pump(() => errItem.IsLoggedIn && !hub.Current!.IsBusy);
        hub.Selected = bgItem;
        hub.Current!.LoginCommand.Execute(null);
        await Pump(() => bgItem.IsLoggedIn && !hub.Current!.IsBusy);
        hub.Selected = item;
        Assert.NotSame(bgItem, hub.Selected);

        // Unselected account with throwing LogoutAsync: Dispose catches it cleanly and still disposes the portal.
        h.Model.Accounts.Upsert(h.Model.Accounts.Find(errAccount.Id)! with { Vendor = BastionVendor.Fort });
        await Pump(() => throwingPortal.Disposed);
        Assert.Null(errItem.Session);
        Assert.False(errItem.IsLoggedIn);
        Assert.Equal(1, throwingPortal.Logouts);

        // Unselected account with in-flight LogoutAsync: Session becomes null, IsLoggedIn false, HasLeaving & NeedsCloseWork true.
        h.Model.Accounts.Upsert(h.Model.Accounts.Find(bgAccount.Id)! with { Vendor = BastionVendor.Fort });
        await Pump(() => logoutEntered.Task.IsCompleted);
        Assert.Null(bgItem.Session);
        Assert.False(bgItem.IsLoggedIn);
        Assert.False(hub.HasLogins);
        Assert.True(hub.HasLeaving);
        Assert.True(h.Model.NeedsCloseWork);

        // Re-selecting bgItem creates a fresh session for the new vendor while the old logout finishes in the background.
        hub.Selected = bgItem;
        Assert.NotNull(bgItem.Session);
        Assert.True(bgItem.Session!.IsLoggedOut);

        logoutGate.TrySetResult();
        await Pump(() => slowPortal.Disposed && !hub.HasLeaving);
        Assert.Equal(1, slowPortal.Logouts);
        Assert.False(h.Model.NeedsCloseWork);
    }

    [AvaloniaFact]
    public async Task ChangingEffectiveTenantWithinSameVendorLogsOutAndRebuildsSession()
    {
        using var fortNoTenant = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1" });
        using var fortWithTenant = LoopbackFixture.Fort();
        using var h = new StudioHarness();

        var account = new BastionAccount
        {
            Vendor = BastionVendor.Fort,
            Name = "同厂商租户切换",
            PortalUrl = $"https://127.0.0.1:{fortNoTenant.Port}/fort/login",
            TenantName = "",
            Username = "synthetic-user",
            HasPassword = true,
            HasSeed = true,
            CertificatePin = fortNoTenant.Fingerprint,
        };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "password", "synthetic-password", CancellationToken.None);
        await h.Credentials.SaveAccountSecretAsync(account.Id, "seed", "JBSWY3DPEHPK3PXP", CancellationToken.None);
        h.Model.Accounts.Upsert(account);
        Dispatcher.UIThread.RunJobs();

        var hub = h.Model.Bastions;
        var item = hub.Items.Single(i => i.Id == account.Id);
        hub.Selected = item;
        Assert.False(item.NeedsTenant);
        Assert.Equal("synthetic-user", item.Detail);

        var session1 = hub.Current!;
        session1.LoginCommand.Execute(null);
        await Pump(() => session1.IsLoggedIn && session1.Assets.Count > 0 && !session1.IsBusy);
        Assert.True(item.IsLoggedIn);
        Assert.Equal(0, fortNoTenant.Stats().GetProperty("logouts").GetInt32());

        // 1. 无租户 -> 有租户: logs out old tenantless Fort session and rebuilds logged-out session.
        h.Model.Accounts.Upsert(h.Model.Accounts.Find(account.Id)! with
        {
            PortalUrl = $"https://127.0.0.1:{fortWithTenant.Port}/fort/login",
            TenantName = "synthetic-tenant",
            CertificatePin = fortWithTenant.Fingerprint,
        });
        await Pump(() => fortNoTenant.Stats().GetProperty("logouts").GetInt32() == 1);
        Assert.False(session1.IsLoggedIn);
        Assert.False(item.IsLoggedIn);
        Assert.True(item.NeedsTenant);
        Assert.Equal("synthetic-user · synthetic-tenant", item.Detail);
        Assert.Equal("synthetic-tenant", item.Tenant);
        var session2 = hub.Current!;
        Assert.NotSame(session1, session2);
        Assert.True(session2.IsLoggedOut);

        // Log into the tenant Fort portal; renaming (or surrounding whitespace on same tenant) does NOT log out.
        session2.LoginCommand.Execute(null);
        await Pump(() => session2.IsLoggedIn && session2.Assets.Count > 0 && !session2.IsBusy);
        Assert.True(item.IsLoggedIn);
        h.Model.Accounts.Upsert(h.Model.Accounts.Find(account.Id)! with { Name = "仅改名不登出", TenantName = "  synthetic-tenant  " });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("仅改名不登出", item.Name);
        Assert.Same(session2, hub.Current);
        Assert.True(session2.IsLoggedIn);
        Assert.Equal(0, fortWithTenant.Stats().GetProperty("logouts").GetInt32());

        // 2. 有租户 -> 另一租户名: logs out and rebuilds logged-out session.
        h.Model.Accounts.Upsert(h.Model.Accounts.Find(account.Id)! with { TenantName = "another-tenant" });
        await Pump(() => fortWithTenant.Stats().GetProperty("logouts").GetInt32() == 1);
        Assert.False(session2.IsLoggedIn);
        Assert.False(item.IsLoggedIn);
        Assert.Equal("synthetic-user · another-tenant", item.Detail);
        var session3 = hub.Current!;
        Assert.NotSame(session2, session3);
        Assert.True(session3.IsLoggedOut);

        // 3. 有租户 -> 无租户 with slow background logout: verifies HasLeaving while logout is in-flight.
        var logoutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logoutGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowFortPortal = new FakePortal
        {
            Assets = [new FortAsset("f-1", "fort-node", "127.0.0.1", "linux", "Linux", [new FortAccount("a1", "root")])],
            OnLogout = async _ => { logoutEntered.TrySetResult(); await logoutGate.Task; },
        };
        var freshFortPortal = new FakePortal();
        var slowStore = new AccountStore(null);
        var slowAcc = new BastionAccount
        {
            Vendor = BastionVendor.Fort,
            Name = "慢登出深信服",
            PortalUrl = "https://127.0.0.1:19443/fort/login",
            TenantName = "tenant-a",
            Username = "synthetic-user",
            HasPassword = true,
        };
        await h.Credentials.SaveAccountSecretAsync(slowAcc.Id, "password", "synthetic-password", CancellationToken.None);
        slowStore.Upsert(slowAcc);
        using var customHub = new BastionHubViewModel(slowStore, h.Credentials, h.Interaction, (_, _, t) => Task.FromResult(t),
            (acc, _, _) => acc.TenantName.Length > 0 ? slowFortPortal : freshFortPortal);
        customHub.Current!.LoginCommand.Execute(null);
        await Pump(() => customHub.Current!.IsLoggedIn && !customHub.Current.IsBusy);
        Assert.Equal("tenant-a", slowFortPortal.LastTenant);

        slowStore.Upsert(slowAcc with { TenantName = "" });
        await Pump(() => logoutEntered.Task.IsCompleted);
        Assert.True(customHub.HasLeaving);
        Assert.False(customHub.HasLogins);
        Assert.True(customHub.Current!.IsLoggedOut);
        Assert.Equal("无（登录页没有租户一栏）", customHub.Selected!.Tenant);

        logoutGate.TrySetResult();
        await Pump(() => slowFortPortal.Disposed && !customHub.HasLeaving);
        Assert.Equal(1, slowFortPortal.Logouts);
    }

    [AvaloniaFact]
    public async Task DirtyTenantOnTenantlessVendorIsHiddenNeverSentAtLoginAndClearedOnSave()
    {
        var fakePortal = new FakePortal
        {
            Assets = [new FortAsset("y-1", "yab-node", "127.0.0.1", "windows", "RDP", [new FortAccount("a1", "AutoAdmin")], CanSsh: false, CanSftp: false, CanDesktop: true)],
        };
        using var h = new StudioHarness();
        string accountsPath = Path.Combine(h.Data, "accounts.json");
        File.WriteAllText(accountsPath, """
        [
          {
            "id": "dirty1",
            "vendor": "yab",
            "name": "脏租户云安宝",
            "portalUrl": "https://127.0.0.1:18443/",
            "username": "synthetic-user",
            "tenantName": "dirty-tenant",
            "hasPassword": true
          }
        ]
        """);
        var store = new AccountStore(h.Data);
        var loaded = Assert.Single(store.Accounts);
        Assert.Equal("dirty-tenant", loaded.TenantName);
        Assert.Equal("", BastionKind.EffectiveTenant(loaded));
        await h.Credentials.SaveAccountSecretAsync("dirty1", "password", "synthetic-password", CancellationToken.None);

        // 1. AccountsWindow details card never shows the dirty tenant, and Edit starts with empty EditTenant (even if switched to Sangfor).
        using var accountsVm = new AccountsViewModel(store, h.Credentials, h.Interaction, startTimer: false);
        Assert.Equal("", accountsVm.SelectedTenant);
        Assert.False(accountsVm.SelectedHasTenant);
        var accountsWindow = new AccountsWindow { DataContext = accountsVm, Width = 860, Height = 620 };
        accountsWindow.Show();
        void SettleAccounts() { for (int i = 0; i < 3; i++) { accountsWindow.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        try
        {
            SettleAccounts();
            var detailKind = accountsWindow.GetVisualDescendants().OfType<TextBlock>().Single(t => AutomationProperties.GetName(t) == "堡垒机类型（账户）");
            Assert.Equal(BastionKind.Yab.Label, detailKind.Text);
            Assert.DoesNotContain(accountsWindow.GetVisualDescendants().OfType<TextBlock>(),
                t => (t.Text == "租户" || t.Text == "dirty-tenant") && t.IsEffectivelyVisible);
        }
        finally { accountsWindow.Close(); }

        // 2. BastionHubView left list Detail and pre-login card never show the dirty tenant; LoginAsync sends tenant == "".
        using var mainVm = new MainWindowViewModel(h.Interaction, h.KnownHosts, h.Store, h.Credentials, accounts: store);
        var mainWindow = new MainWindow { Width = 1280, Height = 760, DataContext = mainVm };
        mainWindow.Show();
        void SettleMain() { for (int i = 0; i < 3; i++) { mainWindow.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        try
        {
            mainVm.Home.ShowBastions();
            SettleMain();
            var hubItem = Assert.Single(mainVm.Bastions.Items);
            Assert.Equal("synthetic-user", hubItem.Detail);
            Assert.False(hubItem.NeedsTenant);
            Assert.Equal("无", hubItem.Tenant);
            Assert.DoesNotContain(mainWindow.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && (t.Text == "租户" || (t.Text?.Contains("dirty-tenant", StringComparison.Ordinal) ?? false)));

            using var assets = new BastionAssetsViewModel(loaded, store, h.Credentials, h.Interaction,
                (_, _, title) => Task.FromResult(title), (_, _, _) => fakePortal);
            assets.LoginCommand.Execute(null);
            await Pump(() => assets.IsLoggedIn && !assets.IsBusy);
            Assert.Equal(1, fakePortal.Logins);
            Assert.Equal("", fakePortal.LastTenant);
        }
        finally { mainWindow.Close(); }

        // 3. Editing does not leak "dirty-tenant" if switched to Sangfor, and saving clears TenantName on disk to "".
        accountsVm.EditCommand.Execute(null);
        Assert.Same(BastionKind.Yab, accountsVm.EditKind);
        Assert.Equal("", accountsVm.EditTenant);
        accountsVm.EditKind = BastionKind.Sangfor;
        accountsVm.EditUseTenant = true;
        Assert.Equal("", accountsVm.EditTenant);
        accountsVm.EditKind = BastionKind.Yab;
        accountsVm.SaveCommand.Execute(null);
        await Pump(() => !accountsVm.IsEditing);

        Assert.Equal("", store.Find("dirty1")!.TenantName);
        Assert.Equal("", Assert.Single(new AccountStore(h.Data).Accounts).TenantName);
    }

    [AvaloniaFact]
    public async Task AssetCapabilitiesAccountCredentialFlagsAndDynamicClientTips()
    {
        var fakePortal = new FakePortal
        {
            Assets =
            [
                new FortAsset("r-ssh", "only-ssh", "127.0.0.1", "t1", "Linux",
                    [new FortAccount("a1", "$user", AsksForCredentials: false), new FortAccount("a2", "手工账号", AsksForCredentials: true)],
                    CanSsh: true, CanSftp: false, CanDesktop: false, CanVnc: false),
                new FortAsset("r-sftp", "only-sftp", "127.0.0.1", "t2", "Storage",
                    [new FortAccount("b1", "ftpuser")],
                    CanSsh: false, CanSftp: true, CanDesktop: false, CanVnc: false),
                new FortAsset("r-hybrid", "ssh-and-desktop", "127.0.0.1", "not-windows-type", "Hybrid",
                    [new FortAccount("c1", "admin")],
                    CanSsh: true, CanSftp: false, CanDesktop: true, CanVnc: true),
                new FortAsset("r-desk", "custom-desktop", "127.0.0.1", "custom-type", "DesktopOS",
                    [new FortAccount("d1", "Administrator")],
                    CanSsh: false, CanSftp: false, CanDesktop: true, CanVnc: false),
                new FortAsset("r-vnc", "only-vnc", "127.0.0.1", "vnc-type", "KVM",
                    [new FortAccount("v1", "vncuser")],
                    CanSsh: false, CanSftp: false, CanDesktop: false, CanVnc: true),
                new FortAsset("r-none", "no-capability", "127.0.0.1", "audit-only", "Audit",
                    [new FortAccount("n1", "auditor")],
                    CanSsh: false, CanSftp: false, CanDesktop: false, CanVnc: false),
            ],
        };
        using var scope = BastionVendor.RegisterForTest(Vendor2, Kind2, Spec2, (_, _, _) => fakePortal);
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1", ["FORT_WINDOWS"] = "1", ["FORT_VNC"] = "1" });
        using var h = new StudioHarness();
        // Turn on DesktopByWindowsApp to verify that non-Fort vendors do NOT enter the Fort-only Mac Windows App trial.
        h.Interaction.DesktopByWindowsApp = true;

        var keptLogin = new BastionLogin { Name = "保存的运维", User = "ops" };
        var v2Account = new BastionAccount
        {
            Vendor = Vendor2,
            Name = "第二厂商堡垒机",
            PortalUrl = "https://127.0.0.1:18443/login",
            Username = "synthetic-user",
            HasPassword = true,
            Logins = [keptLogin],
        };
        var fortAccount = new BastionAccount
        {
            Vendor = BastionVendor.Fort,
            Name = "原厂堡垒机",
            PortalUrl = $"https://127.0.0.1:{fort.Port}/fort/login",
            Username = "synthetic-user",
            HasPassword = true,
            CertificatePin = fort.Fingerprint,
        };
        await h.Credentials.SaveAccountSecretAsync(v2Account.Id, "password", "synthetic-password", CancellationToken.None);
        await h.Credentials.SaveAccountSecretAsync(fortAccount.Id, "password", "synthetic-password", CancellationToken.None);
        h.Model.Accounts.Upsert(v2Account);
        h.Model.Accounts.Upsert(fortAccount);

        var window = new MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        try
        {
            h.Model.Home.ShowBastions();
            Settle();
            var hub = h.Model.Bastions;
            hub.Selected = hub.Items.Single(i => i.Id == v2Account.Id);
            var assets = hub.Current!;
            Assert.False(assets.DesktopTrial);
            Assert.Equal("交给堡垒机的客户端（SyntheticSSO）打开远程桌面（双击这一行也可以）", assets.DesktopTip);
            Assert.Equal("交给堡垒机的客户端（SyntheticSSO）打开这台机器的 VNC", assets.VncTip);

            assets.LoginCommand.Execute(null);
            await Pump(() => assets.IsLoggedIn && assets.Assets.Count == 6 && !assets.IsBusy);
            Settle();

            var sshRow = assets.Assets.Single(r => r.Name == "only-ssh");
            Assert.Equal((true, false, true, false, false), (sshRow.CanSsh, sshRow.CanSftp, sshRow.IsTerminal, sshRow.IsDesktop, sshRow.OffersVnc));
            Assert.Same(sshRow.SshCommand, sshRow.OpenCommand);
            // "$user" with AsksForCredentials: false is treated as a preset account; "手工账号" with AsksForCredentials: true gets kept logins + ask.
            Assert.Equal(["account:$user", "login:" + keptLogin.Id, "ask"], sshRow.Choices.Select(c => c.Key));
            Assert.Equal("手工账号（每次输入）", sshRow.Choices.Single(c => c.Key == "ask").Label);

            var sftpRow = assets.Assets.Single(r => r.Name == "only-sftp");
            Assert.Equal((false, true, true, false, false), (sftpRow.CanSsh, sftpRow.CanSftp, sftpRow.IsTerminal, sftpRow.IsDesktop, sftpRow.OffersVnc));
            Assert.Same(sftpRow.SftpCommand, sftpRow.OpenCommand);

            var hybridRow = assets.Assets.Single(r => r.Name == "ssh-and-desktop");
            Assert.Equal((true, false, true, true, true), (hybridRow.CanSsh, hybridRow.CanSftp, hybridRow.IsTerminal, hybridRow.IsDesktop, hybridRow.OffersVnc));
            Assert.Same(hybridRow.DesktopCommand, hybridRow.OpenCommand);

            var deskRow = assets.Assets.Single(r => r.Name == "custom-desktop");
            Assert.Equal((false, false, false, true, false), (deskRow.CanSsh, deskRow.CanSftp, deskRow.IsTerminal, deskRow.IsDesktop, deskRow.OffersVnc));
            Assert.Same(deskRow.DesktopCommand, deskRow.OpenCommand);

            var vncOnlyRow = assets.Assets.Single(r => r.Name == "only-vnc");
            Assert.Equal((false, false, false, false, true), (vncOnlyRow.CanSsh, vncOnlyRow.CanSftp, vncOnlyRow.IsTerminal, vncOnlyRow.IsDesktop, vncOnlyRow.OffersVnc));
            Assert.Same(vncOnlyRow.VncCommand, vncOnlyRow.OpenCommand);

            var noneRow = assets.Assets.Single(r => r.Name == "no-capability");
            Assert.Equal((false, false, false, false, false), (noneRow.CanSsh, noneRow.CanSftp, noneRow.IsTerminal, noneRow.IsDesktop, noneRow.OffersVnc));
            Assert.False(noneRow.OpenCommand.CanExecute(null));
            window.CaptureRenderedFrame();
            var noneCell = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "no-capability" && t.DataContext is BastionAssetRow);
            var nonePoint = Avalonia.VisualExtensions.TranslatePoint(noneCell, new Avalonia.Point(noneCell.Bounds.Width / 2, noneCell.Bounds.Height / 2), window)!.Value;
            window.MouseMove(nonePoint);
            for (int i = 0; i < 2; i++) { window.MouseDown(nonePoint, MouseButton.Left); window.MouseUp(nonePoint, MouseButton.Left); }
            Settle();
            Assert.Empty(h.Interaction.VendorDesktopsStarted);

            var visibleButtons = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.DataContext is BastionAssetRow).ToList();
            List<string> RowsWith(string content) => visibleButtons.Where(b => b.Content as string == content).Select(b => ((BastionAssetRow)b.DataContext!).Name).ToList();
            Assert.Equal(["only-ssh", "ssh-and-desktop"], RowsWith("SSH"));
            Assert.Equal(["only-sftp"], RowsWith("SFTP"));
            Assert.Equal(["ssh-and-desktop", "only-vnc"], RowsWith("VNC"));
            Assert.Equal(["ssh-and-desktop", "custom-desktop"], RowsWith("远程桌面"));
            // Non-Fort vendor never shows the Mac Windows App "试验" badge.
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Border>(), b => AutomationProperties.GetName(b) == "试验" && b.IsEffectivelyVisible);

            var desktopBtn = visibleButtons.First(b => b.Content as string == "远程桌面");
            var vncBtn = visibleButtons.First(b => b.Content as string == "VNC");
            Assert.Equal("交给堡垒机的客户端（SyntheticSSO）打开远程桌面（双击这一行也可以）", ToolTip.GetTip(desktopBtn));
            Assert.Equal("交给堡垒机的客户端（SyntheticSSO）打开这台机器的 VNC", ToolTip.GetTip(vncBtn));

            hybridRow.DesktopCommand.Execute(null);
            await Pump(() => h.Interaction.VendorDesktopsStarted.Count == 1 && !assets.IsBusy);
            Assert.Equal("已交给堡垒机客户端打开 ssh-and-desktop 的远程桌面", assets.Status);
            hybridRow.VncCommand.Execute(null);
            await Pump(() => h.Interaction.VendorDesktopsStarted.Count == 2 && !assets.IsBusy);
            Assert.Equal("已交给堡垒机客户端打开 ssh-and-desktop 的 VNC", assets.Status);
            Assert.Equal([(Vendor2, false), (Vendor2, true)], h.Interaction.VendorDesktopAsks);
            Assert.Equal([(Vendor2, "synthsso://rdp_ticket_01"), (Vendor2, "synthsso://vnc_ticket_01")], h.Interaction.VendorDesktopsStarted);
            Assert.Empty(h.Interaction.WindowsAppStarted);

            // If Vendor2's portal ever returns a Fort isomp:// address, the per-vendor allow-list blocks it.
            fakePortal.OnDesktop = (_, _, _) => new FortDesktop("0f8fad5b-d9cb-469f-a165-70867728950e", "127.0.0.1", 13389, "127.0.0.1");
            hybridRow.DesktopCommand.Execute(null);
            await Pump(() => !assets.IsBusy && assets.Status.StartsWith("没能启动堡垒机客户端：", StringComparison.Ordinal));
            Assert.Equal("没能启动堡垒机客户端：地址不是 synthsso://", assets.Status);
            Assert.Equal(2, h.Interaction.VendorDesktopsStarted.Count);

            // Switch to the Fort account (with DesktopByWindowsApp off): tips still name IsompSSO.
            h.Interaction.DesktopByWindowsApp = false;
            hub.Selected = hub.Items.Single(i => i.Id == fortAccount.Id);
            var fortAssets = hub.Current!;
            fortAssets.LoginCommand.Execute(null);
            await Pump(() => fortAssets.IsLoggedIn && fortAssets.Assets.Count > 0 && !fortAssets.IsBusy);
            Settle();
            var fortButtons = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.DataContext is BastionAssetRow).ToList();
            Assert.Equal("交给堡垒机的客户端（IsompSSO）打开远程桌面（双击这一行也可以）", ToolTip.GetTip(fortButtons.First(b => b.Content as string == "远程桌面")));
            Assert.Equal("交给堡垒机的客户端（IsompSSO）打开这台机器的 VNC", ToolTip.GetTip(fortButtons.First(b => b.Content as string == "VNC")));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DesktopClientAllowListPerVendorNeverEchoesAddress()
    {
        const string NoClientVendor = "synthetic-no-client";
        var noClientKind = new BastionKind(false, "无本地客户端堡垒机", "不支持桌面客户端", NoClientVendor);
        using var scope2 = BastionVendor.RegisterForTest(Vendor2, Kind2, Spec2);
        using var scopeNoClient = BastionVendor.RegisterForTest(NoClientVendor, noClientKind, desktopClient: null);

        // Default Fort allow-list: only valid isomp:// Base64 up to MaxAddressLength.
        Assert.Null(BastionVendor.ValidateDesktopAddress(BastionVendor.Fort, "isomp://MTI3LjAuMC4xIDEyMDI1"));
        Assert.Null(BastionVendor.ValidateDesktopAddress(Vendor2, "synthsso://ticket_Abc-123"));

        const string SecretToken = "SECRET_ONE_TIME_SID_998877";
        (string Vendor, string Address, string Expected)[] rejected =
        [
            (BastionVendor.Fort, "", "地址不是 isomp://"),
            (BastionVendor.Fort, "isomp://" + new string('A', 4096), "地址不是 isomp://"),
            (BastionVendor.Fort, $"isomp://{SecretToken}\n", "地址不是 isomp://"),
            (BastionVendor.Fort, $"isomp://{SecretToken}\0", "地址不是 isomp://"),
            (BastionVendor.Fort, $"isomp://{SecretToken}!", "地址不是 isomp://"),
            (BastionVendor.Fort, $"synthsso://{SecretToken}", "地址不是 isomp://"),
            (BastionVendor.Fort, $"https://127.0.0.1/{SecretToken}", "地址不是 isomp://"),
            (Vendor2, $"isomp://{SecretToken}", "地址不是 synthsso://"),
            (Vendor2, "synthsso://" + new string('a', 80), "地址不是 synthsso://"),
            (Vendor2, $"synthsso://{SecretToken}\r", "地址不是 synthsso://"),
            (Vendor2, $"synthsso://{SecretToken}==", "地址不是 synthsso://"),
            (NoClientVendor, $"synthsso://{SecretToken}", "当前堡垒机类型不支持启动本地客户端"),
            ("unregistered-vendor", $"isomp://{SecretToken}", "当前堡垒机类型不支持启动本地客户端"),
        ];

        var ui = new DialogInteraction(() => null);
        foreach (var (vendor, address, expected) in rejected)
        {
            string? reason = BastionVendor.ValidateDesktopAddress(vendor, address);
            Assert.Equal(expected, reason);
            Assert.DoesNotContain(SecretToken, reason!);

            string? startReason = await ui.StartDesktopClientAsync(address, vendor);
            Assert.Equal(expected, startReason);
            Assert.DoesNotContain(SecretToken, startReason!);
        }

        Assert.Equal("当前堡垒机类型不支持打开远程桌面或 VNC", ui.DesktopClientMissing(vnc: false, NoClientVendor));
        Assert.Equal("当前堡垒机类型不支持打开远程桌面或 VNC", ui.DesktopClientMissing(vnc: true, NoClientVendor));
        string? v2DesktopMissing = ui.DesktopClientMissing(vnc: false, Vendor2);
        string? v2VncMissing = ui.DesktopClientMissing(vnc: true, Vendor2);
        Assert.Contains("SyntheticSSO", v2DesktopMissing!);
        Assert.Contains("SyntheticSSO", v2VncMissing!);
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal("Mac 上还不能打开远程桌面：远程桌面要交给堡垒机的客户端（SyntheticSSO）打开，只能在 Windows 上用", v2DesktopMissing);
            Assert.Equal("Mac 上还不能打开 VNC：VNC 要交给堡垒机的客户端（SyntheticSSO）打开，只能在 Windows 上用", v2VncMissing);
        }
    }

    [Fact]
    public void DefaultFortTicketRoundTripsUnchangedAndDedupUsesDecodedCredentials()
    {
        const string Sid = "0f8fad5b-d9cb-469f-a165-70867728950e";
        var defaultTicket = new FortTicket(Sid, "127.0.0.1", 2222, "192.0.2.5");
        string defaultUrl = MainWindowViewModel.BastionLaunchUrl(defaultTicket, files: false);
        var defaultPlan = LaunchPlan.Parse(["--entry=xshell", "-newtab", "synthetic-01", "-url", defaultUrl]);
        Assert.Equal("", defaultPlan.Error);
        Assert.Equal(("ssh", "127.0.0.1", 2222, Sid, "''", true),
            (defaultPlan.Connection!.Protocol, defaultPlan.Connection.Host, defaultPlan.Connection.Port, defaultPlan.Connection.User, defaultPlan.Connection.Password, defaultPlan.Connection.HasPassword));

        foreach (var (rawHost, parsedHost) in new[] { ("127.0.0.1", "127.0.0.1"), ("bastion.example", "bastion.example"), ("2001:db8::1", "2001:db8::1"), ("[2001:db8::1]", "2001:db8::1"), ("::1", "::1") })
        {
            var hostPlan = LaunchPlan.Parse(["--entry=xftp", "-newtab", "host-ok", "-url", MainWindowViewModel.BastionLaunchUrl(new FortTicket(Sid, rawHost, 2222, "127.0.0.1"), files: true)]);
            Assert.Equal("", hostPlan.Error);
            Assert.Equal(("sftp", parsedHost, 2222, Sid, "''"),
                (hostPlan.Connection!.Protocol, hostPlan.Connection.Host, hostPlan.Connection.Port, hostPlan.Connection.User, hostPlan.Connection.Password));
        }

        const string SpecialSid = "u:1@h/p\\q?k=v#f%25 'x";
        const string SpecialPw = "p:2@w/s\\b?q#h%zz 'y";
        string specialUrl = MainWindowViewModel.BastionLaunchUrl(new FortTicket(SpecialSid, "127.0.0.1", 2222, "127.0.0.1", SpecialPw), files: false);
        var specialPlan = LaunchPlan.Parse(["--entry=xshell", "-newtab", "special", "-url", specialUrl]);
        Assert.Equal("", specialPlan.Error);
        Assert.Equal((SpecialSid, SpecialPw, true), (specialPlan.Connection!.User, specialPlan.Connection.Password, specialPlan.Connection.HasPassword));

        // LaunchGate deduplicates by the decoded credentials, regardless of hex case in percent-encoding.
        using var gate = new LaunchGate();
        var lowerHexPlan = LaunchPlan.Parse(["--entry=xshell", "-newtab", "other-title", "-url", specialUrl.Replace("%3A", "%3a", StringComparison.Ordinal)]);
        Assert.True(gate.Accept(specialPlan, TimeSpan.FromSeconds(1)));
        Assert.False(gate.Accept(lowerHexPlan, TimeSpan.FromSeconds(2)));
        var emptyPwPlan = LaunchPlan.Parse(["--entry=xshell", "-newtab", "empty", "-url", MainWindowViewModel.BastionLaunchUrl(new FortTicket(SpecialSid, "127.0.0.1", 2222, "127.0.0.1", ""), files: false)]);
        Assert.Equal((SpecialSid, "", true), (emptyPwPlan.Connection!.User, emptyPwPlan.Connection.Password, emptyPwPlan.Connection.HasPassword));
        Assert.True(gate.Accept(emptyPwPlan, TimeSpan.FromSeconds(2)));
    }

    [AvaloniaFact]
    public async Task SpecialAndEmptyTicketCredentialsOpenLoopbackSshSession()
    {
        const string SpecialUser = "tk:u@1/a\\b?c#d%25 'z";
        const string SpecialPw = "pw:p@2/x\\y?m#n%zz 'w";
        using var sshSpecial = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_ACCEPT_USER"] = SpecialUser,
            ["FIXTURE_ACCEPT_PASSWORD"] = SpecialPw,
        });
        using var sshEmpty = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_ACCEPT_USER"] = "empty:sid@host/path",
            ["FIXTURE_ACCEPT_PASSWORD"] = "",
        });
        using var h = new StudioHarness();

        string specialOutcome = await h.Model.OpenBastionTicketAsync(
            new FortTicket(SpecialUser, "127.0.0.1", sshSpecial.Port, "127.0.0.1", SpecialPw), files: false, "特殊凭据机器");
        Assert.Equal("已打开 特殊凭据机器（SSH）", specialOutcome);
        Assert.Equal([SpecialUser], sshSpecial.Stats().GetProperty("acceptedUsers").EnumerateArray().Select(u => u.GetString()));

        string emptyOutcome = await h.Model.OpenBastionTicketAsync(
            new FortTicket("empty:sid@host/path", "127.0.0.1", sshEmpty.Port, "127.0.0.1", ""), files: false, "空密码机器");
        Assert.Equal("已打开 空密码机器（SSH）", emptyOutcome);
        Assert.Empty(h.Interaction.Challenges);
        Assert.Equal(["empty:sid@host/path"], sshEmpty.Stats().GetProperty("acceptedUsers").EnumerateArray().Select(u => u.GetString()));

        foreach (var w in h.Model.Workspaces.ToList()) h.Model.Close(w);
    }

    [AvaloniaFact]
    public async Task ControlCharactersInTicketAreRejectedWithoutOpeningWorkspace()
    {
        using var h = new StudioHarness();
        const string SecretPiece = "SECRET_TICKET_VALUE";
        char[] controls = ['\r', '\n', '\0', '\t', '\x1b'];
        var badTickets = new List<FortTicket>
        {
            new("", "127.0.0.1", 22, "127.0.0.1"),
            new(new string('u', 4097), "127.0.0.1", 22, "127.0.0.1"),
            new("sid", "127.0.0.1", 22, "127.0.0.1", new string('p', 4097)),
            new("sid", "", 22, "127.0.0.1"),
            new("sid", new string('h', 256), 22, "127.0.0.1"),
            new(SecretPiece, "evil@127.0.0.1", 22, "127.0.0.1"),
            new(SecretPiece, "[2001:db8::1]@127.0.0.1", 22, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1/path", 22, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1?a=1", 22, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1#frag", 22, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1:22", 22, "127.0.0.1"),
            new(SecretPiece, "fe80::1%lo0", 22, "127.0.0.1"),
            new(SecretPiece, "[127.0.0.1]", 22, "127.0.0.1"),
            new(SecretPiece, "[[2001:db8::1]]", 22, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1 ", 22, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1", 0, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1", -1, "127.0.0.1"),
            new(SecretPiece, "127.0.0.1", 65536, "127.0.0.1"),
        };
        foreach (char c in controls)
        {
            badTickets.Add(new FortTicket($"{SecretPiece}{c}x", "127.0.0.1", 22, "127.0.0.1"));
            badTickets.Add(new FortTicket("sid", "127.0.0.1", 22, "127.0.0.1", $"{SecretPiece}{c}p"));
            badTickets.Add(new FortTicket("sid", $"127.0.0.1{c}", 22, "127.0.0.1"));
        }

        foreach (var bad in badTickets)
        {
            var ex = await Assert.ThrowsAsync<FortPortalException>(() => h.Model.OpenBastionTicketAsync(bad, files: false, "拒绝会话"));
            Assert.Equal("堡垒机给出的会话包含无效字符", ex.Message);
            Assert.DoesNotContain(SecretPiece, ex.Message);
            Assert.DoesNotContain("evil", ex.Message);
        }
        Assert.Empty(h.Model.Workspaces);
    }

    [Fact]
    public async Task DirectFortAccountNamedDollarUserKeepsBackwardCompatibility()
    {
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1" });
        using var portal = new FortPortal(new Uri($"https://127.0.0.1:{fort.Port}/fort/login"), fort.Fingerprint);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await portal.LoginAsync("", "synthetic-user", "synthetic-password", _ => Task.FromResult<string?>(null), ct.Token);
        var asset = Assert.Single((await portal.ListAsync("synthetic-01", 1, 10, ct.Token)).Assets);
        string userId = asset.Accounts.Single(a => a.Name == "$user").Id;
        // Directly constructed without setting AsksForCredentials: FortPortal.OpenAsync still treats "$user" as typed credentials.
        var directUser = new FortAccount(userId, "$user");
        Assert.False(directUser.AsksForCredentials);
        bool? fixedName = null;
        var ticket = await portal.OpenAsync(asset, directUser, files: false, (_, f, _) => { fixedName = f; return Task.FromResult<FortCredentials?>(new("root", "synthetic-target")); }, ct.Token);
        Assert.False(fixedName);
        Assert.Equal("0f8fad5b-d9cb-469f-a165-70867728950e", ticket.Sid);
        var stats = fort.Stats();
        Assert.Empty(stats.GetProperty("noPass").EnumerateArray());
        Assert.Equal(["root"], stats.GetProperty("credentials").EnumerateArray().Select(c => c.GetString()));
    }
}
