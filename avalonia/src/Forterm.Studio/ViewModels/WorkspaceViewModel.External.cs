using System.Runtime.ExceptionServices;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Services;

namespace Forterm.Studio.ViewModels;

/// <summary>Files of this session that are edited in a program of this computer ("打开方式"): each is downloaded into a folder of
/// its own (<see cref="ExternalEditStore"/>), and what is saved there goes back through the session's queue, only over the
/// version it came from, exactly as a save of the built-in editor does. Whatever could not go back stays on this computer,
/// and the user is told where.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>What an external editor is given over SFTP; larger files are downloaded and uploaded by the user.</summary>
    public const long MostExternal = 32L << 20;
    public const int MaxExternals = 100;

    readonly SafeTransfers externalTransfers = new(TransferPolicy.StudioDefault);
    readonly List<ExternalEdit> externals = new();
    readonly HashSet<string> externalsOpening = new(StringComparer.Ordinal);
    ExternalEditStore? externalStore;
    /// <summary>The last thing said here about external editing: what comes next about it may take its place.</summary>
    string externalNotice = "";

    /// <summary>The files that are followed (UI thread).</summary>
    internal IReadOnlyList<ExternalEdit> ExternalEdits => externals;

    void SayExternal(string text) => FileNotice = externalNotice = text;

    Task OpenSelectedAsync(string opener)
    {
        if (selectedNode is not { IsFile: true } node) { FileNotice = "请选择一个文件"; return Task.CompletedTask; }
        if (opener == ExternalEditors.BuiltIn) return OpenEditorAsync(node);
        // The download may wait behind other transfers: the next file can be opened meanwhile.
        _ = OpenExternalAsync(node, opener);
        return Task.CompletedTask;
    }

    /// <summary>Downloads the file and opens it in the editor, or shows the editor the copy it has already. Says itself what went
    /// wrong.</summary>
    internal async Task OpenExternalAsync(FileNodeViewModel node, string opener)
    {
        if (!externalsOpening.Add(node.Path)) { SayExternal($"“{node.Name}”正在下载，下载完成后会打开"); return; }
        try { await OpenExternallyAsync(node, opener); }
        catch (Exception e) when (disposed == 0)
        {
            RootFailed(e);
            SayExternal(e is OperationCanceledException ? $"已取消，没有打开“{node.Name}”" : $"没有打开“{node.Name}”：{Short(e.Message)}");
        }
        catch (Exception) { } // the session is closed
        finally { externalsOpening.Remove(node.Path); }
    }

    async Task OpenExternallyAsync(FileNodeViewModel node, string opener)
    {
        if (!node.IsRegular) throw new IOException("只能用外部编辑器打开普通文件；链接和特殊文件不跟随");
        if (actions!.Source is not SftpLease lease) { SayExternal("FTP 不支持安全的自动覆盖回传；请使用内置编辑器（另存为）或下载编辑"); return; }
        if (RootWaits()) return;
        bool byRoot = rootOn;
        if (!byRoot && !lease.Client.SupportsAtomicReplacement) { SayExternal("这台服务器的 SFTP 不支持安全的原子替换，外部编辑器保存后无法自动回传；请使用内置编辑器（另存为）或下载编辑"); return; }
        long most = byRoot ? RootFileActions.MostExternal : MostExternal;
        void Check()
        {
            if (OpenedAnywhere(Desk, lease.SourceId, node.Path) is var (_, draft) && (draft.IsDirty || draft.IsSaving))
                throw new IOException("它在内置编辑器里有未保存的修改，请先保存或关闭那份草稿，避免两边互相覆盖");
        }
        Check();
        string name = FileActions.LocalName(node.Name);
        int locks = AppLock.Locks;
        ExternalEditor editor;
        try { editor = await ExternalEditors.ResolveAsync(opener, Appearance.Current.CustomEditorPath); }
        catch (IOException e) { throw new IOException(e.Message + "。请在“系统配置 → 编辑器”里选择打开方式，或用文件右键菜单的“打开方式”"); }
        lifetime.Token.ThrowIfCancellationRequested();

        var edit = externals.FirstOrDefault(e => ReferenceEquals(e.Source, lease) && e.RemotePath == node.Path);
        bool unsent = edit != null && await edit.IsUnsentAsync();
        if (edit != null && unsent)
        {
            // Saving again sends it; only after a refusal is there something to decide.
            bool afresh = edit.Problem is { } why && await interaction.ConfirmAsync("本地有未回传的修改",
                $"{node.Path}\n上次保存没有回传：{Short(why)}\n本地修改在 {edit.LocalPath}\n\n选“重新下载”会取服务器上现在的版本来编辑，原来的修改留在本机，但不再自动回传；选“取消”则继续编辑本地这一份。", "重新下载", danger: false);
            lifetime.Token.ThrowIfCancellationRequested();
            if (afresh) { externals.Remove(edit); edit.Dispose(); edit = null; unsent = false; }
            // What the login account was not allowed to write, root may.
            else if (byRoot && !edit.IsRoot) { edit.IsRoot = true; edit.Most = most; }
        }
        else if (edit != null)
        {
            // Nothing of its own: the editor is to show what the server has now.
            var known = edit;
            if (byRoot || known.IsRoot || known.Stamp == null || !File.Exists(known.LocalPath) || (await MetadataOf(known)).Stamp != known.Stamp)
            {
                var got = await FetchExternalAsync(lease, node, byRoot, most);
                await known.ReceiveAsync(got.File, got.Hash);
                // Only now, and all of it: where the new version did not come, the old one still goes back the way it came.
                (known.IsRoot, known.Most, known.Place, known.Stamp) = (byRoot, most, got.Place ?? known.Place, got.Stamp);
            }
        }
        bool made = edit == null;
        if (edit == null)
        {
            if (externals.Count >= MaxExternals) throw new IOException($"这个会话已经在外部编辑器里打开过 {MaxExternals} 个文件；请重新打开会话后再继续");
            SayExternal($"正在下载“{node.Name}”，完成后用 {editor.Title} 打开");
            var got = await FetchExternalAsync(lease, node, byRoot, most);
            try
            {
                lifetime.Token.ThrowIfCancellationRequested();
                edit = new ExternalEdit(externalStore!, lease, node.Path, name, got.File, got.Hash, most, SendExternalAsync, OnExternalFailed) { IsRoot = byRoot, Place = got.Place, Stamp = got.Stamp };
                externals.Add(edit);
            }
            finally { ExternalEditStore.Forget(got.File); }
        }
        string? refused = null;
        try
        {
            Check();
            // Behind the lock screen nothing of a server is put on the screen.
            if (AppLock.IsLocked || AppLock.Locks != locks) refused = "Studio 已锁屏，请解锁后再打开";
            else refused = await ExternalEditors.OpenAsync(editor, edit.LocalPath);
        }
        catch (IOException e) { refused = e.Message; }
        if (disposed != 0) return;
        if (refused != null)
        {
            if (made) { externals.Remove(edit); edit.Dispose(); }
            throw new IOException(refused);
        }
        SayExternal($"已用 {editor.Title} 打开“{node.Name}”；保存后会自动核对远程版本并排队回传" + (unsent && edit.Problem != null ? "（还有没回传的修改，再保存一次就会重试）" : ""));
    }

    Task<RemoteFileVersion> MetadataOf(ExternalEdit edit) => externalTransfers.CaptureRemoteMetadataAsync(edit.Place!, edit.RemoteName, lifetime.Token);

    /// <summary>The file as it is on the server now, in a new local file; through the queue, so it shows, waits its turn and can be
    /// cancelled.</summary>
    async Task<(string File, string Hash, RemoteDirectoryBinding? Place, RemoteStamp? Stamp)> FetchExternalAsync(SftpLease lease, FileNodeViewModel node, bool byRoot, long most)
    {
        if (node.Size > most) throw new IOException($"文件超过 {FileActions.Size(most)}{(byRoot ? "（root 模式的上限）" : "")}，请直接下载编辑");
        externalStore ??= new ExternalEditStore(knownHosts.StoreDirectory);
        string file = externalStore.NewFile(), hash = "";
        RemoteDirectoryBinding? place = null;
        RemoteStamp? stamp = null;
        var root = rootFiles;
        try
        {
            await QueueExternalAsync(TransferKind.Download, node.Name + " · 外部编辑下载", node.ParentPath, lease, async (progress, ct) =>
            {
                if (byRoot) await (root ?? throw new IOException("root 模式没有开启")).FetchExternalAsync(node.Path, node.Size, file, progress, ct);
                else
                {
                    place = await externalTransfers.CaptureDirectoryAsync(lease, node.ParentPath, ct);
                    var version = await externalTransfers.CaptureRemoteMetadataAsync(place, node.Name, ct, most);
                    if (version.Stamp == null) throw new IOException("服务器上已经没有这个文件，请刷新目录");
                    await externalTransfers.DownloadAsync(new DownloadPlan(place, version, externalTransfers.CaptureLocalMetadata(file), false), progress, ct);
                    stamp = version.Stamp;
                }
                hash = (await externalTransfers.CaptureLocalAsync(file, ct)).Hash ?? throw new IOException("下载的文件不见了");
            });
            return (file, hash, place, stamp);
        }
        catch { ExternalEditStore.Forget(file); throw; }
    }

    /// <summary>One entry of "传输管理" (UI thread); ends when that ends, with what it ended with. How it ended is said here, not
    /// with the other transfers.</summary>
    async Task QueueExternalAsync(TransferKind kind, string name, string directory, SftpLease lease, Func<IProgress<TransferProgress>, CancellationToken, Task> run)
    {
        ExceptionDispatchInfo? failed = null;
        var ticket = queue!.Add(name, $"{Title} · {directory}", async (progress, ct) =>
        {
            try { await run(progress, ct); }
            catch (Exception e) { failed = ExceptionDispatchInfo.Capture(e); throw; }
        }, lease.Closed);
        Transfers?.Register(ticket.Id, kind, told: true);
        var ended = await ticket.Completion;
        failed?.Throw();
        if (ended.State != TransferState.Completed) throw new OperationCanceledException(ended.Message);
    }

    /// <summary>A save of the external editor (called on any thread, one at a time for each file): back to the server, over the
    /// version it came from and nothing else.</summary>
    Task SendExternalAsync(ExternalEdit edit, byte[] content, string hash) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        lifetime.Token.ThrowIfCancellationRequested();
        var lease = (SftpLease)edit.Source;
        if (!lease.IsAvailable) throw new IOException("连接已断开");
        string copy = externalStore!.NewFile();
        try
        {
            // The editor may write again while this goes up: what goes up is a copy.
            await ExternalEditStore.WriteAsync(copy, content, lifetime.Token);
            var input = externalTransfers.CaptureLocalMetadata(copy) with { Hash = hash };
            RootFileActions? Root() => rootOn && rootFiles is { } root && ReferenceEquals(root.Source, lease) ? root : null;
            const string noRoot = "它是在 root 模式下打开的，现在 root 模式没有开启；请重新开启 root 模式后再保存一次，就会回传";
            if (edit.IsRoot && Root() == null) throw new IOException(noRoot);
            await QueueExternalAsync(TransferKind.Upload, edit.RemoteName + " · 外部编辑回传", edit.RemoteDirectory, lease, (progress, ct) => edit.IsRoot
                ? (Root() ?? throw new IOException(noRoot)).ReplaceExternalAsync(input, edit.RemotePath, edit.SyncedHash, progress, ct)
                : ReplaceExternalAsync(edit, input, progress, ct));
        }
        catch (Exception e) when (e is not OperationCanceledException) { RootFailed(e); throw; }
        finally { ExternalEditStore.Forget(copy); }
        if (disposed != 0) return;
        // Takes the place of what was said about it before; the rest of the notices stay.
        if (FileNotice == externalNotice && externalNotice.Length > 0) SayExternal($"“{edit.RemoteName}”的外部修改已回传");
        if (Appearance.Current.NotifyTransfers) interaction.Toast(new ToastMessage(ToastKind.Success, $"{Title}：“{edit.RemoteName}”的外部修改已回传"));
        _ = ReloadDirectoryAsync(edit.RemoteDirectory);
    });

    /// <summary>The login account's own way: the file must still have the content that was opened or saved last. Where only its
    /// attributes have changed (permissions, a new time), it is still that version, and keeps the ones it has now.</summary>
    async Task ReplaceExternalAsync(ExternalEdit edit, LocalFileVersion input, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        var place = edit.Place ?? throw new IOException("不知道它在服务器上的位置，请重新打开");
        if (!((SftpLease)edit.Source).Client.SupportsAtomicReplacement) throw new IOException("服务器不支持安全的原子替换");
        var now = await externalTransfers.CaptureRemoteMetadataAsync(place, edit.RemoteName, ct);
        if (now.Stamp == null) throw new IOException("服务器上已经没有这个文件（被删除或改名），没有新建");
        if (now.Stamp != edit.Stamp)
        {
            progress.Report(new(0, input.Stamp!.Length, "核对远程版本"));
            // Larger than anything that was opened or sent from here is another version, and is not read to find that out.
            if (now.Stamp.Length > edit.Most || edit.Stamp is { } before && before.Length != now.Stamp.Length
                || (now = await externalTransfers.CaptureRemoteAsync(place, edit.RemoteName, ct, maxBytes: edit.Most)).Hash != edit.SyncedHash)
                throw new IOException("服务器上的文件在外部编辑期间被改过（版本冲突），没有覆盖");
        }
        await externalTransfers.UploadWithHashAsync(new UploadPlan(place, now with { Hash = edit.SyncedHash }, input, true), progress, ct);
        // It is there. What it is like now is for the next save; unknown, the next one compares the content.
        edit.Stamp = null;
        try { edit.Stamp = (await externalTransfers.CaptureRemoteMetadataAsync(place, edit.RemoteName, edit.Source.Closed)).Stamp; }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or Renci.SshNet.Common.SshException or ObjectDisposedException) { }
    }

    void OnExternalFailed(ExternalEdit edit, Exception e) => Dispatcher.UIThread.Post(() =>
    {
        if (disposed != 0) return;
        string kept = $"本地修改保留在 {edit.LocalPath}";
        string text = e is CommitUncertainException ? $"“{edit.RemoteName}”的外部修改可能已经回传，但没有得到服务器的确认，请核对；{kept}"
            : !edit.Source.IsAvailable ? $"连接已断开，外部保存未能回传；{kept}"
            : e is OperationCanceledException ? $"“{edit.RemoteName}”的外部修改没有回传：已取消；{kept}"
            // The built-in editor's words for the same refusal speak of a draft.
            : $"“{edit.RemoteName}”的外部修改没有回传：{Short(e.Message.Replace("（草稿保留）", ""))}；{kept}";
        SayExternal(text);
        interaction.Toast(new ToastMessage(ToastKind.Error, $"{Title}：{text}", "打开文件夹", () => _ = interaction.OpenFolderAsync(edit.Slot)));
    });

    /// <summary>The built-in editor beside changes of an external one that the server does not have yet: only when the user says
    /// so. (Whoever saves second is refused; nothing is overwritten.)</summary>
    async Task<bool> MayOpenBesideExternalAsync(string path)
    {
        if (externals.FirstOrDefault(e => ReferenceEquals(e.Source, actions?.Source) && e.RemotePath == path) is not { } edit || !await edit.IsUnsentAsync()) return true;
        return await interaction.ConfirmAsync("外部编辑器里有未回传的修改",
            $"{path}\n它正在外部编辑器里编辑，还有修改没有回传（在 {edit.LocalPath}）。\n内置编辑器打开的是服务器上现在的版本；两边都修改时，后保存的一方会因为版本不同被拒绝。", "仍然打开", danger: false);
    }

    static async Task<List<ExternalEdit>> UnsentAsync(IEnumerable<ExternalEdit> edits)
    {
        var unsent = new List<ExternalEdit>();
        foreach (var edit in edits.ToList()) if (await edit.IsUnsentAsync()) unsent.Add(edit);
        return unsent;
    }

    static string ListUnsent(List<ExternalEdit> edits) => string.Join("\n", edits.Select(e => $"{e.RemotePath}\n  本机：{e.LocalPath}"));

    void EndExternals()
    {
        foreach (var edit in externals) edit.Dispose();
        externals.Clear();
        externalStore?.Dispose();
    }
}
