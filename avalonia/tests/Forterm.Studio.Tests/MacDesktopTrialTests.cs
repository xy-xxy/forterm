using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Studio.Services;
using Forterm.Studio.Services.Bastion;
using Forterm.Studio.ViewModels;
using Xunit;
using static Forterm.Studio.Tests.RemoteDesktopTests;

namespace Forterm.Studio.Tests;

/// <summary>Studio 0.4.0-alpha.29, a trial (user 2026-12-04 "先做试验版"): on macOS, where the bastion vendor has no client, a
/// Windows machine's remote desktop is handed to Windows App as an rdp:// address with the one-time sid as the user name.
/// The portal is asked exactly as before (stand-in portal on 127.0.0.1); no program is started.</summary>
public sealed class MacDesktopTrialTests
{
    const string Address = "rdp://full%20address=s%3A127.0.0.1%3A12025&username=s%3A" + Sid;

    /// <summary>The address: the host and the bastion's remote desktop port, the sid as the user name, the colons of the
    /// values escaped (open(1) refuses plain ones). A host that cannot be written so gives none.</summary>
    [Fact]
    public void TheAddressForWindowsApp()
    {
        Assert.Equal(Address, new FortDesktop(Sid, "127.0.0.1", 12025, "192.0.2.31").WindowsAppAddress);
        Assert.Equal("rdp://full%20address=s%3Abastion.example%3A3389&username=s%3A" + Sid, new FortDesktop(Sid, "bastion.example", 3389, "192.0.2.31").WindowsAppAddress);
        string idn = new FortDesktop(Sid, "堡垒机.example", 3389, "192.0.2.31").WindowsAppAddress!;
        Assert.StartsWith("rdp://full%20address=s%3Axn--", idn, StringComparison.Ordinal);
        Assert.True(FortDesktop.IsWindowsAppAddress(idn));
        Assert.Equal(Address, new FortDesktop(Sid, "127.0.0.1", 12025, "192.0.2.31", "vnc").WindowsAppAddress);
        foreach (var (host, port, sid) in new[] { ("2001:db8::1", 12025, Sid), ("a b", 12025, Sid), ("a&username=s%3Ax", 12025, Sid), ("-bad", 12025, Sid),
                     ("bad.", 12025, Sid), ("", 12025, Sid), ("127.0.0.1", 0, Sid), ("127.0.0.1", 65536, Sid), ("127.0.0.1", 12025, "x"), ("127.0.0.1", 12025, Sid + "&a=b") })
            Assert.Null(new FortDesktop(sid, host, port, "192.0.2.31").WindowsAppAddress);

        Assert.True(FortDesktop.IsWindowsAppAddress(Address));
        foreach (string refused in new[] {
                     "rdp://full%20address=s:127.0.0.1:12025&username=s:" + Sid, // what open(1) refused
                     Address + "&remoteapplicationprogram=s%3Acmd", Address + "\n", "x" + Address, "rdp://full%20address=s%3A127.0.0.1%3A70000&username=s%3A" + Sid,
                     "rdp://full%20address=s%3A127.0.0.1%3A0&username=s%3A" + Sid, "isomp://" + Sid })
            Assert.False(FortDesktop.IsWindowsAppAddress(refused), refused);
    }

    /// <summary>On a Mac: the trial is explained before the first one and nothing is asked of the portal unless the user goes
    /// on; then the portal is asked as on Windows and the address goes to Windows App, never to the vendor's client. It is
    /// explained once; what starting it says is shown.</summary>
    [AvaloniaFact]
    public async Task OnAMacTheRemoteDesktopGoesToWindowsApp()
    {
        using var fort = Fort();
        using var h = new StudioHarness();
        h.Interaction.DesktopByWindowsApp = true;
        var account = await Account(h, fort);
        using var assets = await Machines(h, account, "synthetic-win-31");
        var row = Assert.Single(assets.Assets);
        Assert.True(row.IsDesktop);
        Assert.True(assets.DesktopTrial);
        Assert.StartsWith("试验：", assets.DesktopTip, StringComparison.Ordinal);

        h.Interaction.ConfirmAnswer = false;
        row.DesktopCommand.Execute(null);
        await Pump(() => !assets.IsBusy && h.Interaction.Confirms.Count == 1);
        Assert.StartsWith(BastionAssetsViewModel.TrialTitle + "：", Assert.Single(h.Interaction.Confirms), StringComparison.Ordinal);
        Assert.Contains("用会话号当用户名", h.Interaction.Confirms[0]);
        Assert.Equal("没有打开 synthetic-win-31 的远程桌面", assets.Status);
        Assert.Equal(0, fort.Stats().GetProperty("rdpVersions").GetInt32());
        Assert.Empty(h.Interaction.WindowsAppStarted);

        h.Interaction.ConfirmAnswer = true;
        row.OpenCommand.Execute(null);
        await Pump(() => h.Interaction.WindowsAppStarted.Count == 1 && !assets.IsBusy);
        Assert.Equal(Address, Assert.Single(h.Interaction.WindowsAppStarted));
        Assert.Empty(h.Interaction.DesktopsStarted);
        Assert.Equal(2, h.Interaction.Confirms.Count);
        Assert.Equal("已让 Windows App 打开 synthetic-win-31 的远程桌面（试验）：用户名是会话号；要密码时先留空，不行再试两个英文单引号 ''", assets.Status);
        Assert.Single(Desktops(fort));
        Assert.All(h.Interaction.DesktopAsks, vnc => Assert.False(vnc));

        // Explained once; what starting it says is shown.
        h.Interaction.WindowsAppFails = "open 没有打开 Windows App（退出码 1）";
        row.DesktopCommand.Execute(null);
        await Pump(() => h.Interaction.WindowsAppStarted.Count == 2 && !assets.IsBusy);
        Assert.Equal(2, h.Interaction.Confirms.Count);
        Assert.Equal("没能交给 Windows App：open 没有打开 Windows App（退出码 1）", assets.Status);
        Assert.Equal(2, fort.Stats().GetProperty("registered").GetArrayLength());
        Assert.Empty(h.Interaction.DesktopsStarted);

        // Windows App missing: said, and nothing is sent.
        h.Interaction.DesktopMissing = "这台 Mac 上没有找到 Windows App";
        row.DesktopCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.Equal("这台 Mac 上没有找到 Windows App", assets.Status);
        Assert.Equal(2, fort.Stats().GetProperty("rdpVersions").GetInt32());
    }

    /// <summary>A session the portal opens on an IPv6 address is not handed over in the trial (said; nothing started).</summary>
    [AvaloniaFact]
    public async Task AnAddressThatCannotBeWrittenIsNotHandedOver()
    {
        using var fort = Fort(("FORT_VIP", "2001:db8::31"));
        using var h = new StudioHarness();
        h.Interaction.DesktopByWindowsApp = true;
        var account = await Account(h, fort);
        using var assets = await Machines(h, account, "synthetic-win-31");
        var row = Assert.Single(assets.Assets);
        row.DesktopCommand.Execute(null);
        await Pump(() => !assets.IsBusy && Desktops(fort).Count == 1);
        Assert.Equal("没能交给 Windows App：堡垒机给的地址（IPv6 或带特殊字符）在试验版里不交给 Windows App", assets.Status);
        Assert.Empty(h.Interaction.WindowsAppStarted);
        Assert.Empty(h.Interaction.DesktopsStarted);
    }

    /// <summary>Locked while the portal answered: Windows App is not started behind the lock screen.</summary>
    [AvaloniaFact]
    public async Task NothingGoesToWindowsAppAfterTheProgramLocked()
    {
        AppLock.ForgetForTest();
        using var fort = Fort();
        using var h = new StudioHarness(new ScriptedInteraction(["root", "synthetic-target"]));
        h.Interaction.DesktopByWindowsApp = true;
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
            Assert.Empty(h.Interaction.WindowsAppStarted);
            Assert.Equal("锁屏了，synthetic-win-31 的远程桌面没有打开（请重新打开）", assets.Status);
        }
        finally { AppLock.ForgetForTest(); }
    }

    /// <summary>VNC is no part of the trial: on a Mac it is said that it cannot be opened, and even where the client is
    /// said to be there it goes to the vendor's client, never to Windows App.</summary>
    [AvaloniaFact]
    public async Task VncIsNotPartOfTheTrial()
    {
        using var fort = LoopbackFixture.Fort(new Dictionary<string, string> { ["FORT_TENANTLESS"] = "1", ["FORT_VNC"] = "1", ["FORT_SID"] = Sid });
        using var h = new StudioHarness(new ScriptedInteraction(["", "synthetic-target"]));
        h.Interaction.DesktopByWindowsApp = true;
        var account = await Account(h, fort);
        using var assets = await Machines(h, account, "synthetic-01");
        var row = Assert.Single(assets.Assets);
        Assert.True(row.OffersVnc);
        row.Choice = row.Choices.Single(c => c.Key == "ask");

        h.Interaction.VncMissing = "Mac 上还不能打开 VNC";
        row.VncCommand.Execute(null);
        await Pump(() => !assets.IsBusy);
        Assert.Equal("Mac 上还不能打开 VNC", assets.Status);
        Assert.Equal([true], h.Interaction.DesktopAsks);
        Assert.Equal(0, fort.Stats().GetProperty("rdpVersions").GetInt32());

        h.Interaction.VncMissing = null;
        row.VncCommand.Execute(null);
        await Pump(() => h.Interaction.DesktopsStarted.Count == 1 && !assets.IsBusy);
        Assert.Empty(h.Interaction.WindowsAppStarted);
        Assert.Empty(h.Interaction.Confirms);
    }

    /// <summary>The real interaction on a Mac: VNC is said to be Windows only; an address Studio did not make is refused before
    /// anything is started; LaunchServices answers for an application that is there and for one that is not. Nothing is
    /// started.</summary>
    [AvaloniaFact]
    public async Task TheMacInteraction()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "只在 macOS 上");
        var ui = new DialogInteraction(() => null);
        Assert.True(ui.DesktopByWindowsApp);
        Assert.StartsWith("Mac 上还不能打开 VNC", ui.DesktopClientMissing(vnc: true), StringComparison.Ordinal);
        Assert.Equal(MacApps.Has(MacApps.WindowsApp) ? null : "Mac 上的远程桌面（试验）要用 Windows App 打开，这台 Mac 上没有找到它（App Store 里可以下载）", ui.DesktopClientMissing(vnc: false));
        Assert.Equal("地址不是给 Windows App 的 rdp://", await ui.StartWindowsAppAsync("rdp://full%20address=s:127.0.0.1:12025&username=s:" + Sid));
        Assert.Equal("地址不是给 Windows App 的 rdp://", await ui.StartWindowsAppAsync("-a Calculator"));
        Assert.True(MacApps.Has("com.apple.finder"));
        Assert.False(MacApps.Has("org.forterm.studio.no-such-application"));
    }

    /// <summary>Drawn: on a Mac a Windows machine's row says "试验" beside "远程桌面", and both tell what it does; other rows
    /// do not.</summary>
    [AvaloniaFact]
    public async Task TheRowSaysItIsATrial()
    {
        using var fort = Fort();
        using var h = new StudioHarness();
        h.Interaction.DesktopByWindowsApp = true;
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
            var badges = window.GetVisualDescendants().OfType<Border>().Where(b => AutomationProperties.GetName(b) == "试验" && b.IsEffectivelyVisible).ToList();
            Assert.NotEmpty(badges);
            Assert.All(badges, b => Assert.True(((BastionAssetRow)b.DataContext!).IsDesktop));
            Assert.Equal(window.GetVisualDescendants().OfType<Button>().Count(x => x.Content as string == "远程桌面" && x.IsEffectivelyVisible), badges.Count);
            var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "远程桌面" && b.IsEffectivelyVisible);
            Assert.Equal(assets.DesktopTip, ToolTip.GetTip(button));
            Assert.True(Avalonia.VisualExtensions.TranslatePoint(button, new Avalonia.Point(button.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width, "远程桌面 outside the window");
            Assert.True(button.Bounds.Width >= 60, "远程桌面 is cut");
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "bastion-tab-desktop-trial.png"));
        }
        finally { window.Close(); }
    }
}
