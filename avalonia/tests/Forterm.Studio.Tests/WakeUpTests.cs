using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Launch;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>End-to-end wake-up: controller launches (as forwarded by xshell/xftp) against an owned loopback server, plus
/// 0.4.0-alpha.34 single-instance secondary launch and controller wake-up window restoration, foreground handoff,
/// off-screen rescue, owned-dialog activation, lock-screen preservation, and wake-failure dialog gating.</summary>
public sealed class WakeUpTests
{
    static (MainWindow Window, MainWindowViewModel Model, string Data) Open(ScriptedInteraction interaction)
    {
        string data = Paths.TempDirectory();
        var window = new MainWindow { Width = 1440, Height = 860 };
        var model = new MainWindowViewModel(interaction, new KnownHosts(data), new LibraryStore(data), new CredentialStore(new MemoryVault()));
        window.DataContext = model;
        window.Show();
        return (window, model, data);
    }

    static async Task Pump(Func<bool> until, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (!until() && DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); await Task.Delay(40); }
        Dispatcher.UIThread.RunJobs();
    }

    static void Shot(MainWindow window, string name)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, name + ".png"));
    }

    static void Close(MainWindow window, string data)
    {
        window.Close();
        try { Directory.Delete(data, true); } catch (IOException) { }
    }

    static void Settle(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task XshellLaunchOpensTerminalFilesAndMonitorOnOneConnection()
    {
        using var fixture = LoopbackFixture.Ssh();
        var interaction = new ScriptedInteraction();
        var (window, model, data) = Open(interaction);
        try
        {
            var plan = LaunchPlan.Parse(["--entry=xshell", "-newtab", "联调-终端", "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"]);
            var workspace = await window.AcceptLaunchAsync(plan);
            Assert.NotNull(workspace);
            Assert.Equal("联调-终端", workspace.Title);
            Assert.Equal(WorkspaceKind.Terminal, workspace.Kind);
            Assert.True(workspace.IsConnected, workspace.Status);
            Assert.True(workspace.HasShell, workspace.Status);
            Assert.NotEmpty(workspace.FileRoots);
            Assert.True(workspace.ShowFiles && workspace.ShowTerminal && workspace.ShowMonitor);
            Assert.Single(interaction.HostKeys);
            Assert.False(interaction.HostKeys[0].Changed);
            Assert.Empty(interaction.Challenges);
            Assert.Equal("", plan.Connection!.Password);
            Assert.Same(workspace, model.Selected);
            await Pump(() => false, TimeSpan.FromMilliseconds(600));
            Shot(window, "wakeup-xshell-terminal-workspace");
        }
        finally { Close(window, data); }
    }

    [AvaloniaFact]
    public async Task XftpLaunchOpensFileWorkspaceAndTerminalOnDemand()
    {
        using var fixture = LoopbackFixture.Ssh();
        var (window, _, data) = Open(new ScriptedInteraction());
        try
        {
            var workspace = await window.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xftp", "-url", $"sftp://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"]));
            Assert.NotNull(workspace);
            Assert.Equal(WorkspaceKind.Sftp, workspace.Kind);
            Assert.True(workspace.IsConnected, workspace.Status);
            Assert.False(workspace.HasShell);
            Assert.False(workspace.ShowTerminal);
            Assert.NotEmpty(workspace.FileRoots);
            Shot(window, "wakeup-xftp-file-workspace");
            // The terminal opens on the same authenticated transport, without a new login.
            workspace.ShowTerminal = true;
            await Pump(() => workspace.HasShell, TimeSpan.FromSeconds(15));
            Assert.True(workspace.HasShell, workspace.Status);
        }
        finally { Close(window, data); }
    }

    [AvaloniaFact]
    public async Task LaunchWithoutPasswordAsksOnceForThisConnectionOnly()
    {
        using var fixture = LoopbackFixture.Ssh();
        var interaction = new ScriptedInteraction(["synthetic-only"]);
        var (window, _, data) = Open(interaction);
        try
        {
            var workspace = await window.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-url", $"ssh://synthetic@127.0.0.1:{fixture.Port}"]));
            Assert.True(workspace!.IsConnected, workspace.Status);
            var challenge = Assert.Single(interaction.Challenges);
            Assert.True(challenge.Temporary);
        }
        finally { Close(window, data); }
    }

    [AvaloniaFact]
    public async Task RejectedHostKeyLeavesWorkspaceDisconnected()
    {
        using var fixture = LoopbackFixture.Ssh();
        var (window, _, data) = Open(new ScriptedInteraction { TrustHostKeys = false });
        try
        {
            var workspace = await window.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"]));
            Assert.False(workspace!.IsConnected);
            Assert.False(workspace.HasShell);
            Assert.StartsWith("连接失败", workspace.Status);
        }
        finally { Close(window, data); }
    }

    [AvaloniaFact]
    public async Task XftpFtpLaunchListsTheFtpRoot()
    {
        using var fixture = LoopbackFixture.Ftp();
        var (window, _, data) = Open(new ScriptedInteraction());
        try
        {
            var workspace = await window.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xftp", "-url", $"ftp://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"]));
            Assert.Equal(WorkspaceKind.Ftp, workspace!.Kind);
            Assert.True(workspace.IsConnected, workspace.Status);
            Assert.Contains(workspace.FileRoots, n => n.Name == "a" && n.IsDirectory);
            Assert.Contains(workspace.FileRoots, n => n.Name == "edit.txt" && n.IsFile);
            Assert.False(workspace.CanAddTerminal);
            Assert.Empty(workspace.Terminals);
        }
        finally { Close(window, data); }
    }

    [AvaloniaFact]
    public async Task RejectedArgumentsShowNoticeAndOpenNothing()
    {
        var (window, model, data) = Open(new ScriptedInteraction());
        try
        {
            var result = await window.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-url", "ssh://t:p@h:22", "-bogus"]));
            Assert.Null(result);
            Assert.Empty(model.Workspaces);
            Assert.True(model.HasNotice);
            Assert.Same(model.Home, model.Selected);
            Shot(window, "rejected-arguments-notice");
        }
        finally { Close(window, data); }
    }

    [AvaloniaFact]
    public void EmptyLibraryRendersInBothThemes()
    {
        var (window, _, data) = Open(new ScriptedInteraction());
        try
        {
            Shot(window, "library-empty-dark");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            Shot(window, "library-empty-light");
        }
        finally
        {
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            Close(window, data);
        }
    }

    [AvaloniaFact]
    public void MinimizedNormalWindowIsReusedAndRestoredOnBareAndControllerWakeUps()
    {
        Appearance.Apply(new StudioPreferences());
        using var h = new StudioHarness();
        var main = new MainWindow { DataContext = h.Model, Width = 1200, Height = 760 };
        int created = 0;
        int focusRequests = 0;
        h.Model.FocusRequested += _ => focusRequests++;
        main.Show();
        try
        {
            Settle(main);
            Assert.Equal(WindowState.Normal, main.WindowState);

            // 1. Bare secondary launch (user double-clicks Forterm.exe while minimized).
            main.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Minimized, main.WindowState);

            var routedBare = App.RouteLaunch(
                [main],
                LaunchPlan.Parse([]),
                () => { created++; return new MainWindow(); },
                wakeExisting: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(main, routedBare);
            Assert.Equal(0, created);
            Assert.Equal(WindowState.Normal, main.WindowState);
            Assert.True(main.IsVisible);
            Assert.Equal(0, focusRequests);

            // 2. Controller xshell/xftp launch while minimized again.
            main.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            var routedController = App.RouteLaunch(
                [main],
                LaunchPlan.Parse(["--entry=xshell", "-newtab", "合成唤醒", "-url", "ssh://synthetic:pw@127.0.0.1:2222"]),
                () => { created++; return new MainWindow(); },
                wakeExisting: true);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(main, routedController);
            Assert.Equal(0, created);
            Assert.Equal(WindowState.Normal, main.WindowState);
            Assert.Equal(0, focusRequests);
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public void MaximizedThenMinimizedWindowRestoresBackToMaximized()
    {
        Appearance.Apply(new StudioPreferences());
        using var h = new StudioHarness();
        var main = new MainWindow { DataContext = h.Model, Width = 1200, Height = 760 };
        main.Show();
        try
        {
            Settle(main);
            main.WindowState = WindowState.Maximized;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Maximized, main.WindowState);

            main.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Minimized, main.WindowState);

            var target = App.RouteLaunch([main], LaunchPlan.Parse([]), () => throw new InvalidOperationException("should not create"));
            Dispatcher.UIThread.RunJobs();
            Assert.Same(main, target);
            Assert.Equal(WindowState.Maximized, main.WindowState);

            // Returning to Normal later updates the remembered pre-minimize state back to Normal.
            main.WindowState = WindowState.Normal;
            Dispatcher.UIThread.RunJobs();
            main.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            main.Wake();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Normal, main.WindowState);
        }
        finally { main.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingOrNewWinOpensSecondWindowAndSurvivingWindowReceivesWakeAndFailureNotice()
    {
        Appearance.Apply(new StudioPreferences());
        using var h1 = new StudioHarness();
        using var h2 = new StudioHarness();
        var first = new MainWindow { DataContext = h1.Model, Width = 1100, Height = 700 };
        MainWindow? second = null;
        MainWindow? third = null;
        first.Show();
        try
        {
            Settle(first);

            // 1. Explicit -newwin opens a second MainWindow even while first is alive.
            second = App.RouteLaunch(
                [first],
                LaunchPlan.Parse(["-newwin", "-url", "ssh://synthetic:pw@127.0.0.1:2222"]),
                () => new MainWindow { DataContext = h2.Model, Width = 1100, Height = 700 });
            Settle(second);
            Assert.NotSame(first, second);
            Assert.True(second.IsVisible);

            // 2. Close the initial `first` window; `second` stays open and minimized.
            first.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.True(first.IsClosing);

            second.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            var reused = App.RouteLaunch(
                [first, second],
                LaunchPlan.Parse([]),
                () => throw new InvalidOperationException("surviving window should be reused"));
            Assert.Same(second, reused);
            Assert.Equal(WindowState.Normal, second.WindowState);

            // Failure notice when initial `first` is already closed falls back to surviving `second` and scrubs password.
            var failingPlan = LaunchPlan.Parse(["--entry=xshell", "-url", "ssh://synthetic:secret-ticket@127.0.0.1:2222"]);
            Assert.Equal("secret-ticket", failingPlan.Connection!.Password);
            App.ReportWakeFailure(first, [first, second], failingPlan, new InvalidOperationException("模拟唤醒失败"));
            Assert.Equal("", failingPlan.Connection.Password);
            Assert.Contains("唤醒处理失败：模拟唤醒失败", second.ViewModel.Notice);

            // 3. When a visible window enters IsClosing (in-flight close drain), a wake-up routes to a brand-new window.
            var holdLogout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool logoutStarted = false;
            using var reg = Services.Bastion.BastionVendor.RegisterForTest(
                "synthetic-wake-v",
                new BastionKind(false, "测试门户", "测试", "synthetic-wake-v"),
                null,
                (_, _, _) => new SlowLogoutPortal(() => { logoutStarted = true; return holdLogout.Task; }));
            using var hClosing = new StudioHarness();
            var acc = new BastionAccount
            {
                Vendor = "synthetic-wake-v",
                Name = "测试账户",
                PortalUrl = "https://127.0.0.1:18443/",
                Username = "synthetic-user",
                HasPassword = true,
            };
            await hClosing.Credentials.SaveAccountSecretAsync(acc.Id, "password", "synthetic-pw", CancellationToken.None);
            hClosing.Model.Accounts.Upsert(acc);
            Dispatcher.UIThread.RunJobs();
            hClosing.Model.Bastions.Current!.LoginCommand.Execute(null);
            await Pump(() => hClosing.Model.Bastions.HasLogins, TimeSpan.FromSeconds(5));
            Assert.True(hClosing.Model.NeedsCloseWork);

            var closingWindow = new MainWindow { DataContext = hClosing.Model, Width = 1100, Height = 700 };
            closingWindow.Show();
            try
            {
                Settle(closingWindow);
                closingWindow.Close();
                await Pump(() => logoutStarted, TimeSpan.FromSeconds(5));
                Assert.True(logoutStarted);
                Assert.True(closingWindow.IsVisible);
                Assert.True(closingWindow.IsClosing);

                using var h3 = new StudioHarness();
                third = App.RouteLaunch(
                    [closingWindow],
                    LaunchPlan.Parse([]),
                    () => new MainWindow { DataContext = h3.Model, Width = 1000, Height = 680 });
                Settle(third);
                Assert.NotSame(closingWindow, third);
                Assert.True(third.IsVisible);
            }
            finally
            {
                holdLogout.TrySetResult();
                Dispatcher.UIThread.RunJobs();
                closingWindow.Close();
            }
        }
        finally
        {
            third?.Close();
            second?.Close();
            first.Close();
        }
    }

    sealed class SlowLogoutPortal(Func<Task> onLogout) : Services.Bastion.IBastionPortal
    {
        public Task LoginAsync(string tenant, string user, string password, Func<CancellationToken, Task<string?>> code, CancellationToken ct) => Task.CompletedTask;
        public Task<Services.Bastion.FortPage> ListAsync(string query, int page, int size, CancellationToken ct) => Task.FromResult(new Services.Bastion.FortPage([], 0, 1));
        public Task<Services.Bastion.FortTicket> OpenAsync(Services.Bastion.FortAsset asset, Services.Bastion.FortAccount account, bool files, Func<Services.Bastion.FortAccount, bool, CancellationToken, Task<Services.Bastion.FortCredentials?>> ask, CancellationToken ct) => throw new NotSupportedException();
        public Task<Services.Bastion.FortDesktop> OpenDesktopAsync(Services.Bastion.FortAsset asset, Services.Bastion.FortAccount account, string screen, Func<Services.Bastion.FortAccount, bool, CancellationToken, Task<Services.Bastion.FortCredentials?>> ask, CancellationToken ct) => throw new NotSupportedException();
        public Task<Services.Bastion.FortDesktop> OpenVncAsync(Services.Bastion.FortAsset asset, Services.Bastion.FortAccount account, string screen, Func<Services.Bastion.FortAccount, bool, CancellationToken, Task<Services.Bastion.FortCredentials?>> ask, CancellationToken ct) => throw new NotSupportedException();
        public Task LogoutAsync(CancellationToken ct) => onLogout();
        public void Dispose() { }
    }

    [AvaloniaFact]
    public void EnsureOnScreenKeepsValidMultiMonitorPositionsAndRescuesOffScreenOrShrunkRdp()
    {
        Appearance.Apply(new StudioPreferences());
        using var h = new StudioHarness();
        var window = new MainWindow { DataContext = h.Model, Width = 1440, Height = 860 };
        window.Show();
        try
        {
            var primary = new PixelRect(0, 0, 1920, 1040);
            var secondaryLeft = new PixelRect(-1920, 0, 1920, 1040);

            // 1. Normal position inside primary monitor: untouched.
            window.Position = new PixelPoint(120, 80);
            Assert.False(window.EnsureOnScreen([primary], primary, 1.0));
            Assert.Equal(new PixelPoint(120, 80), window.Position);
            Assert.Equal((1440d, 860d), (window.Width, window.Height));

            // 2. Partially dragged off left edge, but 140x48 of title bar remains visible (>= 80x24): untouched.
            window.Position = new PixelPoint(-1300, 24);
            Assert.False(window.EnsureOnScreen([primary], primary, 1.0));
            Assert.Equal(new PixelPoint(-1300, 24), window.Position);

            // 3. Placed on secondary monitor to the left while secondary monitor is connected: untouched.
            window.Position = new PixelPoint(-1600, 90);
            Assert.False(window.EnsureOnScreen([secondaryLeft, primary], primary, 1.0));
            Assert.Equal(new PixelPoint(-1600, 90), window.Position);

            // 4. Secondary monitor unplugged (only primary remains): rescued to center of primary.
            Assert.True(window.EnsureOnScreen([primary], primary, 1.0));
            Assert.Equal(new PixelPoint((1920 - 1440) / 2, (1040 - 860) / 2), window.Position);

            // 4b. Secondary monitor placed ABOVE primary (negative Y coordinates): untouched while connected, rescued when unplugged.
            var secondaryAbove = new PixelRect(0, -1080, 1920, 1080);
            window.Position = new PixelPoint(160, -920);
            Assert.False(window.EnsureOnScreen([secondaryAbove, primary], primary, 1.0));
            Assert.Equal(new PixelPoint(160, -920), window.Position);
            Assert.True(window.EnsureOnScreen([primary], primary, 1.0));
            Assert.Equal(new PixelPoint((1920 - 1440) / 2, (1040 - 860) / 2), window.Position);

            // 5. Pushed below bottom taskbar so fewer than 24 px of title bar remain: rescued.
            window.Position = new PixelPoint(200, 1026);
            Assert.True(window.EnsureOnScreen([primary], primary, 1.0));
            Assert.Equal(new PixelPoint(240, 90), window.Position);

            // 6. High-DPI (primaryScaling: 1.5) 1920x1080 physical working area (= 1280x720 DIPs):
            // FitTo clamps 1440x860 DIPs to (1280 - 16) x (720 - 16) = 1264 x 704 DIPs (= 1896 x 1056 physical px),
            // centered at ((1920 - 1896) / 2, (1080 - 1056) / 2) = (12, 12) physical px (and offset by monitor origin).
            var hiDpiPrimary = new PixelRect(300, 100, 1920, 1080);
            window.Position = new PixelPoint(2600, 1500);
            Assert.True(window.EnsureOnScreen([hiDpiPrimary], hiDpiPrimary, 1.5));
            Assert.Equal(1264d, window.Width, 1.0);
            Assert.Equal(704d, window.Height, 1.0);
            Assert.Equal(new PixelPoint(312, 112), window.Position);
            // Once rescued onto the 1.5x monitor, a subsequent check leaves it untouched.
            Assert.False(window.EnsureOnScreen([hiDpiPrimary], hiDpiPrimary, 1.5));
            Assert.Equal(new PixelPoint(312, 112), window.Position);

            // 7. RDP reconnected at smaller 1024x680 resolution while window was at (2200, 1200):
            // clamped to fit 1024x680 and centered there.
            var shrunkRdp = new PixelRect(0, 0, 1024, 680);
            window.Position = new PixelPoint(2200, 1200);
            Assert.True(window.EnsureOnScreen([shrunkRdp], shrunkRdp, 1.0));
            Assert.Equal(1008d, window.Width, 1.0);
            Assert.Equal(664d, window.Height, 1.0);
            Assert.True(window.Position.X >= 0 && window.Position.Y >= 0);
            Assert.True(window.Position.X + 1008 <= 1024 && window.Position.Y + 664 <= 680);

            // 8. Degenerate screen list never mutates coordinates.
            var keptPos = window.Position;
            Assert.False(window.EnsureOnScreen([], new PixelRect(0, 0, 0, 0), 1.0));
            Assert.Equal(keptPos, window.Position);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void OwnedChildWindowsRestoreAlongsideMinimizedOwner()
    {
        Appearance.Apply(new StudioPreferences());
        using var h = new StudioHarness();
        var main = new MainWindow { DataContext = h.Model, Width = 1200, Height = 760 };
        using var accountsVm = new AccountsViewModel(new AccountStore(h.Data), h.Credentials, h.Interaction, startTimer: false);
        var owned = new AccountsWindow { DataContext = accountsVm, Width = 860, Height = 620 };
        main.Show();
        try
        {
            Settle(main);
            owned.Show(main);
            Settle(owned);
            Assert.Contains(owned, main.OwnedWindows);
            Assert.True(owned.IsVisible);

            owned.WindowState = WindowState.Minimized;
            main.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();

            main.Wake();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(WindowState.Normal, main.WindowState);
            Assert.Equal(WindowState.Normal, owned.WindowState);
            Assert.True(owned.IsVisible);
            Assert.Contains(owned, main.OwnedWindows);
        }
        finally
        {
            owned.Close();
            main.Close();
        }
    }

    [AvaloniaFact]
    public async Task LockedAndMinimizedWindowRestoresWithoutRevealingLockedContent()
    {
        AppLock.ForgetForTest();
        Appearance.Apply(new StudioPreferences());
        using var h = new StudioHarness();
        var main = new MainWindow { DataContext = h.Model, Width = 1200, Height = 760 };
        main.Show();
        try
        {
            Settle(main);
            Assert.Null(await AppLock.SetPasswordAsync("", "abcd"));
            Assert.Null(await AppLock.LockAsync());
            Settle(main);

            var lockLayer = main.FindControl<LockView>("LockLayer")!;
            var contentLayer = main.FindControl<Grid>("ContentLayer")!;
            Assert.True(AppLock.IsLocked);
            Assert.True(lockLayer.IsVisible);
            Assert.False(contentLayer.IsVisible);

            main.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(WindowState.Minimized, main.WindowState);

            var woken = App.RouteLaunch([main], LaunchPlan.Parse([]), () => throw new InvalidOperationException("should reuse"));
            Settle(main);

            Assert.Same(main, woken);
            Assert.Equal(WindowState.Normal, main.WindowState);
            Assert.True(AppLock.IsLocked);
            Assert.True(lockLayer.IsVisible);
            Assert.False(contentLayer.IsVisible);
        }
        finally
        {
            main.Close();
            AppLock.ForgetForTest();
        }
    }

    [Fact]
    public void AllowForegroundForwardsBareAndControllerLaunchesWhileKeepingDesktopDefault()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string name = "studio-wake-fg-" + Guid.NewGuid().ToString("N");
                var received = new List<string[]>();
                var (primary, forwarded) = InstanceBroker.StartAsync(
                    name,
                    [],
                    a => { lock (received) received.Add(a.ToArray()); return true; },
                    CancellationToken.None,
                    acrossSessions: true,
                    queue: true,
                    allowForeground: true).GetAwaiter().GetResult();
                Assert.False(forwarded);
                using (primary)
                {
                    // 1. Bare secondary launch with allowForeground: true (Forterm.exe double-click).
                    var bare = Task.Run(() => InstanceBroker.StartAsync(
                        name, [], _ => true, CancellationToken.None,
                        acrossSessions: true, queue: true, allowForeground: true)).GetAwaiter().GetResult();
                    Assert.True(bare.Forwarded && bare.Primary == null);

                    // 2. Controller xshell launch with allowForeground: true.
                    string[] controller = ["--entry=xshell", "-newtab", "唤醒", "-url", "ssh://synthetic:pw@127.0.0.1:2222"];
                    var ctrl = Task.Run(() => InstanceBroker.StartAsync(
                        name, controller, _ => true, CancellationToken.None,
                        acrossSessions: true, queue: true, allowForeground: true)).GetAwaiter().GetResult();
                    Assert.True(ctrl.Forwarded && ctrl.Primary == null);
                }

                // 3. Default allowForeground: false (Forterm.Desktop default signature) primary + secondary compatibility.
                string desktopName = "desktop-default-fg-" + Guid.NewGuid().ToString("N");
                var (desktopPrimary, desktopForwarded) = InstanceBroker.StartAsync(
                    desktopName,
                    [],
                    a => { lock (received) received.Add(a.ToArray()); return true; },
                    CancellationToken.None).GetAwaiter().GetResult();
                Assert.False(desktopForwarded);
                using (desktopPrimary)
                {
                    string[] desktopArgs = ["-url", "ssh://synthetic:pw@127.0.0.1:2222"];
                    var compat = Task.Run(() => InstanceBroker.StartAsync(
                        desktopName, desktopArgs, _ => true, CancellationToken.None)).GetAwaiter().GetResult();
                    Assert.True(compat.Forwarded && compat.Primary == null);
                }

                lock (received)
                {
                    Assert.Equal(3, received.Count);
                    Assert.Empty(received[0]);
                    Assert.Equal("唤醒", received[1][2]);
                    Assert.Equal("-url", received[2][0]);
                }
            }
            catch (Exception e) { failure = e; }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "foreground broker test timed out");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Theory]
    [InlineData("", true, true, null, null, true)]
    [InlineData("--entry=xshell", true, true, null, null, false)]
    [InlineData("--entry=xftp", true, true, null, null, false)]
    [InlineData("--diagnose", true, true, null, null, false)]
    [InlineData("", false, true, null, null, false)]
    [InlineData("", true, false, null, null, false)]
    [InlineData("", true, true, "true", null, false)]
    [InlineData("", true, true, null, "1", false)]
    public void WakeFailureMessageBoxIsGatedToInteractiveDirectWindowsLaunchOnly(
        string arg, bool windows, bool interactive, string? ci, string? noErrorBox, bool expected)
    {
        var plan = Program.ParseInitialPlan(arg.Length == 0 ? [] : [arg], out bool rawDiagnose, out bool fromLauncher);
        Assert.Equal(expected, Program.ShouldShowWakeFailureBox(plan, windows, interactive, ci, noErrorBox, fromLauncher, plan.Diagnose || rawDiagnose));
    }

    [Fact]
    public void OversizedAndExcessiveArgumentsPreserveDiagnoseAndLauncherFlagsWithoutDoubleMessageBox()
    {
        string huge = "ssh://synthetic@" + new string('a', 33000);
        string[] tooMany = Enumerable.Repeat("-newtab", 130).ToArray();

        // 1. xshell / xftp launcher entries with > 32,768-char argument (including quoted/uppercase flags): never trigger Forterm.exe's box.
        var xshellHuge = Program.ParseInitialPlan(["--entry=xshell", "-url", huge], out bool diag1, out bool launcher1);
        Assert.False(diag1);
        Assert.True(launcher1);
        Assert.Equal("xshell", xshellHuge.Entry);
        Assert.Equal("启动参数过长", xshellHuge.Error);
        Assert.False(Program.ShouldShowWakeFailureBox(xshellHuge, true, true, null, null, launcher1, xshellHuge.Diagnose || diag1));

        var xftpHugeQuoted = Program.ParseInitialPlan(["\"--ENTRY=XFTP\"", "-url", huge], out bool diag2, out bool launcher2);
        Assert.False(diag2);
        Assert.True(launcher2);
        Assert.Equal("xftp", xftpHugeQuoted.Entry);
        Assert.False(Program.ShouldShowWakeFailureBox(xftpHugeQuoted, true, true, null, null, launcher2, xftpHugeQuoted.Diagnose || diag2));

        // 2. xshell / xftp launcher entries with > 128 arguments: never trigger Forterm.exe's box.
        string[] xshellTooMany = ["--entry=xshell", .. tooMany];
        var xshellManyPlan = Program.ParseInitialPlan(xshellTooMany, out bool diag3, out bool launcher3);
        Assert.False(diag3);
        Assert.True(launcher3);
        Assert.Equal("xshell", xshellManyPlan.Entry);
        Assert.Equal("启动参数过多", xshellManyPlan.Error);
        Assert.False(Program.ShouldShowWakeFailureBox(xshellManyPlan, true, true, null, null, launcher3, xshellManyPlan.Diagnose || diag3));

        // 3. --diagnose and --entry=diagnose (plain, quoted, uppercase) with > 32,768 chars or > 128 items: marked Diagnose = true and box suppressed.
        var diagHuge = Program.ParseInitialPlan(["\"--DIAGNOSE\"", "-url", huge], out bool rawDiagHuge, out bool launcherDiagHuge);
        Assert.True(rawDiagHuge);
        Assert.False(launcherDiagHuge);
        Assert.True(diagHuge.Diagnose);
        Assert.Equal("启动参数过长", diagHuge.Error);
        Assert.False(Program.ShouldShowWakeFailureBox(diagHuge, true, true, null, null, launcherDiagHuge, diagHuge.Diagnose || rawDiagHuge));

        string[] entryDiagMany = ["--entry=xftp", "\"--entry=diagnose\"", .. tooMany];
        var diagMany = Program.ParseInitialPlan(entryDiagMany, out bool rawDiagMany, out bool launcherDiagMany);
        Assert.True(rawDiagMany);
        Assert.True(launcherDiagMany);
        Assert.True(diagMany.Diagnose);
        Assert.Equal("xftp", diagMany.Entry);
        Assert.Equal("启动参数过多", diagMany.Error);
        Assert.False(Program.ShouldShowWakeFailureBox(diagMany, true, true, null, null, launcherDiagMany, diagMany.Diagnose || rawDiagMany));

        // 4. Direct Forterm.exe launch (no launcher flag, no diagnose flag) with oversized argument still allows the user-facing box on interactive Windows.
        var directHuge = Program.ParseInitialPlan(["-url", huge], out bool rawDirectDiag, out bool directLauncher);
        Assert.False(rawDirectDiag);
        Assert.False(directLauncher);
        Assert.Equal("forterm", directHuge.Entry);
        Assert.True(Program.ShouldShowWakeFailureBox(directHuge, true, true, null, null, directLauncher, directHuge.Diagnose || rawDirectDiag));
    }

    [Fact]
    public void OversizedAndExcessiveDiagnoseExitsWithCode2WithoutEnteringRunningBroker()
    {
        string data = Paths.TempDirectory();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
                string app = Path.Combine(Paths.Root, "src", "Forterm.Studio", "bin", configuration, "net10.0", OperatingSystem.IsWindows() ? "Forterm.exe" : "Forterm");
                Assert.True(File.Exists(app), app);

                int brokerHits = 0;
                var (primary, _) = Program.StartBroker(data, [], _ => { Interlocked.Increment(ref brokerHits); return true; });
                Assert.NotNull(primary);
                using (primary)
                {
                    // 1. Cross-platform (Windows + macOS): direct Forterm --diagnose with > 128 arguments (~1,100 chars, well within
                    // Win32 CreateProcessW's 32,767-char command-line limit) while primary broker is active.
                    string[] directManyArgs = ["--diagnose", .. Enumerable.Repeat("-newtab", 130)];
                    var (code1, out1) = RunStudioProcess(app, data, directManyArgs);
                    Assert.Equal(2, code1);
                    using (var doc1 = System.Text.Json.JsonDocument.Parse(out1.Trim()))
                    {
                        Assert.Equal("forterm", doc1.RootElement.GetProperty("entry").GetString());
                        Assert.True(doc1.RootElement.GetProperty("diagnose").GetBoolean());
                        Assert.False(doc1.RootElement.GetProperty("recognized").GetBoolean());
                        Assert.Equal("启动参数过多", doc1.RootElement.GetProperty("message").GetString());
                    }

                    // 2. Cross-platform (Windows + macOS): launcher-forwarded --entry=xshell + --entry=diagnose with > 128 arguments.
                    string[] launcherManyArgs = ["--entry=xshell", "--entry=diagnose", .. Enumerable.Repeat("-newtab", 130)];
                    var (code2, out2) = RunStudioProcess(app, data, launcherManyArgs);
                    Assert.Equal(2, code2);
                    using (var doc2 = System.Text.Json.JsonDocument.Parse(out2.Trim()))
                    {
                        Assert.Equal("xshell", doc2.RootElement.GetProperty("entry").GetString());
                        Assert.True(doc2.RootElement.GetProperty("diagnose").GetBoolean());
                        Assert.False(doc2.RootElement.GetProperty("recognized").GetBoolean());
                        Assert.Equal("启动参数过多", doc2.RootElement.GetProperty("message").GetString());
                    }

                    // 3. POSIX real-process > 32,768-char single argument (Win32 CreateProcessW caps lpCommandLine at 32,767 UTF-16 chars;
                    // Windows > 32,768-char early-exit parsing is covered in-process by OversizedAndExcessiveArgumentsPreserveDiagnoseAndLauncherFlagsWithoutDoubleMessageBox).
                    if (!OperatingSystem.IsWindows())
                    {
                        var (code3, out3) = RunStudioProcess(app, data, ["--diagnose", "-url", "ssh://synthetic@" + new string('x', 33000)]);
                        Assert.Equal(2, code3);
                        using var doc3 = System.Text.Json.JsonDocument.Parse(out3.Trim());
                        Assert.Equal("forterm", doc3.RootElement.GetProperty("entry").GetString());
                        Assert.True(doc3.RootElement.GetProperty("diagnose").GetBoolean());
                        Assert.False(doc3.RootElement.GetProperty("recognized").GetBoolean());
                        Assert.Equal("启动参数过长", doc3.RootElement.GetProperty("message").GetString());
                    }

                    Assert.Equal(0, Volatile.Read(ref brokerHits));
                }
            }
            catch (Exception e) { failure = e; }
        });
        thread.Start();
        bool finished = thread.Join(TimeSpan.FromSeconds(45));
        try { Directory.Delete(data, true); } catch (IOException) { }
        Assert.True(finished, "oversized diagnose process test timed out");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    static (int Code, string Stdout) RunStudioProcess(string executable, string dataDirectory, IReadOnlyList<string> args)
    {
        var start = new System.Diagnostics.ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        start.Environment["FORTERM_STUDIO_DATA"] = dataDirectory;
        start.Environment["FORTERM_NO_ERROR_BOX"] = "1";
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
            start.Environment["DOTNET_ROOT"] = root;
        else if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(Environment.ProcessPath)!;
        using var process = System.Diagnostics.Process.Start(start)!;
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(20_000), "Forterm diagnose process did not exit in time");
            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
            return (process.ExitCode, stdoutTask.Result);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }
}
