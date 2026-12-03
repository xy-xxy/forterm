using System.Windows.Input;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Mvvm;
using Forterm.Studio.Services;

namespace Forterm.Studio.ViewModels;

/// <summary>"root 模式" of the file column (alpha.22, see <see cref="RootRelay"/>): the file channel's account may not
/// read or write where root's files are, and root may not log in. The user switches the terminal in front to root
/// (<c>su -</c>); from then on everything this column does to files (browsing, opening and saving, downloading and
/// uploading files and folders, new files and folders, and since alpha.25 delete, rename, permissions and compress) is
/// done by root there, one command line each, and the contents go through a staging directory of the login account.
/// Root acts only in directories the login account cannot change (see <see cref="RootRelay"/>). Nothing is typed before
/// the user turns it on, and the terminal is the one named then.</summary>
public sealed partial class WorkspaceViewModel
{
    RootRelay? relay;
    RootFileActions? rootFiles;
    /// <summary>The file channel's own lister, while root lists.</summary>
    DirectoryLister? accountLister;
    bool rootOn, rootChecking;
    string rootText = "";

    /// <summary>Tests: the shell that root commands are typed into, instead of the terminal tab.</summary>
    internal Func<WorkspaceViewModel, TerminalTabViewModel, IRelayTerminal>? RelayTerminalFor { get; set; }
    /// <summary>Tests: where the staging directory goes instead of the home directory, and the user commands must run as.</summary>
    internal string? RelayParent { get; set; }
    internal long RelayUser { get; set; }
    /// <summary>Tests: whom root's directories must not be changeable by, instead of the login account (their directories
    /// are their own).</summary>
    internal long? RelayAccount { get; set; }
    /// <summary>Tests: where root's tools are taken from (their stand-ins first).</summary>
    internal string? RelayTools { get; set; }
    /// <summary>The tree being listed again as root mode begins or ends.</summary>
    internal Task RootLoading { get; private set; } = Task.CompletedTask;

    public ICommand RootModeCommand { get; private set; } = null!;
    public ICommand RootReadyCommand { get; private set; } = null!;
    public ICommand RootExitCommand { get; private set; } = null!;

    /// <summary>Root mode has begun: waiting for <c>su -</c>, or on.</summary>
    public bool IsRootMode => relay != null;
    public bool IsRootOn => rootOn;
    public bool IsRootWaiting => relay != null && !rootOn;
    public bool CanRootReady => IsRootWaiting && !rootChecking;
    public string RootText { get => rootText; private set => Set(ref rootText, value); }
    /// <summary>Root mode can be offered: SFTP files, and a terminal of an SSH session next to them.</summary>
    public bool CanRootMode => relay != null || actions?.Source is SftpLease && Desk is { session: not null };

    void InitRootCommands()
    {
        RootModeCommand = new AsyncCommand(() => IsRootMode ? ExitRootAsync() : EnterRootAsync(), Report);
        RootReadyCommand = new AsyncCommand(RootReadyAsync, e => { rootChecking = false; RaiseRoot(); Report(e); });
        RootExitCommand = new AsyncCommand(ExitRootAsync, Report);
    }

    void RaiseRoot()
    {
        Raise(nameof(IsRootMode)); Raise(nameof(IsRootOn)); Raise(nameof(IsRootWaiting)); Raise(nameof(CanRootReady)); Raise(nameof(CanRootMode)); Raise(nameof(CanCompress));
    }

    async Task EnterRootAsync()
    {
        if (relay != null || disposed != 0) return;
        if (actions?.Source is not SftpLease lease) { FileNotice = "root 模式需要 SFTP 文件会话"; return; }
        var desk = Desk;
        if (desk.session == null || desk.ActiveTerminal is not { HasConnection: true } tab)
        { FileNotice = "root 模式需要同一台机器上已经打开的 SSH 终端：请把这个文件会话关联到那台机器的终端会话"; return; }
        // The shell named in the question, not one that took its place meanwhile.
        long shell = tab.Control.SessionId;
        if (!await interaction.ConfirmAsync("用 root 访问文件",
                $"文件栏登录的账号没有权限的地方，可以借一个切换成 root 的终端来操作。\n\n"
                + $"1. 将使用终端“{tab.Title}”（现在在前面的那个）。想用单独的终端，请先用终端栏的“+”新开一个并切到它，再开启。\n"
                + "2. 开启后，请在这个终端里输入 su - 和 root 密码，然后点文件栏上的“已切换”。\n"
                + "3. 之后文件栏的操作（浏览、打开和保存、上传和下载、新建、删除、改名、改权限、压缩），Studio 会在这个终端里输入命令（一次一条，只在它停在提示符时），由 root 执行；堡垒机可能会审计这些命令。\n"
                + $"4. 文件内容经过登录账号家目录下的 {RootRelay.Folder}（只有本账号能读写），用完就删。\n\n"
                + "root 只在登录账号改动不了的目录里操作；登录账号自己能写的目录（例如它的家目录、/tmp），请退出 root 模式直接处理。同名的文件不覆盖。", "开启", danger: false)) return;
        if (disposed != 0 || relay != null || !ReferenceEquals(desk, Desk) || !desk.Terminals.Contains(tab) || !tab.HasConnection || tab.Control.SessionId != shell) { FileNotice = "终端已变化，root 模式没有开启"; return; }
        var terminal = RelayTerminalFor?.Invoke(desk, tab) ?? new TabRelayTerminal(desk, tab, shell);
        var started = await RootRelay.StartAsync(new SftpRelayFiles(lease), terminal, lifetime.Token, RelayParent, RelayUser, RelayAccount);
        if (disposed != 0 || relay != null || !ReferenceEquals(actions?.Source, lease)) { _ = started.DisposeAsync().AsTask(); return; }
        if (RelayTools != null) started.Tools = RelayTools;
        relay = started;
        rootFiles = new RootFileActions(started, lease, queue!, interaction, Title, path => Dispatcher.UIThread.Post(() => _ = ReloadDirectoryAsync(path)));
        rootFiles.Queued += (id, kind) => Transfers?.Register(id, kind);
        RootText = $"请在终端“{tab.Title}”里输入 su - 切换到 root，然后点“已切换”";
        desk.ShowTerminal = true;
        desk.ActiveTerminal = tab;
        RaiseRoot();
    }

    async Task RootReadyAsync()
    {
        if (relay is not { } r || rootOn || rootChecking) return;
        rootChecking = true;
        RaiseRoot();
        RootText = "正在确认终端是否已经是 root…";
        long user;
        try { user = await r.ProbeAsync(lifetime.Token); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            if (ReferenceEquals(relay, r)) RootText = Short(e.Message);
            return;
        }
        finally { rootChecking = false; RaiseRoot(); }
        if (!ReferenceEquals(relay, r) || disposed != 0) return;
        if (user != r.ExpectedUser) { RootText = $"终端“{r.TerminalTitle}”现在还不是 root（id -u 是 {user}）。请在那里输入 su -，再点“已切换”"; return; }
        rootOn = true;
        accountLister ??= lister;
        lister = (path, refresh, ct) => RootListAsync(r, path, ct);
        RootText = $"root 模式：需要 root 的操作在终端“{r.TerminalTitle}”里执行";
        RaiseRoot();
        await (RootLoading = LoadTreeAsync(CurrentDirectory, lifetime.Token));
    }

    async Task<IReadOnlyList<RemoteEntry>> RootListAsync(RootRelay r, string path, CancellationToken ct)
    {
        try { return await r.ListAsync(path, ct); }
        catch (RelayNotRootException e) { Dispatcher.UIThread.Post(() => RootLost(r, e.Message)); throw; }
    }

    /// <summary>The account's own listings again. What root changed meanwhile is not in the file channel's cache: each
    /// directory is listed afresh the first time.</summary>
    static DirectoryLister Afresh(DirectoryLister inner)
    {
        var listed = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        return (path, refresh, ct) => inner(path, refresh || listed.TryAdd(path, true), ct);
    }

    /// <summary>The terminal is no longer root (su ended): back to waiting, the tree listed by the account again (every
    /// row lists through the current lister, so nothing more is typed).</summary>
    void RootLost(RootRelay r, string why)
    {
        if (!ReferenceEquals(relay, r) || !rootOn) return;
        rootOn = false;
        if (accountLister != null) { lister = Afresh(accountLister); accountLister = null; }
        RootText = why;
        RaiseRoot();
        if (disposed == 0 && lister != null) RootLoading = LoadTreeAsync(CurrentDirectory, lifetime.Token);
    }

    /// <summary>The file channel stopped or the session closes: root mode ends with it (its staging directory is removed
    /// where the channel still answers, otherwise at a later root mode a day on).</summary>
    void EndRoot()
    {
        if (relay is not { } r) return;
        relay = null;
        rootFiles = null;
        rootOn = false;
        if (accountLister != null) { lister = Afresh(accountLister); accountLister = null; }
        RootText = "";
        _ = r.DisposeAsync().AsTask();
        if (disposed == 0) RaiseRoot();
    }

    /// <summary>What root mode stands for in a failure: the terminal left root.</summary>
    void RootFailed(Exception e)
    {
        if (e is RelayNotRootException && relay is { } r) RootLost(r, e.Message);
    }

    async Task ExitRootAsync()
    {
        if (relay is not { } r) return;
        relay = null;
        rootFiles = null;
        rootOn = false;
        if (accountLister != null) { lister = Afresh(accountLister); accountLister = null; }
        RootText = "";
        RaiseRoot();
        _ = r.DisposeAsync().AsTask();
        FileNotice = "已退出 root 模式；终端里的 root shell 还在，不用时请在那里输入 exit";
        if (lister != null && disposed == 0) await (RootLoading = LoadTreeAsync(CurrentDirectory, lifetime.Token));
    }

    /// <summary>Root mode is on: what the column does goes there. Waiting for su: nothing is done, the user is told why
    /// (never done as the login account instead).</summary>
    bool RootWaits()
    {
        if (relay == null || rootOn) return false;
        FileNotice = "root 模式还在等终端切换到 root：请先在终端里 su -，再点“已切换”；或者退出 root 模式";
        return true;
    }

    /// <summary>A step of root mode: a terminal that left root is noticed (back to waiting for su).</summary>
    async Task RootDoAsync(Func<RootFileActions, Task> run)
    {
        try { await run(rootFiles!); }
        catch (Exception e) when (e is not OperationCanceledException) { RootFailed(e); throw; }
    }

    async Task RootUploadAsync(string target, IReadOnlyList<string> paths, int unreachable)
    {
        var files = paths.Where(p => !Directory.Exists(p)).ToList();
        var folders = paths.Where(Directory.Exists).ToList();
        int queued = 0, foldersQueued = 0;
        var parts = new List<string>();
        try { if (files.Count > 0) queued = await rootFiles!.UploadFilesAsync(target, files, lifetime.Token); }
        catch (Exception e) when (e is not OperationCanceledException) { RootFailed(e); parts.Add(Short(e.Message)); }
        // Each folder is asked on its own, as from the menu.
        foreach (string folder in folders)
        {
            if (!rootOn || rootFiles == null) { parts.Add($"“{Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))}”没有上传（root 模式已停止）"); continue; }
            try { if (await rootFiles.UploadFolderAsync(target, folder, lifetime.Token)) foldersQueued++; }
            catch (Exception e) when (e is not OperationCanceledException) { RootFailed(e); parts.Add($"“{Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))}”：{Short(e.Message)}"); }
        }
        if (unreachable > 0) parts.Add($"{unreachable} 项不是本机文件");
        string what = string.Join("、", new[] { queued > 0 ? $"{queued} 个文件" : "", foldersQueued > 0 ? $"{foldersQueued} 个文件夹" : "" }.Where(x => x.Length > 0));
        FileNotice = (what.Length > 0 ? $"已加入传输队列（root）：{what} → {target}" : "未上传任何文件") + (parts.Count > 0 ? "。" + string.Join("；", parts) : "");
    }

    async Task RootDownloadFolderAsync(FileNodeViewModel node, string localParent) => await RootDoAsync(async root =>
    {
        if (await root.DownloadFolderAsync(node, localParent, lifetime.Token)) { downloadedTo = localParent; FileNotice = "下载文件夹已加入传输队列（root）"; }
    });

    async Task RootDownloadAsync(FileNodeViewModel node, string localPath)
    {
        try
        {
            if (await rootFiles!.DownloadFileAsync(node, localPath, lifetime.Token)) { downloadedTo = Path.GetDirectoryName(localPath) ?? ""; FileNotice = "下载已加入传输队列（root）"; }
        }
        catch (Exception e) when (e is not OperationCanceledException) { RootFailed(e); throw; }
    }

    async Task RootCreateAsync(string parent, string name, bool folder)
    {
        try
        {
            if (folder) await rootFiles!.CreateFolderAsync(parent, name, lifetime.Token); else await rootFiles!.CreateFileAsync(parent, name, lifetime.Token);
            FileNotice = folder ? "已新建文件夹（root）" : "已新建文件（root）";
        }
        catch (Exception e) when (e is not OperationCanceledException) { RootFailed(e); throw; }
        finally { _ = ReloadDirectoryAsync(parent); }
    }

    async Task<IRemoteTextDocument> RootOpenTextAsync(FileNodeViewModel node)
    {
        try { return await rootFiles!.OpenTextAsync(node, () => rootOn ? rootFiles : null, lifetime.Token); }
        catch (Exception e) when (e is not OperationCanceledException) { RootFailed(e); throw; }
    }

    /// <summary>The terminal tab root commands are typed into: only into the shell that was there when root mode began,
    /// and only when it waits at its prompt quietly: no program on the whole screen, no question such as su's
    /// "Password:", nothing the user began to type (also what the server has not echoed yet: the user typed nothing for a
    /// moment, and no line is begun), and nothing printed between two looks. The last look and the write are one turn of
    /// the UI thread. What is typed is not the user's keystrokes (<c>byUser: false</c>).</summary>
    sealed class TabRelayTerminal(WorkspaceViewModel desk, TerminalTabViewModel tab, long shell) : IRelayTerminal
    {
        static readonly TimeSpan Quiet = TimeSpan.FromSeconds(1);
        public string Title => tab.Title;

        public async Task<string?> TypeAsync(string line, CancellationToken ct)
        {
            long seen = -2;
            for (int i = 0; ; i++)
            {
                var result = await Dispatcher.UIThread.InvokeAsync<(string? Why, Task<bool>? Written)>(() =>
                {
                    if (desk.disposed != 0 || !desk.Terminals.Contains(tab) || !tab.Control.IsLive || tab.Control.SessionId != shell)
                        return ("中转终端已经关闭或换了会话；请退出 root 模式后重新开启", null);
                    var place = tab.Control.ReadPlace();
                    var typing = tab.Idle?.Typing ?? (TimeSpan.MaxValue, false);
                    bool quiet = !place.FullScreen && place.AtPrompt && !typing.Unfinished && typing.SinceTyped >= Quiet && place.Output == seen;
                    seen = place.Output;
                    return quiet ? (null, desk.WriteTerminalAsync(tab, line + "\r", "root 中转命令", byUser: false)) : ("", null);
                });
                if (result.Written is { } written) return await written ? null : "命令没有写入终端";
                if (result.Why is { Length: > 0 } why) return why;
                if (i >= 60) return $"终端“{tab.Title}”现在不在 shell 的提示符，或者你正在里面输入（也可能有程序在运行、在等输入，或者提示符认不出来），命令没有输入";
                await Task.Delay(150, ct);
            }
        }
    }
}
