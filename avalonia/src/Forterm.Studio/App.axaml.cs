using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.Views;

namespace Forterm.Studio;

public sealed partial class App : Application
{
    string? startupNotice;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnLastWindowClose;
            Forterm.Studio.Services.Appearance.Apply(Forterm.Studio.Services.Appearance.Load(StudioPaths.DataDirectory, out string? settingsProblem));
            Forterm.Studio.Services.Motion.Follow(this);
            // What external editors left behind days ago.
            Forterm.Studio.Services.ExternalEditStore.CleanOnce(StudioPaths.DataDirectory);
            var knownHosts = new KnownHosts(StudioPaths.DataDirectory);
            var credentials = new CredentialStore(VaultFactory.ForCurrentPlatform(StudioPaths.DataDirectory));
            LibraryStore library;
            // Any failure here (damaged or hand-edited file) must not stop the app: controller
            // wake-ups still need to work.
            try { library = new LibraryStore(StudioPaths.DataDirectory); }
            catch (Exception e)
            {
                // Never overwrite an unreadable library: run with an in-memory one and say so.
                library = new LibraryStore(null);
                startupNotice = "连接库文件无法读取，本次使用临时空连接库，原文件未改动：" + e.Message;
            }
            AccountStore accounts;
            try { accounts = new AccountStore(StudioPaths.DataDirectory); }
            catch (Exception e)
            {
                accounts = new AccountStore(null);
                startupNotice ??= "账户文件无法读取，本次使用临时空账户列表，原文件未改动：" + e.Message;
            }
            QuickCommandStore commands;
            try { commands = new QuickCommandStore(StudioPaths.DataDirectory); }
            catch (Exception e)
            {
                commands = new QuickCommandStore(null);
                startupNotice ??= "快速命令文件无法读取，本次使用临时空列表，原文件未改动：" + e.Message;
            }
            if (settingsProblem != null) startupNotice ??= "设置文件无法读取，本次使用默认设置；修改设置时原文件会改名保留：" + settingsProblem;
            var main = MainWindow.Create(knownHosts, library, credentials, accounts, commands);
            if (startupNotice != null) main.ViewModel.Notice = startupNotice;
            // "启动时锁定": locked before anything is shown.
            if (Forterm.Studio.Services.Appearance.Current.LockAtStart) Forterm.Studio.Services.AppLock.LockAtStart();
            desktop.MainWindow = main;
            var lifetime = new CancellationTokenSource();
            desktop.Exit += (_, _) => lifetime.Cancel();
            main.Opened += async (_, _) =>
            {
                // Controller launches (the first argv and later forwarded ones) arrive here.
                // "-newwin" opens a separate window; otherwise the most recent window takes it.
                // Each launch runs on its own: one waiting on a password, host-key or slow bastion
                // never holds back the next (already acknowledged) one, and a failure stays local.
                try
                {
                    bool first = true;
                    await foreach (var plan in Program.LaunchInbox.Reader.ReadAllAsync(lifetime.Token))
                    {
                        bool isInitial = first;
                        first = false;
                        MainWindow? target = null;
                        try
                        {
                            target = RouteLaunch(
                                desktop.Windows,
                                plan,
                                () => MainWindow.Create(knownHosts, library, credentials, accounts, commands),
                                wakeExisting: !isInitial);
                            _ = AcceptAsync(target, desktop.Windows, plan);
                        }
                        catch (Exception e)
                        {
                            ReportWakeFailure(target, desktop.Windows, plan, e);
                        }
                    }
                }
                catch (OperationCanceledException) { }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    internal static MainWindow? FindLiveWindow(IReadOnlyList<Avalonia.Controls.Window> windows) =>
        windows.OfType<MainWindow>().LastOrDefault(w => w.IsVisible && !w.IsClosing)
        ?? windows.OfType<MainWindow>().LastOrDefault(w => !w.IsClosing);

    internal static MainWindow RouteLaunch(IReadOnlyList<Avalonia.Controls.Window> windows, LaunchPlan plan, Func<MainWindow> create, bool wakeExisting = true)
    {
        MainWindow? target = plan.NewWindow ? null : FindLiveWindow(windows);
        if (target == null)
        {
            target = create();
            target.Show();
            target.Activate();
            return target;
        }
        if (wakeExisting || target.WindowState == Avalonia.Controls.WindowState.Minimized || !target.IsVisible)
            target.Wake();
        else
            target.Activate();
        return target;
    }

    internal static void ReportWakeFailure(MainWindow? target, IReadOnlyList<Avalonia.Controls.Window> windows, LaunchPlan plan, Exception e)
    {
        if (plan.Connection != null) plan.Connection.Password = "";
        var recipient = (target is { IsClosing: false } ? target : null) ?? FindLiveWindow(windows);
        if (recipient?.DataContext is Forterm.Studio.ViewModels.MainWindowViewModel vm)
            vm.Notice = "唤醒处理失败：" + Forterm.Studio.ViewModels.WorkspaceViewModel.Short(e.Message);
    }

    static async Task AcceptAsync(MainWindow target, IReadOnlyList<Avalonia.Controls.Window> windows, Forterm.Core.LaunchPlan plan)
    {
        try { await target.AcceptLaunchAsync(plan); }
        catch (Exception e) { ReportWakeFailure(target, windows, plan, e); }
    }
}
