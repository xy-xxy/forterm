#pragma warning disable xUnit1051
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.ViewModels;
using Renci.SshNet;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>Pipelined SFTP writes, O(1) metadata verification (zero readback downloads), single-pass downloads,
/// and bounded anti-hang recovery when a bastion stalls on SSH_FXP_WRITE, SSH_FXP_CLOSE, or SSH_FXP_READ.</summary>
public sealed class FastUploadTests
{
    sealed class DelegateProgress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }

    static async Task Pump(Func<bool> until, int seconds = 30)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end && !until())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
    }

    static async Task<WorkspaceViewModel> OpenWorkspaceAsync(StudioHarness h, int port)
    {
        var profile = new StudioProfile
        {
            Name = "极速传输",
            Protocol = "ssh",
            Host = "127.0.0.1",
            Port = port,
            User = "synthetic",
            HasPassword = true,
        };
        await h.Credentials.SavePasswordAsync(profile.Id, "synthetic-only", CancellationToken.None);
        h.Store.Upsert(profile);
        var workspace = await h.Model.OpenProfileAsync(profile);
        Assert.True(workspace.IsConnected, workspace.Status);
        Assert.True(workspace.HasFiles, workspace.FileMessage);
        return workspace;
    }

    static byte[] DeterministicBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    static string ShaHexLower(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    static Dictionary<string, string> ServerFiles(LoopbackFixture fixture) =>
        fixture.Command("files")
            .EnumerateObject()
            .ToDictionary(p => p.Name.Replace('\\', '/'), p => p.Value.GetString()!, StringComparer.Ordinal);

    [Fact]
    public void DefaultPolicyRemainsUnchangedForDesktopWhileStudioEnablesPipeliningAndMetadataVerification()
    {
        Assert.Equal(1, TransferPolicy.Default.WritePipelineDepth);
        Assert.False(TransferPolicy.Default.MetadataOnlyVerification);
        Assert.Equal(128, TransferPolicy.StudioDefault.WritePipelineDepth);
        Assert.True(TransferPolicy.StudioDefault.MetadataOnlyVerification);
    }

    [AvaloniaTheory]
    [InlineData("", false)]
    [InlineData("1", false)]
    [InlineData("written", true)]
    [InlineData("", true)]
    public async Task StudioUploadsAndOverwritesLargeFilesWithZeroReadbackDownloads(string noFstat, bool hideOpen)
    {
        var env = new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" };
        if (noFstat.Length > 0) env["FIXTURE_NO_FSTAT"] = noFstat;
        if (hideOpen) env["FIXTURE_HIDE_OPEN"] = "1";

        using var fixture = LoopbackFixture.Ssh(env);
        const int existingSize = 2 * 1024 * 1024;
        fixture.Command($"seed-bytes a/large.bin {existingSize} 11");
        Assert.Equal(0b110_100_000, fixture.Command("chmod 640 a/large.bin").GetProperty("mode").GetInt32());

        using var h = new StudioHarness();
        var w = await OpenWorkspaceAsync(h, fixture.Port);
        var a = w.FileRoots.First(n => n.Name == "a");
        a.IsExpanded = true;
        await Pump(() => a.Children.Any(c => c.Name == "large.bin"));
        w.SelectedNode = a;

        byte[] replacementBytes = DeterministicBytes((2 * 1024 * 1024) + (512 * 1024) + 37, seed: 42);
        byte[] freshBytes = DeterministicBytes((1024 * 1024) + (256 * 1024) + 9, seed: 99);
        string localReplace = Path.Combine(h.Data, "large.bin");
        string localFresh = Path.Combine(h.Data, "fresh.bin");
        await File.WriteAllBytesAsync(localReplace, replacementBytes);
        await File.WriteAllBytesAsync(localFresh, freshBytes);

        h.Interaction.ConfirmAnswer = true;
        h.Interaction.OpenFiles = [localReplace, localFresh];
        w.UploadFilesCommand.Execute(null);

        await Pump(() => w.Transfers!.Visible.Count == 2 && w.Transfers.Visible.All(i => !i.IsActive), seconds: 45);
        Assert.All(w.Transfers!.Visible, item => Assert.True(item.IsDone, item.StateText));

        var files = ServerFiles(fixture);
        Assert.Equal(ShaHexLower(replacementBytes), files["a/large.bin"]);
        Assert.Equal(ShaHexLower(freshBytes), files["a/fresh.bin"]);
        Assert.DoesNotContain(files.Keys, k => k.Contains(".forterm-upload-", StringComparison.Ordinal));
        Assert.Equal(0b110_100_000, fixture.Command("mode a/large.bin").GetProperty("mode").GetInt32());

        var stats = fixture.Stats();
        Assert.True(stats.GetProperty("sftpWrites").GetInt32() > 50, "expected multi-chunk pipelined SFTP writes");
        Assert.Equal(replacementBytes.LongLength + freshBytes.LongLength, stats.GetProperty("sftpWriteBytes").GetInt64());
        // Neither the pre-existing 2 MiB target nor the newly uploaded staging files were ever downloaded back over SFTP.
        Assert.Equal(0, stats.GetProperty("sftpReads").GetInt32());
        Assert.Equal(0L, stats.GetProperty("sftpReadBytes").GetInt64());
        Assert.Equal(0, stats.GetProperty("sftpReadOpens").GetInt32());

        foreach (var workspace in h.Model.Workspaces.ToList()) h.Model.Close(workspace);
    }

    [Fact]
    public async Task PipelinedUploadAssemblesUnalignedDelayedChunksMonotonicallyAndRejectsMidFlightLocalTampering()
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_POSIX"] = "1",
            ["FIXTURE_WRITE_DELAY_MS"] = "8",
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await SharedSshSession.ConnectAsync(
                "127.0.0.1",
                fixture.Port,
                "synthetic",
                "synthetic-only",
                (_, _) => Task.FromResult(true),
                ct,
                options: new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true });
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault);

            // 3.5 MiB + 17 bytes: unaligned final chunk across >55-113 concurrent delayed SSH_FXP_WRITE packets.
            byte[] payload = DeterministicBytes((3 * 1024 * 1024) + (512 * 1024) + 17, seed: 2026);
            string expectedUpperSha = Convert.ToHexString(SHA256.HashData(payload));
            string localFile = Path.Combine(tempDir, "unaligned.bin");
            await File.WriteAllBytesAsync(localFile, payload, ct);

            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);
            var input = safe.CaptureLocalMetadata(localFile);
            Assert.Null(input.Hash);
            var target = await safe.CaptureRemoteMetadataAsync(directory, "unaligned.bin", ct);

            var reportedBytes = new List<long>();
            object gate = new();
            string computedHash = await safe.UploadWithHashAsync(
                new UploadPlan(directory, target, input, ReplaceApproved: false),
                new DelegateProgress(p =>
                {
                    if (p.Phase == "传输中")
                    {
                        lock (gate) reportedBytes.Add(p.Bytes);
                    }
                }),
                ct);

            Assert.Equal(expectedUpperSha, computedHash);
            Assert.Equal(expectedUpperSha.ToLowerInvariant(), ServerFiles(fixture)["a/unaligned.bin"]);

            Assert.NotEmpty(reportedBytes);
            for (int i = 1; i < reportedBytes.Count; i++)
            {
                Assert.True(reportedBytes[i] >= reportedBytes[i - 1], $"progress went backwards: {reportedBytes[i - 1]} -> {reportedBytes[i]}");
            }
            Assert.Equal(payload.LongLength, reportedBytes[^1]);

            var stats = fixture.Stats();
            Assert.True(stats.GetProperty("maxInFlightWrites").GetInt32() >= 6, $"expected concurrent in-flight writes, got {stats.GetProperty("maxInFlightWrites").GetInt32()}");
            Assert.Equal(0, stats.GetProperty("sftpReads").GetInt32());

            // Mid-upload tampering of local source file (growing length + mtime while chunks are in flight) must abort before commit.
            string tamperLocal = Path.Combine(tempDir, "tamper.bin");
            await File.WriteAllBytesAsync(tamperLocal, DeterministicBytes(1536 * 1024, seed: 303), ct);
            var tamperInput = safe.CaptureLocalMetadata(tamperLocal);
            var existingTarget = await safe.CaptureRemoteMetadataAsync(directory, "unaligned.bin", ct);
            int tampered = 0;

            await Assert.ThrowsAsync<IOException>(() => safe.UploadAsync(
                new UploadPlan(directory, existingTarget, tamperInput, ReplaceApproved: true),
                new DelegateProgress(p =>
                {
                    if (p.Phase == "传输中" && p.Bytes >= 128 * 1024 && Interlocked.Exchange(ref tampered, 1) == 0)
                    {
                        using var append = new FileStream(tamperLocal, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        append.Write("tampered-tail"u8);
                        append.Flush(true);
                    }
                }),
                ct));

            var afterTamperFiles = ServerFiles(fixture);
            Assert.Equal(expectedUpperSha.ToLowerInvariant(), afterTamperFiles["a/unaligned.bin"]);
            Assert.DoesNotContain(afterTamperFiles.Keys, k => k.Contains(".forterm-upload-", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("write")]
    [InlineData("close")]
    [InlineData("read-verify")]
    [InlineData("read-download")]
    public async Task BastionHangTimesOutPromptlyWithoutDeadlockingDisposeOrKillingSharedSshTerminal(string scenario)
    {
        string hangOp = scenario.StartsWith("read-", StringComparison.Ordinal) ? "read" : scenario;
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_POSIX"] = "1",
            ["FIXTURE_HANG_ON"] = hangOp,
        });
        if (scenario == "read-download")
        {
            fixture.Command("seed-bytes a/remote-hang.bin 262144 55");
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await SharedSshSession.ConnectAsync(
                "127.0.0.1",
                fixture.Port,
                "synthetic",
                "synthetic-only",
                (_, _) => Task.FromResult(true),
                ct,
                options: new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true });
            using var shell = await session.OpenShellAsync(80, 24, ct);
            using var sftp = await session.OpenFilesAsync(ct);

            var fastTimeoutPolicy = new TransferPolicy(
                MetadataTimeout: TimeSpan.FromMilliseconds(350),
                IdleTimeout: TimeSpan.FromMilliseconds(450),
                OverallTimeout: TimeSpan.FromSeconds(10))
            {
                WritePipelineDepth = 16,
                MetadataOnlyVerification = scenario != "read-verify",
            };
            var safe = new SafeTransfers(fastTimeoutPolicy);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);

            var sw = Stopwatch.StartNew();
            if (scenario == "read-download")
            {
                var remoteInput = await safe.CaptureRemoteMetadataAsync(directory, "remote-hang.bin", ct);
                string localDest = Path.Combine(tempDir, "downloaded.bin");
                var localTarget = safe.CaptureLocalMetadata(localDest);
                await Assert.ThrowsAsync<TimeoutException>(() => safe.DownloadAsync(
                    new DownloadPlan(directory, remoteInput, localTarget, ReplaceApproved: false),
                    new DelegateProgress(_ => { }),
                    ct));
                Assert.False(File.Exists(localDest));
            }
            else
            {
                string localSrc = Path.Combine(tempDir, "upload-hang.bin");
                int size = scenario == "write" ? 512 * 1024 : 128 * 1024;
                await File.WriteAllBytesAsync(localSrc, DeterministicBytes(size, seed: 77), ct);
                var localInput = safe.CaptureLocalMetadata(localSrc);
                var remoteTarget = await safe.CaptureRemoteMetadataAsync(directory, "upload-hang.bin", ct);
                await Assert.ThrowsAsync<TimeoutException>(() => safe.UploadAsync(
                    new UploadPlan(directory, remoteTarget, localInput, ReplaceApproved: false),
                    new DelegateProgress(_ => { }),
                    ct));
            }
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3.0), $"scenario '{scenario}' took {sw.Elapsed.TotalSeconds:F2}s (expected < 3.0s)");
            Assert.False(sftp.IsAvailable);
            Assert.True(session.IsConnected);

            // Verify the interactive SSH terminal on the very same SharedSshSession remains alive and echoes immediately.
            string marker = $"ALIVE-{scenario}";
            byte[] outgoing = Encoding.ASCII.GetBytes(marker + "\r\n");
            await shell.WriterStream.WriteAsync(outgoing, ct);
            await shell.WriterStream.FlushAsync(ct);

            var echoBuffer = new StringBuilder();
            byte[] readBuf = new byte[512];
            using var shellWait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            shellWait.CancelAfter(TimeSpan.FromSeconds(2));
            while (!echoBuffer.ToString().Contains(marker, StringComparison.Ordinal))
            {
                int n = await shell.ReaderStream.ReadAsync(readBuf, shellWait.Token);
                Assert.True(n > 0, "interactive SSH shell closed unexpectedly after SFTP channel timeout");
                echoBuffer.Append(Encoding.UTF8.GetString(readBuf, 0, n));
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task NoFstatBastionDownloadBoundsReadAheadWithoutFloodingPastEof()
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_POSIX"] = "1",
            ["FIXTURE_NO_FSTAT"] = "1",
        });
        const int fileSize = 1536 * 1024; // 48 chunks of 32 KiB
        string seededSha = fixture.Command($"seed-bytes a/bounded.bin {fileSize} 88").GetProperty("sha256").GetString()!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await SharedSshSession.ConnectAsync(
                "127.0.0.1",
                fixture.Port,
                "synthetic",
                "synthetic-only",
                (_, _) => Task.FromResult(true),
                ct,
                options: new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true });
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault);

            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);
            var remote = await safe.CaptureRemoteMetadataAsync(directory, "bounded.bin", ct);
            string dest = Path.Combine(tempDir, "bounded.bin");
            await safe.DownloadAsync(new DownloadPlan(directory, remote, safe.CaptureLocalMetadata(dest), ReplaceApproved: false), new DelegateProgress(_ => { }), ct);

            Assert.Equal(seededSha, ShaHexLower(await File.ReadAllBytesAsync(dest, ct)));
            var stats = fixture.Stats();
            int readPackets = stats.GetProperty("sftpReads").GetInt32();
            // 1.5 MiB at ~32 KiB/read needs ~48 data reads + 1..4 near-EOF reads; without PrimeKnownReadLength, NO_FSTAT would blast 100+ reads past EOF.
            Assert.InRange(readPackets, 45, 64);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task StudioDownloadReadsRemoteFileExactlyOnceEvenWhenReplacingLocalFile()
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
        const int fileSize = (1024 * 1024) + (512 * 1024) + 29;
        string seededSha = fixture.Command($"seed-bytes a/archive.bin {fileSize} 314").GetProperty("sha256").GetString()!;

        using var h = new StudioHarness();
        var w = await OpenWorkspaceAsync(h, fixture.Port);
        var a = w.FileRoots.First(n => n.Name == "a");
        a.IsExpanded = true;
        await Pump(() => a.Children.Any(c => c.Name == "archive.bin"));

        string localTarget = Path.Combine(h.Data, "archive.bin");
        await File.WriteAllTextAsync(localTarget, "previous-local-version");
        h.Interaction.ConfirmAnswer = true;
        h.Interaction.SaveFile = localTarget;

        w.SelectedNode = a.Children.First(c => c.Name == "archive.bin");
        w.DownloadCommand.Execute(null);

        await Pump(() => w.Transfers!.Visible.Count == 1 && !w.Transfers.Visible[0].IsActive, seconds: 30);
        var item = Assert.Single(w.Transfers!.Visible);
        Assert.True(item.IsDone, item.StateText);

        byte[] downloaded = await File.ReadAllBytesAsync(localTarget);
        Assert.Equal(fileSize, downloaded.Length);
        Assert.Equal(seededSha, ShaHexLower(downloaded));

        var stats = fixture.Stats();
        Assert.Equal(1, stats.GetProperty("sftpReadOpens").GetInt32());
        Assert.Equal(fileSize, stats.GetProperty("sftpReadBytes").GetInt64());
        Assert.Equal(0, stats.GetProperty("sftpWrites").GetInt32());

        foreach (var workspace in h.Model.Workspaces.ToList()) h.Model.Close(workspace);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    public async Task UserCancellationMidUploadAndDuringOverwriteCheckKeepsSftpChannelAliveWithoutLeakingHandles(string noFstat)
    {
        var env = new Dictionary<string, string>
        {
            ["FIXTURE_POSIX"] = "1",
            ["FIXTURE_WRITE_DELAY_MS"] = "8",
        };
        if (noFstat.Length > 0) env["FIXTURE_NO_FSTAT"] = noFstat;

        using var fixture = LoopbackFixture.Ssh(env);
        const int initialTargetSize = 256 * 1024;
        string originalSha = fixture.Command($"seed-bytes a/keep-alive.bin {initialTargetSize} 501").GetProperty("sha256").GetString()!;
        Assert.Equal(0b110_100_000, fixture.Command("chmod 640 a/keep-alive.bin").GetProperty("mode").GetInt32());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await SharedSshSession.ConnectAsync(
                "127.0.0.1",
                fixture.Port,
                "synthetic",
                "synthetic-only",
                (_, _) => Task.FromResult(true),
                ct,
                options: new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true });
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);

            // 1) User cancellation mid-upload while multiple pipelined SSH_FXP_WRITE chunks are in flight.
            string largeLocal = Path.Combine(tempDir, "mid-cancel.bin");
            await File.WriteAllBytesAsync(largeLocal, DeterministicBytes(2 * 1024 * 1024, seed: 601), ct);
            var largeInput = safe.CaptureLocalMetadata(largeLocal);
            var target1 = await safe.CaptureRemoteMetadataAsync(directory, "keep-alive.bin", ct);
            using var cancelMid = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => safe.UploadAsync(
                new UploadPlan(directory, target1, largeInput, ReplaceApproved: true),
                new DelegateProgress(p =>
                {
                    if (p.Phase == "传输中" && p.Bytes >= 128 * 1024)
                    {
                        cancelMid.Cancel();
                    }
                }),
                cancelMid.Token));

            Assert.True(sftp.IsAvailable, "SFTP channel should stay alive after mid-upload user cancellation");
            Assert.Equal(0, fixture.Stats().GetProperty("openWriters").GetInt32());
            Assert.True(fixture.Stats().GetProperty("sftpFileCloses").GetInt32() >= 1);
            var afterMidFiles = ServerFiles(fixture);
            Assert.Equal(originalSha, afterMidFiles["a/keep-alive.bin"]);
            Assert.DoesNotContain(afterMidFiles.Keys, k => k.Contains(".forterm-upload-", StringComparison.Ordinal));
            Assert.Equal(0b110_100_000, fixture.Command("mode a/keep-alive.bin").GetProperty("mode").GetInt32());

            // 2) User cancellation during "校验内容" on overwrite upload (exercises close/permission grace handling).
            byte[] nextPayload = DeterministicBytes(512 * 1024 + 13, seed: 602);
            string nextLocal = Path.Combine(tempDir, "check-cancel.bin");
            await File.WriteAllBytesAsync(nextLocal, nextPayload, ct);
            var nextInput = safe.CaptureLocalMetadata(nextLocal);
            var target2 = await safe.CaptureRemoteMetadataAsync(directory, "keep-alive.bin", ct);
            using var cancelCheck = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => safe.UploadAsync(
                new UploadPlan(directory, target2, nextInput, ReplaceApproved: true),
                new DelegateProgress(p =>
                {
                    if (p.Phase == "校验内容")
                    {
                        cancelCheck.Cancel();
                    }
                }),
                cancelCheck.Token));

            Assert.True(sftp.IsAvailable, "SFTP channel should stay alive after verification-phase user cancellation");
            Assert.Equal(0, fixture.Stats().GetProperty("openWriters").GetInt32());
            Assert.True(fixture.Stats().GetProperty("sftpFileCloses").GetInt32() >= 2);
            var afterCheckFiles = ServerFiles(fixture);
            Assert.Equal(originalSha, afterCheckFiles["a/keep-alive.bin"]);
            Assert.DoesNotContain(afterCheckFiles.Keys, k => k.Contains(".forterm-upload-", StringComparison.Ordinal));
            Assert.Equal(0b110_100_000, fixture.Command("mode a/keep-alive.bin").GetProperty("mode").GetInt32());

            // 3) Reusing the exact same SftpLease immediately afterwards succeeds cleanly.
            var target3 = await safe.CaptureRemoteMetadataAsync(directory, "keep-alive.bin", ct);
            string committedHash = await safe.UploadWithHashAsync(
                new UploadPlan(directory, target3, nextInput, ReplaceApproved: true),
                new DelegateProgress(_ => { }),
                ct);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(nextPayload)), committedHash);
            Assert.Equal(ShaHexLower(nextPayload), ServerFiles(fixture)["a/keep-alive.bin"]);
            Assert.Equal(0b110_100_000, fixture.Command("mode a/keep-alive.bin").GetProperty("mode").GetInt32());
            Assert.Equal(0, fixture.Stats().GetProperty("openWriters").GetInt32());
            Assert.Equal(0, fixture.Stats().GetProperty("sftpReads").GetInt32());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    public async Task ZeroByteEmptyFileUploadOverwriteAndDownloadWorkUnderStudioDefault(string noFstat)
    {
        var env = new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" };
        if (noFstat.Length > 0) env["FIXTURE_NO_FSTAT"] = noFstat;

        using var fixture = LoopbackFixture.Ssh(env);
        fixture.Command("seed-bytes a/replace-with-empty.bin 4096 701");
        Assert.Equal(0b110_100_000, fixture.Command("chmod 640 a/replace-with-empty.bin").GetProperty("mode").GetInt32());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await SharedSshSession.ConnectAsync(
                "127.0.0.1",
                fixture.Port,
                "synthetic",
                "synthetic-only",
                (_, _) => Task.FromResult(true),
                ct,
                options: new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true });
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);

            string emptyUpperSha = Convert.ToHexString(SHA256.HashData([]));
            string emptyLowerSha = emptyUpperSha.ToLowerInvariant();
            string localEmpty = Path.Combine(tempDir, "empty.bin");
            await File.WriteAllBytesAsync(localEmpty, [], ct);

            // 1) New 0-byte upload.
            var inputEmpty = safe.CaptureLocalMetadata(localEmpty);
            Assert.Equal(0L, inputEmpty.Stamp!.Length);
            var newTarget = await safe.CaptureRemoteMetadataAsync(directory, "empty.bin", ct);
            string newHash = await safe.UploadWithHashAsync(new UploadPlan(directory, newTarget, inputEmpty, ReplaceApproved: false), new DelegateProgress(_ => { }), ct);
            Assert.Equal(emptyUpperSha, newHash);

            // 2) Overwrite existing 4 KiB file (mode 0640) with 0-byte empty file.
            var existingTarget = await safe.CaptureRemoteMetadataAsync(directory, "replace-with-empty.bin", ct);
            string overwriteHash = await safe.UploadWithHashAsync(new UploadPlan(directory, existingTarget, inputEmpty, ReplaceApproved: true), new DelegateProgress(_ => { }), ct);
            Assert.Equal(emptyUpperSha, overwriteHash);

            var files = ServerFiles(fixture);
            Assert.Equal(emptyLowerSha, files["a/empty.bin"]);
            Assert.Equal(emptyLowerSha, files["a/replace-with-empty.bin"]);
            Assert.Equal(0b110_100_000, fixture.Command("mode a/replace-with-empty.bin").GetProperty("mode").GetInt32());
            Assert.Equal(0, fixture.Stats().GetProperty("sftpReads").GetInt32());

            // 3) Download 0-byte file both as a new local file and overwriting a non-empty local file.
            var remoteEmpty = await safe.CaptureRemoteMetadataAsync(directory, "empty.bin", ct);
            Assert.Equal(0L, remoteEmpty.Stamp!.Length);

            string downloadedNew = Path.Combine(tempDir, "downloaded-empty.bin");
            await safe.DownloadAsync(new DownloadPlan(directory, remoteEmpty, safe.CaptureLocalMetadata(downloadedNew), ReplaceApproved: false), new DelegateProgress(_ => { }), ct);
            Assert.Empty(await File.ReadAllBytesAsync(downloadedNew, ct));

            string downloadedOverwrite = Path.Combine(tempDir, "overwrite-local.bin");
            await File.WriteAllTextAsync(downloadedOverwrite, "non-empty-before", ct);
            await safe.DownloadAsync(new DownloadPlan(directory, remoteEmpty, safe.CaptureLocalMetadata(downloadedOverwrite), ReplaceApproved: true), new DelegateProgress(_ => { }), ct);
            Assert.Empty(await File.ReadAllBytesAsync(downloadedOverwrite, ct));
            Assert.DoesNotContain(Directory.GetFiles(tempDir), p => Path.GetFileName(p).StartsWith(".forterm-download-", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static Task<SharedSshSession> ConnectAsync(LoopbackFixture fixture, CancellationToken ct, SessionConnectOptions? options = null) =>
        SharedSshSession.ConnectAsync("127.0.0.1", fixture.Port, "synthetic", "synthetic-only", (_, _) => Task.FromResult(true), ct,
            options: options ?? new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true });

    static async Task<string> EchoAsync(SshPtyConnection shell, string marker, CancellationToken ct)
    {
        await shell.WriterStream.WriteAsync(Encoding.ASCII.GetBytes(marker + "\r\n"), ct);
        await shell.WriterStream.FlushAsync(ct);
        var seen = new StringBuilder();
        byte[] block = new byte[512];
        while (!seen.ToString().Contains(marker, StringComparison.Ordinal))
        {
            int n = await shell.ReaderStream.ReadAsync(block, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(3), ct);
            Assert.True(n > 0, "the terminal has ended");
            seen.Append(Encoding.UTF8.GetString(block, 0, n));
        }
        return seen.ToString();
    }

    static async Task WaitForAsync(Func<bool> until, string what, int seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!until())
        {
            Assert.True(DateTime.UtcNow < end, "did not happen: " + what);
            await Task.Delay(15);
        }
    }

    /// <summary>One sender: the pieces reach the server from the first to the last, however many are under way.</summary>
    [Theory]
    [InlineData(0, 128)]   // the answers come one by one, as fast as the server can
    [InlineData(40, 128)]  // late and side by side: as much under way as is allowed
    [InlineData(40, 8)]    // a smaller depth is kept to
    public async Task PiecesReachTheServerInOrderWithMuchUnderWay(int delay, int depth)
    {
        var env = new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1", ["FIXTURE_WINDOW"] = "16777216" };
        if (delay > 0) env["FIXTURE_WRITE_DELAY_MS"] = delay.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var fixture = LoopbackFixture.Ssh(env);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await ConnectAsync(fixture, ct);
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault with { WritePipelineDepth = depth });
            byte[] payload = DeterministicBytes((6 * 1024 * 1024) + 31, seed: 3501);
            string local = Path.Combine(tempDir, "ordered.bin");
            await File.WriteAllBytesAsync(local, payload, ct);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);
            string hash = await safe.UploadWithHashAsync(
                new UploadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, "ordered.bin", ct), safe.CaptureLocalMetadata(local), ReplaceApproved: false),
                new DelegateProgress(_ => { }),
                ct);

            Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), hash);
            Assert.Equal(ShaHexLower(payload), ServerFiles(fixture)["a/ordered.bin"]);
            var stats = fixture.Stats();
            Assert.Equal(0, stats.GetProperty("sftpOutOfOrderWrites").GetInt32());
            Assert.Equal(payload.LongLength, stats.GetProperty("sftpWriteBytes").GetInt64());
            Assert.Equal(0, stats.GetProperty("sftpReads").GetInt32());
            // A new file's attributes are asked of its handle three times: when it is opened (by the library and by
            // SafeTransfers) and once after the content.
            Assert.Equal(3, stats.GetProperty("handleAsks").GetInt32());
            if (delay > 0)
            {
                int most = stats.GetProperty("maxInFlightWrites").GetInt32();
                int allowed = Math.Min(depth, 129); // 4 MiB in pieces of a little less than 32 KiB
                Assert.InRange(most, depth == 8 ? 4 : 33, allowed);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>A window far smaller than what may be under way is used up again and again, in the middle of messages too.
    /// Other questions on the same channel go between the pieces, never into one.</summary>
    [Theory]
    [InlineData(131072)]
    [InlineData(100003)]
    [InlineData(32768)]
    public async Task ANarrowWindowNeitherMixesMessagesNorHoldsUpTheProgram(int window)
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_POSIX"] = "1",
            ["FIXTURE_SFTP_WINDOW"] = window.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["FIXTURE_WRITE_PACE_MS"] = "4",
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await ConnectAsync(fixture, ct);
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault);
            byte[] payload = DeterministicBytes((5 * 1024 * 1024) + 77, seed: 3502);
            string local = Path.Combine(tempDir, "narrow.bin");
            await File.WriteAllBytesAsync(local, payload, ct);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);
            var plan = new UploadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, "narrow.bin", ct), safe.CaptureLocalMetadata(local), ReplaceApproved: false);
            var upload = safe.UploadWithHashAsync(plan, new DelegateProgress(_ => { }), ct);
            int asked = 0;
            while (!upload.IsCompleted)
            {
                Assert.True((await sftp.Client.LStatRawAsync("/a", ct)).IsDirectory);
                asked++;
                await Task.Delay(10, ct);
            }

            Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), await upload);
            Assert.Equal(ShaHexLower(payload), ServerFiles(fixture)["a/narrow.bin"]);
            Assert.True(asked > 3, $"asked {asked} times meanwhile");
            var stats = fixture.Stats();
            Assert.Equal(0, stats.GetProperty("sftpOutOfOrderWrites").GetInt32());
            Assert.Equal(0, stats.GetProperty("sftpReads").GetInt32());
            // The window was used up: that much was waiting at the server, and never more.
            int backlog = stats.GetProperty("sftpMaxBacklog").GetInt32();
            Assert.True(backlog >= window / 2 && backlog <= window, $"{backlog} of {window} were waiting");
            Assert.True(sftp.IsAvailable);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>The server takes nothing for a while. No thread of the pool is spent on waiting for it, and the user can stop:
    /// at once, and with the channel intact when the server goes on soon; when it does not, the channel ends and the terminal
    /// of the same connection stays.</summary>
    [Theory]
    [InlineData(131072, true)]
    [InlineData(100003, true)]
    [InlineData(131072, false)]
    [InlineData(100003, false)]
    public async Task StoppingWhileTheWindowIsUsedUp(int window, bool goesOn)
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_POSIX"] = "1",
            ["FIXTURE_SFTP_WINDOW"] = window.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await ConnectAsync(fixture, ct);
            using var shell = await session.OpenShellAsync(80, 24, ct);
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault);
            string local = Path.Combine(tempDir, "stalled.bin");
            await File.WriteAllBytesAsync(local, DeterministicBytes(6 * 1024 * 1024, seed: 3503), ct);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);
            var plan = new UploadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, "stalled.bin", ct), safe.CaptureLocalMetadata(local), ReplaceApproved: false);

            fixture.Command("stall-sftp");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var upload = safe.UploadWithHashAsync(plan, new DelegateProgress(_ => { }), stop.Token);
            // All of the window but what is being dealt with (one message of 32 KiB, and what was read along with it).
            await WaitForAsync(() => fixture.Stats().GetProperty("sftpMaxBacklog").GetInt32() >= window - 66 * 1024, "the window is used up");
            await Task.Delay(300, ct);
            Assert.False(upload.IsCompleted);

            var slowest = TimeSpan.Zero;
            for (int i = 0; i < 40; i++)
            {
                var asked = Stopwatch.StartNew();
                await Task.Run(static () => { }, ct);
                if (asked.Elapsed > slowest) slowest = asked.Elapsed;
                await Task.Delay(5, ct);
            }
            Assert.True(slowest < TimeSpan.FromMilliseconds(300), $"the thread pool answered after {slowest.TotalMilliseconds:F0} ms");
            await EchoAsync(shell, "WHILE-STALLED", ct);

            var clock = Stopwatch.StartNew();
            stop.Cancel();
            if (goesOn)
            {
                await Task.Delay(150, ct);
                fixture.Command("resume-sftp");
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload);
            clock.Stop();

            if (goesOn)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"stopping took {clock.Elapsed.TotalSeconds:F2} s");
                Assert.True(sftp.IsAvailable);
                Assert.Equal(0, fixture.Stats().GetProperty("openWriters").GetInt32());
                Assert.DoesNotContain(ServerFiles(fixture).Keys, k => k.Contains("stalled", StringComparison.Ordinal) || k.Contains(".forterm-upload-", StringComparison.Ordinal));
                // Nothing of the messages was left half way: the same channel goes on.
                byte[] next = DeterministicBytes((1024 * 1024) + 5, seed: 3504);
                await File.WriteAllBytesAsync(local, next, ct);
                await safe.UploadAsync(new UploadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, "next.bin", ct), safe.CaptureLocalMetadata(local), ReplaceApproved: false), new DelegateProgress(_ => { }), ct);
                Assert.Equal(ShaHexLower(next), ServerFiles(fixture)["a/next.bin"]);
            }
            else
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"stopping took {clock.Elapsed.TotalSeconds:F2} s");
                Assert.False(sftp.IsAvailable);
                Assert.True(sftp.Closed.IsCancellationRequested);
            }
            Assert.True(session.IsConnected);
            await EchoAsync(shell, "AFTERWARDS", ct);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>A slow server has 4 MiB waiting, which takes it longer than the keepalive's 8 seconds and than closing a file
    /// usually may: neither ends a channel on which answers keep coming.</summary>
    [Fact]
    public async Task ASlowServerWithAFullPipelineKeepsItsChannel()
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string>
        {
            ["FIXTURE_POSIX"] = "1",
            ["FIXTURE_WINDOW"] = "16777216",
            ["FIXTURE_WRITE_PACE_MS"] = "75",
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        try
        {
            using var session = await ConnectAsync(fixture, ct, new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true, KeepAliveSeconds = 5 });
            using var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(TransferPolicy.StudioDefault);
            byte[] payload = DeterministicBytes(6 * 1024 * 1024, seed: 3505);
            string local = Path.Combine(tempDir, "slow.bin");
            await File.WriteAllBytesAsync(local, payload, ct);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);
            var clock = Stopwatch.StartNew();
            await safe.UploadAsync(new UploadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, "slow.bin", ct), safe.CaptureLocalMetadata(local), ReplaceApproved: false), new DelegateProgress(_ => { }), ct);
            Assert.True(clock.Elapsed > TimeSpan.FromSeconds(13), $"the server was not slow enough for this test: {clock.Elapsed.TotalSeconds:F1} s");
            Assert.True(sftp.IsAvailable, sftp.CloseReason);
            Assert.Equal(ShaHexLower(payload), ServerFiles(fixture)["a/slow.bin"]);

            // Stopped with everything under way: the server needs about five seconds for that before it comes to the close.
            fixture.Command("pace 40");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            clock.Restart();
            TimeSpan stopped = default;
            var target = await safe.CaptureRemoteMetadataAsync(directory, "stopped.bin", ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => safe.UploadAsync(
                new UploadPlan(directory, target, safe.CaptureLocalMetadata(local), ReplaceApproved: false),
                new DelegateProgress(p => { if (p.Phase == "传输中" && p.Bytes >= 512 * 1024 && !stop.IsCancellationRequested) { stopped = clock.Elapsed; stop.Cancel(); } }),
                stop.Token));
            var drained = clock.Elapsed - stopped;
            Assert.True(drained > TimeSpan.FromSeconds(3.2), $"not enough was under way for this test: {drained.TotalSeconds:F1} s");
            Assert.True(sftp.IsAvailable, sftp.CloseReason);
            var stats = fixture.Stats();
            Assert.Equal(0, stats.GetProperty("openWriters").GetInt32());
            Assert.Equal(0, stats.GetProperty("sftpOutOfOrderWrites").GetInt32());
            Assert.DoesNotContain(ServerFiles(fixture).Keys, k => k.Contains(".forterm-upload-", StringComparison.Ordinal) || k == "a/stopped.bin");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static Socket SocketOf(SharedSshSession session)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var client = typeof(SharedSshSession).GetField("client", any)!.GetValue(session)!;
        var transport = typeof(BaseClient).GetProperty("Session", any)!.GetValue(client)!;
        return (Socket)transport.GetType().GetField("_socket", any)!.GetValue(transport)!;
    }

    /// <summary>The socket's buffers do not hold the connection to 134 KiB any more (2 × the largest SSH packet).</summary>
    [Fact]
    public async Task TheSocketTakesMoreThanTwoPackets()
    {
        using var fixture = LoopbackFixture.Ssh();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var plain = new Socket(SocketType.Stream, ProtocolType.Tcp);
        using var session = await ConnectAsync(fixture, cts.Token);
        var socket = SocketOf(session);
        Assert.True(socket.NoDelay);
        // Linux gives at most what net.core.wmem_max allows; macOS and Windows all of it.
        int least = OperatingSystem.IsLinux() ? 137_073 : 4 * 1024 * 1024;
        Assert.True(socket.SendBufferSize >= least, $"SendBufferSize {socket.SendBufferSize}");
        // On Windows it is left to the system, which then tunes the receive window itself.
        if (OperatingSystem.IsWindows()) Assert.Equal(plain.ReceiveBufferSize, socket.ReceiveBufferSize);
        else Assert.True(socket.ReceiveBufferSize >= least, $"ReceiveBufferSize {socket.ReceiveBufferSize}");
    }

    /// <summary>The program at the other end of the connection stands still, and the socket is full: the sender is inside the
    /// system's own send, which no token ends. The transfer is given up all the same.</summary>
    [Fact]
    public async Task AConnectionThatTakesNothingIsGivenUp()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("没有 SIGSTOP");
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1", ["FIXTURE_WINDOW"] = "67108864" });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = cts.Token;
        string tempDir = Paths.TempDirectory();
        bool held = false;
        try
        {
            var session = await ConnectAsync(fixture, ct, new SessionConnectOptions { SubsystemEndsWaits = true, PathStampWhenHandleFails = true, KeepAliveEnabled = false });
            var sftp = await session.OpenFilesAsync(ct);
            var safe = new SafeTransfers(new TransferPolicy(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)) { WritePipelineDepth = 128, MetadataOnlyVerification = true });
            string local = Path.Combine(tempDir, "held.bin");
            await File.WriteAllBytesAsync(local, DeterministicBytes(8 * 1024 * 1024, seed: 3506), ct);
            var directory = await safe.CaptureDirectoryAsync(sftp, "/a", ct);
            var plan = new UploadPlan(directory, await safe.CaptureRemoteMetadataAsync(directory, "held.bin", ct), safe.CaptureLocalMetadata(local), ReplaceApproved: false);
            SocketOf(session).SendBufferSize = 64 * 1024;
            var clock = new Stopwatch();
            await Assert.ThrowsAsync<TimeoutException>(() => safe.UploadAsync(plan, new DelegateProgress(p =>
            {
                if (p.Bytes < 256 * 1024 || clock.IsRunning) return;
                clock.Start();
                fixture.Hold(true);
                held = true;
            }), ct));
            Assert.True(held);
            Assert.InRange(clock.Elapsed.TotalSeconds, 0.9, 6);
            Assert.False(sftp.IsAvailable);
            Assert.True(sftp.Closed.IsCancellationRequested);
            fixture.Hold(false);
            held = false;
            sftp.Dispose();
            session.Dispose();
        }
        finally
        {
            if (held) fixture.Hold(false);
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
