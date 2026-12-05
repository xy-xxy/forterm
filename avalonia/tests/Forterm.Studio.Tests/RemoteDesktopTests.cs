using System.Text;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.Services.Bastion;
using Forterm.Studio.ViewModels;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>The remote desktop of a Windows machine on the tenantless fort portal (recorded 2026-12-01; the page's
/// <c>sso-list.js</c> for what the recording does not show), against the stand-in portal with FORT_WINDOWS=1: the calls in
/// the page's order, the fields of its two requests, the sid handed to the vendor's client as the page's isomp:// address.
/// Everything is on 127.0.0.1; no client is started.</summary>
public sealed class RemoteDesktopTests
{
    internal const string User = "synthetic-user", Password = "synthetic-password", Sid = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const string Screen = "1600*900";

    static Task<string?> NoCode(CancellationToken _) => throw new Xunit.Sdk.XunitException("this portal asks for no code");
    static Task<FortCredentials?> NoQuestion(FortAccount a, bool fixedName, CancellationToken _) => throw new Xunit.Sdk.XunitException("nothing should be asked for " + a.Name);

    internal static LoopbackFixture Fort(params (string Name, string Value)[] settings)
    {
        var environment = new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1", ["FORT_WINDOWS"] = "1", ["FORT_SID"] = Sid };
        foreach (var (name, value) in settings) environment[name] = value;
        return LoopbackFixture.Fort(environment);
    }

    static FortPortal Portal(LoopbackFixture fort) => new(new Uri($"https://127.0.0.1:{fort.Port}/fort/login"), fort.Fingerprint);
    static List<string> Strings(LoopbackFixture fort, string name) => fort.Stats().GetProperty(name).EnumerateArray().Select(c => c.GetString()!).ToList();
    internal static List<JsonElement> Desktops(LoopbackFixture fort) => fort.Stats().GetProperty("desktops").EnumerateArray().ToList();
    static FortAccount Named(FortAsset asset, string name) => asset.Accounts.Single(a => a.Name == name);

    static void Clean(LoopbackFixture fort)
    {
        var stats = fort.Stats();
        Assert.Empty(stats.GetProperty("badSignature").EnumerateArray());
        Assert.Empty(stats.GetProperty("badToken").EnumerateArray());
        Assert.Empty(stats.GetProperty("unsigned").EnumerateArray());
        Assert.Empty(stats.GetProperty("strangers").EnumerateArray());
    }

    static async Task<(FortPortal Portal, FortAsset Asset)> SignedIn(LoopbackFixture fort, CancellationToken ct)
    {
        var portal = Portal(fort);
        await portal.LoginAsync("", User, Password, NoCode, ct);
        var asset = Assert.Single((await portal.ListAsync("synthetic-win-31", 1, 10, ct)).Assets);
        return (portal, asset);
    }

    /// <summary>The recording: an account the portal keeps no password for (<c>is_no_pass</c> true) is asked its password,
    /// with the name filled in as the page fills it, and the page's getSsoVncData is sent with the screen's size.</summary>
    [Fact]
    public async Task AWindowsMachineOpensAsTheRecordingShows()
    {
        using var fort = Fort(("FORT_FAIL", "no-pass"), ("FORT_RDP_PORT", "12999"));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        Assert.Equal((FortPortal.WindowsType, "192.0.2.31"), (asset.TypeId, asset.Ip));
        Assert.Equal(["Administrator", "$user", "corp/admin", "$aduser", "$user(local)", "$anonymous"], asset.Accounts.Select(a => a.Name));
        int before = Strings(fort, "calls").Count;
        var asked = new List<(string Name, bool Fixed)>();
        Task<FortCredentials?> Ask(FortAccount a, bool fixedName, CancellationToken _) { asked.Add((a.Name, fixedName)); return Task.FromResult<FortCredentials?>(new("ignored", "synthetic-target")); }

        var desktop = await portal.OpenDesktopAsync(asset, Named(asset, "Administrator"), Screen, Ask, ct.Token);
        Assert.Equal((Sid, "127.0.0.1", 12999, "192.0.2.31"), (desktop.Sid, desktop.Host, desktop.Port, desktop.Target));
        Assert.Equal("isomp://MTI3LjAuMC4xIDEyOTk5IG1zdHNjIDBmOGZhZDViLWQ5Y2ItNDY5Zi1hMTY1LTcwODY3NzI4OTUwZSByZHAgMTkyLjAuMi4zMQ==", desktop.ClientAddress);
        Assert.Equal($"127.0.0.1 12999 mstsc {Sid} rdp 192.0.2.31", Encoding.UTF8.GetString(Convert.FromBase64String(desktop.ClientAddress["isomp://".Length..])));
        // In the page's order (get_rdp_version is what it asks as it opens), and the sid registered without an action token.
        Assert.Equal(["POST sso/get_rdp_version", "POST sso/get_operator_client_by_resource", "POST resource/select_resource", "POST resource/get_saved_rdp", "POST sso/is_no_pass",
            "POST equipment/get_super_ip", "POST sso/get_sso_graphic", "POST process/set_double_approval_sid"], Strings(fort, "calls").Skip(before));
        Assert.Equal([("Administrator", true)], asked);
        var sent = Assert.Single(Desktops(fort));
        Assert.True(sent.GetProperty("typed").GetBoolean());
        Assert.Equal(Screen, sent.GetProperty("resolution").GetString());
        Assert.Equal(["3"], Strings(fort, "rdpCodes"));

        // A preset name with "/" is filled in with a backslash; $aduser whose password is asked goes the same way.
        await portal.OpenDesktopAsync(asset, Named(asset, "corp/admin"), Screen, Ask, ct.Token);
        await portal.OpenDesktopAsync(asset, Named(asset, "$aduser"), Screen, Ask, ct.Token);
        Assert.Equal(["Administrator", "corp\\admin", "$aduser"], Strings(fort, "credentials"));
        // The question names the account as the page's does, as it is sent.
        Assert.Equal([("Administrator", true), ("corp\\admin", true), ("$aduser", true)], asked);
        Assert.Equal(3, fort.Stats().GetProperty("registered").GetArrayLength());
        // SSH is not what this machine offers.
        var ssh = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenAsync(asset, Named(asset, "Administrator"), files: false, NoQuestion, ct.Token));
        Assert.Contains("没有开放 SSH", ssh.Message);
        Clean(fort);
    }

    /// <summary>Only in the script: where the portal keeps the password, nothing is asked and the page's getSsoGraphicData
    /// goes with "undefined", the machine's codes and its choices as they first are; <c>$user</c> and <c>$user(local)</c>
    /// ask the account and the password; <c>$aduser</c> without an AD login stops with the page's words.</summary>
    [Fact]
    public async Task EachAccountGoesTheWayThePageSendsIt()
    {
        using var fort = Fort();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        var kept = await portal.OpenDesktopAsync(asset, Named(asset, "Administrator"), Screen, NoQuestion, ct.Token);
        Assert.Equal((Sid, 12025), (kept.Sid, kept.Port));
        var asked = new List<bool>();
        Task<FortCredentials?> Typed(FortAccount a, bool fixedName, CancellationToken _) { asked.Add(fixedName); return Task.FromResult<FortCredentials?>(new("root", "synthetic-target")); }
        await portal.OpenDesktopAsync(asset, Named(asset, "$user"), Screen, Typed, ct.Token);
        await portal.OpenDesktopAsync(asset, Named(asset, "$user(local)"), Screen, Typed, ct.Token);
        await portal.OpenDesktopAsync(asset, Named(asset, "$anonymous"), Screen, Typed, ct.Token);
        Assert.Equal([false, false, false], asked);
        Assert.Equal(["root", "root", "root"], Strings(fort, "credentials"));
        Assert.Equal([false, true, true, true], Desktops(fort).Select(d => d.GetProperty("typed").GetBoolean()));
        Assert.Equal(["adap", Screen, Screen, Screen], Desktops(fort).Select(d => d.GetProperty("resolution").GetString()));
        // $user asks nothing of the portal before the question.
        Assert.Equal(1, Strings(fort, "noPass").Count);

        int sessions = Strings(fort, "calls").Count(c => c == "POST sso/get_sso_graphic");
        var ad = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenDesktopAsync(asset, Named(asset, "$aduser"), Screen, NoQuestion, ct.Token));
        Assert.Equal("必须使用AD域认证登录后才可以使用$aduser进行单点登录。", ad.Message);
        // A question left unanswered or without a password opens nothing.
        var cancelled = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenDesktopAsync(asset, Named(asset, "$user"), Screen, (_, _, _) => Task.FromResult<FortCredentials?>(null), ct.Token));
        Assert.Contains("没有打开", cancelled.Message);
        var empty = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenDesktopAsync(asset, Named(asset, "$user"), Screen, (_, _, _) => Task.FromResult<FortCredentials?>(new("root", "")), ct.Token));
        Assert.Contains("密码不能为空", empty.Message);
        Assert.Equal(sessions, Strings(fort, "calls").Count(c => c == "POST sso/get_sso_graphic"));
        Assert.Equal(4, fort.Stats().GetProperty("registered").GetArrayLength());
        Clean(fort);
    }

    /// <summary><c>is_no_pass</c> as the page compares it, <c>1 == isNoPass</c>: true, 1 and "1" ask the password; "true"
    /// (a string) does not, nor do false, 0 and null.</summary>
    [Theory]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("\"1\"", true)]
    [InlineData("\"true\"", false)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("null", false)]
    public async Task IsNoPassIsComparedAsThePageComparesIt(string answer, bool asks)
    {
        using var fort = Fort(("FORT_NO_PASS_VALUE", answer));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        int asked = 0;
        var desktop = await portal.OpenDesktopAsync(asset, Named(asset, "Administrator"), Screen, (_, _, _) => { asked++; return Task.FromResult<FortCredentials?>(new("x", "synthetic-target")); }, ct.Token);
        Assert.Equal(Sid, desktop.Sid);
        Assert.Equal(asks ? 1 : 0, asked);
        Assert.Equal(asks, Assert.Single(Desktops(fort)).GetProperty("typed").GetBoolean());
        Clean(fort);
    }

    /// <summary><c>$aduser</c> without a question goes on only after an AD login of the user (the page's check of
    /// <c>userLoginMethod</c>); otherwise the page's words, and nothing is sent.</summary>
    [Theory]
    [InlineData("8-", true)]
    [InlineData("128-8", true)]
    [InlineData("128-2-8", true)]
    [InlineData("128-2-3-8", false)]
    [InlineData("2-", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    public async Task AnAduserGoesOnOnlyAfterAnAdLogin(string method, bool opens)
    {
        using var fort = Fort(("FORT_LOGIN_METHOD", method));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        if (opens) Assert.Equal(Sid, (await portal.OpenDesktopAsync(asset, Named(asset, "$aduser"), Screen, NoQuestion, ct.Token)).Sid);
        else Assert.Equal("必须使用AD域认证登录后才可以使用$aduser进行单点登录。", (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenDesktopAsync(asset, Named(asset, "$aduser"), Screen, NoQuestion, ct.Token))).Message);
        Assert.Equal(opens ? 1 : 0, Strings(fort, "calls").Count(c => c == "POST sso/get_sso_graphic"));
        Clean(fort);
    }

    /// <summary>The machine's RDP code as getRdpCode reads it (null, "null" and missing are "0"), and what get_saved_rdp
    /// gives as the page joins it (a refusal there is passed over, as the page only shows it).</summary>
    [Theory]
    [InlineData("3", "", "3")]
    [InlineData("null", "", "0")]
    [InlineData("missing", "", "0")]
    [InlineData("3", "saved-rdp", "3")]
    public async Task TheMachinesRdpSettingsAreReadAsThePageReadsThem(string code, string fail, string asked)
    {
        using var fort = Fort(("FORT_RDP_CODE", code), ("FORT_FAIL", fail));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        var desktop = await portal.OpenDesktopAsync(asset, Named(asset, "Administrator"), Screen, NoQuestion, ct.Token);
        Assert.Equal(Sid, desktop.Sid);
        Assert.Equal([asked], Strings(fort, "rdpCodes"));
        Clean(fort);
    }

    /// <summary>What stops a remote desktop, and how far it got: the older way of the portal, a machine without RDP, an
    /// answer that is not a remote desktop or whose address the client would split, a port that is none; a vip elsewhere
    /// and a missing port (the page's 12025) open.</summary>
    [Theory]
    [InlineData("FORT_RDP_VERSION", "0", "选择访问控制", "POST sso/get_rdp_version", 0, "", 0)]
    [InlineData("FORT_FAIL", "no-rdp", "没有开放远程桌面", "POST sso/get_operator_client_by_resource", 0, "", 0)]
    [InlineData("FORT_FAIL", "rdp-protocol", "不是远程桌面会话", "POST sso/get_sso_graphic", 0, "", 0)]
    [InlineData("FORT_FAIL", "rdp-target", "目标地址不是预期的格式", "POST sso/get_sso_graphic", 0, "", 0)]
    [InlineData("FORT_RDP_PORT", "70000", "远程桌面端口不对", null, 0, "", 0)]
    [InlineData("FORT_RDP_PORT", "12a", "远程桌面端口不对", null, 0, "", 0)]
    [InlineData("FORT_RDP_PORT", "none", null, "POST process/set_double_approval_sid", 1, "127.0.0.1", 12025)]
    [InlineData("FORT_VIP", "192.0.2.200", null, "POST process/set_double_approval_sid", 1, "192.0.2.200", 12025)]
    public async Task WhatStopsARemoteDesktop(string setting, string value, string? said, string? last, int registered, string host, int port)
    {
        using var fort = Fort((setting, value));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        int before = Strings(fort, "calls").Count;
        if (said == null)
        {
            var desktop = await portal.OpenDesktopAsync(asset, Named(asset, "Administrator"), Screen, NoQuestion, ct.Token);
            Assert.Equal((host, port), (desktop.Host, desktop.Port));
        }
        else Assert.Contains(said, (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenDesktopAsync(asset, Named(asset, "Administrator"), Screen, NoQuestion, ct.Token))).Message);
        var calls = Strings(fort, "calls").Skip(before).ToList();
        Assert.Equal(last, calls.LastOrDefault());
        Assert.Equal(registered, fort.Stats().GetProperty("registered").GetArrayLength());
        Clean(fort);
    }

    /// <summary>The portal with a tenant has no recording of a remote desktop: it is said, and nothing is sent.</summary>
    [Fact]
    public async Task ThePortalWithATenantHasNoRemoteDesktopYet()
    {
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_WINDOWS"] = "1" });
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var seed = Totp.DecodeBase32("JBSWY3DPEHPK3PXP");
        await portal.LoginAsync("synthetic-tenant", User, Password, _ => Task.FromResult<string?>(Totp.Generate(seed, new TotpParameters(), DateTimeOffset.UtcNow).Code), ct.Token);
        var asset = Assert.Single((await portal.ListAsync("synthetic-win-31", 1, 10, ct.Token)).Assets);
        Assert.Equal(FortPortal.WindowsType, asset.TypeId);
        int before = Strings(fort, "calls").Count;
        var refused = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenDesktopAsync(asset, asset.Accounts[0], Screen, NoQuestion, ct.Token));
        Assert.Contains("还没有适配远程桌面", refused.Message);
        Assert.Equal(before, Strings(fort, "calls").Count);
    }

    /// <summary>JavaScript's replace with a string replaces the first only: the page's first "\" to "/" and then first "/"
    /// to "\".</summary>
    [Theory]
    [InlineData("Administrator", "Administrator")]
    [InlineData("corp/admin", "corp\\admin")]
    [InlineData("corp\\admin", "corp\\admin")]
    [InlineData("a/b/c", "a\\b/c")]
    [InlineData("a\\b\\c", "a\\b\\c")]
    [InlineData("a/b\\c", "a\\b/c")]
    [InlineData("", "")]
    public void APresetNameIsFilledInAsThePageFillsIt(string name, string filled) => Assert.Equal(filled, FortPortal.PageFill(name));

    // ---------- the "堡垒机" tab ----------

    internal static async Task Pump(Func<bool> until, int seconds = 15)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
    }

    internal static async Task<BastionAccount> Account(StudioHarness h, LoopbackFixture fort)
    {
        var account = new BastionAccount { Name = "合成堡垒机", PortalUrl = $"https://127.0.0.1:{fort.Port}/fort/login", TenantName = "", Username = User, HasPassword = true, CertificatePin = fort.Fingerprint };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "password", Password, CancellationToken.None);
        h.Model.Accounts.Upsert(account);
        return account;
    }

    internal static async Task<BastionAssetsViewModel> Machines(StudioHarness h, BastionAccount account, string query)
    {
        var assets = new BastionAssetsViewModel(account, h.Model.Accounts, h.Credentials, h.Interaction, (_, _, title) => Task.FromResult("已打开 " + title));
        assets.LoginCommand.Execute(null);
        await Pump(() => assets.IsLoggedIn && assets.Assets.Count > 0 && !assets.IsBusy);
        Assert.True(assets.IsLoggedIn, assets.Status);
        assets.Query = query;
        assets.SearchCommand.Execute(null);
        await Pump(() => assets.Assets.Count == 1 && !assets.IsBusy);
        return assets;
    }

    /// <summary>A Windows machine's row offers its remote desktop (also on a double click): nothing is sent before the vendor's
    /// client is known to be there; then its address goes to that client, and what came of it is said.</summary>
    [AvaloniaFact]
    public async Task TheRowHandsTheRemoteDesktopToTheVendorsClient()
    {
        using var fort = Fort();
        using var h = new StudioHarness(new ScriptedInteraction(["root", "synthetic-target"]));
        var account = await Account(h, fort);
        using var assets = await Machines(h, account, "synthetic-win-31");
        var row = Assert.Single(assets.Assets);
        Assert.True(row.IsDesktop);
        Assert.False(row.IsTerminal);
        Assert.Same(row.DesktopCommand, row.OpenCommand);
        Assert.Equal("account:Administrator", row.Choice!.Key);

        h.Interaction.DesktopMissing = "这台电脑上没有装堡垒机的客户端";
        row.DesktopCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.Equal("这台电脑上没有装堡垒机的客户端", assets.Status);
        Assert.Equal(0, fort.Stats().GetProperty("rdpVersions").GetInt32());
        Assert.Empty(h.Interaction.DesktopsStarted);

        h.Interaction.DesktopMissing = null;
        row.OpenCommand.Execute(null);
        await Pump(() => h.Interaction.DesktopsStarted.Count == 1 && !assets.IsBusy);
        Assert.Equal("isomp://MTI3LjAuMC4xIDEyMDI1IG1zdHNjIDBmOGZhZDViLWQ5Y2ItNDY5Zi1hMTY1LTcwODY3NzI4OTUwZSByZHAgMTkyLjAuMi4zMQ==", Assert.Single(h.Interaction.DesktopsStarted));
        Assert.Equal("已交给堡垒机客户端打开 synthetic-win-31 的远程桌面", assets.Status);
        Assert.Empty(h.Interaction.Challenges);

        // $user: the account and password are asked, and the screen's size goes with them.
        row.Choice = row.Choices.Single(c => c.Key == "ask");
        h.Interaction.DesktopStartFails = "找不到应用程序";
        row.DesktopCommand.Execute(null);
        await Pump(() => h.Interaction.DesktopsStarted.Count == 2 && !assets.IsBusy);
        Assert.Equal("没能启动堡垒机客户端：找不到应用程序", assets.Status);
        Assert.Single(h.Interaction.Challenges);
        Assert.Equal(["adap", h.Interaction.Screen], Desktops(fort).Select(d => d.GetProperty("resolution").GetString()));
        Assert.Equal(["root"], Strings(fort, "credentials"));
        Assert.Equal(2, fort.Stats().GetProperty("registered").GetArrayLength());
        Clean(fort);

        // A refusal of the portal is said, and the client is not started.
        row.Choice = row.Choices.Single(c => c.Key == "account:$aduser");
        row.DesktopCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.Equal("必须使用AD域认证登录后才可以使用$aduser进行单点登录。", assets.Status);
        Assert.Equal(2, h.Interaction.DesktopsStarted.Count);
    }

    /// <summary>Locked while the portal answered: the client is not started behind the lock screen.</summary>
    [AvaloniaFact]
    public async Task NothingIsStartedAfterTheProgramLocked()
    {
        AppLock.ForgetForTest();
        using var fort = Fort();
        using var h = new StudioHarness(new ScriptedInteraction(["root", "synthetic-target"]));
        try
        {
            var account = await Account(h, fort);
            using var assets = await Machines(h, account, "synthetic-win-31");
            var row = Assert.Single(assets.Assets);
            row.Choice = row.Choices.Single(c => c.Key == "ask");
            Assert.Null(await AppLock.SetPasswordAsync("", "abcd"));
            h.Interaction.OnAsk = async () => Assert.Null(await AppLock.LockAsync());
            row.DesktopCommand.Execute(null);
            await Pump(() => !assets.IsBusy && Desktops(fort).Count == 1);
            Assert.True(AppLock.IsLocked);
            Assert.Empty(h.Interaction.DesktopsStarted);
            Assert.Equal("锁屏了，synthetic-win-31 的远程桌面没有打开（请重新打开）", assets.Status);
        }
        finally { AppLock.ForgetForTest(); }
    }

    /// <summary>On the portal with a tenant (no remote desktop there yet) a Windows machine's row stays as it was.</summary>
    [AvaloniaFact]
    public async Task OnThePortalWithATenantAWindowsRowStaysAsItWas()
    {
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_WINDOWS"] = "1" });
        using var h = new StudioHarness();
        var account = (await Account(h, fort)) with { TenantName = "synthetic-tenant", HasSeed = true };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "seed", "JBSWY3DPEHPK3PXP", CancellationToken.None);
        h.Model.Accounts.Upsert(account);
        using var assets = await Machines(h, account, "synthetic-win-31");
        var row = Assert.Single(assets.Assets);
        Assert.Equal(FortPortal.WindowsType, row.Asset.TypeId);
        Assert.False(row.IsDesktop);
        Assert.True(row.IsTerminal);
        Assert.Same(row.SshCommand, row.OpenCommand);
    }

    /// <summary>Drawn in the main window: a Windows machine shows "远程桌面" where the others show SSH and SFTP.</summary>
    [AvaloniaFact]
    public async Task AWindowsMachineShowsItsRemoteDesktopButton()
    {
        using var fort = Fort();
        using var h = new StudioHarness();
        var window = new Forterm.Studio.Views.MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        try
        {
            h.Model.Home.ShowBastions();
            await Account(h, fort);
            Dispatcher.UIThread.RunJobs();
            var assets = h.Model.Bastions.Current!;
            assets.LoginCommand.Execute(null);
            await Pump(() => assets.IsLoggedIn && assets.Assets.Count > 0 && !assets.IsBusy);
            Assert.True(assets.Assets.Take(3).All(a => a.IsDesktop) && assets.Assets.Skip(3).All(a => a.IsTerminal));
            Settle();
            List<string> Shown(string name) => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Button>()
                .Where(b => b.Content as string == name && b.IsEffectivelyVisible && b.DataContext is BastionAssetRow).Select(b => ((BastionAssetRow)b.DataContext!).Name).ToList();
            var desktops = Shown("远程桌面");
            Assert.NotEmpty(desktops);
            Assert.All(desktops, n => Assert.StartsWith("synthetic-win-", n, StringComparison.Ordinal));
            Assert.DoesNotContain(Shown("SSH").Concat(Shown("SFTP")), n => n.StartsWith("synthetic-win-", StringComparison.Ordinal));
            Assert.NotEmpty(Shown("SSH"));
            var button = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Button>().First(b => b.Content as string == "远程桌面" && b.IsEffectivelyVisible);
            Assert.True(Avalonia.VisualExtensions.TranslatePoint(button, new Avalonia.Point(button.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width, "远程桌面 outside the window");
            Assert.True(button.Bounds.Width >= 60, "远程桌面 is cut");
            // Not on a Mac (the trial): no "试验" beside it, and its tip names the vendor's client.
            Assert.DoesNotContain(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Border>(), b => Avalonia.Automation.AutomationProperties.GetName(b) == "试验" && b.IsEffectivelyVisible);
            Assert.Equal("交给堡垒机的客户端（IsompSSO）打开远程桌面（双击这一行也可以）", Avalonia.Controls.ToolTip.GetTip(button));
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "bastion-tab-desktop.png"));
        }
        finally { window.Close(); }
    }
}
