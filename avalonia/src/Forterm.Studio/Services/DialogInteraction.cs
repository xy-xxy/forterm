using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views.Dialogs;

namespace Forterm.Studio.Services;

/// <summary>Shows Studio's dialogs and pickers on the UI thread over the owning window.</summary>
public sealed class DialogInteraction(Func<Window?> owner) : IStudioInteraction
{
    // Counted: under the lock screen the user is told that a connection waits for an answer.
    public Task<string[]?> AskCredentialsAsync(CredentialChallenge challenge, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => AppLock.AskingAsync(() => CredentialDialog.AskAsync(owner(), challenge, "", ct)));

    public Task<string?> AskCaptchaAsync(CaptchaQuestion question, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => AppLock.AskingAsync(() => CaptchaDialog.AskAsync(owner(), question, ct)));

    public Task<bool> ConfirmHostKeyAsync(HostKeyQuestion question, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => AppLock.AskingAsync(() => HostKeyDialog.AskAsync(owner(), question, ct)));

    public Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger) =>
        Dispatcher.UIThread.InvokeAsync(() => SimpleDialog.ConfirmAsync(owner(), title, message, confirmText, danger));

    public Task<FolderUploadChoice?> ChooseFolderUploadAsync(FolderUploadQuestion question) =>
        Dispatcher.UIThread.InvokeAsync(() => SimpleDialog.ChooseFolderUploadAsync(owner(), question));

    public Task<string?> PromptTextAsync(string title, string label, string initial) =>
        Dispatcher.UIThread.InvokeAsync(() => SimpleDialog.PromptAsync(owner(), title, label, initial));

    public Task<bool> EditConnectionAsync(ConnectionEditorViewModel editor) =>
        Dispatcher.UIThread.InvokeAsync(() => ConnectionEditorDialog.ShowAsync(owner(), editor));

    /// <summary>The system's pickers cannot be covered by the lock screen: what one gives back after Studio locked, or
    /// while it is locked, is not used (somebody else may have chosen it).</summary>
    static bool Locked(int locks) => AppLock.IsLocked || AppLock.Locks != locks;

    public Task<string?> PickOpenFileAsync(string title) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner() is not { } window) return null;
        int locks = AppLock.Locks;
        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        try { return files.Count == 0 || Locked(locks) ? null : files[0].TryGetLocalPath(); }
        finally { foreach (var file in files) file.Dispose(); }
    });

    public Task<string[]> PickOpenFilesAsync(string title) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner() is not { } window) return Array.Empty<string>();
        int locks = AppLock.Locks;
        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true });
        try { return Locked(locks) ? Array.Empty<string>() : files.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray(); }
        finally { foreach (var file in files) file.Dispose(); }
    });

    public Task<string?> PickFolderAsync(string title) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner() is not { } window) return null;
        int locks = AppLock.Locks;
        var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        try { return folders.Count == 0 || Locked(locks) ? null : folders[0].TryGetLocalPath(); }
        finally { foreach (var folder in folders) folder.Dispose(); }
    });

    public Task<string?> PickProgramAsync(string title) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner() is not { } window) return null;
        int locks = AppLock.Locks;
        // An application of macOS is a folder that the system's panel shows, and gives back, as one file.
        var programs = OperatingSystem.IsWindows() ? new FilePickerFileType("程序") { Patterns = ["*.exe"] }
            : new FilePickerFileType("程序") { AppleUniformTypeIdentifiers = ["com.apple.application-bundle", "public.unix-executable"] };
        var start = OperatingSystem.IsMacOS() ? await window.StorageProvider.TryGetFolderFromPathAsync("/Applications") : null;
        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false, FileTypeFilter = [programs], SuggestedStartLocation = start });
        try { return files.Count == 0 || Locked(locks) ? null : files[0].TryGetLocalPath() is { } path ? Path.TrimEndingDirectorySeparator(path) : null; }
        finally { foreach (var file in files) file.Dispose(); start?.Dispose(); }
    });

    public Task<string?> PickSaveFileAsync(string title, string suggestedName) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner() is not { } window) return null;
        int locks = AppLock.Locks;
        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title, SuggestedFileName = suggestedName, ShowOverwritePrompt = true });
        try { return Locked(locks) ? null : file?.TryGetLocalPath(); }
        finally { file?.Dispose(); }
    });

    public void ShowProcesses(ProcessListViewModel processes) => Dispatcher.UIThread.Post(() =>
    {
        var window = new Views.ProcessWindow { DataContext = processes };
        window.Closed += (_, _) => processes.Dispose();
        if (owner() is { } o) window.Show(o); else window.Show();
    });

    public Task<PermissionRequest?> EditPermissionsAsync(PermissionSnapshot current, bool sudoAvailable) =>
        Dispatcher.UIThread.InvokeAsync(() => PermissionDialog.AskAsync(owner(), current, sudoAvailable));

    public void ClearClipboardLater(string expected, TimeSpan after) => _ = Task.Run(async () =>
    {
        await Task.Delay(after);
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (owner()?.Clipboard is { } clipboard && await clipboard.TryGetTextAsync() == expected) await clipboard.SetTextAsync("");
        });
    });

    public Task OpenUrlAsync(string url) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner() is { } window && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            await window.Launcher.LaunchUriAsync(uri);
    });

    public string? DesktopClientMissing(bool vnc, string vendor = Bastion.BastionVendor.Fort)
    {
        if (Bastion.BastionVendor.DesktopClient(vendor) is not { } spec) return "当前堡垒机类型不支持打开远程桌面或 VNC";
        if (spec.OpensSessions) return ClientMissing(vnc ? "VNC" : "远程桌面", spec);
        if (OperatingSystem.IsMacOS())
        {
            if (!vnc && vendor == Bastion.BastionVendor.Fort)
                return MacApps.Has(MacApps.WindowsApp) ? null : "Mac 上的远程桌面（试验）要用 Windows App 打开，这台 Mac 上没有找到它（App Store 里可以下载）";
            return vnc
                ? $"Mac 上还不能打开 VNC：VNC 要交给堡垒机的客户端（{spec.ClientName}）打开，只能在 Windows 上用"
                : $"Mac 上还不能打开远程桌面：远程桌面要交给堡垒机的客户端（{spec.ClientName}）打开，只能在 Windows 上用";
        }
        if (!OperatingSystem.IsWindows()) return $"远程桌面和 VNC 都要交给堡垒机的客户端（{spec.ClientName}）打开，只能在 Windows 上用";
        if (IsRegistered(spec)) return null;
        return $"这台电脑上没有装堡垒机的客户端（{spec.ClientName}，堡垒机网页上可以下载），远程桌面和 VNC 都要交给它打开";
    }

    public string? SessionClientMissing(bool files, string vendor) =>
        Bastion.BastionVendor.DesktopClient(vendor) is { OpensSessions: true } spec ? ClientMissing(files ? "SFTP" : "SSH", spec) : "当前堡垒机类型的 SSH 和 SFTP 不经过本地客户端";

    /// <summary>A vendor whose client opens everything: says just what was clicked.</summary>
    static string? ClientMissing(string what, Bastion.BastionVendor.DesktopClientSpec spec)
    {
        // Spaced as a Latin word is.
        string open = char.IsAscii(what[0]) ? "打开 " + what : "打开" + what, subject = char.IsAscii(what[0]) ? what + " " : what;
        if (!OperatingSystem.IsWindows()) return $"{(OperatingSystem.IsMacOS() ? "Mac 上" : "这个系统上")}还不能从这里{open}：{subject}要交给堡垒机的客户端（{spec.ClientName}）打开，只能在 Windows 上用";
        return IsRegistered(spec) ? null : $"这台电脑上没有装堡垒机的客户端（{spec.ClientName}，请从堡垒机网页或管理员那里获取），{subject}要交给它打开";
    }

    /// <summary>What the vendor's client registers under HKCR (e.g. isomp\shell\open\command → "…\sso.exe" "%1").</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static bool IsRegistered(Bastion.BastionVendor.DesktopClientSpec spec)
    {
        try
        {
            using var command = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(spec.WindowsRegistrySubKey);
            return command?.GetValue("") is string { Length: > 0 };
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    public Task<string?> StartDesktopClientAsync(string address, string vendor = Bastion.BastionVendor.Fort) => Dispatcher.UIThread.InvokeAsync<string?>(() =>
    {
        // Only what the vendor's allow-list permits (e.g. isomp:// and Base64). System.Uri would lower-case it as a host.
        if (Bastion.BastionVendor.ValidateDesktopAddress(vendor, address) is { } invalid) return invalid;
        try
        {
            using var started = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true });
            return null;
        }
        // Never the exception's own message: it names the file it started, i.e. the address with the one-time sid in it.
        catch (System.ComponentModel.Win32Exception e) { return $"{new System.ComponentModel.Win32Exception(e.NativeErrorCode).Message}（错误 {e.NativeErrorCode}）"; }
        catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException) { return "系统没有打开它"; }
    }).GetTask();

    public bool DesktopByWindowsApp => OperatingSystem.IsMacOS();

    public async Task<string?> StartWindowsAppAsync(string address)
    {
        if (!OperatingSystem.IsMacOS()) return "只在 Mac 上交给 Windows App";
        if (!Bastion.FortDesktop.IsWindowsAppAddress(address)) return "地址不是给 Windows App 的 rdp://";
        // open(1) with Windows App named, the address as one argument (no shell); what it prints is not shown: it may
        // repeat the address, i.e. the one-time sid.
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-b", MacApps.WindowsApp, address }) start.ArgumentList.Add(argument);
        try
        {
            using var open = System.Diagnostics.Process.Start(start);
            if (open == null) return "系统没有启动 open";
            var said = Task.WhenAll(open.StandardOutput.ReadToEndAsync(), open.StandardError.ReadToEndAsync());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await open.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { return "open 20 秒没有结束"; }
            await said;
            return open.ExitCode == 0 ? null : $"open 没有打开 Windows App（退出码 {open.ExitCode}）";
        }
        catch (System.ComponentModel.Win32Exception e) { return $"{new System.ComponentModel.Win32Exception(e.NativeErrorCode).Message}（错误 {e.NativeErrorCode}）"; }
    }

    public string ScreenSize()
    {
        // As the page's window.screen: the screen of the window in front, in device-independent pixels.
        if (Dispatcher.UIThread.CheckAccess() && owner() is { } window && (window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary) is { } screen)
        {
            var size = screen.Bounds.Size.ToSize(screen.Scaling);
            int width = (int)Math.Round(size.Width), height = (int)Math.Round(size.Height);
            if (width is > 0 and < 100000 && height is > 0 and < 100000) return $"{width}*{height}";
        }
        return "1920*1080";
    }

    public void ShowAccounts(AccountsViewModel accounts) => Dispatcher.UIThread.Post(() =>
    {
        var window = new Views.AccountsWindow { DataContext = accounts };
        window.Closed += (_, _) => accounts.Dispose();
        if (owner() is { } o) window.Show(o); else window.Show();
    });

    public void ShowSettings(SettingsViewModel settings) => Dispatcher.UIThread.Post(() =>
    {
        var window = new Views.SettingsWindow { DataContext = settings };
        if (owner() is { } o) window.Show(o); else window.Show();
    });

    public Task<bool> ReviewPasteAsync(PasteReview review) => Dispatcher.UIThread.InvokeAsync(() => PasteDialog.AskAsync(owner(), review));

    public Task<Library.TunnelDefinition?> EditTunnelAsync(Library.TunnelDefinition? existing, IReadOnlyList<Library.StudioProfile> sshProfiles) =>
        Dispatcher.UIThread.InvokeAsync(() => TunnelDialog.AskAsync(owner(), existing, sshProfiles));

    /// <summary>The window this interaction belongs to: also when the user is in another one.</summary>
    public void Moved() => CloseGuard.MovedIn(owner());

    public void Toast(ToastMessage message) => Dispatcher.UIThread.Post(() => (owner()?.DataContext as MainWindowViewModel)?.Toasts.Show(message));

    public Task OpenFolderAsync(string path) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner() is { } window && Directory.Exists(path)) await window.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
    });

    public Task CopyTextAsync(string text) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (owner()?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    });
}
