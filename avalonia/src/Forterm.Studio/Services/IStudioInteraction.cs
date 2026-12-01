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

    /// <summary>Why the bastion vendor's own client (IsompSSO, which the portal's page hands its isomp:// addresses to) cannot
    /// open a remote desktop on this computer (not Windows, not installed); null when it can.</summary>
    string? DesktopClientMissing();

    /// <summary>Hands an isomp:// address to that client, as the page's <c>window.location.href</c> does (explicit user
    /// action); null when the system started it, otherwise what it said.</summary>
    Task<string?> StartDesktopClientAsync(string address);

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
