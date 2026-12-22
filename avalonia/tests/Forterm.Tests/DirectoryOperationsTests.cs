using Forterm.Core;
using Xunit;
namespace Forterm.Tests;
public sealed class DirectoryOperationsTests
{
    sealed class Sink : IProgress<TransferProgress> { public void Report(TransferProgress p) { } }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task DirectoryCreateRenameAndEmptyDeleteRejectExistingAndNonempty(bool ftpMode)
    {
        using var sshFixture = new TransportTests.Fixture(posix: true); using var ftpFixture = new FtpTests.Fixture(); using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var root = await SharedSshSession.ConnectAsync("127.0.0.1", sshFixture.Port, "synthetic", "synthetic-only", (_, _) => Task.FromResult(true), ct.Token);
        using var sftp = await root.OpenFilesAsync(ct.Token); using var ftp = await FtpFileSession.ConnectAsync("127.0.0.1", ftpFixture.Port, "synthetic", "synthetic-only", ct.Token, new() { KeepAliveEnabled = false });
        IRemoteFileSource source = ftpMode ? ftp : sftp; var operations = new RemoteFileOperations(); var parent = await operations.DirectoryAsync(source, "/", ct.Token);
        await operations.CreateDirectoryAsync(parent, "created", ct.Token); if (!ftpMode) Assert.Equal(448u, (await sftp.Client.LStatRawAsync("/created", ct.Token)).PermissionBits);
        await Assert.ThrowsAnyAsync<IOException>(() => operations.CreateDirectoryAsync(parent, "created", ct.Token));
        var directory = await operations.CaptureNodeAsync(parent, "created", ct.Token); Assert.True(directory.IsDirectory); await operations.RenameAsync(directory, "renamed", ct.Token);
        var target = await operations.DirectoryAsync(source, "/renamed", ct.Token); var child = await operations.WriteNewAsync(target, "child.txt", new byte[] { 1, 2, 3 }, new Sink(), ct.Token);
        directory = await operations.CaptureNodeAsync(parent, "renamed", ct.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => operations.RemoveAsync(directory, new Sink(), ct.Token)); Assert.True(source.IsAvailable);
        Assert.Equal(new byte[] { 1, 2, 3 }, await operations.ReadAsync(child, ct.Token));
        await operations.RemoveAsync(child, new Sink(), ct.Token); directory = await operations.CaptureNodeAsync(parent, "renamed", ct.Token);
        await operations.RemoveAsync(directory, new Sink(), ct.Token); await Assert.ThrowsAnyAsync<IOException>(() => operations.CaptureNodeAsync(parent, "renamed", ct.Token)); Assert.True(root.IsConnected);
        Assert.Equal(1, sshFixture.Stats().GetProperty("auth").GetInt32()); Assert.Equal(1, ftpFixture.Stats().GetProperty("auth").GetInt32());
    }

    /// <summary>The additions Studio renames and creates with: checked by what a node is, not by what is in it. A refusal
    /// changes nothing and the source stays usable. The older calls (Forterm.Desktop's) go on comparing the content.</summary>
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task RenameByMetadataAndEmptyFileReadNoContent(bool ftpMode)
    {
        using var sshFixture = new TransportTests.Fixture(posix: true); using var ftpFixture = new FtpTests.Fixture(); using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var root = await SharedSshSession.ConnectAsync("127.0.0.1", sshFixture.Port, "synthetic", "synthetic-only", (_, _) => Task.FromResult(true), ct.Token);
        using var sftp = await root.OpenFilesAsync(ct.Token); using var ftp = await FtpFileSession.ConnectAsync("127.0.0.1", ftpFixture.Port, "synthetic", "synthetic-only", ct.Token, new() { KeepAliveEnabled = false });
        if (ftpMode) ftpFixture.Large(); else sshFixture.Large();
        int Reads() => ftpMode ? ftpFixture.Stats().GetProperty("commands").EnumerateArray().Count(c => c.GetProperty("command").GetString() == "RETR") : sshFixture.Stats().GetProperty("sftpReadOpens").GetInt32() + sshFixture.Stats().GetProperty("sftpReads").GetInt32();
        IRemoteFileSource source = ftpMode ? ftp : sftp; var operations = new RemoteFileOperations(); var parent = await operations.DirectoryAsync(source, "/a", ct.Token); const long length = 544 * 32768 + 14;
        RemoteNodeStat? seen = null; string? Verify(RemoteNodeStat now) { seen = now; return null; }
        async Task Refused(string name, string newName, Func<RemoteNodeStat, string?> verify, string said)
        { var e = await Assert.ThrowsAnyAsync<IOException>(() => operations.RenameNodeByMetadataAsync(parent, name, newName, verify, new Sink(), ct.Token)); Assert.IsNotType<CommitUncertainException>(e); Assert.Contains(said, e.Message); Assert.True(source.IsAvailable); }

        await operations.CreateDirectoryAsync(parent, "taken", ct.Token);
        await Refused("large.bin", "next.bin", _ => "与确认时不同", "与确认时不同"); await Refused("large.bin", "taken", Verify, "已存在"); await Refused("taken", "large.bin", Verify, "已存在");
        await Refused("large.bin", "large.bin", Verify, "等于源"); await Refused("missing", "next.bin", Verify, "不存在"); await Refused("large.bin", "../b", Verify, "文件名无效");
        await Assert.ThrowsAnyAsync<IOException>(() => operations.CreateEmptyFileAsync(parent, "large.bin", new Sink(), ct.Token)); await Assert.ThrowsAnyAsync<IOException>(() => operations.CreateEmptyFileAsync(parent, "taken", new Sink(), ct.Token));
        // Cancelled before the rename is asked for: nothing happens (an FTP connection stops at any cancel, as with every FTP request).
        if (!ftpMode) using (var cancelled = new CancellationTokenSource()) { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operations.RenameNodeByMetadataAsync(parent, "taken", "never", _ => { cancelled.Cancel(); return null; }, new Sink(), cancelled.Token)); }
        Assert.True(source.IsAvailable);

        await operations.RenameNodeByMetadataAsync(parent, "large.bin", "next.bin", Verify, new Sink(), ct.Token); Assert.Equal((false, false, true, length), (seen!.Directory, seen.Link, seen.Regular, seen.Length));
        await operations.RenameNodeByMetadataAsync(parent, "taken", "folder", Verify, new Sink(), ct.Token); Assert.True(seen is { Directory: true, Link: false, Regular: false });
        Assert.Equal(0, Reads());
        await operations.CreateEmptyFileAsync(parent, "empty", new Sink(), ct.Token); if (!ftpMode) Assert.Equal(0, Reads());
        Assert.Equal(0, (await operations.CaptureAsync(parent, "empty", ct.Token)).Length); var moved = await operations.CaptureNodeAsync(parent, "next.bin", ct.Token); Assert.Equal(length, moved.Length); Assert.True((await operations.CaptureNodeAsync(parent, "folder", ct.Token)).IsDirectory);
        int before = Reads(); await operations.RenameAsync(moved, "old-way.bin", ct.Token); Assert.True(Reads() > before);
        if (ftpMode) { parent = await operations.DirectoryAsync(source, "/", ct.Token); await Refused("link.txt", "other", Verify, "链接"); await Refused("link-dir", "other", Verify, "链接"); await Refused("edit.txt", "link.txt", Verify, "已存在"); }
    }
}
