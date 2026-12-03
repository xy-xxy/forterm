using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views.Dialogs;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>Studio 0.4.0-alpha.17: "上传文件夹" asks how (compressed by default) and what becomes of the archive.</summary>
public sealed class Alpha17Tests
{
    static readonly Dictionary<string, string> Unpacks = new() { ["FIXTURE_POSIX"] = "1", ["FIXTURE_RUN_UNPACK"] = "1" };

    static void Settle(Window window) { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }

    static async Task Pump(Func<bool> until, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (!until() && DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); await Task.Delay(40); }
        Dispatcher.UIThread.RunJobs();
    }

    static async Task<WorkspaceViewModel> Open(StudioHarness h, int port)
    {
        var p = new StudioProfile { Name = "文件", Protocol = "ssh", Host = "127.0.0.1", Port = port, User = "synthetic", HasPassword = true };
        await h.Credentials.SavePasswordAsync(p.Id, "synthetic-only", CancellationToken.None);
        h.Store.Upsert(p);
        var w = await h.Model.OpenProfileAsync(p);
        Assert.True(w.IsConnected, w.Status);
        Assert.True(w.HasFiles, w.FileMessage);
        return w;
    }

    static async Task<List<TransferItemViewModel>> Drain(WorkspaceViewModel w, int atLeast)
    {
        await Pump(() => w.Transfers!.Visible.Count >= atLeast && w.Transfers.Visible.All(i => !i.IsActive), TimeSpan.FromSeconds(30));
        return w.Transfers!.Visible.ToList();
    }

    /// <summary>A local folder of three files in two subdirectories, and a link that is not followed.</summary>
    static string Tree(StudioHarness h)
    {
        string tree = Path.Combine(h.Data, "工程");
        Directory.CreateDirectory(Path.Combine(tree, "sub", "deep"));
        File.WriteAllText(Path.Combine(tree, "x.txt"), "x");
        File.WriteAllText(Path.Combine(tree, "sub", "y.txt"), "yy");
        File.WriteAllText(Path.Combine(tree, "sub", "deep", "z.txt"), new string('z', 300_000));
        try { File.CreateSymbolicLink(Path.Combine(tree, "link-to-x"), Path.Combine(tree, "x.txt")); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return tree;
    }

    static string Sha(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    static Dictionary<string, string> Files(LoopbackFixture fixture) =>
        fixture.Command("files").EnumerateObject().ToDictionary(p => p.Name.Replace('\\', '/'), p => p.Value.GetString()!);

    static void AssertTree(Dictionary<string, string> files, string under)
    {
        Assert.Equal(Sha("x"), files[under + "x.txt"]);
        Assert.Equal(Sha("yy"), files[under + "sub/y.txt"]);
        Assert.Equal(Sha(new string('z', 300_000)), files[under + "sub/deep/z.txt"]);
    }

    /// <summary>The dialog starts at "压缩上传" and "只上传压缩包"; a way this session cannot offer is shown with its reason and
    /// cannot be chosen; what is chosen is what is answered.</summary>
    [AvaloniaFact]
    public async Task TheDialogStartsAtCompressed()
    {
        var owner = new Window { Width = 900, Height = 700 };
        owner.Show();
        try
        {
            var question = new FolderUploadQuestion("工程", "/srv/app", 3, 2, 300_003, 1, "这个会话没有可以输入命令的终端", null);
            async Task<FolderUploadChoice?> Answer(Action<Window, Func<string, RadioButton>>? choose, bool accept = true)
            {
                var answer = SimpleDialog.ChooseFolderUploadAsync(owner, question);
                await Pump(() => owner.OwnedWindows.Count > 0, TimeSpan.FromSeconds(2));
                var dialog = owner.OwnedWindows[0];
                Settle(dialog);
                RadioButton Named(string name) => dialog.GetVisualDescendants().OfType<RadioButton>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == name);
                choose?.Invoke(dialog, Named);
                Settle(dialog);
                var ok = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == (accept ? "上传" : "取消"));
                ok.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Pump(() => answer.IsCompleted, TimeSpan.FromSeconds(2));
                return await answer;
            }

            Assert.Equal(new FolderUploadChoice(FolderUploadWay.Compressed, ArchiveAfter.Keep), await Answer((dialog, named) =>
            {
                Assert.True(named("压缩上传").IsChecked);
                Assert.False(named("逐个文件上传").IsChecked);
                Assert.True(named("只上传压缩包，不解压").IsChecked);
                var terminal = named("上传后在终端里解压");
                Assert.False(terminal.IsEnabled);
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "这个会话没有可以输入命令的终端");
                Assert.True(named("上传后在服务器上自动解压").IsEnabled);
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("3 个文件") == true && t.Text.Contains("跳过 1 个符号链接"));
                dialog.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "folder-upload-choice.png"));
            }));
            Assert.Equal(new FolderUploadChoice(FolderUploadWay.Compressed, ArchiveAfter.Server), await Answer((_, named) => named("上传后在服务器上自动解压").IsChecked = true));
            // File by file: what was chosen for the archive does not matter, and its choices are not available.
            Assert.Equal(new FolderUploadChoice(FolderUploadWay.FileByFile, ArchiveAfter.Keep), await Answer((_, named) =>
            {
                named("上传后在服务器上自动解压").IsChecked = true;
                named("逐个文件上传").IsChecked = true;
                Assert.False(named("上传后在服务器上自动解压").IsEffectivelyEnabled);
            }));
            Assert.Null(await Answer(null, accept: false));
        }
        finally { owner.Close(); }
    }

    /// <summary>Compressed, kept: one <c>工程.tar.gz</c> goes up, with everything under <c>工程/</c> and the link left out;
    /// no folder is made and no command is sent.</summary>
    [AvaloniaFact]
    public async Task ACompressedFolderGoesUpAsOneArchive()
    {
        using var fixture = LoopbackFixture.Ssh(Unpacks);
        using var h = new StudioHarness();
        var w = await Open(h, fixture.Port);
        h.Interaction.FolderUploadAnswer = new(FolderUploadWay.Compressed, ArchiveAfter.Keep);
        // A folder of that name is there already: only the archive goes up, so that does not stop it.
        fixture.Command("mkdir 工程");
        w.SelectedNode = null;
        h.Interaction.Folder = Tree(h);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(h.Interaction.Folder, "x.txt"), (UnixFileMode)0b111_101_000);
            File.SetUnixFileMode(Path.Combine(h.Interaction.Folder, "sub", "y.txt"), (UnixFileMode)0b110_110_110);
        }
        w.UploadFolderCommand.Execute(null);
        var done = await Drain(w, 1);
        Assert.True(done.Single().IsDone, done.Single().StateText);
        Assert.Equal("工程.tar.gz", done.Single().Name);
        var question = h.Interaction.FolderUploads.Single();
        Assert.Equal((3, 2), (question.Files, question.Directories));
        Assert.Null(question.NoServer);
        Assert.Null(question.NoTerminal);

        var files = Files(fixture);
        Assert.Contains("工程.tar.gz", files.Keys);
        Assert.DoesNotContain(files.Keys, k => k.StartsWith("工程/x"));
        var members = fixture.Command("archive 工程.tar.gz").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!.TrimEnd('/'), m => m);
        Assert.Equal(["工程", "工程/sub", "工程/sub/deep", "工程/sub/deep/z.txt", "工程/sub/y.txt", "工程/x.txt"], members.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("dir", members["工程/sub"].GetProperty("kind").GetString());
        Assert.Equal(Sha(new string('z', 300_000)), members["工程/sub/deep/z.txt"].GetProperty("sha256").GetString());
        Assert.Equal(Sha("yy"), members["工程/sub/y.txt"].GetProperty("sha256").GetString());
        // No owner of this machine: the files belong to whoever unpacks them, as uploaded files belong to the login.
        Assert.All(members.Values, m => Assert.Equal((0, 0, "", ""), (m.GetProperty("uid").GetInt32(), m.GetProperty("gid").GetInt32(), m.GetProperty("uname").GetString(), m.GetProperty("gname").GetString())));
        Assert.Equal(0b111_101_101, members["工程/sub/deep"].GetProperty("mode").GetInt32());
        // A file keeps its own mode (an executable stays one), without write for group and others; on Windows, 0644.
        Assert.Equal(OperatingSystem.IsWindows() ? 0b110_100_100 : 0b111_101_000, members["工程/x.txt"].GetProperty("mode").GetInt32());
        if (!OperatingSystem.IsWindows()) Assert.Equal(0b110_100_100, members["工程/sub/y.txt"].GetProperty("mode").GetInt32());
        Assert.False(fixture.Stats().TryGetProperty("unpacks", out _));
        // Nothing of the packing is left on this machine.
        Assert.Empty(Directory.EnumerateDirectories(Path.GetTempPath(), "forterm-pack-*").Where(d => Directory.GetLastWriteTimeUtc(d) > DateTime.UtcNow.AddMinutes(-2)));

        // The archive's name is taken now: a second compressed upload is refused before anything is packed.
        w.DismissFileNoticeCommand.Execute(null);
        w.UploadFolderCommand.Execute(null);
        await Pump(() => w.FileNotice.Contains("已存在"), TimeSpan.FromSeconds(5));
        Assert.Contains("工程.tar.gz 已存在", w.FileNotice);
        Assert.Single(w.Transfers!.Visible);
    }

    /// <summary>Compressed, unpacked on the server: after the upload, one command (asked as every command channel is) unpacks
    /// it into <c>工程/</c> and removes the archive. When <c>工程</c> appeared meanwhile, nothing is unpacked or removed.</summary>
    [AvaloniaFact]
    public async Task UnpackedOnTheServerAfterTheUpload()
    {
        using var fixture = LoopbackFixture.Ssh(Unpacks);
        using var h = new StudioHarness();
        var w = await Open(h, fixture.Port);
        h.Interaction.FolderUploadAnswer = new(FolderUploadWay.Compressed, ArchiveAfter.Server);
        w.SelectedNode = null;
        h.Interaction.Folder = Tree(h);
        w.UploadFolderCommand.Execute(null);
        var done = await Drain(w, 1);
        Assert.True(done.Single().IsDone, done.Single().StateText);
        var files = Files(fixture);
        AssertTree(files, "工程/");
        Assert.DoesNotContain("工程.tar.gz", files.Keys);
        Assert.DoesNotContain("工程/link-to-x", files.Keys);
        var stats = fixture.Stats();
        Assert.Equal(["工程"], stats.GetProperty("unpacks").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains(stats.GetProperty("commands").EnumerateArray(), c => c.GetString() == FileActions.UnpackCommand("/", "工程", "工程.tar.gz"));

        // In a controller-launched session the command channel is asked about first; into a directory whose name needs
        // quoting, where 工程 appears meanwhile: the archive goes up, nothing is unpacked or removed, the server's words are said.
        fixture.Command("mkdir it's here");
        var launched = (await h.Model.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-newtab", "终端", "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"])))!;
        await Pump(() => launched.HasFiles && launched.FileRoots.Any(n => n.Name == "it's here"), TimeSpan.FromSeconds(10));
        launched.SelectedNode = launched.FileRoots.Single(n => n.Name == "it's here");
        h.Interaction.OnConfirm = title => { if (title == "在这个连接上执行命令") fixture.Command("mkdir it's here/工程"); };
        launched.UploadFolderCommand.Execute(null);
        var failed = Assert.Single(await Drain(launched, 1));
        Assert.Contains(h.Interaction.Confirms, c => c.StartsWith("在这个连接上执行命令"));
        Assert.False(failed.IsDone);
        Assert.Contains("已上传 工程.tar.gz，解压没有完成", failed.StateText);
        Assert.Contains("File exists", failed.StateText);
        Assert.Contains("已存在时不会解压", failed.StateText);
        files = Files(fixture);
        Assert.Contains("it's here/工程.tar.gz", files.Keys);
        Assert.DoesNotContain(files.Keys, k => k.StartsWith("it's here/工程/"));
        Assert.Contains(FileActions.UnpackCommand("/it's here", "工程", "工程.tar.gz"), fixture.Stats().GetProperty("commands").EnumerateArray().Select(c => c.GetString()));
        foreach (var x in h.Model.Workspaces.ToList()) h.Model.Close(x);
    }

    /// <summary>Compressed, unpacked in the terminal: once the archive is up, the command is shown and, agreed, typed into the
    /// terminal in a subshell; declined, nothing is typed. A session without a command channel offers no server unpack.</summary>
    [AvaloniaFact]
    public async Task UnpackedInTheTerminalWhenTheUserAgrees()
    {
        using var fixture = LoopbackFixture.Ssh(Unpacks);
        using var h = new StudioHarness();
        var window = new Views.MainWindow { Width = 1200, Height = 720, DataContext = h.Model };
        window.Show();
        try { await TypedIntoTheTerminal(fixture, h); }
        finally { foreach (var x in h.Model.Workspaces.ToList()) h.Model.Close(x); window.Close(); }
    }

    static async Task TypedIntoTheTerminal(LoopbackFixture fixture, StudioHarness h)
    {
        var w = (await h.Model.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-newtab", "终端", "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"])))!;
        await Pump(() => w.HasFiles && w.IsTerminalLive, TimeSpan.FromSeconds(10));
        Assert.True(w.HasFiles, w.FileMessage);
        Assert.True(w.IsTerminalLive);
        h.Interaction.FolderUploadAnswer = new(FolderUploadWay.Compressed, ArchiveAfter.Terminal);
        w.SelectedNode = null;
        h.Interaction.Folder = Tree(h);
        w.UploadFolderCommand.Execute(null);
        var done = await Drain(w, 1);
        Assert.True(done.Single().IsDone, done.Single().StateText);
        await Pump(() => w.FileNotice.Contains("已在终端里输入解压命令"), TimeSpan.FromSeconds(5));
        string asked = h.Interaction.Confirms.Single(c => c.StartsWith("在终端里解压"));
        Assert.Contains("控制器唤醒的临时会话", asked);
        Assert.Contains($"终端“{w.ActiveTerminal!.Title}”", asked);
        string command = FileActions.UnpackCommand("/", "工程", "工程.tar.gz");
        Assert.EndsWith(command, asked);
        string typed() => string.Concat(fixture.Stats().GetProperty("input").EnumerateArray().Select(e => System.Text.Encoding.UTF8.GetString(Convert.FromHexString(e.GetString()!))));
        await Pump(() => typed().Contains("(" + command + ")\r"), TimeSpan.FromSeconds(5));
        Assert.Contains("(" + command + ")\r", typed());
        Assert.Contains("工程.tar.gz", Files(fixture).Keys);

        // Declined: the archive stays, nothing more is typed.
        string before = typed();
        h.Interaction.OnConfirm = title => { if (title == "在终端里解压") h.Interaction.ConfirmAnswer = false; };
        // The listing the upload's end started must have come back first: a refresh while a listing of the same directory
        // is still answered takes that listing (Core's RemoteDirectoryCatalog), which was read before "第二" was made.
        // Windows CI met that once (2026-12-03, run 47064418841); a fixture that answers listings late does it every time.
        await Pump(() => w.FileRoots.Any(n => n.Name == "工程.tar.gz"), TimeSpan.FromSeconds(5));
        fixture.Command("mkdir 第二");
        w.SelectedNode = null;
        w.RefreshDirectoryCommand.Execute(null);
        await Pump(() => w.FileRoots.Any(n => n.Name == "第二"), TimeSpan.FromSeconds(5));
        w.SelectedNode = w.FileRoots.Single(n => n.Name == "第二");
        w.UploadFolderCommand.Execute(null);
        done = await Drain(w, 2);
        Assert.All(done, i => Assert.True(i.IsDone, i.StateText));
        await Pump(() => w.FileNotice.Contains("没有解压"), TimeSpan.FromSeconds(5));
        Assert.Contains("压缩包已上传，没有解压", w.FileNotice);
        await Pump(() => false, TimeSpan.FromMilliseconds(300));
        Assert.Equal(before, typed());
        Assert.Contains("第二/工程.tar.gz", Files(fixture).Keys);

        // The terminal named in the question is closed meanwhile: nothing is typed, into it or into another.
        h.Interaction.ConfirmAnswer = true;
        h.Interaction.OnConfirm = title => { if (title == "在终端里解压") w.ActiveTerminal!.CloseCommand!.Execute(null); };
        fixture.Command("mkdir 第三");
        w.SelectedNode = null;
        w.RefreshDirectoryCommand.Execute(null);
        await Pump(() => w.FileRoots.Any(n => n.Name == "第三"), TimeSpan.FromSeconds(5));
        w.SelectedNode = w.FileRoots.Single(n => n.Name == "第三");
        w.UploadFolderCommand.Execute(null);
        done = await Drain(w, 3);
        Assert.All(done, i => Assert.True(i.IsDone, i.StateText));
        await Pump(() => w.FileNotice.Contains("终端已变化"), TimeSpan.FromSeconds(5));
        Assert.Contains("终端已变化，解压命令没有输入", w.FileNotice);
        await Pump(() => false, TimeSpan.FromMilliseconds(300));
        Assert.Equal(before, typed());
        Assert.False(w.HasShell);
    }

    /// <summary>With the Studio options on, a server that says what an open file is keeps every check by handle (the
    /// temporary file's path is compared with its handle while it is still open), as before alpha.16; only a refusal makes
    /// Studio close it and check it by its path.</summary>
    [AvaloniaFact]
    public async Task AServerThatAnswersKeepsTheChecksByHandle()
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
        using var h = new StudioHarness();
        var w = await Open(h, fixture.Port);
        w.SelectedNode = null;
        string local = Path.Combine(h.Data, "上传.txt");
        File.WriteAllText(local, "内容\n");
        h.Interaction.OpenFiles = [local];
        w.UploadFilesCommand.Execute(null);
        var done = await Drain(w, 1);
        Assert.True(done.Single().IsDone, done.Single().StateText);
        var stats = fixture.Stats();
        Assert.True(stats.TryGetProperty("openStats", out var open) && open.GetInt32() > 0, "the path was compared while the file was open");
        Assert.True(stats.GetProperty("handleAsks").GetInt32() >= 2, "asked by handle");
        Assert.False(stats.TryGetProperty("handleStats", out _));
    }

    /// <summary>The command quotes what it is given; it makes the folder first, so a name that is taken stops it.</summary>
    [Fact]
    public void TheUnpackCommandIsQuoted() =>
        Assert.Equal("cd -- '/srv/it'\\''s' && mkdir -- '-工程' && tar -xzf '-工程.tar.gz' && rm -f -- '-工程.tar.gz'",
            FileActions.UnpackCommand("/srv/it's", "-工程", "-工程.tar.gz"));

    sealed class NoProgress : IProgress<TransferProgress> { public void Report(TransferProgress value) { } }

    /// <summary>What is packed is what a real <c>sh</c> and <c>tar</c> unpack with the command (where there are both): every
    /// file, a name that needs quoting, a directory with a quote in its name, modes without write for group and others; run
    /// again where the folder now is, it stops at <c>mkdir</c> and leaves the folder and the archive as they were.</summary>
    [Fact]
    public async Task ARealShellAndTarUnpackWhatIsPacked()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh") || !File.Exists("/usr/bin/tar")) return;
        string root = Path.Combine(Path.GetTempPath(), "forterm-unpack-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string tree = Path.Combine(root, "local", "工程");
            Directory.CreateDirectory(Path.Combine(tree, "sub dir", "deep"));
            File.WriteAllText(Path.Combine(tree, "it's a file.txt"), "引号");
            File.WriteAllText(Path.Combine(tree, "sub dir", "deep", "-dash"), new string('d', 70_000));
            File.WriteAllText(Path.Combine(tree, "run.sh"), "#!/bin/sh\n");
            File.SetUnixFileMode(Path.Combine(tree, "run.sh"), (UnixFileMode)0b111_111_111);
            File.CreateSymbolicLink(Path.Combine(tree, "outside"), "/etc/hosts");
            string remote = Path.Combine(root, "远程 it's");
            Directory.CreateDirectory(remote);
            var plan = FileActions.PlanLocal(tree);
            Assert.Equal(1, plan.Skipped);
            async Task<int> Unpack()
            {
                await FileActions.PackAsync(tree, "工程", plan, Path.Combine(remote, "工程.tar.gz"), new NoProgress(), CancellationToken.None);
                var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { RedirectStandardError = true, RedirectStandardOutput = true };
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(FileActions.UnpackCommand(remote, "工程", "工程.tar.gz"));
                using var sh = System.Diagnostics.Process.Start(start)!;
                await sh.WaitForExitAsync();
                return sh.ExitCode;
            }
            Assert.Equal(0, await Unpack());
            string got = Path.Combine(remote, "工程");
            Assert.Equal("引号", File.ReadAllText(Path.Combine(got, "it's a file.txt")));
            Assert.Equal(new string('d', 70_000), File.ReadAllText(Path.Combine(got, "sub dir", "deep", "-dash")));
            Assert.False(Path.Exists(Path.Combine(got, "outside")));
            Assert.False(File.Exists(Path.Combine(remote, "工程.tar.gz")));
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(Path.Combine(got, "run.sh")) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
            Assert.True(File.GetUnixFileMode(Path.Combine(got, "run.sh")).HasFlag(UnixFileMode.UserExecute));

            File.WriteAllText(Path.Combine(got, "it's a file.txt"), "已改");
            Assert.NotEqual(0, await Unpack());
            Assert.Equal("已改", File.ReadAllText(Path.Combine(got, "it's a file.txt")));
            Assert.True(File.Exists(Path.Combine(remote, "工程.tar.gz")));

            // A file replaced by a link after the folder was planned (the question, the queue) is not packed through it.
            File.Delete(Path.Combine(tree, "it's a file.txt"));
            File.CreateSymbolicLink(Path.Combine(tree, "it's a file.txt"), "/etc/hosts");
            await Assert.ThrowsAsync<IOException>(() => FileActions.PackAsync(tree, "工程", plan, Path.Combine(root, "again.tar.gz"), new NoProgress(), CancellationToken.None));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
