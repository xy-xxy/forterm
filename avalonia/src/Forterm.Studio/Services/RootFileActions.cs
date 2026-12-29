using System.Security.Cryptography;
using Forterm.Core;
using Forterm.Studio.ViewModels;

namespace Forterm.Studio.Services;

/// <summary>What the file column does in "root 模式" (see <see cref="RootRelay"/>): contents go between this computer and
/// the staging directory over the file channel, with the same checks as every transfer (Core's SafeTransfers), and
/// between the staging directory and their place by root in the terminal. Downloads, uploads and saves go through the
/// connection's queue. Uploads make new files only; an editor save replaces only the version that was opened.</summary>
public sealed class RootFileActions(RootRelay relay, SftpLease sftp, TransferQueue queue, IStudioInteraction ui, string title, Action<string> refresh)
{
    readonly SafeTransfers safe = new(TransferPolicy.StudioDefault);

    public event Action<Guid, TransferKind>? Queued;
    public RootRelay Relay => relay;
    public SftpLease Source => sftp;

    void Enqueue(TransferKind kind, string name, string directory, Func<IProgress<TransferProgress>, CancellationToken, Task> run, string? refreshPath)
    {
        var ticket = queue.Add(name, $"{title} · root · {directory}", async (progress, ct) =>
        {
            try { await run(progress, ct); }
            finally { if (refreshPath != null) refresh(refreshPath); }
        }, sftp.Closed);
        Queued?.Invoke(ticket.Id, kind);
    }

    Task<RemoteDirectoryBinding> StagingAsync(CancellationToken ct) => safe.CaptureDirectoryAsync(sftp, relay.Staging, ct);

    /// <summary>A regular file, as root reads it, to <paramref name="localPath"/> (asked first when that exists).</summary>
    public async Task<bool> DownloadFileAsync(FileNodeViewModel node, string localPath, CancellationToken ct)
    {
        if (!node.IsRegular) throw new IOException("只能下载普通文件；链接和特殊文件不跟随");
        var target = safe.CaptureLocalMetadata(localPath);
        bool replace = false;
        if (target.Stamp is { } existing)
        {
            if (existing.Directory) throw new IOException("本地目标是目录，未下载");
            if (!await ui.ConfirmAsync("替换本地文件", $"{localPath} 已存在。\n下载完成并校验前，旧文件保持不动。", "替换", danger: true)) return false;
            replace = true;
        }
        if (node.Size > 1L << 30 && !await ui.ConfirmAsync("下载大文件", $"{node.Name} 有 {node.Size / (double)(1L << 30):0.0} GB。root 会先把它复制到登录账号的暂存目录（{relay.Staging}），下载后删除；请确认那里的磁盘空间够用。", "下载", danger: false)) return false;
        Enqueue(TransferKind.Download, node.Name, node.ParentPath, async (progress, t) =>
        {
            progress.Report(new(0, node.Size, "root 复制中"));
            string staged = await relay.FetchAsync(node.Path, node.Size, t);
            try
            {
                var directory = await safe.CaptureDirectoryAsync(sftp, RootRelay.Join(relay.Staging, staged[..staged.LastIndexOf('/')]), t);
                var input = await safe.CaptureRemoteMetadataAsync(directory, "data", t);
                await safe.DownloadAsync(new DownloadPlan(directory, input, target, replace), progress, t);
            }
            finally { await relay.ReleaseAsync(staged); }
        }, null);
        return true;
    }

    /// <summary>New files only: a name that is there already is named and not queued. Returns how many were queued.</summary>
    public async Task<int> UploadFilesAsync(string remoteDirectory, IReadOnlyList<string> localFiles, CancellationToken ct)
    {
        var present = (await relay.ListAsync(remoteDirectory, ct)).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var taken = new List<string>();
        int queued = 0;
        foreach (string local in localFiles)
        {
            if (Directory.Exists(local)) throw new IOException("root 模式下只能上传文件，不能上传文件夹");
            string name = FileActions.ValidName(Path.GetFileName(local));
            if (present.Contains(name)) { taken.Add(name); continue; }
            var input = safe.CaptureLocalMetadata(local);
            if (input.Stamp is not { Directory: false } stamp) throw new IOException($"“{name}”不是本机的文件");
            Enqueue(TransferKind.Upload, name, remoteDirectory, async (progress, t) =>
            {
                string staged = relay.NewStaged();
                try
                {
                    var directory = await StagingAsync(t);
                    var target = await safe.CaptureRemoteMetadataAsync(directory, staged, t);
                    string hash = await safe.UploadWithHashAsync(new UploadPlan(directory, target, input, false), progress, t);
                    progress.Report(new(stamp.Length, stamp.Length, "提交中"));
                    await relay.InstallNewAsync(staged, remoteDirectory, name, stamp.Length, hash, t);
                }
                finally { await relay.ReleaseAsync(staged); }
            }, remoteDirectory);
            queued++;
        }
        if (taken.Count > 0) throw new IOException($"{string.Join("、", taken.Take(3))}{(taken.Count > 3 ? " 等" : "")} 在 {remoteDirectory} 里已经存在，root 模式下不覆盖" + (queued > 0 ? $"；其余 {queued} 个已加入队列" : ""));
        return queued;
    }

    /// <summary>A UTF-8 text file of at most 1 MiB, as root reads it, for the built-in editor. <paramref name="current"/>
    /// is root mode as it is when the editor saves: on, or not.</summary>
    public async Task<IRemoteTextDocument> OpenTextAsync(FileNodeViewModel node, Func<RootFileActions?> current, CancellationToken ct)
    {
        if (!node.IsRegular || node.Size > RemoteText.MaxBytes) throw new IOException("在线编辑只支持不超过1MiB的普通文件；不跟随符号链接");
        string staged = await relay.FetchAsync(node.Path, node.Size, ct, RemoteText.MaxBytes);
        try
        {
            string slash = staged[..staged.LastIndexOf('/')];
            var text = await safe.OpenTextAsync(await safe.CaptureDirectoryAsync(sftp, RootRelay.Join(relay.Staging, slash), ct), "data", ct);
            return new RootTextDocument(current, sftp, node.Path, text.Text, text.HasBom, text.Version.Hash ?? throw new IOException("没有得到文件的校验值"));
        }
        finally { await relay.ReleaseAsync(staged); }
    }

    /// <summary>What an external editor may be given in root mode: every save is copied by root twice, and read once more.</summary>
    public const long MostExternal = 16L << 20;

    /// <summary>A regular file, as root reads it, for an external editor: into <paramref name="local"/>, which must be new.</summary>
    internal async Task FetchExternalAsync(string path, long size, string local, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        progress.Report(new(0, size, "root 复制中"));
        string staged = await relay.FetchAsync(path, size, ct, MostExternal);
        try
        {
            var directory = await safe.CaptureDirectoryAsync(sftp, RootRelay.Join(relay.Staging, staged[..staged.LastIndexOf('/')]), ct);
            await safe.DownloadAsync(new DownloadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, "data", ct), safe.CaptureLocalMetadata(local), false), progress, ct);
        }
        finally { await relay.ReleaseAsync(staged); }
    }

    /// <summary>What an external editor saved takes the place of the version it was given (<paramref name="oldHash"/>), as a save
    /// of the built-in editor does; <paramref name="input"/> is a copy nobody writes to, with its hash.</summary>
    internal async Task ReplaceExternalAsync(LocalFileVersion input, string path, string oldHash, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        long length = input.Stamp!.Length;
        string staged = relay.NewStaged();
        try
        {
            var directory = await StagingAsync(ct);
            string hash = await safe.UploadWithHashAsync(new UploadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, staged, ct), input, false), progress, ct);
            progress.Report(new(length, length, "提交中"));
            await relay.ReplaceAsync(staged, path, oldHash, hash, length, ct);
        }
        finally { await relay.ReleaseAsync(staged); }
    }

    /// <summary>Stages <paramref name="content"/> over the file channel (a new file of the login account), then lets root
    /// use it.</summary>
    async Task<string> StageAsync(byte[] content, CancellationToken ct)
    {
        string staged = relay.NewStaged();
        await new SftpRelayFiles(sftp).WriteNewAsync(RootRelay.Join(relay.Staging, staged), content, ct);
        return staged;
    }

    internal async Task<string> SaveTextAsync(string path, string oldHash, string text, bool bom, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        byte[] content = RemoteText.Encode(text, bom);
        string hash = Convert.ToHexString(SHA256.HashData(content));
        string staged = await StageAsync(content, ct);
        try
        {
            progress.Report(new(content.Length, content.Length, "提交中"));
            await relay.ReplaceAsync(staged, path, oldHash, hash, content.Length, ct);
            return hash;
        }
        finally { await relay.ReleaseAsync(staged); }
    }

    internal async Task<string> SaveNewTextAsync(string directory, string name, string text, bool bom, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        byte[] content = RemoteText.Encode(text, bom);
        string staged = await StageAsync(content, ct);
        try
        {
            progress.Report(new(content.Length, content.Length, "提交中"));
            string hash = Convert.ToHexString(SHA256.HashData(content));
            await relay.InstallNewAsync(staged, directory, name, content.Length, hash, ct);
            return hash;
        }
        finally { await relay.ReleaseAsync(staged); }
    }

    public Task CreateFolderAsync(string parent, string name, CancellationToken ct) => relay.MakeDirectoryAsync(parent, name, ct);
    public Task CreateFileAsync(string parent, string name, CancellationToken ct) => relay.CreateEmptyAsync(parent, name, ct);

    // ---------- alpha.25: delete, rename, permissions, compress, folders ----------

    /// <summary>The item as the user sees it in the tree; root acts only while it is still that.</summary>
    internal static RootItem ItemOf(FileNodeViewModel node) =>
        new(node.IsLink ? RootKind.Link : node.IsDirectory ? RootKind.Directory : node.IsRegular ? RootKind.Regular : RootKind.Other, node.IsRegular && !node.IsLink ? node.Size : null);

    /// <summary>A folder root counted: no more than the file column handles in one go.</summary>
    async Task<RootTree> PlanAsync(FileNodeViewModel node, CancellationToken ct, bool names = false)
    {
        var tree = await relay.PlanAsync(node.Path, ct, names);
        if (tree.Count + 1 > FileActions.MaxItems || tree.Cut) throw new IOException($"目录超过 {FileActions.MaxItems} 项，已停止规划，未做任何修改");
        return tree;
    }

    static string Others(RootTree tree, string what) => tree.Links + tree.Others > 0 ? $"、{tree.Links + tree.Others} 个链接或特殊项{what}" : "";

    /// <summary>Asked first. A file, link or special file is removed only while it is what the user saw; a folder is
    /// counted by root first and removed only while it is unchanged.</summary>
    public async Task<bool> DeleteAsync(FileNodeViewModel node, CancellationToken ct)
    {
        var item = ItemOf(node);
        if (item.Kind != RootKind.Directory)
        {
            if (!await ui.ConfirmAsync("删除（root）", $"由 root 删除 {node.Path}？{(node.IsLink ? "\n只删除链接本身，不影响链接目标。" : "")}\n删除不能撤销。", "删除", danger: true)) return false;
            Enqueue(TransferKind.Operation, node.Name + " · 删除", node.ParentPath, (_, t) => relay.RemoveAsync(node.Path, item, t), node.ParentPath);
            return true;
        }
        var tree = await PlanAsync(node, ct);
        if (!await ui.ConfirmAsync("删除目录（root）",
                $"由 root 删除 {node.Path} 及其中全部内容：{tree.Files} 个文件、{tree.Directories} 个子目录{Others(tree, "")}，共 {tree.Count + 1} 项。\n"
                + "链接只删除链接本身，不跟随。删除前会核对文件夹和刚才数的一样，有变化就不删。删除不能撤销；中途失败时，已删除的项不会恢复。", "全部删除", danger: true)) return false;
        Enqueue(TransferKind.Operation, node.Name + "/ · 删除", node.ParentPath, (_, t) => relay.RemoveTreeAsync(node.Path, tree.Fingerprint, t), node.ParentPath);
        return true;
    }

    /// <summary>A new name in the same directory: never over another.</summary>
    public void Rename(FileNodeViewModel node, string newName)
    {
        newName = FileActions.ValidName(newName);
        if (newName == node.Name) return;
        var item = ItemOf(node);
        Enqueue(TransferKind.Operation, node.Name + " → " + newName, node.ParentPath, (_, t) => relay.RenameAsync(node.Path, item, newName, t), node.ParentPath);
    }

    /// <summary>The mode as root sees it, the same dialog as always (without sudo: root already does it), then asked with
    /// what changes. A folder applied to everything in it is counted by root first and changed only while it is unchanged.</summary>
    public async Task<bool> ChangePermissionsAsync(FileNodeViewModel node, CancellationToken ct)
    {
        if (node.IsLink) throw new IOException("不修改链接的权限");
        var item = ItemOf(node);
        var current = await relay.InspectAsync(node.Path, ct);
        var request = await ui.EditPermissionsAsync(current, false);
        if (request == null) return false;
        if (request.Recursive && item.Kind == RootKind.Directory)
        {
            var tree = await PlanAsync(node, ct);
            if (!await ui.ConfirmAsync("修改权限（root）",
                    $"{node.Path}\n由 root 把目录（{tree.Directories + 1} 个）设为 {FileActions.Octal(request.Mode)}，文件（{tree.Files} 个）{(request.FileMode is { } f ? "设为 " + FileActions.Octal(f) : "保持不变")}{(tree.Links + tree.Others > 0 ? $"；跳过 {tree.Links + tree.Others} 个链接或特殊项" : "")}。\n"
                    + "保留特殊位、不改所有者。执行前会核对文件夹和刚才数的一样，有变化就不改；已改的不回滚。", "修改", danger: true)) return false;
            Enqueue(TransferKind.Operation, node.Name + " · 权限 " + FileActions.Octal(request.Mode), node.ParentPath, (_, t) => relay.ChangeTreeModeAsync(node.Path, tree.Fingerprint, request.Mode, request.FileMode, t), node.ParentPath);
            return true;
        }
        if (!await ui.ConfirmAsync("修改权限（root）", $"{node.Path}\n由 root 设为 {FileActions.Octal(request.Mode)}（原为 {FileActions.Octal(current.Mode)}）。\n保留特殊位、不改所有者。", "修改", danger: false)) return false;
        Enqueue(TransferKind.Operation, node.Name + " · 权限 " + FileActions.Octal(request.Mode), node.ParentPath, (_, t) => relay.ChangeModeAsync(node.Path, item, request.Mode, t), node.ParentPath);
        return true;
    }

    /// <summary>"压缩" by root, in the terminal: a new <c>name.tar.gz</c> beside the item, root's and readable by root only.</summary>
    public async Task<bool> CompressAsync(FileNodeViewModel node, CancellationToken ct)
    {
        string archive = FileActions.ValidName(node.Name + ".tar.gz");
        if (!await ui.ConfirmAsync("压缩（root）",
                $"由 root 在终端“{relay.TerminalTitle}”里用 tar 把 {node.Path} 打包为 {RootRelay.Join(node.ParentPath, archive)}。\n"
                + "压缩包属于 root，只有 root 能读（里面可能有只有 root 能读的文件）；符号链接按链接本身打包；同名的已存在时不打包。", "压缩", danger: false)) return false;
        var item = ItemOf(node);
        Enqueue(TransferKind.Operation, archive + " · 压缩", node.ParentPath, (_, t) => relay.CompressAsync(node.Path, item, t), node.ParentPath);
        return true;
    }

    /// <summary>"上传文件夹" in root mode: packed here as for any compressed folder upload (links and special files left
    /// out), staged over the file channel, then made by root as a new folder and unpacked into it: root's, directories
    /// 0755, files without write for group and others. A name that is there already is not uploaded.</summary>
    public async Task<bool> UploadFolderAsync(string remoteDirectory, string localFolder, CancellationToken ct)
    {
        string name = FileActions.ValidName(Path.GetFileName(Path.TrimEndingDirectorySeparator(localFolder)));
        var tree = await Task.Run(() => FileActions.PlanLocal(localFolder), ct);
        long total = tree.Files.Sum(f => f.Length);
        if ((await relay.ListAsync(remoteDirectory, ct)).Any(e => e.Name == name)) throw new IOException($"{RootRelay.Join(remoteDirectory, name)} 已存在；root 模式下不合并、不覆盖");
        if (!await ui.ConfirmAsync("上传文件夹（root）",
                $"把 {localFolder} 上传为 {RootRelay.Join(remoteDirectory, name)}：{tree.Files.Count} 个文件（{FileActions.Size(total)}）、{tree.Directories.Count} 个子目录。{(tree.Skipped > 0 ? $"跳过 {tree.Skipped} 个链接或特殊文件。" : "")}\n"
                + $"先在本机打包，经暂存目录（{relay.Staging}）传上去，再由 root 在终端里新建这个文件夹并解开：属于 root，目录 0755，文件去掉组和其他人的写权限。", "上传", danger: false)) return false;
        Enqueue(TransferKind.Upload, name + "/", remoteDirectory, async (progress, t) =>
        {
            FileActions.ForgetOldPacks();
            string folder = Path.Combine(Path.GetTempPath(), "forterm-pack-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(folder);
            try
            {
                string packed = Path.Combine(folder, name + ".tar.gz");
                await FileActions.PackAsync(localFolder, name, tree, packed, progress, t);
                var input = safe.CaptureLocalMetadata(packed);
                if (input.Stamp is not { Directory: false } stamp) throw new IOException("本机打包没有完成");
                string staged = relay.NewStaged();
                try
                {
                    var directory = await StagingAsync(t);
                    var target = await safe.CaptureRemoteMetadataAsync(directory, staged, t);
                    string hash = await safe.UploadWithHashAsync(new UploadPlan(directory, target, input, false), progress, t);
                    progress.Report(new(stamp.Length, stamp.Length, "root 解开中"));
                    await relay.UnpackNewAsync(staged, remoteDirectory, name, stamp.Length, hash, t);
                }
                finally { await relay.ReleaseAsync(staged); }
            }
            finally { try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        }, remoteDirectory);
        return true;
    }

    /// <summary>"下载文件夹" in root mode: counted by root (every path checked as a local name before anything is asked or
    /// written), packed by root while it is unchanged, downloaded through the staging directory and unpacked here into
    /// <c>localParent/name</c>, which must not exist (<see cref="UnpackLocalAsync"/>).</summary>
    public async Task<bool> DownloadFolderAsync(FileNodeViewModel node, string localParent, CancellationToken ct)
    {
        string localRoot = FileActions.LocalChild(localParent, node.Name);
        if (Path.Exists(localRoot)) throw new IOException($"{localRoot} 已存在；为避免覆盖，请选择其他位置");
        var tree = await PlanAsync(node, ct, names: true);
        foreach (string path in tree.Paths) Below(node.Name, path, localRoot);
        if (!await ui.ConfirmAsync("下载文件夹（root）",
                $"由 root 打包 {node.Path}，下载到 {localRoot}：{tree.Files} 个文件（{FileActions.Size(tree.Bytes)}）、{tree.Directories} 个子目录。{(tree.Links + tree.Others > 0 ? $"\n跳过 {tree.Links + tree.Others} 个链接或特殊文件（不跟随）。" : "")}\n"
                + $"压缩包先放在登录账号的暂存目录（{relay.Staging}），下载后删除；请确认那里的磁盘空间够用。", "下载", danger: false)) return false;
        Enqueue(TransferKind.Download, node.Name + "/", node.ParentPath, async (progress, t) =>
        {
            // Queued jobs run later: a folder that appeared meanwhile is never merged into.
            if (Path.Exists(localRoot)) throw new IOException($"{localRoot} 已存在，未合并写入");
            progress.Report(new(0, null, "root 打包中"));
            string staged = await relay.PackAsync(node.Path, tree.Fingerprint, tree.Bytes, t);
            FileActions.ForgetOldPacks();
            string folder = Path.Combine(Path.GetTempPath(), "forterm-pack-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(folder);
            try
            {
                string archive = Path.Combine(folder, "root.tar.gz");
                try
                {
                    var directory = await safe.CaptureDirectoryAsync(sftp, RootRelay.Join(relay.Staging, staged[..staged.LastIndexOf('/')]), t);
                    var input = await safe.CaptureRemoteMetadataAsync(directory, "data", t);
                    await safe.DownloadAsync(new DownloadPlan(directory, input, safe.CaptureLocalMetadata(archive), false), progress, t);
                }
                finally { await relay.ReleaseAsync(staged); }
                await UnpackLocalAsync(archive, node.Name, localRoot, progress, tree.Bytes, t);
            }
            finally { try { Directory.Delete(folder, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        }, null);
        return true;
    }

    /// <summary>A path of the folder <paramref name="name"/> as root's tools write it ("./name/a/b" or "name/a/b"): the local
    /// path it stands for under <paramref name="localRoot"/> (null for the folder itself), every part a safe local name, at
    /// most <see cref="FileActions.MaxDepth"/> levels; anything outside the folder is refused.</summary>
    internal static string? Below(string name, string path, string localRoot)
    {
        string trimmed = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
        trimmed = trimmed.TrimEnd('/');
        if (trimmed == name) return null;
        if (!trimmed.StartsWith(name + "/", StringComparison.Ordinal)) throw new IOException("root 打包的内容不在这个文件夹里，已停止，没有写入本机");
        string relative = trimmed[(name.Length + 1)..];
        if (relative.Split('/').Length > FileActions.MaxDepth) throw new IOException($"目录超过 {FileActions.MaxDepth} 层，已停止，没有写入本机");
        return FileActions.LocalChild(localRoot, relative);
    }

    /// <summary>Root's tar.gz of a folder into <paramref name="localRoot"/>, which must not exist: directories and regular
    /// files only (a hard link is a copy of the file it names, when that came first; symbolic links and special files are
    /// left out), every name through <see cref="Below"/>, nothing replaced (each file is new), at most
    /// <see cref="FileActions.MaxItems"/> entries. Unpacked first into a new hidden folder beside it, which takes the name
    /// only when everything is there (a folder of that name that appeared meanwhile is never merged into) and is removed
    /// when anything fails: what is written is the whole folder or nothing.</summary>
    internal static async Task UnpackLocalAsync(string archive, string name, string localRoot, IProgress<TransferProgress> progress, long total, CancellationToken ct)
    {
        if (Path.Exists(localRoot)) throw new IOException($"{localRoot} 已存在，未合并写入");
        string parent = Path.GetDirectoryName(localRoot) ?? throw new IOException("本机目标没有上级目录");
        string unpacking = FileActions.LocalChild(parent, ".forterm-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(unpacking);
        try
        {
            await UnpackIntoAsync(archive, name, unpacking, progress, total, ct);
            Directory.Move(unpacking, localRoot);
        }
        catch
        {
            try { Directory.Delete(unpacking, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    static async Task UnpackIntoAsync(string archive, string name, string localRoot, IProgress<TransferProgress> progress, long total, CancellationToken ct)
    {
        var written = new HashSet<string>(StringComparer.Ordinal);
        int entries = 0, files = 0;
        long done = 0;
        try
        {
            await using var file = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await using var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionMode.Decompress);
            await using var tar = new System.Formats.Tar.TarReader(gzip);
            while (await tar.GetNextEntryAsync(copyData: false, ct) is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                if (++entries > FileActions.MaxItems + 1) throw new IOException($"压缩包超过 {FileActions.MaxItems} 项，已停止");
                string? local = Below(name, entry.Name, localRoot);
                switch (entry.EntryType)
                {
                    case System.Formats.Tar.TarEntryType.Directory:
                        if (local != null) Directory.CreateDirectory(local);
                        break;
                    case System.Formats.Tar.TarEntryType.RegularFile or System.Formats.Tar.TarEntryType.V7RegularFile or System.Formats.Tar.TarEntryType.ContiguousFile when local != null:
                        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                        await using (var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                            if (entry.DataStream is { } data) await data.CopyToAsync(output, ct);
                        written.Add(local);
                        done += entry.Length;
                        progress.Report(new(done, Math.Max(total, done), $"本机解开中 {++files} 个文件"));
                        break;
                    case System.Formats.Tar.TarEntryType.HardLink when local != null:
                        // tar writes a second name of a file as a link to the first; only a file it wrote here is copied.
                        string? first = null;
                        try { first = Below(name, entry.LinkName, localRoot); } catch (IOException) { } // a name outside: not copied
                        if (first != null && written.Contains(first))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                            File.Copy(first, local, overwrite: false);
                            written.Add(local);
                        }
                        break;
                    default:
                        break; // symbolic links and special files are not made here
                }
            }
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or EndOfStreamException)
        {
            throw new IOException("root 打包的内容读不了，已停止：" + e.Message, e);
        }
    }
}

/// <summary>A file opened in "root 模式": saved by root, only over the version that was opened (its SHA-256), with its
/// owner, group and mode. It saves through root mode as it is then (<see cref="Current"/>): a root mode turned on again
/// saves it; none says so, and the draft stays.</summary>
public sealed record RootTextDocument(Func<RootFileActions?> Current, SftpLease Lease, string Path, string Text, bool HasBom, string Hash) : IRemoteTextDocument
{
    public IRemoteFileSource Source => Lease;
    public bool Exists => true;
    public bool CanReplace => true;

    RootFileActions Files => Current() is { } files && ReferenceEquals(files.Source, Lease) ? files : throw new RelayException("root 模式没有开启：请先开启并在终端里切换到 root，再保存（草稿保留）");

    public async Task<IRemoteTextDocument> SaveAsync(string text, IProgress<TransferProgress> progress, CancellationToken ct) =>
        this with { Text = text, Hash = await Files.SaveTextAsync(Path, Hash, text, HasBom, progress, ct) };

    public async Task<IRemoteTextDocument> SaveAsNewAsync(string name, string text, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        string directory = Path.LastIndexOf('/') is > 0 and var i ? Path[..i] : "/";
        string hash = await Files.SaveNewTextAsync(directory, name, text, HasBom, progress, ct);
        return this with { Path = RootRelay.Join(directory, FileActions.ValidName(name)), Text = text, Hash = hash };
    }
}
