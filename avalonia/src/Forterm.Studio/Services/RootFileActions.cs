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
    readonly SafeTransfers safe = new();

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
        var target = await safe.CaptureLocalAsync(localPath, ct);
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
                var input = await safe.CaptureRemoteAsync(directory, "data", t);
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
            var input = await safe.CaptureLocalAsync(local, ct);
            if (input.Stamp is not { Directory: false } stamp) throw new IOException($"“{name}”不是本机的文件");
            Enqueue(TransferKind.Upload, name, remoteDirectory, async (progress, t) =>
            {
                string staged = relay.NewStaged();
                try
                {
                    // What root is to publish: the content of the local file (the upload checks that it did not change).
                    string hash;
                    await using (var read = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous)) hash = Convert.ToHexString(await SHA256.HashDataAsync(read, t));
                    var directory = await StagingAsync(t);
                    var target = await safe.CaptureRemoteAsync(directory, staged, t);
                    await safe.UploadAsync(new UploadPlan(directory, target, input, false), progress, t);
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
