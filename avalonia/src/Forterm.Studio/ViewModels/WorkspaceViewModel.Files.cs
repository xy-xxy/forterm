using System.Windows.Input;
using Forterm.Studio.Launch;
using Forterm.Studio.Mvvm;
using Forterm.Studio.Services;

namespace Forterm.Studio.ViewModels;

/// <summary>File tree commands (toolbar, path bar and the right-click menu).</summary>
public sealed partial class WorkspaceViewModel
{
    public ICommand RefreshDirectoryCommand { get; private set; } = null!;
    public ICommand UploadFilesCommand { get; private set; } = null!;
    public ICommand UploadFolderCommand { get; private set; } = null!;
    public ICommand NewFileCommand { get; private set; } = null!;
    public ICommand NewFolderCommand { get; private set; } = null!;
    public ICommand DownloadCommand { get; private set; } = null!;
    public ICommand CopyPathCommand { get; private set; } = null!;
    public ICommand CopyDirectoryPathCommand { get; private set; } = null!;
    public ICommand BeginEditPathCommand { get; private set; } = null!;
    public ICommand SubmitPathCommand { get; private set; } = null!;
    public ICommand CopyNameCommand { get; private set; } = null!;
    public ICommand CdToTerminalCommand { get; private set; } = null!;
    public ICommand NewTerminalHereCommand { get; private set; } = null!;
    public ICommand RenameCommand { get; private set; } = null!;
    public ICommand DeleteCommand { get; private set; } = null!;
    public ICommand NavigateCommand { get; private set; } = null!;
    public ICommand NavigateRootCommand { get; private set; } = null!;
    public ICommand EnterDirectoryCommand { get; private set; } = null!;
    public ICommand OpenEditorCommand { get; private set; } = null!;
    /// <summary>A double click or Enter on a file: opened as the settings say ("默认打开文件方式").</summary>
    public ICommand OpenFileCommand { get; private set; } = null!;
    /// <summary>"打开方式": the parameter is one of <see cref="ExternalEditors"/>.</summary>
    public ICommand OpenWithCommand { get; private set; } = null!;
    public ICommand PermissionsCommand { get; private set; } = null!;
    public ICommand CompressCommand { get; private set; } = null!;
    public ICommand DownloadToDesktopCommand { get; private set; } = null!;
    public bool CanCompress => session != null || rootOn;

    void InitFileCommands()
    {
        AsyncCommand Command(Func<Task> run) => new(async () =>
        {
            if (actions == null) { FileNotice = "文件通道不可用"; return; }
            await run();
        }, Report);
        RefreshDirectoryCommand = Command(() => ReloadDirectoryAsync(CurrentDirectory));
        UploadFilesCommand = Command(UploadFilesAsync);
        UploadFolderCommand = Command(UploadFolderAsync);
        NewFileCommand = Command(() => CreateAsync(folder: false));
        NewFolderCommand = Command(() => CreateAsync(folder: true));
        DownloadCommand = Command(DownloadAsync);
        CopyPathCommand = new AsyncCommand(() => CopyAsync(selectedNode?.Path ?? CurrentDirectory, "路径"), Report);
        CopyDirectoryPathCommand = new AsyncCommand(() => CopyAsync(CurrentDirectory, "路径"), Report);
        BeginEditPathCommand = new RelayCommand(BeginEditPath);
        // Not single-flight: another path takes the place of the one that is still being looked for.
        SubmitPathCommand = new RelayCommand(() => _ = SubmitPathAsync());
        CopyNameCommand = new AsyncCommand(() => CopyAsync(selectedNode?.Name ?? "", "文件名"), Report);
        CdToTerminalCommand = new AsyncCommand(CdToTerminalAsync, Report);
        NewTerminalHereCommand = new AsyncCommand(NewTerminalHereAsync, Report);
        RenameCommand = Command(RenameAsync);
        DeleteCommand = Command(DeleteAsync);
        NavigateCommand = new RelayCommand(p => { if (p is PathSegment segment) _ = NavigateAsync(segment.FullPath); });
        NavigateRootCommand = new RelayCommand(() => _ = NavigateAsync(rootPath));
        EnterDirectoryCommand = new AsyncCommand(EnterDirectoryAsync, Report);
        OpenEditorCommand = Command(async () => { if (selectedNode is { IsFile: true } node) await OpenEditorAsync(node); else FileNotice = "请选择一个文件"; });
        OpenFileCommand = Command(() => OpenSelectedAsync(Appearance.Current.FileOpener));
        // Not single-flight: another file, or another editor, while one is still being downloaded.
        OpenWithCommand = new RelayCommand(async p =>
        {
            try { if (actions == null) FileNotice = "文件通道不可用"; else if (p is string id) await OpenSelectedAsync(id); }
            catch (Exception e) { Report(e); }
        });
        PermissionsCommand = Command(ChangePermissionsAsync);
        CompressCommand = Command(async () =>
        {
            if (selectedNode is not { } node || RootWaits()) return;
            if (rootOn) { await RootDoAsync(async root => { if (await root.CompressAsync(node, lifetime.Token)) FileNotice = "压缩已排队（root，在终端里执行）"; }); return; }
            if (await actions!.CompressAsync(node, lifetime.Token)) FileNotice = "压缩已排队（服务器端 tar）";
        });
        DownloadToDesktopCommand = Command(async () =>
        {
            if (selectedNode is not { } node) return;
            if (node.IsLink) { FileNotice = "链接不跟随；请在链接目标所在目录下载"; return; }
            if (RootWaits()) return;
            if (rootOn)
            {
                if (node.IsDirectory) await RootDownloadFolderAsync(node, actions!.DownloadHereFolder());
                else await RootDownloadAsync(node, actions!.DownloadHereTarget(node.Name));
                return;
            }
            if (await actions!.DownloadToDesktopAsync(node, lifetime.Token) is { } target) { downloadedTo = Path.GetDirectoryName(target) ?? ""; FileNotice = "已加入下载队列 → " + target; }
        });
        InitRootCommands();
    }

    void Report(Exception e) => FileNotice = e is OperationCanceledException ? "已取消" : Short(e.Message);

    async Task CopyAsync(string text, string what)
    {
        await interaction.CopyTextAsync(text);
        interaction.Toast(new ToastMessage(ToastKind.Success, $"已复制{what}：{Short(text)}"));
    }

    async Task UploadFilesAsync()
    {
        string target = CurrentDirectory;
        var files = await interaction.PickOpenFilesAsync("上传到 " + target);
        if (files.Length > 0) await UploadFilesAsync(target, files);
    }

    Task UploadFilesAsync(string target, IReadOnlyList<string> files) => UploadAsync(target, files, 0);

    /// <summary>Where files dropped on this row (or on empty space) go. A row that only says something ("空目录")
    /// stands for the directory it is in.</summary>
    public string DropDirectory(FileNodeViewModel? node) => node switch
    {
        null => CurrentDirectory,
        { IsPlaceholder: true } => node.Parent is { } parent ? DropDirectory(parent) : CurrentDirectory,
        { IsDirectory: true, IsLink: false } => node.Path,
        _ => node.ParentPath,
    };

    /// <summary>Files and folders dropped on the file column: the same plans, limits and questions as uploading
    /// them from the menu. <paramref name="unreachable"/> items had no local path.</summary>
    public async Task DropAsync(string target, IReadOnlyList<string> paths, int unreachable = 0)
    {
        if (actions == null) { FileNotice = "文件通道不可用"; return; }
        try { await UploadAsync(target, paths, unreachable); }
        catch (Exception e) { Report(e); }
    }

    /// <summary>One after the other; one that is refused does not keep the others back, and is named.</summary>
    async Task UploadAsync(string target, IReadOnlyList<string> paths, int unreachable)
    {
        if (RootWaits()) return;
        if (rootOn) { await RootUploadAsync(target, paths, unreachable); return; }
        int files = 0, folders = 0, left = unreachable;
        var refused = new List<string>();
        // Files first: their questions are short.
        var items = paths.Where(p => !Directory.Exists(p)).Concat(paths.Where(Directory.Exists)).ToList();
        for (int i = 0; i < items.Count; i++)
        {
            string path = items[i], name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            try
            {
                if (Directory.Exists(path)) { if (await actions!.UploadFolderAsync(target, path, lifetime.Token, Unpacker)) folders++; }
                else if (File.Exists(path)) files += await actions!.UploadFilesAsync(target, [path], lifetime.Token);
                else { left++; refused.Add($"“{name}”已不存在"); }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                // Closed, or the connection is gone: none of the rest can be uploaded either.
                left += items.Count - i;
                refused.Insert(0, "已取消，或连接已断开");
                break;
            }
            catch (Exception e)
            {
                string reason = Short(e.Message);
                left++;
                refused.Add(reason.Contains(name, StringComparison.Ordinal) ? reason : $"“{name}”：{reason}");
            }
        }
        if (disposed != 0) return;
        if (unreachable > 0) refused.Add($"{unreachable} 项不是本机文件");
        string queued = string.Join("、", new[] { files > 0 ? $"{files} 个文件" : "", folders > 0 ? $"{folders} 个文件夹" : "" }.Where(x => x.Length > 0));
        FileNotice = (queued.Length > 0 ? $"已加入传输队列：{queued} → {target}" : "未上传任何文件")
            + (left > 0 ? $"。{left} 项没有上传：{string.Join("；", refused.Take(3))}{(refused.Count > 3 ? "…" : "")}" : "");
        if (left > 0 && queued.Length > 0) interaction.Toast(new ToastMessage(ToastKind.Warning, $"{Title}：{left} 项没有上传。{Short(refused[0])}"));
    }

    string downloadedTo = "";
    /// <summary>The menu entry for downloading without asking where to.</summary>
    public string DownloadHereHeader => Appearance.Current.DownloadFolder is { Length: > 0 } folder ? "下载到“" + Short(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder) + "”" : "下载到桌面";

    void OnTransfersEnded(TransferBatch batch)
    {
        if (disposed != 0) return;
        if (batch.Failures.Count > 0)
        {
            interaction.Toast(new ToastMessage(ToastKind.Error, $"{Title}：{batch.Failures.Count} 项没有完成。{Short(batch.Failures[0])}"));
            return;
        }
        if (!Appearance.Current.NotifyTransfers) return; // what went wrong is always said
        var parts = new List<string>();
        if (batch.Uploads > 0) parts.Add($"上传 {batch.Uploads} 项");
        if (batch.Downloads > 0) parts.Add($"下载 {batch.Downloads} 项");
        if (batch.Operations > 0) parts.Add($"文件操作 {batch.Operations} 项");
        if (parts.Count == 0) return; // everything was cancelled
        string folder = downloadedTo;
        interaction.Toast(batch.Downloads > 0 && folder.Length > 0
            ? new ToastMessage(ToastKind.Success, $"{Title}：已完成{string.Join("，", parts)}", "打开文件夹", () => _ = interaction.OpenFolderAsync(folder))
            : new ToastMessage(ToastKind.Success, $"{Title}：已完成{string.Join("，", parts)}"));
    }

    async Task UploadFolderAsync()
    {
        if (RootWaits()) return;
        string target = CurrentDirectory;
        var folder = await interaction.PickFolderAsync("选择要上传到 " + target + " 的文件夹");
        if (folder == null) return;
        if (rootOn) { await RootDoAsync(async root => { if (await root.UploadFolderAsync(target, folder, lifetime.Token)) FileNotice = $"已加入传输队列（root）：文件夹 {Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))} → {target}"; }); return; }
        if (await actions!.UploadFolderAsync(target, folder, lifetime.Token, Unpacker)) FileNotice = $"已加入传输队列：文件夹 {Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))} → {target}";
    }

    /// <summary>Unpacking an uploaded archive in the terminal is offered where these files have a terminal to type into.</summary>
    Action<string>? Unpacker => Desk.session != null ? UnpackInTerminal : null;

    /// <summary>"上传后在终端里解压": once the archive is up, shows the command and, when the user agrees, types it into a
    /// terminal of the session that shows these files, in a subshell (its directory stays): the terminal named in the
    /// question (the one "CD 到终端" would use, whether or not it is in front), re-checked by its shell afterwards, or a new
    /// one where there is none. Asked every time, with the focus on "取消": it comes when the upload ends, maybe while the
    /// user is typing.</summary>
    void UnpackInTerminal(string command) => Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
    {
        try
        {
            var desk = Desk;
            if (disposed != 0 || desk.disposed != 0) return;
            if (desk.session == null) { FileNotice = "压缩包已上传；没有可以输入命令的终端，没有解压"; return; }
            var chosen = desk.ActiveTerminal is { Control.IsLive: true } live ? live : null;
            long shell = chosen?.Control.SessionId ?? 0;
            string intro = desk.IsLaunchedSession ? "这是控制器唤醒的临时会话，Studio 不会自动向它写入任何内容" + (desk.IsIdleOn ? "（你打开的空闲保活除外）" : "") + "。\n" : "";
            string where = chosen != null ? $"终端“{chosen.Title}”" : "新开的终端";
            if (!await interaction.ConfirmAsync("在终端里解压", intro + $"压缩包已上传。现在在{where}里输入下面的命令：在子 shell 里执行，不改变终端的当前目录；同名的文件夹已存在时不解压，解压成功后删除压缩包。\n堡垒机可能会审计；若终端是堡垒机菜单而不是 shell，请取消。\n\n" + command, "输入", danger: true))
            { FileNotice = "压缩包已上传，没有解压"; return; }
            // Typed into the shell the user was told of, not into one started since.
            if (disposed != 0 || desk.disposed != 0 || !ReferenceEquals(desk, Desk) || chosen != null && (!desk.Terminals.Contains(chosen) || !chosen.Control.IsLive || chosen.Control.SessionId != shell))
            { FileNotice = "终端已变化，解压命令没有输入；压缩包已上传"; return; }
            var tab = chosen ?? await desk.AddTerminalAsync();
            if (tab == null || disposed != 0 || desk.disposed != 0) { FileNotice = "终端不可用，解压命令没有输入；压缩包已上传"; return; }
            desk.ActiveTerminal = tab;
            long typedInto = tab.Control.SessionId;
            bool written = await desk.WriteTerminalAsync(tab, "(" + command + ")\r", "解压命令", byUser: true);
            FileNotice = written && tab.Control.SessionId == typedInto ? "已在终端里输入解压命令" : "解压命令可能没有输入到终端；压缩包已上传";
        }
        catch (Exception e) { FileNotice = "解压命令没有输入：" + Short(e.Message); }
    });

    async Task CreateAsync(bool folder)
    {
        if (RootWaits()) return;
        string parent = CurrentDirectory;
        string? name = await interaction.PromptTextAsync(folder ? "新建文件夹" : "新建文件", "名称（在 " + parent + " 下）", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        if (rootOn) { await RootCreateAsync(parent, name.Trim(), folder); return; }
        if (folder) actions!.CreateFolder(parent, name); else actions!.CreateFile(parent, name);
        FileNotice = folder ? "新建文件夹已排队" : "新建文件已排队（同名时不会覆盖）";
    }

    async Task DownloadAsync()
    {
        if (selectedNode is not { } node) { FileNotice = "请先选择要下载的文件或目录"; return; }
        if (RootWaits()) return;
        if (rootOn)
        {
            if (node.IsLink) { FileNotice = "链接不跟随；请在链接目标所在目录下载"; return; }
            if (node.IsDirectory)
            {
                var into = await interaction.PickFolderAsync("选择保存“" + node.Name + "”的本地位置");
                if (into != null) await RootDownloadFolderAsync(node, into);
                return;
            }
            var chosen = await interaction.PickSaveFileAsync("下载 " + node.Name, node.Name);
            if (chosen != null) await RootDownloadAsync(node, chosen);
            return;
        }
        if (node.IsDirectory && !node.IsLink)
        {
            var folder = await interaction.PickFolderAsync("选择保存“" + node.Name + "”的本地位置");
            if (folder != null && await actions!.DownloadFolderAsync(node, folder, lifetime.Token)) { downloadedTo = folder; FileNotice = "下载文件夹已加入传输队列"; }
            return;
        }
        if (node.IsLink) { FileNotice = "链接不跟随；请在链接目标所在目录下载"; return; }
        var path = await interaction.PickSaveFileAsync("下载 " + node.Name, node.Name);
        if (path != null && await actions!.DownloadFileAsync(node, path, lifetime.Token)) { downloadedTo = Path.GetDirectoryName(path) ?? ""; FileNotice = "下载已加入传输队列"; }
    }

    async Task RenameAsync()
    {
        if (selectedNode is not { } node || RootWaits()) return;
        string? name = await interaction.PromptTextAsync("重命名", "新名称", node.Name);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == node.Name) return;
        if (rootOn) { await RootDoAsync(root => { root.Rename(node, name); FileNotice = "重命名已排队（root）；同名的已存在时不改"; return Task.CompletedTask; }); return; }
        actions!.Rename(node, name);
        FileNotice = "重命名已排队；执行前会核对类型和大小，同名的已存在时不改";
    }

    async Task DeleteAsync()
    {
        if (selectedNode is not { } node || RootWaits()) return;
        if (rootOn) { await RootDoAsync(async root => { if (await root.DeleteAsync(node, lifetime.Token)) FileNotice = "删除已排队（root）；执行前会核对它没有变化"; }); return; }
        if (await actions!.DeleteAsync(node, lifetime.Token)) FileNotice = "删除已排队；每一项删除前都会核对类型和大小，变化则停止";
    }

    bool launchTypingConfirmed;

    /// <summary>A session opened by the controller (xshell/xftp), not a saved connection or the local shell.</summary>
    internal bool IsLaunchedSession => profile == null && Kind != WorkspaceKind.Local;

    /// <summary>Another column is maximised over the terminals.</summary>
    internal bool IsCentreCovered { get; set; }

    /// <summary>Controller-launched sessions get nothing written automatically. A user-initiated cd is
    /// typed only after an explicit confirmation (once per workspace), because bastions may audit it
    /// or present a menu rather than a shell.</summary>
    async Task<bool> MayTypeIntoTerminalAsync()
    {
        if (!IsLaunchedSession || launchTypingConfirmed) return true;
        if (!await interaction.ConfirmAsync("向终端输入命令",
                "这是控制器唤醒的临时会话，Studio 不会自动向它写入任何内容" + (IsIdleOn ? "（你打开的空闲保活除外）" : "") + "。\n现在将按你的操作在终端中输入一条 cd 命令（堡垒机可能会审计；若终端是堡垒机菜单而不是 shell，请取消）。\n本会话中不再询问。",
                "输入", danger: false)) return false;
        launchTypingConfirmed = true;
        return true;
    }

    /// <summary>"执行 CD 命令到终端": types <c>cd &lt;dir&gt;</c> into the active terminal (user action).</summary>
    async Task CdToTerminalAsync()
    {
        // Linked files are used next to the terminal of the session that shows them.
        var desk = Desk;
        if (desk.session == null) { FileNotice = "只有 SSH 会话可以联动终端"; return; }
        string directory = CurrentDirectory;
        if (CdCommand(directory) is not { } command) { FileNotice = "路径含控制字符，不输入到终端"; return; }
        if (!await desk.MayTypeIntoTerminalAsync()) return;
        if (desk.disposed != 0 || !ReferenceEquals(desk, Desk)) return;
        desk.ShowTerminal = true;
        var tab = await desk.EnsureShellAsync();
        if (tab == null) { FileNotice = "终端不可用"; return; }
        desk.ActiveTerminal = tab;
        await desk.WriteTerminalAsync(tab, command, "CD 命令", byUser: true);
    }

    /// <summary>"新建终端到当前目录": a new shell tab on the same transport, then <c>cd</c>.</summary>
    async Task NewTerminalHereAsync()
    {
        var desk = Desk;
        if (desk.session == null) { FileNotice = "只有 SSH 会话可以新建终端"; return; }
        string directory = CurrentDirectory;
        if (CdCommand(directory) is not { } command) { FileNotice = "路径含控制字符，不输入到终端"; return; }
        if (!await desk.MayTypeIntoTerminalAsync()) return;
        if (desk.disposed != 0 || !ReferenceEquals(desk, Desk)) return;
        var tab = await desk.AddTerminalAsync();
        if (tab == null) { FileNotice = "终端不可用"; return; }
        await desk.WriteTerminalAsync(tab, command, "CD 命令", byUser: true);
    }

    int navigation;

    /// <param name="follow">The shell went there: that yields to what the user does meanwhile.</param>
    async Task NavigateAsync(string path, bool follow = false)
    {
        if (follow && fileMenuOpen) { deferredFollow = path; return; }
        if (follow && jump != null) return; // the user is on the way to a path they typed
        if (path == rootPath) { SelectNothing(); return; }
        int mine = ++navigation;
        var before = selectedNode;
        var node = await ExpandToAsync(path);
        if (node == null || disposed != 0 || mine != navigation) return;
        if (follow && !ReferenceEquals(before, selectedNode) && selectedNode != null) return;
        if (follow && fileMenuOpen) { deferredFollow = path; return; }
        SelectedNode = node;
    }

    // ---------- path bar: a whole path, typed or pasted ----------

    /// <summary>A path the user asked for and that is being looked for. It ends when another one, or a cancel, takes its place.
    /// List, turn and before are how things were when it set out: who lists, and where the user was.</summary>
    sealed class PathJump(string text, DirectoryLister list, int turn, string? before, CancellationToken lifetime)
    {
        readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        bool ended;
        public string Text => text;
        public DirectoryLister List => list;
        public int Turn => turn;
        public string? Before => before;

        /// <summary>Waits for an answer of the server until the jump ends. Only the waiting is given up, never the request: one
        /// that is broken off stops an FTP connection for good, and leaves root's command half read.</summary>
        public async Task<T> For<T>(Task<T> answer)
        {
            // Nobody may be left to hear that it failed.
            _ = answer.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return await answer.WaitAsync(stop.Token);
        }

        public void End()
        {
            if (ended) return;
            ended = true;
            stop.Cancel();
            stop.Dispose();
        }
    }
    PathJump? jump;
    bool editingPath;
    string pathInput = "", pathRefusal = "";

    /// <summary>The path bar is a field for a path instead of the steps of the current one.</summary>
    public bool IsEditingPath { get => editingPath; private set => Set(ref editingPath, value); }
    /// <summary>What the user types there. Only they (and the beginning of an edit) change it, never the shell's directory.</summary>
    public string PathInput { get => pathInput; set => Set(ref pathInput, value ?? ""); }
    public bool CanEditPath => HasFiles || NeedsDirectory;
    /// <summary>There is a current directory. Before the user has named one, "/" only stands for it.</summary>
    public bool CanCopyDirectoryPath => HasFiles && !NeedsDirectory;
    /// <summary>A typed path is being looked for on the server.</summary>
    public bool IsGoingToPath => jump != null;
    /// <summary>A typed path was reached (true: its row is selected), or refused after asking the server; and whether the
    /// field holds something else by now, because the user has gone on typing.</summary>
    public event Action<bool, bool>? PathJumped;

    void BeginEditPath()
    {
        if (!CanEditPath || IsEditingPath) return;
        PathInput = NeedsDirectory ? "/" : CurrentDirectory;
        IsEditingPath = true;
    }

    /// <summary>Back to the steps; a path that is still being looked for is not gone to.</summary>
    public void CancelEditPath()
    {
        TakeJump(null);
        IsEditingPath = false;
    }

    /// <summary>Another jump, or none, takes the place of the one under way. It is there before the last one is told to
    /// end: what waited for that one may go on at once.</summary>
    void TakeJump(PathJump? next)
    {
        var last = jump;
        jump = next;
        last?.End();
    }

    Task SubmitPathAsync() => GoToPathAsync(PathInput);

    /// <summary>The path cannot be gone to: said below the tree, and the field stays for correcting it.</summary>
    void RefusePath(string why) => FileNotice = pathRefusal = why;

    /// <summary>Shows a typed absolute path in the tree: a directory is opened and selected, a file or link is selected in its
    /// directory. Links are never followed on the way, so ".." is refused: what it means after one, only the server knows.
    /// Whatever stops it, the selection stays where it was.</summary>
    internal async Task GoToPathAsync(string? rawPath)
    {
        string text = (rawPath ?? "").Trim();
        if (text.Length == 0) { CancelEditPath(); return; }
        if (jump?.Text == text) return;
        if (RootWaits()) { pathRefusal = FileNotice; return; }
        if (disposed != 0 || lister == null || !CanEditPath) { RefusePath("文件通道不可用"); return; }
        if (treesLoading > 0) { RefusePath("正在打开另一个目录，请稍候"); return; }
        if (text.Any(char.IsControl)) { RefusePath("路径不能包含控制字符"); return; }
        if (!text.StartsWith('/')) { RefusePath("必须是以 / 开头的绝对路径"); return; }
        string[] parts = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or "..")) { RefusePath("路径不能包含 . 或 ..，请输入完整绝对路径"); return; }
        string path = "/" + string.Join('/', parts), typed = PathInput;
        // What was wrong with the last one; not what anything else has said since.
        if (pathRefusal.Length > 0 && FileNotice == pathRefusal) FileNotice = "";
        var mine = new PathJump(text, lister, ++navigation, selectedNode?.Path, lifetime.Token);
        TakeJump(mine);
        string? why;
        try { why = !NeedsDirectory && IsInTree(path) ? await WalkToAsync(path, mine) : await OpenOutsideAsync(path, mine); }
        catch (Exception e) { why = CannotOpen(path, e); }
        if (disposed != 0 || !ReferenceEquals(jump, mine)) { mine.End(); return; }
        TakeJump(null);
        bool typedOn = PathInput != typed;
        if (why != null) RefusePath(why);
        // Somebody who has gone on typing meanwhile keeps the field.
        else if (!typedOn) IsEditingPath = false;
        PathJumped?.Invoke(why == null, typedOn);
    }

    static string CannotOpen(string path, Exception e) =>
        $"无法打开 {Short(path)}：{(e is OperationCanceledException ? "读取没有完成，服务器没有回应，或文件通道已停止" : Short(e.Message))}";

    const string Reread = "文件列表刚刚重新读取，没有跳转；请再试一次";

    /// <summary>After each answer of the server: true when there is nothing more to do, with what stopped it, if anything did.
    /// Nothing when the user went elsewhere meanwhile; that also ends the edit.</summary>
    bool Ended(PathJump mine, out string? why)
    {
        why = null;
        if (disposed != 0 || !ReferenceEquals(jump, mine)) return true;
        if (!ReferenceEquals(mine.List, lister)) { why = Reread; return true; }
        if (mine.Turn == navigation && (selectedNode == null || selectedNode.Path == mine.Before)) return false;
        CancelEditPath();
        return true;
    }

    /// <summary>There is no tree yet (the server refused REALPATH, and the user names a directory here instead of in the
    /// question), or it does not begin at "/" (the server does not list that) and the path is not below its beginning: a tree
    /// that begins at the path takes its place, all at once and only when the server has listed it. Until then, and
    /// whatever stops it, the rows, the question and what is said there stay as they are.</summary>
    async Task<string?> OpenOutsideAsync(string path, PathJump mine)
    {
        // Without a directory from the server only what the user named may be opened; this is such a one.
        if (sftp is { HasWorkingDirectory: false }) sftp.AuthorizeAbsoluteDirectory(path);
        var top = await mine.For(mine.List(path, false, lifetime.Token));
        if (Ended(mine, out var why)) return why;
        NeedsDirectory = false;
        FileMessage = "";
        ShowTree(path, top);
        SetPath(path);
        return null;
    }

    /// <summary>Down the tree by the names in it, and selects the last one. Returns what stopped it; null when it is there, or
    /// when the user went elsewhere meanwhile.</summary>
    async Task<string?> WalkToAsync(string path, PathJump mine)
    {
        if (path == rootPath) { SelectNothing(); return null; }
        FileNodeViewModel? at = null;
        string[] names = path[rootPath.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < names.Length; i++)
        {
            var next = Named(at, names[i]);
            if (next == null)
            {
                // Made since the directory was listed (mkdir in the terminal): looked for once more.
                string? failed = await ListAgainAsync(at);
                if (Ended(mine, out var why)) return why;
                if (failed != null) return failed;
                next = Named(at, names[i]);
            }
            if (next == null) return "没有找到路径：" + Short(path);
            bool last = i == names.Length - 1;
            if (next is { IsDirectory: true, IsLink: false })
            {
                next.IsExpanded = true;
                await next.EnsureLoadedAsync();
                if (Ended(mine, out var why)) return why;
                // The last one says it in its own row.
                if (!last && Unread(next) is { } failed) return failed;
            }
            else if (!last) return $"“{Short(next.Path)}”{(next.IsLink ? "是符号链接，不跟随展开" : "不是目录")}";
            at = next;
        }
        SelectedNode = at;
        return null;
    }

    /// <summary>The row of this name in a directory (null: at the top); a hidden one is shown because the user asks for it.</summary>
    FileNodeViewModel? Named(FileNodeViewModel? directory, string name)
    {
        if (directory == null) RevealRoot(name); else directory.Reveal(name);
        return (directory?.Children ?? FileRoots).FirstOrDefault(n => !n.IsPlaceholder && n.Name == name);
    }

    /// <summary>Lists a directory (null: the top) again. What went wrong, or null.</summary>
    async Task<string?> ListAgainAsync(FileNodeViewModel? directory)
    {
        if (actions?.Source.Closed.IsCancellationRequested == true) return "文件通道已停止，文件列表不再更新";
        var listing = rootListing;
        await ReloadDirectoryAsync(directory?.Path ?? rootPath);
        // At the top it has said so itself.
        return directory != null ? Unread(directory) : ReferenceEquals(listing, rootListing) ? FileNotice : null;
    }

    /// <summary>Why a directory shows no listing, as its only row says it; null when it was listed.</summary>
    static string? Unread(FileNodeViewModel directory) =>
        directory.Children is [{ IsPlaceholder: true, Name: var note }] && (note.StartsWith("读取失败：", StringComparison.Ordinal) || note.StartsWith("读取没有完成：", StringComparison.Ordinal))
            ? $"“{Short(directory.Path)}”{note}" : null;

    async Task ChangePermissionsAsync()
    {
        if (selectedNode is not { } node || RootWaits()) return;
        if (node.IsLink) { FileNotice = "不修改链接的权限"; return; }
        if (rootOn) { await RootDoAsync(async root => { if (await root.ChangePermissionsAsync(node, lifetime.Token)) FileNotice = "权限修改已排队（root）；执行前会核对它没有变化"; }); return; }
        var current = await actions!.InspectPermissionsAsync(node.Path, lifetime.Token);
        var request = await interaction.EditPermissionsAsync(current, actions.SudoAvailable);
        if (request == null) return;
        if (await actions.ChangePermissionsAsync(node, request.Mode, request.Recursive, request.FileMode, lifetime.Token, request.UseSudo))
            FileNotice = request.UseSudo ? "sudo 权限修改已排队；每一项都会再次核对身份，需要密码时会单独询问" : "权限修改已排队；每一项都会再次核对";
    }

    /// <summary>The server refused REALPATH: open a directory only after the user names it.</summary>
    async Task EnterDirectoryAsync()
    {
        if (sftp == null || lister == null) return;
        string? path = await interaction.PromptTextAsync("打开目录", "绝对路径（以 / 开头）", "/");
        if (string.IsNullOrWhiteSpace(path)) return;
        path = path.Trim();
        if (!path.StartsWith('/')) { FileNotice = "必须是以 / 开头的绝对路径"; return; }
        sftp.AuthorizeAbsoluteDirectory(path);
        // A path that was typed before is no longer wanted.
        CancelEditPath();
        NeedsDirectory = false;
        await LoadTreeAsync(path, lifetime.Token);
    }
}
