using Forterm.Core;
using Renci.SshNet.Common;

namespace Forterm.Studio.Services;

/// <summary><see cref="IRelayFiles"/> over the file channel, as its login account: absolute paths only, links never
/// followed, every request with a deadline.</summary>
public sealed class SftpRelayFiles(SftpLease sftp) : IRelayFiles
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    async Task<T> Timed<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, sftp.Closed);
        limit.CancelAfter(Deadline);
        try { return await work(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException(sftp.Closed.IsCancellationRequested ? "文件通道已停止" : "文件通道没有在 15 秒内回应"); }
    }

    Task Timed(Func<CancellationToken, Task> work, CancellationToken ct) => Timed(async t => { await work(t); return true; }, ct);

    public Task<string> HomeAsync(CancellationToken ct) =>
        Task.FromResult(sftp.HasWorkingDirectory && sftp.Client.WorkingDirectory is { Length: > 0 } home && home.StartsWith('/') ? home : throw new RelayException("文件通道没有给出家目录，root 模式需要在那里放暂存文件"));

    public Task<RelayNode?> StatAsync(string path, CancellationToken ct) => Timed<RelayNode?>(async t =>
    {
        try
        {
            var a = await sftp.Client.LStatRawAsync(path, t);
            return new RelayNode(a.IsDirectory, a.IsSymbolicLink, a.UserId, a.PermissionBits, DateTime.SpecifyKind(a.LastWriteTimeUtc, DateTimeKind.Utc));
        }
        catch (SftpPathNotFoundException) { return null; }
    }, ct);

    public Task MakeDirectoryAsync(string path, CancellationToken ct) => Timed(t => sftp.Client.MakeDirectoryRawAsync(path, t), ct);

    public Task SetModeAsync(string path, uint mode, CancellationToken ct) =>
        Timed(t => sftp.Client.SetPermissionsRawAsync(path, short.Parse(Convert.ToString(mode & 0xFFF, 8), System.Globalization.CultureInfo.InvariantCulture), t), ct);

    public Task WriteNewAsync(string path, byte[] content, CancellationToken ct) => Timed(async t =>
    {
        await using var stream = await sftp.Client.OpenRawAsync(path, FileMode.CreateNew, FileAccess.Write, t);
        await stream.WriteAsync(content, t);
        await stream.FlushAsync(t);
    }, ct);

    public async Task<byte[]> ReadAsync(string path, int max, CancellationToken ct)
    {
        // A listing may take a while to come over: the deadline is for each block, not the whole.
        await using var stream = await Timed(t => sftp.Client.OpenRawAsync(path, FileMode.Open, FileAccess.Read, t), ct);
        using var buffer = new MemoryStream();
        var block = new byte[32768];
        while (true)
        {
            int n = await Timed(t => stream.ReadAsync(block, t).AsTask(), ct);
            if (n == 0) break;
            if (buffer.Length + n > max) throw new IOException("中转命令的输出超过上限，没有读取");
            buffer.Write(block, 0, n);
        }
        return buffer.ToArray();
    }

    public Task DeleteAsync(string path, CancellationToken ct) => Timed(t => sftp.Client.RemoveRawAsync(path, t), ct);

    public Task<IReadOnlyList<string>> NamesAsync(string directory, CancellationToken ct) => Timed<IReadOnlyList<string>>(async t =>
    {
        var names = new List<string>();
        await foreach (var f in sftp.Client.ListDirectoryAsync(directory, t))
        {
            if (f.Name is "." or "..") continue;
            if (names.Count >= 10000) break;
            names.Add(f.Name);
        }
        return names;
    }, ct);

    public Task RemoveDirectoryAsync(string path, CancellationToken ct) => Timed(t => sftp.Client.RemoveDirectoryRawAsync(path, t), ct);
}
