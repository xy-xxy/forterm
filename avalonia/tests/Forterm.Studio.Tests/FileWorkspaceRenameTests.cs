using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Forterm.Studio.Library;
using Forterm.Studio.ViewModels;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>"重命名" and "新建文件" read no file content (alpha.37): neither of what is renamed (until alpha.36 it was
/// downloaded twice) nor of what already has the name. What they check instead is each node's type and size, unfollowed.
/// Against owned loopback fixtures that count what is read.</summary>
public sealed class FileWorkspaceRenameTests
{
    const int Large = 5 * 1024 * 1024;

    static async Task Pump(Func<bool> until, int seconds = 15)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!until() && DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
    }

    static LoopbackFixture Ssh(params (string Key, string Value)[] more)
    {
        // Listings that show links themselves, as OpenSSH's.
        var env = new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1", ["FIXTURE_LSTAT_LIST"] = "1" };
        foreach (var (key, value) in more) env[key] = value;
        return LoopbackFixture.Ssh(env);
    }

    static async Task<WorkspaceViewModel> Open(StudioHarness h, LoopbackFixture fixture, string protocol = "ssh")
    {
        var p = new StudioProfile { Name = "改名", Protocol = protocol, Host = "127.0.0.1", Port = fixture.Port, User = "synthetic", HasPassword = true, DisablePwdFollow = true, DisableListMonitor = true };
        await h.Credentials.SavePasswordAsync(p.Id, "synthetic-only", CancellationToken.None);
        h.Store.Upsert(p);
        var w = await h.Model.OpenProfileAsync(p);
        Assert.True(w.IsConnected, w.Status);
        Assert.True(w.HasFiles, w.FileMessage);
        return w;
    }

    static async Task<FileNodeViewModel> Row(WorkspaceViewModel w, string path)
    {
        IEnumerable<FileNodeViewModel> level = w.FileRoots;
        FileNodeViewModel? node = null;
        foreach (string part in path.Split('/'))
        {
            var here = level;
            await Pump(() => here.Any(n => n.Name == part));
            node = here.FirstOrDefault(n => n.Name == part);
            Assert.True(node != null, $"no row {part} of {path}: {w.FileNotice}");
            if (node.IsDirectory && !node.IsLink) await node.EnsureLoadedAsync();
            level = node.Children;
        }
        return node!;
    }

    /// <summary>Queues an action through its command and waits for what became of it.</summary>
    static async Task<TransferItemViewModel> Do(WorkspaceViewModel w, System.Windows.Input.ICommand command)
    {
        var known = w.Transfers!.Visible.ToHashSet();
        command.Execute(null);
        await Pump(() => w.Transfers.Visible.Any(i => !known.Contains(i) && !i.IsActive), 30);
        return Assert.Single(w.Transfers.Visible, i => !known.Contains(i));
    }

    static async Task<TransferItemViewModel> Rename(StudioHarness h, WorkspaceViewModel w, string path, string name)
    {
        w.SelectedNode = await Row(w, path);
        h.Interaction.PromptAnswer = name;
        return await Do(w, w.RenameCommand);
    }

    static async Task<TransferItemViewModel> NewFile(StudioHarness h, WorkspaceViewModel w, string directory, string name)
    {
        w.SelectedNode = await Row(w, directory);
        h.Interaction.PromptAnswer = name;
        return await Do(w, w.NewFileCommand);
    }

    static (string Kind, string Target) Kind(LoopbackFixture fixture, string path)
    {
        var said = fixture.Command("kind " + path);
        return (said.GetProperty("kind").GetString()!, said.GetProperty("target").GetString()!);
    }

    static string Hash(LoopbackFixture fixture, string path)
    {
        var files = fixture.Command("files");
        return (files.TryGetProperty(path, out var v) ? v : files.GetProperty(path.Replace('/', '\\'))).GetString()!;
    }

    static void NothingRead(LoopbackFixture fixture)
    {
        var stats = fixture.Stats();
        Assert.Equal((0, 0L, 0), (stats.GetProperty("sftpReads").GetInt32(), stats.GetProperty("sftpReadBytes").GetInt64(), stats.GetProperty("sftpReadOpens").GetInt32()));
    }

    static int Renames(LoopbackFixture fixture) => fixture.Stats().GetProperty("renames").GetInt32();

    [AvaloniaFact]
    public async Task ALargeFileIsRenamedWithoutReadingIt()
    {
        using var fixture = Ssh();
        string sha = fixture.Command($"seed-bytes a/large.bin {Large} 7").GetProperty("sha256").GetString()!;
        using var h = new StudioHarness();
        var w = await Open(h, fixture);
        var done = await Rename(h, w, "a/large.bin", "改名 后.bin");
        Assert.True(done.IsDone, done.StateText);
        Assert.Contains("执行前会核对类型和大小", w.FileNotice);
        await Row(w, "a/改名 后.bin"); // the list follows
        Assert.Equal(sha, Hash(fixture, "a/改名 后.bin"));
        Assert.Equal("none", Kind(fixture, "a/large.bin").Kind);
        Assert.Equal(1, Renames(fixture));
        NothingRead(fixture);
    }

    /// <summary>A directory with what is in it, and links: to a directory, to a file and to nothing. Only the link itself
    /// gets the new name; where it points stays as it was.</summary>
    [AvaloniaFact]
    public async Task DirectoriesAndLinksAreRenamedThemselves()
    {
        using var fixture = Ssh();
        fixture.Command("seed-bytes a/dir/inside.bin 70000 3");
        fixture.Command("symlink dir a/to-dir");
        fixture.Command("symlink dir/inside.bin a/to-file");
        fixture.Command("symlink gone a/to-nothing");
        using var h = new StudioHarness();
        var w = await Open(h, fixture);
        foreach (var (name, target) in new[] { ("to-dir", "dir"), ("to-file", "dir/inside.bin"), ("to-nothing", "gone") })
        {
            Assert.True((await Row(w, "a/" + name)).IsLink);
            var link = await Rename(h, w, "a/" + name, name + "-2");
            Assert.True(link.IsDone, name + ": " + link.StateText);
            Assert.Equal(("link", target), Kind(fixture, $"a/{name}-2"));
            Assert.Equal("none", Kind(fixture, "a/" + name).Kind);
        }
        Assert.Equal("dir", Kind(fixture, "a/dir").Kind);
        var folder = await Rename(h, w, "a/dir", "目录");
        Assert.True(folder.IsDone, folder.StateText);
        Assert.Equal("file", Kind(fixture, "a/目录/inside.bin").Kind);
        Assert.Equal(4, Renames(fixture));
        NothingRead(fixture);
    }

    /// <summary>What already has the name stays, is not read, and no rename is asked for: the fixture, as some servers, would
    /// put the file in the place of a link that points to nothing.</summary>
    [AvaloniaFact]
    public async Task ATakenNameIsRefusedWithoutReadingWhatHasIt()
    {
        using var fixture = Ssh();
        string source = fixture.Command("seed-bytes a/source.bin 100000 1").GetProperty("sha256").GetString()!;
        string large = fixture.Command($"seed-bytes a/large.bin {Large} 2").GetProperty("sha256").GetString()!;
        fixture.Command("mkdir a/folder");
        fixture.Command("symlink gone a/to-nothing");
        fixture.Command("symlink folder a/to-folder");
        using var h = new StudioHarness();
        var w = await Open(h, fixture);
        foreach (string taken in new[] { "large.bin", "folder", "to-nothing", "to-folder" })
        {
            var before = Kind(fixture, "a/" + taken);
            var renamed = await Rename(h, w, "a/source.bin", taken);
            Assert.True(renamed.IsFailed && renamed.StateText.Contains("已存在"), taken + ": " + renamed.StateText);
            var created = await NewFile(h, w, "a", taken);
            Assert.True(created.IsFailed && created.StateText.Contains("已存在"), taken + ": " + created.StateText);
            Assert.Equal(before, Kind(fixture, "a/" + taken));
        }
        Assert.Equal((source, large), (Hash(fixture, "a/source.bin"), Hash(fixture, "a/large.bin")));
        var stats = fixture.Stats();
        Assert.Equal((0, 0), (stats.GetProperty("renames").GetInt32(), stats.GetProperty("sftpWrites").GetInt32()));
        NothingRead(fixture);

        // A free name: an empty file, still without reading anything, and nothing temporary stays.
        var free = await NewFile(h, w, "a", "空 文件.txt");
        Assert.True(free.IsDone, free.StateText);
        var row = await Row(w, "a/空 文件.txt");
        Assert.True(row.IsRegular && row.Size == 0);
        Assert.DoesNotContain(fixture.Command("files").EnumerateObject(), f => f.Name.Contains(".forterm-", StringComparison.Ordinal));
        NothingRead(fixture);
    }

    /// <summary>The queue is held up by an upload; what is to be renamed changes meanwhile.</summary>
    [AvaloniaFact]
    public async Task WhatChangedWhileItWaitedIsLeftAlone()
    {
        using var fixture = Ssh();
        foreach (string name in new[] { "grows.log", "becomes-link", "goes", "stays.txt" }) fixture.Command($"seed-bytes a/{name} 2000 5");
        using var h = new StudioHarness();
        var w = await Open(h, fixture);
        await Row(w, "a/stays.txt");
        string local = Path.Combine(h.Data, "first.bin");
        File.WriteAllBytes(local, new byte[300_000]);
        h.Interaction.OpenFiles = [local];
        w.SelectedNode = await Row(w, "a");
        fixture.Command("stall-sftp");
        w.UploadFilesCommand.Execute(null);
        await Pump(() => w.Transfers!.Visible.Count == 1);
        foreach (string name in new[] { "grows.log", "becomes-link", "goes", "stays.txt" })
        {
            w.SelectedNode = await Row(w, "a/" + name);
            h.Interaction.PromptAnswer = "new-" + name;
            int queued = w.Transfers!.Visible.Count;
            w.RenameCommand.Execute(null);
            await Pump(() => w.Transfers.Visible.Count > queued);
        }
        Assert.All(w.Transfers!.Visible, i => Assert.True(i.IsActive));
        fixture.Command("seed-bytes a/grows.log 2001 5");
        fixture.Command("remove a/becomes-link");
        fixture.Command("symlink stays.txt a/becomes-link");
        fixture.Command("remove a/goes");
        fixture.Command("resume-sftp");
        await Pump(() => w.Transfers.Visible.All(i => !i.IsActive), 30);
        TransferItemViewModel Item(string name) => w.Transfers.Visible.Single(i => i.Name.StartsWith(name + " →", StringComparison.Ordinal));
        foreach (string name in new[] { "grows.log", "becomes-link" })
        {
            Assert.True(Item(name).IsFailed && Item(name).StateText.Contains("已变化"), Item(name).StateText);
            Assert.Equal("none", Kind(fixture, "a/new-" + name).Kind);
        }
        Assert.True(Item("goes").IsFailed && Item("goes").StateText.Contains("不存在"), Item("goes").StateText);
        Assert.Equal(("link", "stays.txt"), Kind(fixture, "a/becomes-link"));
        Assert.True(Item("stays.txt").IsDone, Item("stays.txt").StateText); // one that failed does not hold up the others
        Assert.Equal("file", Kind(fixture, "a/new-stays.txt").Kind);
        NothingRead(fixture);
    }

    /// <summary>No answer to the rename: it may have happened. That is said, and the file channel is not used again.</summary>
    [AvaloniaFact]
    public async Task ARenameWithoutAnAnswerIsNotSaidToHaveFailed()
    {
        using var fixture = Ssh(("FIXTURE_RENAME_HANGUP", "1"));
        fixture.Command("seed-bytes a/one.bin 2000 5");
        using var h = new StudioHarness();
        var w = await Open(h, fixture);
        var item = await Rename(h, w, "a/one.bin", "two.bin");
        Assert.True(item.IsFailed && item.StateText.Contains("未确认") && item.StateText.Contains("请核对两个路径"), item.StateText);
        await Pump(() => w.FileNotice.Contains("文件通道已停止"), 20);
        Assert.Contains("文件通道已停止", w.FileNotice);
        Assert.True(w.IsConnected, w.Status); // the terminal goes on
        Assert.Equal(1, Renames(fixture)); // and nothing was tried again
    }

    static List<string> FtpCommands(LoopbackFixture fixture) => fixture.Stats().GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("command").GetString()!).ToList();

    [AvaloniaFact]
    public async Task FtpRenamesWithoutReadingAndRefusesLinks()
    {
        using var fixture = LoopbackFixture.Ftp();
        fixture.Command("large"); // a/large.bin, 17 MiB
        using var h = new StudioHarness();
        var w = await Open(h, fixture, "ftp");
        string large = Hash(fixture, "a/large.bin"), edit = Hash(fixture, "edit.txt");
        // Taken names, for a rename and for a new file: a large file, a directory and a link.
        foreach (var (path, taken) in new[] { ("edit.txt", "b"), ("edit.txt", "link.txt"), ("b", "a") })
        {
            var refused = await Rename(h, w, path, taken);
            Assert.True(refused.IsFailed && refused.StateText.Contains("已存在"), taken + ": " + refused.StateText);
        }
        var created = await NewFile(h, w, "a", "large.bin");
        Assert.True(created.IsFailed && created.StateText.Contains("已存在"), created.StateText);
        Assert.DoesNotContain(FtpCommands(fixture), c => c is "RETR" or "STOR" or "RNFR" or "RNTO" or "DELE");

        var file = await Rename(h, w, "a/large.bin", "renamed.bin");
        Assert.True(file.IsDone, file.StateText);
        var folder = await Rename(h, w, "a", "目录");
        Assert.True(folder.IsDone, folder.StateText);
        Assert.Equal((large, edit), (Hash(fixture, "目录/renamed.bin"), Hash(fixture, "edit.txt")));
        // What has the new name inside the same directory is not read either.
        var again = await NewFile(h, w, "目录", "renamed.bin");
        Assert.True(again.IsFailed && again.StateText.Contains("已存在"), again.StateText);

        // Links: said at once, nothing is queued.
        foreach (string link in new[] { "link.txt", "link-dir" })
        {
            w.SelectedNode = await Row(w, link);
            Assert.True(w.SelectedNode.IsLink);
            w.DismissFileNoticeCommand.Execute(null);
            h.Interaction.PromptAnswer = "other";
            int queued = w.Transfers!.Visible.Count;
            w.RenameCommand.Execute(null);
            await Pump(() => w.FileNotice.Length > 0, 5);
            Assert.Contains("FTP 不重命名链接", w.FileNotice);
            Assert.Equal(queued, w.Transfers.Visible.Count);
        }
        var commands = FtpCommands(fixture);
        Assert.DoesNotContain("RETR", commands);
        Assert.Equal((2, 2), (commands.Count(c => c == "RNFR"), commands.Count(c => c == "RNTO")));

        var free = await NewFile(h, w, "b", "empty.txt");
        Assert.True(free.IsDone, free.StateText);
        Assert.Equal(0, (await Row(w, "b/empty.txt")).Size);
    }

    /// <summary>The server renames and its answer never comes: not known, said so, and the connection is not used again.</summary>
    [AvaloniaFact]
    public async Task AnFtpRenameWithoutAnAnswerIsNotSaidToHaveFailed()
    {
        using var fixture = LoopbackFixture.Ftp();
        using var h = new StudioHarness();
        var w = await Open(h, fixture, "ftp");
        fixture.Command("drop-reply RNTO");
        var item = await Rename(h, w, "edit.txt", "renamed.txt");
        Assert.True(item.IsFailed && item.StateText.Contains("未确认"), item.StateText);
        var files = fixture.Command("files");
        Assert.True(files.TryGetProperty("renamed.txt", out _));
        await Pump(() => w.FileNotice.Contains("停止") || !w.IsConnected, 10);
        var commands = FtpCommands(fixture);
        Assert.Equal(1, commands.Count(c => c == "RNTO"));
        w.SelectedNode = null;
        Assert.DoesNotContain("RETR", commands);
    }
}
