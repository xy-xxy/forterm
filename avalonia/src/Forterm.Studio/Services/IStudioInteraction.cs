using Forterm.Core;
using Forterm.Studio.ViewModels;

namespace Forterm.Studio.Services;

/// <summary>Questions and pickers that need the user. Callers may invoke these from any
/// thread; implementations marshal to the UI thread themselves.</summary>
public interface IStudioInteraction
{
    /// <summary>Password or keyboard-interactive answers; null when the user cancels.
    /// Callers clear the returned array after use.</summary>
    Task<string[]?> AskCredentialsAsync(CredentialChallenge challenge, CancellationToken ct);

    /// <summary>A picture captcha of a bastion's login page, shown with "换一张": the user reads and types it. Null when
    /// cancelled. Nothing in Studio ever reads the picture itself.</summary>
    Task<string?> AskCaptchaAsync(CaptchaQuestion question, CancellationToken ct);

    /// <summary>First-use or changed host key. False rejects the connection.</summary>
    Task<bool> ConfirmHostKeyAsync(HostKeyQuestion question, CancellationToken ct);

    Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger);

    /// <summary>"上传文件夹": compressed (the default) or file by file, and what becomes of the archive; null: cancelled.</summary>
    Task<FolderUploadChoice?> ChooseFolderUploadAsync(FolderUploadQuestion question);

    /// <summary>Single-line text (group names); null when cancelled.</summary>
    Task<string?> PromptTextAsync(string title, string label, string initial);

    /// <summary>Shows the connection editor; true when the user saved.</summary>
    Task<bool> EditConnectionAsync(ConnectionEditorViewModel editor);

    Task<string?> PickOpenFileAsync(string title);
    /// <summary>Several local files (upload); empty when cancelled.</summary>
    Task<string[]> PickOpenFilesAsync(string title);
    Task<string?> PickFolderAsync(string title);
    /// <summary>A program of this computer: an .exe on Windows; on macOS an application (.app) or an executable file. Null when
    /// cancelled.</summary>
    Task<string?> PickProgramAsync(string title);
    Task<string?> PickSaveFileAsync(string title, string suggestedName);
    Task CopyTextAsync(string text);

    /// <summary>A short message in the corner of the window. Never the only place something important is said.</summary>
    void Toast(ToastMessage message);

    /// <summary>Shows a local folder in the system's file manager (explicit user action).</summary>
    Task OpenFolderAsync(string path);

    /// <summary>Opens the process manager window (non-modal). The window disposes the model when closed.</summary>
    void ShowProcesses(ProcessListViewModel processes);

    /// <summary>"修改权限": returns the requested normal bits (000–777), or null when cancelled.
    /// <paramref name="sudoAvailable"/> offers the sudo (root) option for SFTP over SSH.</summary>
    Task<PermissionRequest?> EditPermissionsAsync(PermissionSnapshot current, bool sudoAvailable);

    /// <summary>After <paramref name="after"/>, clears the clipboard only if it still holds <paramref name="expected"/>.</summary>
    void ClearClipboardLater(string expected, TimeSpan after);

    /// <summary>Opens an http(s) address in the system browser (explicit user action).</summary>
    Task OpenUrlAsync(string url);

    /// <summary>Why a remote desktop (or with <paramref name="vnc"/> a VNC session) cannot be opened on this computer: on
    /// Windows the bastion vendor's own client (e.g. IsompSSO, which the portal's page hands its isomp:// addresses to) is not
    /// installed; on macOS (<see cref="DesktopByWindowsApp"/>) Windows App is not, or it is VNC or another vendor; elsewhere
    /// neither is there. Null when it can.</summary>
    string? DesktopClientMissing(bool vnc, string vendor = Bastion.BastionVendor.Fort);

    /// <summary>The same for SSH, or SFTP with <paramref name="files"/>, of a vendor whose page hands them to its own client
    /// too (<see cref="Bastion.BastionVendor.SessionsByClient"/>).</summary>
    string? SessionClientMissing(bool files, string vendor);

    /// <summary>Hands a validated client address to <paramref name="vendor"/>'s client, as the page's <c>window.location.href</c>
    /// does (explicit user action); null when the system started it, otherwise what it said (never the address).</summary>
    Task<string?> StartDesktopClientAsync(string address, string vendor = Bastion.BastionVendor.Fort);

    /// <summary>macOS (alpha.29, a trial): remote desktops go to Windows App (<see cref="Bastion.FortDesktop.WindowsAppAddress"/>)
    /// instead of the vendor's client, which has no Mac version.</summary>
    bool DesktopByWindowsApp { get; }

    /// <summary>Hands such an rdp:// address to Windows App (explicit user action); null when it was started, otherwise
    /// what went wrong (never the address: it holds the one-time sid).</summary>
    Task<string?> StartWindowsAppAsync(string address);

    /// <summary>The size of the screen Studio is on as a page's <c>window.screen</c> gives it: "width*height" in
    /// device-independent pixels.</summary>
    string ScreenSize();

    void ShowAccounts(AccountsViewModel accounts);

    /// <summary>Opens the settings window (non-modal). The window disposes the model when closed.</summary>
    void ShowSettings(SettingsViewModel settings);

    /// <summary>Shows clipboard text before it goes into a terminal; true = paste it.</summary>
    Task<bool> ReviewPasteAsync(PasteReview review);

    /// <summary>Something with a × has just gone away in this window, and the next × has taken its place (see
    /// <see cref="CloseGuard"/>): that window's × do not react for a moment.</summary>
    void Moved();

    /// <summary>New/edit tunnel; null when cancelled.</summary>
    Task<Library.TunnelDefinition?> EditTunnelAsync(Library.TunnelDefinition? existing, IReadOnlyList<Library.StudioProfile> sshProfiles);
}

/// <summary>A captcha to type: what is being logged into, the picture as the portal sent it, what was wrong with the answer
/// before (or null), and how to get another picture (the one before is no longer valid then).</summary>
public sealed record CaptchaQuestion(string Context, byte[] Picture, string? Notice, Func<CancellationToken, Task<byte[]>> Another);

/// <summary>Requested permission change. <see cref="FileMode"/> applies to files inside a recursive
/// directory change; null keeps those files unchanged. <see cref="UseSudo"/> applies through sudo
/// on a separate exec channel of the same SSH connection (never the terminal).</summary>
public sealed record PermissionRequest(uint Mode, bool Recursive, uint? FileMode, bool UseSudo = false);

/// <summary>How a folder goes up: packed into one <c>name.tar.gz</c> (the default), or each file on its own.</summary>
public enum FolderUploadWay { Compressed, FileByFile }

/// <summary>What becomes of the uploaded archive: kept as it is (the default), unpacked by a command typed into the terminal
/// (asked once more), or unpacked on a separate command channel (some bastions end the whole connection for that).</summary>
public enum ArchiveAfter { Keep, Terminal, Server }

/// <summary>What "上传文件夹" is about, and which ways of unpacking this session offers (a reason when it does not).</summary>
public sealed record FolderUploadQuestion(string Name, string Directory, int Files, int Directories, long Bytes, int SkippedLinks, string? NoTerminal, string? NoServer);

public sealed record FolderUploadChoice(FolderUploadWay Way, ArchiveAfter After);
