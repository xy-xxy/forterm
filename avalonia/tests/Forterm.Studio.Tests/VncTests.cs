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

/// <summary>Studio 0.4.0-alpha.27: the VNC of a machine on the tenantless fort portal (user 2026-12-02; recorded that day on
/// a Linux machine, the page's <c>sso-list.js</c> for what the recording does not show), against the stand-in portal with
/// FORT_VNC=1: the calls in the page's order, the fields of its getSsoVncData, and the sid handed to the vendor's client
/// as the page's getSsoClient does it: like a remote desktop ("mstsc", the remote desktop port), with "vnc".
/// Everything is on 127.0.0.1; no client is started.</summary>
public sealed class VncTests
{
    const string User = "synthetic-user", Password = "synthetic-password", Sid = "0f8fad5b-d9cb-469f-a165-70867728950e";
    const string Screen = "1600*900";

    static Task<string?> NoCode(CancellationToken _) => throw new Xunit.Sdk.XunitException("this portal asks for no code");
    static Task<FortCredentials?> NoQuestion(FortAccount a, bool fixedName, CancellationToken _) => throw new Xunit.Sdk.XunitException("nothing should be asked for " + a.Name);

    static LoopbackFixture Fort(params (string Name, string Value)[] settings)
    {
        var environment = new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1", ["FORT_VNC"] = "1", ["FORT_SID"] = Sid };
        foreach (var (name, value) in settings) environment[name] = value;
        return LoopbackFixture.Fort(environment);
    }

    static FortPortal Portal(LoopbackFixture fort) => new(new Uri($"https://127.0.0.1:{fort.Port}/fort/login"), fort.Fingerprint);
    static List<string> Strings(LoopbackFixture fort, string name) => fort.Stats().GetProperty(name).EnumerateArray().Select(c => c.GetString()!).ToList();
    static List<JsonElement> Vncs(LoopbackFixture fort) => fort.Stats().GetProperty("vncs").EnumerateArray().ToList();
    static FortAccount Named(FortAsset asset, string name) => asset.Accounts.Single(a => a.Name == name);
    static string Plain(FortDesktop desktop) => Encoding.UTF8.GetString(Convert.FromBase64String(desktop.ClientAddress["isomp://".Length..]));

    static void Clean(LoopbackFixture fort)
    {
        var stats = fort.Stats();
        Assert.Empty(stats.GetProperty("badSignature").EnumerateArray());
        Assert.Empty(stats.GetProperty("badToken").EnumerateArray());
        Assert.Empty(stats.GetProperty("unsigned").EnumerateArray());
        Assert.Empty(stats.GetProperty("strangers").EnumerateArray());
    }

    static async Task<(FortPortal Portal, FortAsset Asset)> SignedIn(LoopbackFixture fort, CancellationToken ct, string name = "synthetic-01")
    {
        var portal = Portal(fort);
        await portal.LoginAsync("", User, Password, NoCode, ct);
        var asset = Assert.Single((await portal.ListAsync(name, 1, 10, ct)).Assets);
        return (portal, asset);
    }

    /// <summary>The recording: <c>$user</c> asks the target's account and password (no <c>is_no_pass</c>), then the vip,
    /// getSsoVncData's eleven fields from the "vnc" client, the sid registered; the address is the page's.</summary>
    [Fact]
    public async Task AMachinesVncOpensAsTheRecordingShows()
    {
        using var fort = Fort(("FORT_RDP_PORT", "12999"));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        Assert.Equal(("1000000000076", "192.0.2.1"), (asset.TypeId, asset.Ip));
        int before = Strings(fort, "calls").Count;
        var asked = new List<(string Name, bool Fixed)>();
        Task<FortCredentials?> Ask(FortAccount a, bool fixedName, CancellationToken _) { asked.Add((a.Name, fixedName)); return Task.FromResult<FortCredentials?>(new("root", "synthetic-target")); }

        var desktop = await portal.OpenVncAsync(asset, Named(asset, "$user"), Screen, Ask, ct.Token);
        Assert.Equal((Sid, "127.0.0.1", 12999, "192.0.2.1", "vnc"), (desktop.Sid, desktop.Host, desktop.Port, desktop.Target, desktop.Protocol));
        Assert.Equal($"127.0.0.1 12999 mstsc {Sid} vnc 192.0.2.1", Plain(desktop));
        Assert.Equal("isomp://MTI3LjAuMC4xIDEyOTk5IG1zdHNjIDBmOGZhZDViLWQ5Y2ItNDY5Zi1hMTY1LTcwODY3NzI4OTUwZSB2bmMgMTkyLjAuMi4x", desktop.ClientAddress);
        Assert.Equal(["POST sso/get_rdp_version", "POST sso/get_operator_client_by_resource", "POST equipment/get_super_ip", "POST sso/get_sso_graphic", "POST process/set_double_approval_sid"],
            Strings(fort, "calls").Skip(before));
        Assert.Equal([("$user", false)], asked);
        var sent = Assert.Single(Vncs(fort));
        Assert.True(sent.GetProperty("typed").GetBoolean());
        Assert.Equal(Screen, sent.GetProperty("resolution").GetString());
        Assert.Equal(["root"], Strings(fort, "credentials"));
        Assert.Empty(Strings(fort, "noPass"));
        Assert.Equal([Sid], Strings(fort, "registered"));
        // The machine's SSH is unchanged by the clients it has now.
        var ssh = await portal.OpenAsync(asset, Named(asset, "root"), files: false, NoQuestion, ct.Token);
        Assert.Equal(Sid, ssh.Sid);
        Clean(fort);
    }

    /// <summary>As the page's VNC branch takes each account: <c>$user(local)</c> is asked too, and an empty account goes
    /// empty (its question wants the password only); preset accounts and <c>$anonymous</c> go without a question and
    /// without <c>is_no_pass</c>, "undefined" for both. A question unanswered or without a password sends nothing.</summary>
    [Fact]
    public async Task EachAccountGoesTheWayThePageSendsIt()
    {
        using var fort = Fort();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        Assert.Equal(["root", "$user", "corp/admin", "$user(local)", "$anonymous"], asset.Accounts.Select(a => a.Name));
        foreach (var preset in new[] { "root", "corp/admin", "$anonymous" })
            Assert.Equal(("vnc", 12025), (await portal.OpenVncAsync(asset, Named(asset, preset), Screen, NoQuestion, ct.Token) is var d ? (d.Protocol, d.Port) : default));
        var asked = new List<string>();
        Task<FortCredentials?> Typed(string user) => Task.FromResult<FortCredentials?>(new(user, "synthetic-target"));
        await portal.OpenVncAsync(asset, Named(asset, "$user(local)"), Screen, (a, _, _) => { asked.Add(a.Name); return Typed("root"); }, ct.Token);
        await portal.OpenVncAsync(asset, Named(asset, "$user"), Screen, (a, _, _) => { asked.Add(a.Name); return Typed(""); }, ct.Token);
        Assert.Equal(["$user(local)", "$user"], asked);
        Assert.Equal(["root", ""], Strings(fort, "credentials"));
        Assert.Equal([false, false, false, true, true], Vncs(fort).Select(v => v.GetProperty("typed").GetBoolean()));
        Assert.Empty(Strings(fort, "noPass"));

        int sessions = Strings(fort, "calls").Count(c => c == "POST sso/get_sso_graphic");
        var cancelled = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenVncAsync(asset, Named(asset, "$user"), Screen, (_, _, _) => Task.FromResult<FortCredentials?>(null), ct.Token));
        Assert.Contains("没有打开", cancelled.Message);
        var empty = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenVncAsync(asset, Named(asset, "$user"), Screen, (_, _, _) => Task.FromResult<FortCredentials?>(new("root", "")), ct.Token));
        Assert.Equal("密码不能为空", empty.Message);
        Assert.Equal(sessions, Strings(fort, "calls").Count(c => c == "POST sso/get_sso_graphic"));
        Assert.Equal(5, Strings(fort, "registered").Count);
        Clean(fort);
    }

    /// <summary>What stops a VNC, and how far it got: a machine without VNC or without the "vnc" client, or whose clients
    /// the portal does not list (the button is on every row; the page shows the client only where it is listed), the older
    /// way of the portal, an answer that is not VNC or whose address the client would split, a port that is none; a vip
    /// elsewhere opens there.</summary>
    [Theory]
    [InlineData("FORT_VNC", "0", "这台资产没有开放 VNC", "POST sso/get_operator_client_by_resource", 0, "")]
    [InlineData("FORT_FAIL", "vnc-client", "堡垒机没有为这台资产配置 VNC 客户端", "POST sso/get_operator_client_by_resource", 0, "")]
    [InlineData("FORT_FAIL", "no-clients", "这台资产没有开放 VNC", "POST sso/get_operator_client_by_resource", 0, "")]
    [InlineData("FORT_RDP_VERSION", "0", "旧的方式", "POST sso/get_rdp_version", 0, "")]
    [InlineData("FORT_FAIL", "vnc-protocol", "堡垒机给出的不是 VNC 会话，没有打开", "POST sso/get_sso_graphic", 0, "")]
    [InlineData("FORT_FAIL", "vnc-target", "目标地址不是预期的格式", "POST sso/get_sso_graphic", 0, "")]
    [InlineData("FORT_RDP_PORT", "70000", "远程桌面端口不对", null, 0, "")]
    [InlineData("FORT_VIP", "192.0.2.200", null, "POST process/set_double_approval_sid", 1, "192.0.2.200")]
    public async Task WhatStopsAVnc(string setting, string value, string? said, string? last, int registered, string host)
    {
        using var fort = Fort((setting, value));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token);
        using var _ = portal;
        int before = Strings(fort, "calls").Count;
        if (said == null) Assert.Equal(host, (await portal.OpenVncAsync(asset, Named(asset, "root"), Screen, NoQuestion, ct.Token)).Host);
        else Assert.Contains(said, (await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenVncAsync(asset, Named(asset, "root"), Screen, NoQuestion, ct.Token))).Message);
        Assert.Equal(last, Strings(fort, "calls").Skip(before).LastOrDefault());
        Assert.Equal(registered, Strings(fort, "registered").Count);
        Clean(fort);
    }

    /// <summary>A Windows machine offers no VNC (as recorded: FTP and RDP); its remote desktop is unchanged.</summary>
    [Fact]
    public async Task AWindowsMachineSaysItHasNoVnc()
    {
        using var fort = Fort(("FORT_WINDOWS", "1"));
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (portal, asset) = await SignedIn(fort, ct.Token, "synthetic-win-31");
        using var _ = portal;
        var refused = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenVncAsync(asset, Named(asset, "$anonymous"), Screen, NoQuestion, ct.Token));
        Assert.Equal("这台资产没有开放 VNC", refused.Message);
        var desktop = await portal.OpenDesktopAsync(asset, Named(asset, "$anonymous"), Screen, (_, _, _) => Task.FromResult<FortCredentials?>(new("root", "synthetic-target")), ct.Token);
        Assert.Equal($"127.0.0.1 12025 mstsc {Sid} rdp 192.0.2.31", Plain(desktop));
        Assert.Empty(Vncs(fort));
        Clean(fort);
    }

    /// <summary>The portal with a tenant has no recording of a VNC: it is said, and nothing is sent.</summary>
    [Fact]
    public async Task ThePortalWithATenantHasNoVncYet()
    {
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_VNC"] = "1" });
        using var portal = Portal(fort);
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var seed = Totp.DecodeBase32("JBSWY3DPEHPK3PXP");
        await portal.LoginAsync("synthetic-tenant", User, Password, _ => Task.FromResult<string?>(Totp.Generate(seed, new TotpParameters(), DateTimeOffset.UtcNow).Code), ct.Token);
        Assert.False(portal.HasDesktops);
        var asset = Assert.Single((await portal.ListAsync("synthetic-01", 1, 10, ct.Token)).Assets);
        int before = Strings(fort, "calls").Count;
        var refused = await Assert.ThrowsAsync<FortPortalException>(() => portal.OpenVncAsync(asset, asset.Accounts[0], Screen, NoQuestion, ct.Token));
        Assert.Contains("还没有适配 VNC", refused.Message);
        Assert.Equal(before, Strings(fort, "calls").Count);
    }

    // ---------- the "堡垒机" tab ----------

    static async Task Pump(Func<bool> until, int seconds = 15)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
    }

    static async Task<BastionAccount> Account(StudioHarness h, LoopbackFixture fort)
    {
        var account = new BastionAccount { Name = "合成堡垒机", PortalUrl = $"https://127.0.0.1:{fort.Port}/fort/login", TenantName = "", Username = User, HasPassword = true, CertificatePin = fort.Fingerprint };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "password", Password, CancellationToken.None);
        h.Model.Accounts.Upsert(account);
        return account;
    }

    static async Task<BastionAssetsViewModel> Machines(StudioHarness h, BastionAccount account, string query)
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

    /// <summary>A Linux machine's row offers VNC beside SSH and SFTP (a double click still opens SSH): nothing is sent before
    /// the vendor's client is known to be there; <c>$user</c> is asked, the account may stay empty; then the address goes to
    /// that client, and what came of it is said.</summary>
    [AvaloniaFact]
    public async Task TheRowHandsTheVncToTheVendorsClient()
    {
        using var fort = Fort();
        using var h = new StudioHarness(new ScriptedInteraction(["", "synthetic-target"], ["root", ""]));
        var account = await Account(h, fort);
        using var assets = await Machines(h, account, "synthetic-01");
        var row = Assert.Single(assets.Assets);
        Assert.True(row.OffersVnc);
        Assert.True(row.IsTerminal);
        Assert.False(row.IsDesktop);
        Assert.Same(row.SshCommand, row.OpenCommand);

        h.Interaction.DesktopMissing = "这台电脑上没有装堡垒机的客户端";
        int calls = Strings(fort, "calls").Count;
        row.VncCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.Equal("这台电脑上没有装堡垒机的客户端", assets.Status);
        Assert.Equal(calls, Strings(fort, "calls").Count);

        h.Interaction.DesktopMissing = null;
        row.Choice = row.Choices.Single(c => c.Key == "ask");
        row.VncCommand.Execute(null);
        await Pump(() => h.Interaction.DesktopsStarted.Count == 1 && !assets.IsBusy);
        Assert.Equal($"127.0.0.1 12025 mstsc {Sid} vnc 192.0.2.1", Encoding.UTF8.GetString(Convert.FromBase64String(Assert.Single(h.Interaction.DesktopsStarted)["isomp://".Length..])));
        Assert.Equal("已交给堡垒机客户端打开 synthetic-01 的 VNC", assets.Status);
        var question = Assert.Single(h.Interaction.Challenges);
        Assert.Equal("synthetic-01（192.0.2.1）的 VNC 账号和密码（账号可以不填）", question.Instruction);
        Assert.Equal([""], Strings(fort, "credentials"));
        Assert.Equal([h.Interaction.Screen], Vncs(fort).Select(v => v.GetProperty("resolution").GetString()));

        // An empty password is refused here, as the page's question refuses it; nothing is sent.
        row.VncCommand.Execute(null);
        await Pump(() => h.Interaction.Challenges.Count == 2 && !assets.IsBusy);
        Assert.Equal("密码不能为空", assets.Status);
        Assert.Single(Vncs(fort));
        Assert.Single(h.Interaction.DesktopsStarted);
        Clean(fort);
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
            using var assets = await Machines(h, account, "synthetic-01");
            var row = Assert.Single(assets.Assets);
            row.Choice = row.Choices.Single(c => c.Key == "ask");
            Assert.Null(await AppLock.SetPasswordAsync("", "abcd"));
            h.Interaction.OnAsk = async () => Assert.Null(await AppLock.LockAsync());
            row.VncCommand.Execute(null);
            await Pump(() => !assets.IsBusy && Vncs(fort).Count == 1);
            Assert.True(AppLock.IsLocked);
            Assert.Empty(h.Interaction.DesktopsStarted);
            Assert.Equal("锁屏了，synthetic-01 的 VNC 没有打开（请重新打开）", assets.Status);
        }
        finally { AppLock.ForgetForTest(); }
    }

    /// <summary>On the portal with a tenant (no VNC there yet) a row stays as it was.</summary>
    [AvaloniaFact]
    public async Task OnThePortalWithATenantARowStaysAsItWas()
    {
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_VNC"] = "1" });
        using var h = new StudioHarness();
        var account = (await Account(h, fort)) with { TenantName = "synthetic-tenant", HasSeed = true };
        await h.Credentials.SaveAccountSecretAsync(account.Id, "seed", "JBSWY3DPEHPK3PXP", CancellationToken.None);
        h.Model.Accounts.Upsert(account);
        using var assets = await Machines(h, account, "synthetic-01");
        Assert.False(Assert.Single(assets.Assets).OffersVnc);
    }

    /// <summary>Drawn in the main window: the Linux machines show "VNC" beside SSH and SFTP, inside the window and not cut;
    /// the Windows machines show only "远程桌面".</summary>
    [AvaloniaFact]
    public async Task TheVncButtonSitsBesideSshAndSftp()
    {
        using var fort = Fort(("FORT_WINDOWS", "1"));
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
            Settle();
            var buttons = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Button>()
                .Where(b => b.IsEffectivelyVisible && b.DataContext is BastionAssetRow).ToList();
            List<string> Shown(string name) => buttons.Where(b => b.Content as string == name).Select(b => ((BastionAssetRow)b.DataContext!).Name).ToList();
            var vnc = Shown("VNC");
            Assert.NotEmpty(vnc);
            Assert.Equal(vnc, Shown("SSH"));
            Assert.DoesNotContain(vnc, n => n.StartsWith("synthetic-win-", StringComparison.Ordinal));
            Assert.All(Shown("远程桌面"), n => Assert.StartsWith("synthetic-win-", n, StringComparison.Ordinal));
            // A StackPanel gives its buttons their whole width: one that does not fit runs past its row (and is clipped there).
            foreach (var button in buttons.Where(b => b.Content is "VNC" or "SFTP" or "SSH" or "远程桌面"))
            {
                var row = Avalonia.VisualTree.VisualExtensions.GetVisualAncestors(button).OfType<Avalonia.Controls.Grid>().First(g => g.ColumnDefinitions.Count == 5);
                Assert.True(Avalonia.VisualExtensions.TranslatePoint(button, new Avalonia.Point(button.Bounds.Width, 0), row)!.Value.X <= row.Bounds.Width + 0.5, $"{button.Content} runs past its row");
                Assert.True(Avalonia.VisualExtensions.TranslatePoint(button, new Avalonia.Point(button.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width, $"{button.Content} outside the window");
            }
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "bastion-tab-vnc.png"));
        }
        finally { window.Close(); }
    }
}
