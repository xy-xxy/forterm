using System.Collections.Concurrent;
using System.Security.Cryptography;
using Forterm.Core;

namespace Forterm.Studio.Services;

/// <summary>Where the files are that external editors work on: <c>external-edits/&lt;session&gt;/&lt;slot&gt;/&lt;name&gt;</c> in the
/// data directory, each remote file in a folder of its own (two of the same name never meet, and an editor sees the real name
/// and extension), folders 0700 and files 0600. Beside each folder a small file says which content the server has
/// (<c>&lt;slot&gt;.synced</c>: its SHA-256), so that what was left behind by a crash can be told from what still has to go up.</summary>
public sealed class ExternalEditStore(string? dataDirectory) : IDisposable
{
    public const string Folder = "external-edits";
    /// <summary>What is left of earlier sessions and is on the server too goes after a day; changes that never got there are the
    /// user's only copy, and stay for a month.</summary>
    public static readonly TimeSpan KeepClean = TimeSpan.FromDays(1), KeepUnsent = TimeSpan.FromDays(30);
    const string Synced = ".synced";

    static readonly ConcurrentDictionary<string, byte> live = new(StringComparer.Ordinal), cleaned = new(StringComparer.Ordinal);
    readonly string root = RootOf(dataDirectory);
    string? session;

    /// <summary>In the data directory; without one (nothing is kept) in the user's own temporary folder.</summary>
    public static string RootOf(string? dataDirectory) =>
        Path.Combine(LocalStamp.FullPath(dataDirectory ?? Path.GetTempPath()), dataDirectory == null ? "forterm-" + Folder : Folder);

    /// <summary>The folder of this session, made when the first file is opened.</summary>
    public string Session
    {
        get
        {
            if (session != null) return session;
            CleanOnce(dataDirectory);
            string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)), path = Path.Combine(root, id);
            // Known as in use before it is there: the cleaning may be at work.
            live[path] = 0;
            MakeFolder(root);
            MakeFolder(path);
            return session = path;
        }
    }

    /// <summary>A new folder for one file.</summary>
    public string NewSlot()
    {
        string slot = Path.Combine(Session, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
        MakeFolder(slot);
        return slot;
    }

    /// <summary>A name in the session's folder, outside of what is watched: a download on its way, or the content of one save.</summary>
    public string NewFile() => Path.Combine(Session, ".part-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));

    static void MakeFolder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path); // the data directory is the user's own
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (LocalStamp.Read(path) is not { Directory: true } stamp) throw new IOException("外部编辑的暂存目录不是目录");
        if (!OperatingSystem.IsWindows() && stamp.Mode != 0x1C0) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>A new file only the user can read.</summary>
    public static async Task WriteAsync(string path, byte[] content, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(path, options);
        await file.WriteAsync(content, ct);
    }

    public static void Forget(string file) { try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    /// <summary>Best effort: without it a slot counts as one that has nothing to send.</summary>
    internal static void SaySynced(string slot, string hash)
    {
        try { File.WriteAllText(slot + Synced, hash); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The slot has nothing the server does not have: its file goes, and its folder when nothing else is in it (an editor
    /// may have put something of its own there; the next cleaning takes that).</summary>
    internal static void Remove(string slot, string file)
    {
        try
        {
            File.Delete(file);
            Directory.Delete(slot);
            File.Delete(slot + Synced);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The session has ended: its folder goes when nothing is left in it.</summary>
    public void Dispose()
    {
        if (session is not { } path) return;
        session = null;
        try { Directory.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        live.TryRemove(path, out _);
    }

    /// <summary>Once per data directory while the program runs, in the background.</summary>
    public static void CleanOnce(string? dataDirectory)
    {
        string root;
        try { root = RootOf(dataDirectory); } catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { return; }
        if (cleaned.TryAdd(root, 0)) _ = Task.Run(() => Clean(root, DateTime.UtcNow));
    }

    /// <summary>What earlier sessions left behind. Only folders named as Studio names them, never through a link, and never one of
    /// a session that is open.</summary>
    internal static void Clean(string root, DateTime now)
    {
        try
        {
            if (new DirectoryInfo(root) is not { Exists: true, LinkTarget: null } top) return;
            foreach (var old in top.EnumerateDirectories().ToArray())
            {
                if (!IsId(old.Name) || old.LinkTarget != null || live.ContainsKey(old.FullName)) continue;
                try { CleanSession(old, now); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    static bool IsId(string name) => name.Length == 12 && name.All(char.IsAsciiHexDigitLower);

    static void CleanSession(DirectoryInfo old, DateTime now)
    {
        foreach (var slot in old.EnumerateDirectories().ToArray())
        {
            if (slot.LinkTarget != null) { slot.Delete(); continue; }
            var age = now - slot.EnumerateFileSystemInfos().Select(f => f.LastWriteTimeUtc).Append(slot.LastWriteTimeUtc).Max();
            if (age < KeepClean || age < KeepUnsent && HasUnsent(slot)) continue;
            slot.Delete(recursive: true); // links in it are removed, not followed
            File.Delete(slot.FullName + Synced);
        }
        // Downloads that were cut off, and what belonged to a folder that is gone.
        foreach (var file in old.EnumerateFiles().ToArray())
            if (now - file.LastWriteTimeUtc >= KeepClean && !(file.Extension == Synced && Directory.Exists(file.FullName[..^Synced.Length]))) file.Delete();
        if (!old.EnumerateFileSystemInfos().Any()) old.Delete();
    }

    /// <summary>Its file is not what the server last had. Never opened completely (no note): there was nothing to send.</summary>
    static bool HasUnsent(DirectoryInfo slot)
    {
        string note = slot.FullName + Synced;
        if (!File.Exists(note)) return false;
        string synced = File.ReadAllText(note).Trim();
        foreach (var file in slot.EnumerateFiles().Where(f => f.LinkTarget == null))
        {
            using var content = file.OpenRead();
            if (Convert.ToHexString(SHA256.HashData(content)) != synced) return true;
        }
        return false;
    }
}

/// <summary>One remote file that is being edited in a program of this computer. Follows its local copy: a save (written in
/// place, or, as IDEA and VS Code may do, written beside it and moved over it) that changed the content is handed to
/// <paramref name="send"/>, one after the other, the newest content last; what the server has by then is
/// <see cref="SyncedHash"/>, and the next save starts from that.</summary>
public sealed class ExternalEdit : IDisposable
{
    /// <summary>An editor writes in several steps: only when nothing has happened for this long is the file read.</summary>
    static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300), Retry = TimeSpan.FromMilliseconds(150), Longest = TimeSpan.FromSeconds(5);
    const int Tries = 8;

    readonly object gate = new();
    /// <summary>Reading, sending and exchanging the local file are one at a time.</summary>
    readonly SemaphoreSlim turn = new(1, 1);
    readonly CancellationTokenSource ended = new();
    readonly Func<ExternalEdit, byte[], string, Task> send;
    readonly Action<ExternalEdit, Exception> failed;
    FileSystemWatcher? watcher;
    long changes;
    bool following, disposed;
    volatile bool sending;
    /// <summary>The local file as it was when it had the server's content, and as it was when it could not be sent.</summary>
    LocalStamp? synced, refused;

    /// <summary>Takes over <paramref name="downloaded"/>, whose content is <paramref name="hash"/>, as <paramref name="name"/> in
    /// a new folder of its own.</summary>
    public ExternalEdit(ExternalEditStore store, IRemoteFileSource source, string remotePath, string name, string downloaded, string hash, long most,
        Func<ExternalEdit, byte[], string, Task> send, Action<ExternalEdit, Exception> failed)
    {
        (Source, RemotePath, SyncedHash, Most, this.send, this.failed) = (source, remotePath, hash, most, send, failed);
        Slot = store.NewSlot();
        LocalPath = Path.Combine(Slot, FileActions.LocalName(name));
        try
        {
            File.Move(downloaded, LocalPath, overwrite: false);
            synced = LocalStamp.Read(LocalPath);
            ExternalEditStore.SaySynced(Slot, hash);
            Watch();
        }
        catch { watcher?.Dispose(); ExternalEditStore.Remove(Slot, LocalPath); throw; }
    }

    public IRemoteFileSource Source { get; }
    public string RemotePath { get; }
    public string RemoteName => RemotePath[(RemotePath.LastIndexOf('/') + 1)..];
    public string RemoteDirectory => RemotePath.LastIndexOf('/') is > 0 and var at ? RemotePath[..at] : "/";
    /// <summary>The folder of this file alone, and the file the editor has.</summary>
    public string Slot { get; }
    public string LocalPath { get; }
    /// <summary>The largest content that is sent back.</summary>
    public long Most { get; set; }
    /// <summary>Opened by root, so only root puts it back.</summary>
    public bool IsRoot { get; set; }
    /// <summary>Where it is on the server and what it was like there when it was last read or written (as the login account); a null
    /// <see cref="Stamp"/> is not known, and the content is then compared instead.</summary>
    public RemoteDirectoryBinding? Place { get; set; }
    public RemoteStamp? Stamp { get; set; }
    /// <summary>SHA-256 of what the server has, as far as this program knows.</summary>
    public string SyncedHash { get; private set; }
    /// <summary>Why the last save is not on the server; null when it is.</summary>
    public string? Problem { get; private set; }
    public bool IsSending => sending;

    void Watch()
    {
        var w = new FileSystemWatcher(Slot) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime };
        string name = Path.GetFileName(LocalPath);
        // What an editor puts beside the file (a lock, a backup, the new version before it is moved) is not the file.
        void On(string? changed) { if (string.Equals(Path.GetFileName(changed), name, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) Touched(); }
        w.Changed += (_, e) => On(e.Name);
        w.Created += (_, e) => On(e.Name);
        w.Renamed += (_, e) => On(e.Name);
        // Too much at once, or the system gave the watch up: looked at once, and watched again.
        w.Error += (_, _) =>
        {
            lock (gate) { if (disposed || !ReferenceEquals(watcher, w)) return; watcher = null; }
            w.Dispose();
            try { Watch(); } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { Fail(new IOException("不能再监听外部编辑器的保存：" + e.Message), null); }
            Touched();
        };
        lock (gate) { if (disposed) { w.Dispose(); return; } watcher = w; }
        w.EnableRaisingEvents = true;
    }

    /// <summary>Something happened to the file.</summary>
    internal void Touched()
    {
        lock (gate)
        {
            if (disposed) return;
            changes++;
            if (following) return;
            following = true;
        }
        _ = Task.Run(FollowAsync);
    }

    async Task FollowAsync()
    {
        try
        {
            while (true)
            {
                long seen, began = Environment.TickCount64;
                lock (gate) seen = changes;
                while (true)
                {
                    await Task.Delay(Quiet, ended.Token);
                    lock (gate)
                    {
                        if (changes == seen || Environment.TickCount64 - began > Longest.TotalMilliseconds) { seen = changes; break; }
                        seen = changes;
                    }
                }
                await SyncAsync();
                // Saved again while that was sent: once more, so the last save is never left behind.
                lock (gate) { if (changes == seen) { following = false; return; } }
            }
        }
        catch (OperationCanceledException) { } // the session is closed
    }

    async Task SyncAsync()
    {
        await turn.WaitAsync(ended.Token);
        try
        {
            while (true)
            {
                (LocalStamp, byte[], string)? read;
                try { read = await ReadAsync(); }
                catch (Exception e) when (!ended.IsCancellationRequested) { Fail(e, null); return; }
                if (read is not var (stamp, content, hash)) return;
                // Opened, saved without a change, or changed back: nothing the server does not have.
                if (hash == SyncedHash) { (synced, refused, Problem) = (stamp, null, null); return; }
                // The same save again, told twice by the system: it has been said that it was not sent.
                if (stamp == refused) return;
                sending = true;
                try { await send(this, content, hash); }
                catch (Exception e) when (!ended.IsCancellationRequested) { Fail(e, stamp); return; }
                finally { sending = false; }
                (SyncedHash, synced, refused, Problem) = (hash, stamp, null, null);
                ExternalEditStore.SaySynced(Slot, hash);
                // What was saved meanwhile goes next.
            }
        }
        finally { turn.Release(); }
    }

    void Fail(Exception e, LocalStamp? at)
    {
        refused = at;
        Problem = e is OperationCanceledException ? "回传已取消" : e.Message;
        if (!ended.IsCancellationRequested) failed(this, e);
    }

    /// <summary>The local file as it is now; null when there is none (the editor deleted it, or is about to put another in its
    /// place). A file that is being written is waited for a little.</summary>
    async Task<(LocalStamp Stamp, byte[] Content, string Hash)?> ReadAsync()
    {
        for (int i = 1; ; i++)
        {
            LocalStamp? before;
            try { before = LocalStamp.Read(LocalPath); }
            catch (IOException e) { throw new IOException("本地文件被换成了链接或特殊文件，不会跟随", e); }
            if (before is { Directory: true }) throw new IOException("本地文件被换成了目录");
            if (before != null && before.Length > Most) throw new IOException($"文件超过 {FileActions.Size(Most)}，不能自动回传；请用“上传文件”");
            // An editor that empties the file first and writes then: an empty one is looked at twice.
            if (before != null && !(before.Length == 0 && i < 4))
            {
                try
                {
                    byte[] content;
                    // Shared with readers only: on Windows an editor that is still writing refuses that.
                    await using (var file = new FileStream(LocalPath, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, Options = FileOptions.Asynchronous | FileOptions.SequentialScan }))
                    {
                        content = new byte[before.Length];
                        await file.ReadExactlyAsync(content, ended.Token);
                    }
                    if (LocalStamp.Read(LocalPath) == before) return (before, content, Convert.ToHexString(SHA256.HashData(content)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < Tries) { }
            }
            if (i >= Tries) return before == null ? null : throw new IOException("本地文件一直在变化，没有读到完整的内容；请再保存一次");
            await Task.Delay(Retry, ended.Token);
        }
    }

    LocalStamp? Now { get { try { return LocalStamp.Read(LocalPath); } catch (IOException) { return null; } } }

    /// <summary>There may be something the server does not have (<see cref="IsUnsentAsync"/> knows). Quick: on the UI thread.</summary>
    public bool MayBeUnsent { get { lock (gate) if (following) return true; return sending || Problem != null || Now is { } now && now != synced; } }

    /// <summary>The local file has a content that is not on the server, or is on its way there.</summary>
    public async Task<bool> IsUnsentAsync()
    {
        if (!MayBeUnsent) return false;
        return sending || await Task.Run(Differs);
    }

    bool Differs()
    {
        try
        {
            if (LocalStamp.Read(LocalPath) is not { } now) return false; // the editor deleted it
            if (now == synced) return false;
            using var file = new FileStream(LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(file)) != SyncedHash;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; } // not known: kept, and asked about
    }

    /// <summary>The server has another content by now, and the local file nothing of its own: the new one takes its place, in the
    /// editor too.</summary>
    public async Task ReceiveAsync(string downloaded, string hash)
    {
        await turn.WaitAsync(ended.Token);
        string before = SyncedHash;
        try
        {
            if (hash == SyncedHash && Now == synced) { ExternalEditStore.Forget(downloaded); return; }
            if (await Task.Run(Differs)) throw new IOException("本地文件刚刚又保存过，没有用服务器上的版本替换它");
            // First what it is, then the file: the watch must not take it for a save.
            SyncedHash = hash;
            File.Move(downloaded, LocalPath, overwrite: true);
            (synced, refused, Problem) = (Now, null, null);
            ExternalEditStore.SaySynced(Slot, hash);
        }
        catch { SyncedHash = before; ExternalEditStore.Forget(downloaded); throw; }
        finally { turn.Release(); }
    }

    /// <summary>Follows the file no more. What the server has too is removed; changes it does not have stay where they are.</summary>
    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; watcher?.Dispose(); watcher = null; }
        bool keep = sending || Differs();
        ended.Cancel();
        if (!keep) ExternalEditStore.Remove(Slot, LocalPath);
    }
}
