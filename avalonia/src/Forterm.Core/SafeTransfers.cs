using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
namespace Forterm.Core;

public sealed record TransferPolicy(TimeSpan MetadataTimeout, TimeSpan IdleTimeout, TimeSpan OverallTimeout)
{
    public int WritePipelineDepth { get; init; } = 1;
    public bool MetadataOnlyVerification { get; init; } = false;
    public static TransferPolicy Default { get; } = new(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(30));
    public static TransferPolicy StudioDefault { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromHours(2))
    {
        WritePipelineDepth = 128,
        MetadataOnlyVerification = true,
    };
}
public sealed record RemoteStamp(long Length, DateTime Modified, int User, int Group, bool Directory, bool Regular, bool Link, uint Mode)
{ public static RemoteStamp From(SftpFileAttributes a) => new(a.Size, a.LastWriteTimeUtc, a.UserId, a.GroupId, a.IsDirectory, a.IsRegularFile, a.IsSymbolicLink, a.PermissionBits); }
public sealed record RemoteDirectoryBinding(SftpLease Source, Guid SourceId, string Path, RemoteStamp Stamp);
public sealed record RemoteFileVersion(string Path, RemoteStamp? Stamp, string? Hash);
public sealed record LocalFileVersion(string Path, LocalStamp? Stamp, LocalStamp Parent, string? Hash);
public sealed record UploadPlan(RemoteDirectoryBinding Directory, RemoteFileVersion Target, LocalFileVersion Input, bool ReplaceApproved);
public sealed record DownloadPlan(RemoteDirectoryBinding Directory, RemoteFileVersion Input, LocalFileVersion Target, bool ReplaceApproved);

/// <summary>Snapshot paths before async pickers/prompts; stage and verify data
/// before a single commit point. No delete-then-rename overwrite fallback.</summary>
public sealed partial class SafeTransfers(TransferPolicy? policy = null)
{
    readonly TransferPolicy options = policy ?? TransferPolicy.Default;
    /// <summary>How much of one file is under way at most, however large the pieces are.</summary>
    internal const int MaxInFlightBytes = 4 * 1024 * 1024;
    /// <summary>Longer than a stopped sender may take for the rest of a piece it has begun (SSH.NET's Channel: 1 s).</summary>
    static readonly TimeSpan SenderGrace = TimeSpan.FromMilliseconds(2500);
    static void Available(RemoteDirectoryBinding d) { if (d.Source.SourceId != d.SourceId || !d.Source.IsAvailable) throw new OperationCanceledException("原文件来源已关闭，不改投其他来源"); d.Source.Closed.ThrowIfCancellationRequested(); }
    async Task<T> Metadata<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(options.MetadataTimeout);
        try { return await action(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("远程元数据读取超时；没有将未知状态当成不存在"); }
    }
    static string Absolute(string path, string cwd)
    {
        if (path.IndexOfAny(['\0', '\r', '\n', '\\']) >= 0) throw new IOException("远程路径无效");
        if (!path.StartsWith('/')) { if (string.IsNullOrEmpty(cwd)) throw new IOException("服务端未提供当前目录，请明确输入并确认已知绝对目录"); path = cwd.TrimEnd('/') + "/" + path; }
        var pieces = path.Split('/', StringSplitOptions.RemoveEmptyEntries); if (pieces.Contains("..")) throw new IOException("请使用明确的绝对目录，不接受父跳转路径"); return "/" + string.Join('/', pieces.Where(s => s != "."));
    }
    static string Name(string name) { if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0', '\r', '\n']) >= 0 || System.Text.Encoding.UTF8.GetByteCount(name) > 1024) throw new IOException("文件名无效"); return name; }
    /// <summary>The open file is the version expected: by its handle, or (<see cref="SftpLease.PathStampWhenHandleFails"/>, a
    /// server that cannot say what an open file is) by its path.</summary>
    async Task<bool> Is(SftpFileStream open, string path, SftpLease source, RemoteStamp? expected, CancellationToken token)
    {
        try { return RemoteStamp.From(await Metadata(t => open.ReadHandleAttributesAsync(t), token)) == expected; }
        catch (SftpException e) when (source.PathStampWhenHandleFails && e is not SftpPathNotFoundException) { return await Stat(source, path, token) == expected; }
    }
    async Task<RemoteStamp?> Stat(SftpLease source, string path, CancellationToken ct)
    { try { return RemoteStamp.From(await Metadata(t => source.Client.LStatRawAsync(path, t), ct)); } catch (SftpPathNotFoundException) { return null; } }
    async Task<RemoteStamp> Directory(SftpLease source, string path, CancellationToken ct)
    {
        RemoteStamp? result = null; string current = "";
        foreach (string part in new[] { "" }.Concat(path.Split('/', StringSplitOptions.RemoveEmptyEntries))) { current = part == "" ? "/" : current.TrimEnd('/') + "/" + part; result = await Stat(source, current, ct); if (result is not { Directory: true, Link: false }) throw new IOException("远程父目录不存在、不是目录或包含符号链接"); }
        return result!;
    }
    public async Task<RemoteDirectoryBinding> CaptureDirectoryAsync(SftpLease source, string selectedPath, CancellationToken ct)
    {
        if (!source.IsAvailable) throw new OperationCanceledException("文件来源已关闭"); string absolute = Absolute(selectedPath, source.Client.WorkingDirectory);
        if (!source.IsDirectoryAuthorized(absolute)) throw new IOException("当前目录未知；必须由用户明确确认绝对目录，未静默猜路径");
        var stamp = await Directory(source, absolute, ct); source.VerifiedDirectory(absolute); return new(source, source.SourceId, absolute, stamp);
    }
    async Task CheckDirectory(RemoteDirectoryBinding d, CancellationToken ct)
    { Available(d); var now = await Directory(d.Source, d.Path, ct); if (now.User != d.Stamp.User || now.Group != d.Stamp.Group || now.Mode != d.Stamp.Mode) throw new IOException("远程目录身份属性已变化"); Available(d); }

    public async Task<RemoteFileVersion> CaptureRemoteMetadataAsync(RemoteDirectoryBinding d, string name, CancellationToken ct, long maxBytes = long.MaxValue)
    {
        await CheckDirectory(d, ct); string path = d.Path.TrimEnd('/') + "/" + Name(name); var stamp = await Stat(d.Source, path, ct); if (stamp == null) return new(path, null, null);
        if (!stamp.Regular || stamp.Link || stamp.Length < 0 || stamp.Length > maxBytes) throw new IOException("只传输普通文件，不跟随链接或特殊文件");
        return new(path, stamp, null);
    }
    public async Task<RemoteFileVersion> CaptureRemoteAsync(RemoteDirectoryBinding d, string name, CancellationToken ct, long maxBytes = long.MaxValue)
    {
        await CheckDirectory(d, ct); string path = d.Path.TrimEnd('/') + "/" + Name(name); var stamp = await Stat(d.Source, path, ct); if (stamp == null) return new(path, null, null);
        if (!stamp.Regular || stamp.Link || stamp.Length < 0 || stamp.Length > maxBytes) throw new IOException("只传输普通文件，不跟随链接或特殊文件");
        string hash = await HashRemote(d.Source, path, ct, Math.Min(stamp.Length, maxBytes)); if (stamp != await Stat(d.Source, path, ct)) throw new IOException("远程文件在核对时变化"); return new(path, stamp, hash);
    }
    public LocalFileVersion CaptureLocalMetadata(string path)
    {
        path = LocalStamp.FullPath(path); var parent = LocalStamp.RequireParent(path); var stamp = LocalStamp.Read(path);
        if (stamp == null) return new(path, null, parent, null);
        if (stamp.Directory) throw new IOException("请选择本地普通文件");
        return new(path, stamp, parent, null);
    }
    public async Task<LocalFileVersion> CaptureLocalAsync(string path, CancellationToken ct)
    {
        path = LocalStamp.FullPath(path); var parent = LocalStamp.RequireParent(path); var stamp = LocalStamp.Read(path); if (stamp == null) return new(path, null, parent, null); if (stamp.Directory) throw new IOException("请选择本地普通文件");
        string hash = await HashLocal(path, ct); if (stamp != LocalStamp.Read(path)) throw new IOException("本地文件在核对时变化"); return new(path, stamp, parent, hash);
    }
    async Task CheckLocal(LocalFileVersion v, CancellationToken ct)
    {
        if (!LocalStamp.SameDirectory(v.Parent, LocalStamp.RequireParent(v.Path)) || v.Stamp != LocalStamp.Read(v.Path)) throw new IOException("本地文件或父目录已变化，未覆盖");
        if (v.Stamp != null && v.Hash != null && v.Hash != await HashLocal(v.Path, ct)) throw new IOException("本地文件内容已变化，未覆盖");
    }
    async Task CheckRemote(RemoteDirectoryBinding d, RemoteFileVersion v, CancellationToken ct)
    {
        string expected = d.Path.TrimEnd('/') + "/" + Name(v.Path[(v.Path.LastIndexOf('/') + 1)..]);
        if (!StringComparer.Ordinal.Equals(expected, v.Path)) throw new IOException("文件路径不属于已绑定的原目录，拒绝改投目标");
        await CheckDirectory(d, ct); if (v.Stamp != await Stat(d.Source, v.Path, ct)) throw new IOException("远程目标属性已变化，未覆盖");
        if (v.Stamp != null && v.Hash != null && v.Hash != await HashRemote(d.Source, v.Path, ct, v.Stamp.Length)) throw new IOException("远程文件内容已变化，未覆盖");
    }

    static async Task CloseStreamBoundedAsync(SftpFileStream stream, SftpLease source, TimeSpan timeout, CancellationToken ct)
    {
        using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct, source.Closed);
        closeCts.CancelAfter(timeout);
        try
        {
            await stream.CloseAsync(closeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !source.Closed.IsCancellationRequested)
        {
            try { source.Dispose(); } catch { }
            throw new TimeoutException("关闭远程文件句柄超时，已停止当前文件通道");
        }
        catch (OperationCanceledException) when (!source.Closed.IsCancellationRequested)
        {
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(source.Closed);
            grace.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(timeout.TotalMilliseconds, 100, 1500)));
            try { await stream.CloseAsync(grace.Token).ConfigureAwait(false); }
            catch { try { source.Dispose(); } catch { } }
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    static readonly TimeSpan LongestDrain = TimeSpan.FromSeconds(60);

    static async Task CloseStreamOnCleanupAsync(SftpFileStream stream, SftpLease source, TimeSpan timeout)
    {
        if (!source.IsAvailable)
        {
            stream.AbandonLocal();
            return;
        }
        // The server comes to the close after everything that was sent before it: up to MaxInFlightBytes, which takes a slow
        // line longer than this. While it goes on answering, the channel is healthy and is waited for.
        var quiet = TimeSpan.FromMilliseconds(Math.Clamp(timeout.TotalMilliseconds, 100, 3000));
        long began = Stopwatch.GetTimestamp();
        try
        {
            for (bool closed = false; !closed;)
            {
                using var cleanupClose = CancellationTokenSource.CreateLinkedTokenSource(source.Closed);
                cleanupClose.CancelAfter(quiet);
                try
                {
                    await stream.CloseAsync(cleanupClose.Token).ConfigureAwait(false);
                    closed = true;
                }
                catch (OperationCanceledException) when (!source.Closed.IsCancellationRequested && source.AnsweredWithin(quiet) && Stopwatch.GetElapsedTime(began) < LongestDrain) { }
            }
        }
        catch
        {
            if (!source.Closed.IsCancellationRequested)
            {
                try { source.Dispose(); } catch { }
            }
        }
    }

    async Task RunBoundedMutationAsync(RemoteDirectoryBinding d, Func<CancellationToken, Task> mutation, CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        Available(d);
        using var serverTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(d.Source.Closed);
        serverTimeoutCts.CancelAfter(options.MetadataTimeout);
        var work = Task.Run(() => mutation(serverTimeoutCts.Token), CancellationToken.None);
        _ = work.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            await work.WaitAsync(callerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested && !d.Source.Closed.IsCancellationRequested)
        {
            using var grace = CancellationTokenSource.CreateLinkedTokenSource(d.Source.Closed);
            grace.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(options.MetadataTimeout.TotalMilliseconds, 100, 1500)));
            try
            {
                await work.WaitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { serverTimeoutCts.Cancel(); } catch { }
                try { d.Source.Dispose(); } catch { }
            }
            catch
            {
            }
            callerToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && !d.Source.Closed.IsCancellationRequested)
        {
            try { d.Source.Dispose(); } catch { }
            throw new TimeoutException("远程元数据读取超时；没有将未知状态当成不存在");
        }
    }

    async Task<string> HashRemote(SftpLease s, string path, CancellationToken ct, long maxBytes = long.MaxValue)
    {
        var stream = await Metadata(t => s.Client.OpenRawAsync(path, FileMode.Open, FileAccess.Read, t), ct);
        try
        {
            if (maxBytes is >= 0 and < long.MaxValue)
                stream.PrimeKnownReadLength(maxBytes, 32);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] block = new byte[32768];
            long count = 0;
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct, s.Closed);
                idle.CancelAfter(options.IdleTimeout);
                int n;
                try
                {
                    n = await stream.ReadAsync(block, idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !s.Closed.IsCancellationRequested)
                {
                    try { s.Dispose(); } catch { }
                    throw new TimeoutException("远程文件校验读取超时，已停止当前任务");
                }
                s.TouchActivity();
                if (n == 0) break;
                if (count > maxBytes - n) throw new IOException("远程文件超过读取边界");
                count += n;
                hash.AppendData(block, 0, n);
            }
            await CloseStreamBoundedAsync(stream, s, options.MetadataTimeout, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            await CloseStreamOnCleanupAsync(stream, s, options.MetadataTimeout).ConfigureAwait(false);
        }
    }
    static async Task<string> HashLocal(string path, CancellationToken ct) { await using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, true); return await Hash(s, ct); }
    static async Task<string> Hash(Stream stream, CancellationToken ct) => Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    async Task<(long Bytes, string Hash)> Copy(Stream input, Stream output, SftpLease source, long length, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); byte[] buffer = new byte[32768]; long bytes = 0;
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct); idle.CancelAfter(options.IdleTimeout); int n;
            try { n = await input.ReadAsync(buffer, idle.Token); if (n == 0) break; if (bytes > length - n) throw new IOException("内容在传输时超过预先核对的长度"); await output.WriteAsync(buffer.AsMemory(0, n), idle.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("传输长时间无进展，已停止当前任务"); }
            source.TouchActivity(); hash.AppendData(buffer, 0, n); bytes += n; progress.Report(new(bytes, length, "传输中"));
        }
        await output.FlushAsync(ct); if (bytes != length) throw new IOException("内容长度在传输期间变化"); return (bytes, Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary>One sender takes the file in order and puts each piece on its way, so the server gets them in order too; the
    /// answers are waited for beside it, with at most <see cref="MaxInFlightBytes"/> (and <paramref name="pipelineDepth"/>
    /// pieces) not yet answered. While the server's window is used up nothing holds a thread.</summary>
    async Task<(long Bytes, string Hash)> CopyPipelinedAsync(
        Stream input,
        SftpFileStream output,
        SftpLease source,
        long length,
        int pipelineDepth,
        IProgress<TransferProgress> progress,
        CancellationToken ct)
    {
        int chunkSize = output.GetOptimalWriteLength(65536u);
        int depth = Math.Clamp(Math.Min(pipelineDepth, MaxInFlightBytes / chunkSize), 1, 128);
        // Not disposed: a sender that had to be left behind (below) may still release it.
        var slots = new SemaphoreSlim(depth, depth);
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(ct, source.Closed);
        var transferToken = abortCts.Token;

        long lastActivityTicks = Stopwatch.GetTimestamp();
        long ackedBytes = 0;
        long highestReported = 0;
        int timedOutByWatchdog = 0;
        int pendingCount = 0;
        Exception? firstWriteError = null;
        object errorGate = new();

        void TouchActivity() => Interlocked.Exchange(ref lastActivityTicks, Stopwatch.GetTimestamp());

        void Abort() { try { abortCts.Cancel(); } catch (ObjectDisposedException) { } }

        void RecordError(Exception ex)
        {
            lock (errorGate)
            {
                firstWriteError ??= ex;
            }
            Abort();
        }

        void ReportAck(int n)
        {
            long totalAcked = Interlocked.Add(ref ackedBytes, n);
            TouchActivity();
            source.TouchActivity();
            long prev = Interlocked.Read(ref highestReported);
            while (totalAcked > prev)
            {
                long seen = Interlocked.CompareExchange(ref highestReported, totalAcked, prev);
                if (seen == prev)
                {
                    progress.Report(new(totalAcked, length, "传输中"));
                    break;
                }
                prev = seen;
            }
        }

        async Task ObserveAckAsync(Task ack, int n)
        {
            try
            {
                await ack.ConfigureAwait(false);
                ReportAck(n);
            }
            catch (OperationCanceledException) when (transferToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                RecordError(ex);
            }
            finally
            {
                Interlocked.Decrement(ref pendingCount);
                slots.Release();
            }
        }

        async Task<(long Bytes, string Hash)> SendAsync()
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var inFlight = new List<Task>(depth * 2);
            byte[] readScratch = ArrayPool<byte>.Shared.Rent(chunkSize);
            long readBytes = 0;
            try
            {
                while (true)
                {
                    int n = 0;
                    while (n < chunkSize)
                    {
                        int got = await input.ReadAsync(readScratch.AsMemory(n, chunkSize - n), transferToken).ConfigureAwait(false);
                        if (got == 0) break;
                        if (Volatile.Read(ref pendingCount) == 0) TouchActivity();
                        n += got;
                    }
                    if (n == 0) break;
                    if (readBytes > length - n) throw new IOException("内容在传输时超过预先核对的长度");
                    hash.AppendData(readScratch, 0, n);

                    await slots.WaitAsync(transferToken).ConfigureAwait(false);
                    // From here on it is the server's turn: no answer for IdleTimeout ends the transfer.
                    Interlocked.Increment(ref pendingCount);
                    Task ack = await output.QueueWriteChunkAtAsync((ulong)readBytes, readScratch.AsMemory(0, n), transferToken).ConfigureAwait(false);
                    readBytes += n;
                    if (inFlight.Count >= depth * 2) inFlight.RemoveAll(static t => t.IsCompleted);
                    inFlight.Add(ObserveAckAsync(ack, n));
                }
                await Task.WhenAll(inFlight).ConfigureAwait(false);
                return (readBytes, Convert.ToHexString(hash.GetHashAndReset()));
            }
            catch
            {
                Abort();
                await Task.WhenAll(inFlight).ConfigureAwait(false);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(readScratch);
            }
        }

        using var watchdogDone = new CancellationTokenSource();
        using var watchdogLinked = CancellationTokenSource.CreateLinkedTokenSource(transferToken, watchdogDone.Token);
        long idleLimitTicks = (long)Math.Max(1, Math.Round(options.IdleTimeout.TotalSeconds * Stopwatch.Frequency));
        int pollMs = (int)Math.Clamp(options.IdleTimeout.TotalMilliseconds / 4, 20, 500);
        var watchdog = Task.Run(async () =>
        {
            try
            {
                while (!watchdogLinked.IsCancellationRequested)
                {
                    await Task.Delay(pollMs, watchdogLinked.Token).ConfigureAwait(false);
                    long elapsed = Stopwatch.GetTimestamp() - Interlocked.Read(ref lastActivityTicks);
                    if (elapsed >= idleLimitTicks)
                    {
                        Interlocked.Exchange(ref timedOutByWatchdog, 1);
                        Abort();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);

        // One task for the whole file: reading, hashing, encrypting and sending are not for the caller's thread.
        var sender = Task.Run(SendAsync, CancellationToken.None);
        Task running = sender;
        _ = running.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await running.WaitAsync(transferToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // It ends at once when it is stopped, or with the piece it has begun. Only a connection that takes nothing at all any
        // more holds it, in the socket: it is then left behind, and ends with the connection.
        if (!running.IsCompleted) await running.WaitAsync(SenderGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        bool leftBehind = !running.IsCompleted;
        Abort();
        watchdogDone.Cancel();
        await watchdog.ConfigureAwait(false);

        bool sourceClosed = source.Closed.IsCancellationRequested, timedOut = Volatile.Read(ref timedOutByWatchdog) == 1 && !ct.IsCancellationRequested && !sourceClosed;
        // The channel has ended, or must not be used any more: the source says so to everybody who shows it. Closing it may
        // wait for the socket the sender is in.
        if (leftBehind) source.DisposeInBackground();
        else if (!sourceClosed && (timedOut || !source.IsAvailable)) { try { source.Dispose(); } catch { } }
        if (timedOut) throw new TimeoutException("传输长时间无进展，已停止当前任务");
        ct.ThrowIfCancellationRequested();
        if (sourceClosed) source.Closed.ThrowIfCancellationRequested();

        Exception? fatal;
        lock (errorGate) { fatal = firstWriteError; }
        if (fatal != null) ExceptionDispatchInfo.Capture(fatal).Throw();
        var (bytes, contentHash) = await sender.ConfigureAwait(false);
        if (bytes != length || Interlocked.Read(ref ackedBytes) != length)
            throw new IOException("内容长度在传输期间变化");
        return (bytes, contentHash);
    }

    public Task UploadAsync(UploadPlan plan, IProgress<TransferProgress> progress, CancellationToken ct) =>
        UploadWithHashAsync(plan, progress, ct);

    public async Task<string> UploadWithHashAsync(UploadPlan plan, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        using var reservation = await FileReservations.AcquireAsync(new[] { plan.Directory.Source }, ct);
        if (plan.Input.Stamp is not { Directory: false } stamp) throw new IOException("上传源不是普通文件");
        return await UploadContentAsync(plan.Directory, plan.Target, stamp.Length, plan.Input.Hash, plan.ReplaceApproved,
            _ => Task.FromResult<Stream>(new FileStream(plan.Input.Path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read, BufferSize = 262144, Options = FileOptions.Asynchronous | FileOptions.SequentialScan })),
            token => CheckLocal(plan.Input, token), progress, ct);
    }

    async Task<string> UploadContentAsync(RemoteDirectoryBinding d, RemoteFileVersion target, long length, string? expectedHash, bool replaceApproved,
        Func<CancellationToken, Task<Stream>> openInput, Func<CancellationToken, Task> checkInput, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, d.Source.Closed); lifetime.CancelAfter(options.OverallTimeout); var token = lifetime.Token;
        string temp = d.Path.TrimEnd('/') + "/.forterm-upload-" + Guid.NewGuid().ToString("N"); bool created = false, committing = false; SftpFileStream? staging = null;
        // A server that cannot say what an open file is (PathStampWhenHandleFails, Studio only; a bastion answered FSTAT with
        // "failure", and the path of a file still open for writing with "No such file"): once its handle refuses, the temporary
        // file is closed and checked by its path instead. A server that answers keeps every check by handle.
        bool byPath = false;
        Exception? primaryError = null;
        try
        {
            await checkInput(token); await CheckRemote(d, target, token);
            if (target.Stamp != null && (!replaceApproved || !d.Source.Client.SupportsAtomicReplacement)) throw new IOException("目标已存在；需要明确确认且服务器支持原子替换，否则保留旧文件");
            progress.Report(new(0, length, "传输中"));
            (long Bytes, string Hash) copied;
            await using (var input = await openInput(token))
            {
                staging = await Metadata(t => d.Source.Client.OpenRawAsync(temp, FileMode.CreateNew, FileAccess.Write, t), token);
                created = true;
                byPath = d.Source.PathStampWhenHandleFails && !await HandleAnswers(staging, token);
                copied = options.WritePipelineDepth > 1
                    ? await CopyPipelinedAsync(input, staging, d.Source, length, options.WritePipelineDepth, progress, token)
                    : await Copy(input, staging, d.Source, length, progress, token);
            }
            progress.Report(new(copied.Bytes, length, "校验内容"));
            if (expectedHash != null && copied.Hash != expectedHash)
                throw new IOException("上传内容校验失败，未提交目标");

            if (!byPath)
            {
                try
                {
                    RemoteStamp? handleVersion = null;
                    if (options.MetadataOnlyVerification)
                    {
                        var initialHandleStamp = RemoteStamp.From(await Metadata(t => staging!.ReadHandleAttributesAsync(t), token));
                        if (initialHandleStamp is not { Regular: true, Link: false } || initialHandleStamp.Length != copied.Bytes)
                            throw new IOException("上传内容校验失败，未提交目标");
                        // For a new file nothing is changed on the handle from here on: this is its version.
                        if (target.Stamp == null) handleVersion = initialHandleStamp;
                    }
                    else
                    {
                        if (await HashRemote(d.Source, temp, token, length) != copied.Hash)
                            throw new IOException("上传内容校验失败，未提交目标");
                    }
                    if (target.Stamp != null)
                    {
                        var temporaryStamp = RemoteStamp.From(await Metadata(t => staging!.ReadHandleAttributesAsync(t), token));
                        if (temporaryStamp == null || temporaryStamp.User != target.Stamp.User || temporaryStamp.Group != target.Stamp.Group) throw new IOException("无法保留旧目标的所有者或组，未提交覆盖");
                        short mode = short.Parse(Convert.ToString((int)target.Stamp.Mode, 8), System.Globalization.CultureInfo.InvariantCulture);
                        await RunBoundedMutationAsync(d, t => staging!.SetHandlePermissionsAsync(mode, t), token);
                        var afterMode = await Metadata(t => staging!.ReadHandleAttributesAsync(t), token);
                        if (afterMode.PermissionBits != target.Stamp.Mode || afterMode.Size != copied.Bytes) throw new IOException("服务器未保留目标权限，未提交覆盖");
                    }
                    handleVersion ??= RemoteStamp.From(await Metadata(t => staging!.ReadHandleAttributesAsync(t), token));
                    if (handleVersion is not { Regular: true, Link: false } || handleVersion.Length != copied.Bytes)
                        throw new IOException("临时上传文件不完整或已被替换，未提交");
                    if (handleVersion != await Stat(d.Source, temp, token)) throw new IOException("临时上传路径已被替换，未提交");
                    await checkInput(token); await CheckRemote(d, target, token); token.ThrowIfCancellationRequested(); Available(d);
                    await CloseStreamBoundedAsync(staging!, d.Source, options.MetadataTimeout, token);
                    staging = null;
                }
                catch (SftpException e) when (d.Source.PathStampWhenHandleFails && e is not SftpPathNotFoundException) { byPath = true; }
            }
            if (byPath)
            {
                async Task<T> Step<T>(string what, Func<Task<T>> action)
                {
                    try { return await action(); }
                    catch (SftpException e) { throw new IOException(what + "失败（服务器说：" + SshTrace.Plain(e.Message, 200) + "），未提交", e); }
                }
                if (staging != null)
                {
                    await Step("关闭临时文件", async () => { await CloseStreamBoundedAsync(staging, d.Source, options.MetadataTimeout, token); return true; });
                    staging = null;
                }
                var stamp = await Step("读取临时文件的属性", () => Stat(d.Source, temp, token));
                if (stamp == null) throw new IOException("写完的临时文件在服务器上找不到，未提交");
                if (stamp is not { Regular: true, Link: false } || stamp.Length != copied.Bytes) throw new IOException("临时上传文件不完整或已被替换，未提交");
                if (!options.MetadataOnlyVerification)
                {
                    if (await Step("读回临时文件做校验", () => HashRemote(d.Source, temp, token, length)) != copied.Hash)
                        throw new IOException("上传内容校验失败，未提交目标");
                }
                if (target.Stamp != null)
                {
                    if (stamp.User != target.Stamp.User || stamp.Group != target.Stamp.Group) throw new IOException("无法保留旧目标的所有者或组，未提交覆盖");
                    short mode = short.Parse(Convert.ToString((int)target.Stamp.Mode, 8), System.Globalization.CultureInfo.InvariantCulture);
                    await Step("设置临时文件的权限", async () => { await RunBoundedMutationAsync(d, t => d.Source.Client.SetPermissionsRawAsync(temp, mode, t), token); return true; });
                    var modeSet = await Step("读取临时文件的属性", () => Stat(d.Source, temp, token));
                    if (modeSet == null || modeSet.Mode != target.Stamp.Mode) throw new IOException("服务器未保留目标权限，未提交覆盖");
                    // Nothing but the mode changed since the content was checked.
                    if (modeSet with { Mode = stamp.Mode } != stamp) throw new IOException("临时上传路径已被替换，未提交");
                    stamp = modeSet;
                }
                if (await Step("读取临时文件的属性", () => Stat(d.Source, temp, token)) != stamp) throw new IOException("临时上传路径已被替换，未提交");
                await checkInput(token); await CheckRemote(d, target, token); token.ThrowIfCancellationRequested(); Available(d);
            }
            progress.Report(new(copied.Bytes, length, "提交中")); committing = true;
            using var commit = new CancellationTokenSource(options.MetadataTimeout);
            try
            {
                await d.Source.Client.RenameRawAsync(temp, target.Path, target.Stamp != null, commit.Token);
            }
            catch (SftpException e) { committing = false; throw new IOException(byPath ? "服务器明确拒绝提交（" + SshTrace.Plain(e.Message, 200) + "），未删除旧目标；不会以删除再改名回退" : "服务器明确拒绝提交，未删除旧目标；不会以删除再改名回退", e); }
            catch (Exception e) { try { d.Source.Dispose(); } catch { } throw new CommitUncertainException("提交回执未确认；原来源已停止文件操作，请核对目标与临时文件，不能当作成功或自动重试", e); }
            created = false;
            return copied.Hash;
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            bool channelUnreliable = primaryError is TimeoutException or SshConnectionException or Renci.SshNet.SshSubsystemEndedException;
            if (channelUnreliable && !ct.IsCancellationRequested && !d.Source.Closed.IsCancellationRequested)
            {
                try { d.Source.Dispose(); } catch { }
            }
            if (staging != null)
            {
                await CloseStreamOnCleanupAsync(staging, d.Source, options.MetadataTimeout);
            }
            if (created && !committing && d.Source.IsAvailable)
            {
                double maxCleanupMs = primaryError is TimeoutException or SshException ? 1000 : 5000;
                using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(d.Source.Closed);
                cleanup.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(options.MetadataTimeout.TotalMilliseconds, 200, maxCleanupMs)));
                try
                {
                    await CheckDirectory(d, cleanup.Token);
                    await d.Source.Client.RemoveRawAsync(temp, cleanup.Token);
                }
                catch (Exception e)
                {
                    if (primaryError == null)
                    {
                        throw new IOException("未提交目标；临时上传项清理未确认：" + temp, e);
                    }
                }
            }
        }
    }

    /// <summary>Whether the server says what this open file is (FSTAT); only its refusal counts as no.</summary>
    async Task<bool> HandleAnswers(SftpFileStream open, CancellationToken token)
    {
        try { await Metadata(t => open.ReadHandleAttributesAsync(t), token); return true; }
        catch (SftpException e) when (e is not SftpPathNotFoundException) { return false; }
    }

    public async Task DownloadAsync(DownloadPlan plan, IProgress<TransferProgress> progress, CancellationToken ct)
    {
        using var reservation = await FileReservations.AcquireAsync(new[] { plan.Directory.Source }, ct);
        var d = plan.Directory; if (plan.Input.Stamp is not { Regular: true, Link: false }) throw new IOException("下载源不是普通文件");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, d.Source.Closed); lifetime.CancelAfter(options.OverallTimeout); var token = lifetime.Token;
        string temp = Path.Combine(Path.GetDirectoryName(plan.Target.Path)!, ".forterm-download-" + Guid.NewGuid().ToString("N")); bool created = false, committing = false; string? temporaryId = null;
        SftpFileStream? remoteInput = null;
        Exception? primaryError = null;
        try
        {
            await CheckLocal(plan.Target, token); await CheckRemote(d, plan.Input, token); if (plan.Target.Stamp != null && !plan.ReplaceApproved) throw new IOException("未明确确认覆盖本地文件");
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 65536, Options = FileOptions.Asynchronous }; if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            (long Bytes, string Hash) copied;
            remoteInput = await Metadata(t => d.Source.Client.OpenRawAsync(plan.Input.Path, FileMode.Open, FileAccess.Read, t), token);
            remoteInput.PrimeKnownReadLength(plan.Input.Stamp.Length, 32);
            await using (var output = new FileStream(temp, fileOptions))
            {
                created = true;
                temporaryId = LocalStamp.Read(temp)!.Id;
                try
                {
                    copied = await Copy(remoteInput, output, d.Source, plan.Input.Stamp.Length, progress, token);
                }
                catch (TimeoutException)
                {
                    try { d.Source.Dispose(); } catch { }
                    throw;
                }
                output.Flush(true);
            }
            await CloseStreamBoundedAsync(remoteInput, d.Source, options.MetadataTimeout, token);
            remoteInput = null;

            progress.Report(new(copied.Bytes, plan.Input.Stamp.Length, "校验内容"));
            var tempStamp = LocalStamp.Read(temp);
            if (tempStamp?.Id != temporaryId || tempStamp?.Length != copied.Bytes)
                throw new IOException("下载内容校验失败，未提交目标");
            if (plan.Input.Hash != null && copied.Hash != plan.Input.Hash)
                throw new IOException("下载内容校验失败，未提交目标");
            if (!options.MetadataOnlyVerification && await HashLocal(temp, token) != copied.Hash)
                throw new IOException("下载内容校验失败，未提交目标");

            if (!OperatingSystem.IsWindows() && plan.Target.Stamp != null) File.SetUnixFileMode(temp, (UnixFileMode)plan.Target.Stamp.Mode);
            await CheckRemote(d, plan.Input, token); await CheckLocal(plan.Target, token); token.ThrowIfCancellationRequested(); Available(d);
            progress.Report(new(copied.Bytes, plan.Input.Stamp.Length, "提交中")); committing = true;
            try { File.Move(temp, plan.Target.Path, plan.Target.Stamp != null); } catch (Exception e) { if (File.Exists(temp)) { committing = false; throw new IOException("本地提交被拒绝，未删除旧目标", e); } throw new CommitUncertainException("本地提交结果未确认；请核对原文件和临时文件，不自动重试", e); }
            created = false;
        }
        catch (Exception ex)
        {
            primaryError = ex;
            throw;
        }
        finally
        {
            if (remoteInput != null)
            {
                await CloseStreamOnCleanupAsync(remoteInput, d.Source, options.MetadataTimeout);
            }
            if (created && !committing)
            {
                try
                {
                    var remaining = LocalStamp.Read(temp);
                    if (remaining != null && remaining.Id != temporaryId) throw new IOException("临时路径归属已变化，不删除替换项");
                    File.Delete(temp);
                }
                catch (Exception e)
                {
                    if (primaryError == null)
                    {
                        throw new IOException("未提交目标；临时下载项清理未确认：" + temp, e);
                    }
                }
            }
        }
    }
}
