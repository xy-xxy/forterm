using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Avalonia.Headless.XUnit;
using Forterm.Core;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Xunit;
using static Forterm.Studio.Tests.RootRelayTests;

namespace Forterm.Studio.Tests;

/// <summary>"root 模式" alpha.25: delete, rename, permissions, compress and folders up and down, by the exact lines Studio
/// types, run by a real /bin/sh in temporary directories (see <see cref="RootRelayTests"/>); and the rule that root works
/// only in directories the login account cannot change, which since alpha.25 every operation keeps.</summary>
public sealed class RootOperationsTests
{
    static RootItem Seen(string path) => new(RootKind.Regular, new FileInfo(path).Length);
    static readonly RootItem Folder = new(RootKind.Directory, null), Link = new(RootKind.Link, null), Special = new(RootKind.Other, null);

    static async Task<string> Stage(RootRelay relay, string text)
    {
        string staged = relay.NewStaged();
        await new LocalRelayFiles().WriteNewAsync(Path.Combine(relay.Staging, staged), Encoding.UTF8.GetBytes(text), CancellationToken.None);
        return staged;
    }

    static async Task<int> Refused(Func<Task> run, string expected)
    {
        var e = await Assert.ThrowsAsync<RelayException>(run);
        Assert.Contains(expected, e.Message);
        return 1;
    }

    /// <summary>Root does nothing in a directory the login account can change: its own, writable by others (also with the
    /// sticky bit), writable by a group the account may be in, with an ACL, or reached through a link; listing is still
    /// done there (names only). Nothing in such a directory is read, written or followed.</summary>
    [Fact]
    public async Task RootActsOnlyWhereTheAccountCannotChangeTheDirectory()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string mine = Path.Combine(parent, "mine"), open = Path.Combine(parent, "open"), shared = Path.Combine(parent, "shared"), sticky = Path.Combine(parent, "sticky"), others = Path.Combine(parent, "others");
            foreach (var (dir, mode) in new[] { (mine, 0x1EDu), (open, 0x1FFu), (shared, 0x1FDu), (sticky, 0x3FFu), (others, 0x1EFu) })
            {
                Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(Path.Combine(dir, "f.conf"), "k=v\n");
                System.IO.File.SetUnixFileMode(dir, (UnixFileMode)mode);
            }
            System.IO.File.CreateSymbolicLink(Path.Combine(parent, "alias"), mine);
            using var shell = new ShellTerminal(gnuFind: true);

            // The test's own directories are the "account's": every operation that reads, writes or follows is refused.
            await using (var own = await Start(parent, shell, CancellationToken.None, account: Uid.Value))
            {
                string f = Path.Combine(mine, "f.conf");
                string fake = new('a', 64);
                int refused = 0;
                refused += await Refused(() => own.FetchAsync(f, 4, CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(async () => await own.InstallNewAsync(await Stage(own, "new\n"), mine, "n.conf", 4, Sha("new\n"), CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(async () => await own.ReplaceAsync(await Stage(own, "new\n"), f, Sha("k=v\n"), Sha("new\n"), 4, CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(async () => await own.UnpackNewAsync(await Stage(own, "new\n"), mine, "u", 4, Sha("new\n"), CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.RemoveTreeAsync(mine, fake, CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.ChangeTreeModeAsync(mine, fake, 0x1FF, 0x1FF, CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.PackAsync(mine, fake, 1, CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.MakeDirectoryAsync(mine, "d", CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.CreateEmptyAsync(mine, "e", CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.RemoveAsync(f, Seen(f), CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.RenameAsync(f, Seen(f), "g.conf", CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.ChangeModeAsync(f, Seen(f), 0x1FF, CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.CompressAsync(f, Seen(f), CancellationToken.None), "登录账号（或其他人）能改动");
                refused += await Refused(() => own.PlanAsync(mine, CancellationToken.None), "登录账号（或其他人）能改动");
                Assert.Equal(14, refused);
                Assert.Equal(["f.conf"], Directory.EnumerateFileSystemEntries(mine).Select(p => Path.GetFileName(p)));
                Assert.Equal("k=v\n", System.IO.File.ReadAllText(f));
                Assert.Equal((UnixFileMode)0x1A4, RootRelayTests.Mode(f));
                Assert.Equal(["f.conf"], (await own.ListAsync(mine, CancellationToken.None)).Select(e => e.Name));
                Assert.Equal(["token"], Left(own));
            }

            // Another account: what others, a group or an ACL may change is still refused; its own directories are not.
            await using var relay = await Start(parent, shell, CancellationToken.None);
            foreach (string dir in new[] { open, shared, sticky, others })
            {
                await Refused(() => relay.FetchAsync(Path.Combine(dir, "f.conf"), 4, CancellationToken.None), "登录账号（或其他人）能改动");
                await Refused(() => relay.MakeDirectoryAsync(dir, "d", CancellationToken.None), "登录账号（或其他人）能改动");
                Assert.Single(Directory.EnumerateFileSystemEntries(dir));
            }
            string copy = await relay.FetchAsync(Path.Combine(mine, "f.conf"), 4, CancellationToken.None);
            Assert.Equal("k=v\n", System.IO.File.ReadAllText(Path.Combine(relay.Staging, copy)));
            await relay.ReleaseAsync(copy);
            // A link on the way: root does not go there (listing neither).
            await Refused(() => relay.FetchAsync(Path.Combine(parent, "alias", "f.conf"), 4, CancellationToken.None), "路径里有链接");
            await Refused(() => relay.ListAsync(Path.Combine(parent, "alias"), CancellationToken.None), "路径里有链接");
            if (OperatingSystem.IsMacOS())
            {
                string acl = Path.Combine(parent, "acl");
                Directory.CreateDirectory(acl);
                var chmod = System.Diagnostics.Process.Start("/bin/chmod", ["+a", "everyone allow add_file", acl])!;
                await chmod.WaitForExitAsync();
                Assert.Equal(0, chmod.ExitCode);
                await Refused(() => relay.MakeDirectoryAsync(acl, "d", CancellationToken.None), "登录账号（或其他人）能改动");
                Assert.Empty(Directory.EnumerateFileSystemEntries(acl));
            }
            // A folder with a directory the account could change inside is not handled as a whole.
            string tree = Path.Combine(parent, "tree"), inner = Path.Combine(tree, "uploads");
            Directory.CreateDirectory(inner);
            System.IO.File.WriteAllText(Path.Combine(inner, "x"), "x");
            System.IO.File.SetUnixFileMode(inner, (UnixFileMode)0x1FF);
            await Refused(() => relay.PlanAsync(tree, CancellationToken.None), "能改动的子目录");
            await Refused(() => relay.CompressAsync(tree, Folder, CancellationToken.None), "能改动的子目录");
            System.IO.File.SetUnixFileMode(inner, (UnixFileMode)0x1ED);
            var plan = await relay.PlanAsync(tree, CancellationToken.None);
            System.IO.File.SetUnixFileMode(inner, (UnixFileMode)0x1FF);
            await Refused(() => relay.RemoveTreeAsync(tree, plan.Fingerprint, CancellationToken.None), "能改动的子目录");
            await Refused(() => relay.ChangeTreeModeAsync(tree, plan.Fingerprint, 0x1C0, null, CancellationToken.None), "能改动的子目录");
            await Refused(() => relay.PackAsync(tree, plan.Fingerprint, 1, CancellationToken.None), "能改动的子目录");
            Assert.True(System.IO.File.Exists(Path.Combine(inner, "x")));
            Assert.Equal((UnixFileMode)0x1FF, RootRelayTests.Mode(inner));
            // A folder that changed after it was counted is not packed for download either.
            System.IO.File.SetUnixFileMode(inner, (UnixFileMode)0x1ED);
            plan = await relay.PlanAsync(tree, CancellationToken.None);
            System.IO.File.WriteAllText(Path.Combine(inner, "later"), "later");
            await Refused(() => relay.PackAsync(tree, plan.Fingerprint, 1, CancellationToken.None), "确认之后有变化");
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A file, a link (never what it points to) or a special file is removed only while it is what the user saw;
    /// a folder only while it is what root counted: anything added meanwhile stops it, and links in it are removed, never
    /// followed.</summary>
    [Fact]
    public async Task ADeleteRemovesOnlyWhatWasConfirmed()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string www = Path.Combine(parent, "www"), outside = Path.Combine(parent, "outside");
            Directory.CreateDirectory(www);
            Directory.CreateDirectory(outside);
            string keep = Path.Combine(outside, "keep.txt"), a = Path.Combine(www, "a it's.txt");
            System.IO.File.WriteAllText(keep, "keep");
            System.IO.File.WriteAllText(a, "12345");
            System.IO.File.CreateSymbolicLink(Path.Combine(www, "ln"), keep);
            Directory.CreateDirectory(Path.Combine(www, "-sub"));
            Assert.Equal(0, Mkfifo(Path.Combine(www, "pipe")));
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);

            await Refused(() => relay.RemoveAsync(a, new RootItem(RootKind.Regular, 4), CancellationToken.None), "确认之后变了");
            await Refused(() => relay.RemoveAsync(Path.Combine(www, "-sub"), Link, CancellationToken.None), "确认之后变了");
            Assert.True(System.IO.File.Exists(a));
            await relay.RemoveAsync(a, new RootItem(RootKind.Regular, 5), CancellationToken.None);
            await relay.RemoveAsync(Path.Combine(www, "ln"), Link, CancellationToken.None);
            await relay.RemoveAsync(Path.Combine(www, "pipe"), Special, CancellationToken.None);
            Assert.Equal(["-sub"], Directory.EnumerateFileSystemEntries(www).Select(p => Path.GetFileName(p)));
            Assert.Equal("keep", System.IO.File.ReadAllText(keep));
            await Assert.ThrowsAsync<RelayException>(() => relay.RemoveAsync("/", Link, CancellationToken.None));

            // A folder: counted, then removed only as counted.
            string tree = Path.Combine(parent, "tree");
            Directory.CreateDirectory(Path.Combine(tree, "a", "b"));
            System.IO.File.WriteAllText(Path.Combine(tree, "1.log"), "123");
            System.IO.File.WriteAllText(Path.Combine(tree, "a", "b", "2.log"), "4567");
            System.IO.File.CreateSymbolicLink(Path.Combine(tree, "to-outside"), outside);
            var plan = await relay.PlanAsync(tree, CancellationToken.None);
            Assert.Equal((2, 2, 1, 0, 7L), (plan.Directories, plan.Files, plan.Links, plan.Others, plan.Bytes));
            Assert.Equal(64, plan.Fingerprint.Length);
            System.IO.File.WriteAllText(Path.Combine(tree, "a", "new.log"), "added after the question");
            await Refused(() => relay.RemoveTreeAsync(tree, plan.Fingerprint, CancellationToken.None), "确认之后有变化");
            Assert.True(System.IO.File.Exists(Path.Combine(tree, "1.log")));
            var again = await relay.PlanAsync(tree, CancellationToken.None);
            Assert.Equal(3, again.Files);
            Assert.NotEqual(plan.Fingerprint, again.Fingerprint);
            await relay.RemoveTreeAsync(tree, again.Fingerprint, CancellationToken.None);
            Assert.False(Directory.Exists(tree));
            Assert.Equal("keep", System.IO.File.ReadAllText(keep));
            await Refused(() => relay.PlanAsync(Path.Combine(parent, "nowhere"), CancellationToken.None), "确认之后变了");
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); }
    }

    internal static int Mkfifo(string path)
    {
        using var p = System.Diagnostics.Process.Start("/usr/bin/mkfifo", [path])!;
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>A new name in the same directory, never over another (also not a dangling link), only while the item is of
    /// the kind the user saw; a link is renamed itself.</summary>
    [Fact]
    public async Task ARenameNeverReplacesAnother()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string etc = Path.Combine(parent, "etc"), a = Path.Combine(etc, "a.conf"), b = Path.Combine(etc, "b.conf");
            Directory.CreateDirectory(Path.Combine(etc, "conf.d"));
            System.IO.File.WriteAllText(a, "a");
            System.IO.File.WriteAllText(b, "b");
            System.IO.File.CreateSymbolicLink(Path.Combine(etc, "dangling"), Path.Combine(parent, "nothing"));
            System.IO.File.CreateSymbolicLink(Path.Combine(etc, "ln"), b);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            await Refused(() => relay.RenameAsync(a, Seen(a), "b.conf", CancellationToken.None), "同名的已经存在");
            await Refused(() => relay.RenameAsync(a, Seen(a), "dangling", CancellationToken.None), "同名的已经存在");
            await Refused(() => relay.RenameAsync(a, Folder, "c.conf", CancellationToken.None), "确认之后变了");
            Assert.Equal(("a", "b"), (System.IO.File.ReadAllText(a), System.IO.File.ReadAllText(b)));
            await Assert.ThrowsAsync<InvalidDataException>(() => relay.RenameAsync(a, Seen(a), "x/y", CancellationToken.None));
            await relay.RenameAsync(a, Seen(a), "a it's.conf", CancellationToken.None);
            await relay.RenameAsync(Path.Combine(etc, "conf.d"), Folder, "conf.d.old", CancellationToken.None);
            await relay.RenameAsync(Path.Combine(etc, "ln"), Link, "ln2", CancellationToken.None);
            Assert.Equal(new[] { "a it's.conf", "b.conf", "conf.d.old", "dangling", "ln2" }, Directory.EnumerateFileSystemEntries(etc).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal));
            Assert.Equal(b, new FileInfo(Path.Combine(etc, "ln2")).LinkTarget);
            Assert.Equal("a", System.IO.File.ReadAllText(Path.Combine(etc, "a it's.conf")));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The mode as root sees it (special bits too); a change keeps the special bits and the owner; a folder's
    /// directories and files get their own modes, links are never followed (what they point to keeps its mode), and a
    /// folder that changed after it was counted is left alone.</summary>
    [Fact]
    public async Task PermissionsKeepTheSpecialBitsAndNeverFollowLinks()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string bin = Path.Combine(parent, "bin"), tool = Path.Combine(bin, "tool"), outside = Path.Combine(parent, "secret");
            Directory.CreateDirectory(Path.Combine(bin, "lib"));
            System.IO.File.WriteAllText(tool, "#!/bin/sh\n");
            System.IO.File.WriteAllText(Path.Combine(bin, "lib", "x.so"), "x");
            System.IO.File.WriteAllText(outside, "s");
            System.IO.File.SetUnixFileMode(outside, (UnixFileMode)0x180);
            System.IO.File.SetUnixFileMode(tool, (UnixFileMode)0x9ED);
            System.IO.File.SetUnixFileMode(bin, (UnixFileMode)0x3ED);
            System.IO.File.CreateSymbolicLink(Path.Combine(bin, "ln"), outside);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var seen = await relay.InspectAsync(tool, CancellationToken.None);
            Assert.Equal((0x9EDu, false, 10L, tool), (seen.Mode, seen.Directory, seen.Length, seen.Path));
            Assert.True((await relay.InspectAsync(bin, CancellationToken.None)) is { Directory: true, Mode: 0x3EDu });
            await relay.ChangeModeAsync(tool, Seen(tool), 0x1E8, CancellationToken.None);
            Assert.Equal((UnixFileMode)0x9E8, System.IO.File.GetUnixFileMode(tool));
            await Refused(() => relay.ChangeModeAsync(Path.Combine(bin, "ln"), Link, 0x1FF, CancellationToken.None), "不修改链接");

            var plan = await relay.PlanAsync(bin, CancellationToken.None);
            System.IO.File.WriteAllText(Path.Combine(bin, "lib", "y.so"), "y");
            await Refused(() => relay.ChangeTreeModeAsync(bin, plan.Fingerprint, 0x1C0, 0x180, CancellationToken.None), "确认之后有变化");
            Assert.Equal((UnixFileMode)0x3ED, System.IO.File.GetUnixFileMode(bin));
            plan = await relay.PlanAsync(bin, CancellationToken.None);
            await relay.ChangeTreeModeAsync(bin, plan.Fingerprint, 0x1E8, 0x1A0, CancellationToken.None);
            Assert.Equal((UnixFileMode)0x3E8, System.IO.File.GetUnixFileMode(bin)); // sticky kept
            Assert.Equal((UnixFileMode)0x1E8, System.IO.File.GetUnixFileMode(Path.Combine(bin, "lib")));
            Assert.Equal((UnixFileMode)0x9A0, System.IO.File.GetUnixFileMode(tool)); // setuid kept
            Assert.Equal((UnixFileMode)0x1A0, System.IO.File.GetUnixFileMode(Path.Combine(bin, "lib", "x.so")));
            Assert.Equal((UnixFileMode)0x180, System.IO.File.GetUnixFileMode(outside));
            // Directories only: files keep their modes.
            plan = await relay.PlanAsync(bin, CancellationToken.None);
            await relay.ChangeTreeModeAsync(bin, plan.Fingerprint, 0x1ED, null, CancellationToken.None);
            Assert.Equal((UnixFileMode)0x1ED, System.IO.File.GetUnixFileMode(Path.Combine(bin, "lib")));
            Assert.Equal((UnixFileMode)0x1A0, System.IO.File.GetUnixFileMode(Path.Combine(bin, "lib", "x.so")));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>"压缩" by root: a new archive beside the item, readable by root only, links as links; never over an
    /// existing one.</summary>
    [Fact]
    public async Task CompressMakesOnlyANewArchiveThatOnlyRootReads()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string logs = Path.Combine(parent, "logs");
            Directory.CreateDirectory(Path.Combine(logs, "old"));
            System.IO.File.WriteAllText(Path.Combine(logs, "a.log"), "aaa");
            System.IO.File.WriteAllText(Path.Combine(logs, "old", "b.log"), "bb");
            System.IO.File.CreateSymbolicLink(Path.Combine(logs, "ln"), "/etc/hosts");
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            Assert.Equal("logs.tar.gz", await relay.CompressAsync(logs, Folder, CancellationToken.None));
            string archive = Path.Combine(parent, "logs.tar.gz");
            Assert.Equal((UnixFileMode)0x180, RootRelayTests.Mode(archive));
            var members = Members(archive);
            Assert.Contains(("logs/a.log", TarEntryType.RegularFile), members.Select(m => (m.Name.TrimStart('.', '/'), m.Type == TarEntryType.V7RegularFile ? TarEntryType.RegularFile : m.Type)));
            Assert.Contains(members, m => m.Name.EndsWith("logs/ln", StringComparison.Ordinal) && m.Type == TarEntryType.SymbolicLink);
            long before = new FileInfo(archive).Length;
            await Refused(() => relay.CompressAsync(logs, Folder, CancellationToken.None), "同名的已经存在");
            Assert.Equal(before, new FileInfo(archive).Length);
            string single = Path.Combine(logs, "a.log");
            await relay.CompressAsync(single, Seen(single), CancellationToken.None);
            Assert.True(System.IO.File.Exists(single + ".tar.gz"));
        }
        finally { Directory.Delete(parent, true); }
    }

    static List<(string Name, TarEntryType Type)> Members(string archive)
    {
        var list = new List<(string, TarEntryType)>();
        using var file = System.IO.File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is { } e) list.Add((e.Name, e.EntryType));
        return list;
    }

    /// <summary>Folders up and down through the file channel (OpenSSH's sftp-server): up, packed here, unpacked by root
    /// into a new folder (directories 0755, files without write for others; links left out; never over a name that is
    /// there); down, packed by root while unchanged and unpacked here into a new folder (links left out).</summary>
    [AvaloniaFact]
    public async Task FoldersGoUpAndDownThroughTheFileChannel()
    {
        Assert.SkipWhen(!HasShell || SftpServer() == null, "没有 /bin/sh 或 OpenSSH 的 sftp-server");
        string parent = Temp(), local = Temp();
        try
        {
            string dir = Path.Combine(parent, "srv");
            Directory.CreateDirectory(dir);
            string site = Path.Combine(local, "site");
            Directory.CreateDirectory(Path.Combine(site, "css"));
            System.IO.File.WriteAllText(Path.Combine(site, "index.html"), "<h1>首页</h1>");
            System.IO.File.WriteAllText(Path.Combine(site, "css", "a b.css"), "body{}");
            System.IO.File.SetUnixFileMode(Path.Combine(site, "index.html"), (UnixFileMode)0x1B6);
            System.IO.File.CreateSymbolicLink(Path.Combine(site, "ln"), "/etc/hosts");
            using var fixture = LoopbackFixture.Ssh(RealSftp());
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var session = await SharedSshSession.ConnectAsync("127.0.0.1", fixture.Port, "synthetic", "synthetic-only", (_, _) => Task.FromResult(true), ct.Token);
            using var sftp = await session.OpenFilesAsync(ct.Token);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await RootRelay.StartAsync(new SftpRelayFiles(sftp), shell, ct.Token, parent, account: Stranger);
            relay.Tools = shell.Tools;
            using var queue = new TransferQueue();
            var ui = new ScriptedInteraction();
            var root = new RootFileActions(relay, sftp, queue, ui, "测试", _ => { });
            async Task Done(int count)
            {
                await Pump(() => queue.Snapshot().Count == count && queue.Snapshot().All(s => s.State is TransferState.Completed or TransferState.Failed or TransferState.Uncertain), 60);
                Assert.All(queue.Snapshot(), s => Assert.True(s.State == TransferState.Completed, s.Message));
            }

            Assert.True(await root.UploadFolderAsync(dir, site, ct.Token));
            Assert.Contains(ui.Confirms, c => c.StartsWith("上传文件夹（root）", StringComparison.Ordinal) && c.Contains("2 个文件") && c.Contains("跳过 1 个"));
            await Done(1);
            string up = Path.Combine(dir, "site");
            Assert.Equal("<h1>首页</h1>", System.IO.File.ReadAllText(Path.Combine(up, "index.html")));
            Assert.Equal("body{}", System.IO.File.ReadAllText(Path.Combine(up, "css", "a b.css")));
            Assert.False(Path.Exists(Path.Combine(up, "ln")));
            Assert.Equal((UnixFileMode)0x1ED, RootRelayTests.Mode(Path.Combine(up, "css")));
            Assert.Equal((UnixFileMode)0x1A4, RootRelayTests.Mode(Path.Combine(up, "index.html")));
            Assert.Contains("已存在", (await Assert.ThrowsAsync<IOException>(() => root.UploadFolderAsync(dir, site, ct.Token))).Message);

            // Down: into a new folder here.
            System.IO.File.CreateSymbolicLink(Path.Combine(up, "to-etc"), "/etc");
            DirectoryLister none = (_, _, _) => throw new InvalidOperationException();
            var node = new FileNodeViewModel(new RemoteEntry(up, "site", true, false, false, 0), none, ct.Token);
            string into = Path.Combine(local, "down");
            Directory.CreateDirectory(into);
            Assert.True(await root.DownloadFolderAsync(node, into, ct.Token));
            Assert.Contains(ui.Confirms, c => c.StartsWith("下载文件夹（root）", StringComparison.Ordinal) && c.Contains("2 个文件") && c.Contains("跳过 1 个"));
            await Done(2);
            Assert.Equal("<h1>首页</h1>", System.IO.File.ReadAllText(Path.Combine(into, "site", "index.html")));
            Assert.Equal("body{}", System.IO.File.ReadAllText(Path.Combine(into, "site", "css", "a b.css")));
            Assert.False(Path.Exists(Path.Combine(into, "site", "to-etc")));
            Assert.Contains("已存在", (await Assert.ThrowsAsync<IOException>(() => root.DownloadFolderAsync(node, into, ct.Token))).Message);
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); Directory.Delete(local, true); }
    }

    /// <summary>Root unpacks only Studio's own archive (its SHA-256), only into a new folder: a staged archive that is not
    /// the one Studio made, or a name that is taken (also by a dangling link), leaves nothing behind.</summary>
    [Fact]
    public async Task RootUnpacksOnlyTheArchiveStudioMadeIntoANewFolder()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp(), local = Temp();
        try
        {
            string srv = Path.Combine(parent, "srv");
            Directory.CreateDirectory(srv);
            Directory.CreateDirectory(Path.Combine(local, "app", "conf"));
            System.IO.File.WriteAllText(Path.Combine(local, "app", "conf", "a.conf"), "a=1");
            string packed = Path.Combine(local, "app.tar.gz");
            await FileActions.PackAsync(Path.Combine(local, "app"), "app", FileActions.PlanLocal(Path.Combine(local, "app")), packed, new Progress<TransferProgress>(), CancellationToken.None);
            byte[] bytes = await System.IO.File.ReadAllBytesAsync(packed);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            async Task<string> Staged(byte[] content) { string s = relay.NewStaged(); await new LocalRelayFiles().WriteNewAsync(Path.Combine(relay.Staging, s), content, CancellationToken.None); return s; }
            var other = (byte[])bytes.Clone();
            other[^5] ^= 0x55;
            await Refused(async () => await relay.UnpackNewAsync(await Staged(other), srv, "app", other.Length, Sha(bytes), CancellationToken.None), "和 Studio 放进去的不一样");
            Assert.Empty(Directory.EnumerateFileSystemEntries(srv));
            System.IO.File.CreateSymbolicLink(Path.Combine(srv, "app"), Path.Combine(parent, "nothing"));
            await Refused(async () => await relay.UnpackNewAsync(await Staged(bytes), srv, "app", bytes.Length, Sha(bytes), CancellationToken.None), "同名的已经存在");
            Assert.False(Directory.Exists(Path.Combine(parent, "nothing")));
            System.IO.File.Delete(Path.Combine(srv, "app"));
            await relay.UnpackNewAsync(await Staged(bytes), srv, "app", bytes.Length, Sha(bytes), CancellationToken.None);
            Assert.Equal("a=1", System.IO.File.ReadAllText(Path.Combine(srv, "app", "conf", "a.conf")));
            await Refused(async () => await relay.UnpackNewAsync(await Staged(bytes), srv, "app", bytes.Length, Sha(bytes), CancellationToken.None), "同名的已经存在");
        }
        finally { Directory.Delete(parent, true); Directory.Delete(local, true); }
    }

    /// <summary>A folder of more than 2000 items is not handled in one go (as for the login account): refused before it is
    /// asked, nothing removed.</summary>
    [Fact]
    public async Task AFolderOfMoreThanTwoThousandItemsIsNotHandledInOneGo()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string big = Path.Combine(parent, "big");
            Directory.CreateDirectory(big);
            for (int i = 0; i < FileActions.MaxItems; i++) System.IO.File.WriteAllText(Path.Combine(big, i + ".log"), "");
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var ui = new ScriptedInteraction();
            var root = new RootFileActions(relay, null!, null!, ui, "测试", _ => { });
            DirectoryLister none = (_, _, _) => throw new InvalidOperationException();
            var node = new FileNodeViewModel(new RemoteEntry(big, "big", true, false, false, 0), none, CancellationToken.None);
            Assert.Contains("超过 2000 项", (await Assert.ThrowsAnyAsync<IOException>(() => root.DeleteAsync(node, CancellationToken.None))).Message);
            Assert.Empty(ui.Confirms);
            Assert.Equal(FileActions.MaxItems, Directory.EnumerateFiles(big).Count());
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A folder that grew past 2000 items after it was counted and confirmed is refused as such by root, before
    /// it is walked through (fingerprint, tree guard) and before anything is done.</summary>
    [Fact]
    public async Task AFolderThatGrewPastTheLimitAfterItWasCountedIsLeftAlone()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string logs = Path.Combine(parent, "logs");
            Directory.CreateDirectory(logs);
            System.IO.File.WriteAllText(Path.Combine(logs, "a.log"), "a");
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var tree = await relay.PlanAsync(logs, CancellationToken.None);
            Assert.Equal((0, 1), (tree.Directories, tree.Files)); // the folder itself is not counted
            for (int i = 0; i < FileActions.MaxItems; i++) System.IO.File.WriteAllText(Path.Combine(logs, i + ".log"), "");
            await Refused(() => relay.RemoveTreeAsync(logs, tree.Fingerprint, CancellationToken.None), "超过 2000 项");
            await Refused(() => relay.ChangeTreeModeAsync(logs, tree.Fingerprint, 0x1C0, 0x180, CancellationToken.None), "超过 2000 项");
            await Refused(() => relay.PackAsync(logs, tree.Fingerprint, 1, CancellationToken.None), "超过 2000 项");
            Assert.Equal(FileActions.MaxItems + 1, Directory.EnumerateFiles(logs).Count());
            Assert.Equal((UnixFileMode)0x1A4, Mode(Path.Combine(logs, "a.log")));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The directory guard passes only on what it read: where <c>ls</c> prints nothing for the directory, root
    /// does nothing there.</summary>
    [Fact]
    public async Task TheGuardPassesOnlyOnWhatItRead()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string www = Path.Combine(parent, "www");
            Directory.CreateDirectory(www);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            await relay.MakeDirectoryAsync(www, "a", CancellationToken.None);
            shell.EmptyLs = true;
            await Refused(() => relay.MakeDirectoryAsync(www, "b", CancellationToken.None), "登录账号（或其他人）能改动");
            await Refused(() => relay.CreateEmptyAsync(www, "c", CancellationToken.None), "登录账号（或其他人）能改动");
            Assert.Equal(["a"], Directory.EnumerateFileSystemEntries(www).Select(Path.GetFileName));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>As on a server, with a terminal that runs the line while Studio goes on: root's directory of the command is
    /// root's 0700 until it is handed over, so the account's look at <c>done</c> is refused while the line runs. That is
    /// "not yet", never a failure (alpha.22 failed every command so on a real server).</summary>
    [Fact]
    public async Task WhileRootsLineRunsItsDirectoryIsClosedAndThatIsNoFailure()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string www = Path.Combine(parent, "www");
            Directory.CreateDirectory(www);
            var files = new LocalRelayFiles();
            using var shell = new ShellTerminal(gnuFind: true) { Background = true, SlowId = "0.5" };
            await using var relay = await Start(parent, shell, CancellationToken.None, files);
            await relay.MakeDirectoryAsync(www, "a", CancellationToken.None);
            await relay.CreateEmptyAsync(www, "b", CancellationToken.None);
            Assert.True(Directory.Exists(Path.Combine(www, "a")));
            Assert.True(System.IO.File.Exists(Path.Combine(www, "b")));
            Assert.True(files.Denied >= 2, $"the account was refused {files.Denied} times");
            Assert.Equal(2, shell.Lines.Count);
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The account wins the race for root's new directory of a command: it renames it and puts its own in its
    /// place, with <c>out</c> a link it chose. Root sees that what it entered is not its own, empty, 0700 directory and
    /// writes nothing (the command never ends: said).</summary>
    [Fact]
    public async Task RootWritesNothingIntoADirectoryTheAccountPutInPlaceOfItsOwn()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string victim = Path.Combine(parent, "victim");
            System.IO.File.WriteAllText(victim, "keep");
            using var shell = new ShellTerminal(gnuFind: true) { SwapRootsDirectory = victim };
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(2);
            await Refused(() => relay.ListAsync(parent, CancellationToken.None), "没有在 2 秒内完成");
            await Assert.ThrowsAsync<CommitUncertainException>(() => relay.MakeDirectoryAsync(parent, "made", CancellationToken.None));
            var put = Directory.EnumerateDirectories(relay.Staging).Where(d => !d.EndsWith(".root", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, put.Count);
            Assert.All(put, d => Assert.Equal(["out"], Directory.EnumerateFileSystemEntries(d).Select(p => Path.GetFileName(p))));
            Assert.Equal(2, Directory.EnumerateDirectories(relay.Staging, "*.root").Count());
            Assert.Equal("keep", System.IO.File.ReadAllText(victim));
            Assert.False(Directory.Exists(Path.Combine(parent, "made")));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The same race with a link in place of root's directory, to an empty 0700 directory elsewhere that root
    /// owns: what root entered is not, by the kernel's path, its directory in the staging directory; nothing is written
    /// there and it is not handed over.</summary>
    [Fact]
    public async Task RootDoesNotWorkWhereALinkInPlaceOfItsDirectoryLeads()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string elsewhere = Path.Combine(parent, "usr-local-bin");
            Directory.CreateDirectory(elsewhere);
            System.IO.File.SetUnixFileMode(elsewhere, (UnixFileMode)0x1C0);
            using var shell = new ShellTerminal(gnuFind: true) { LinkRootsDirectory = elsewhere };
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(2);
            await Refused(() => relay.ListAsync(parent, CancellationToken.None), "没有在 2 秒内完成");
            Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>What the account put in place of a staged content (a FIFO, a link, a directory) is taken without being
    /// opened and refused at once: the terminal is not held, a device or another file is never read.</summary>
    [Fact]
    public async Task OnlyARegularFileIsTakenFromTheStagingDirectory()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string www = Path.Combine(parent, "www"), other = Path.Combine(parent, "other");
            Directory.CreateDirectory(www);
            System.IO.File.WriteAllText(other, "page");
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(20);
            string fifo = relay.NewStaged(), link = relay.NewStaged(), folder = relay.NewStaged();
            Assert.Equal(0, Mkfifo(Path.Combine(relay.Staging, fifo)));
            System.IO.File.CreateSymbolicLink(Path.Combine(relay.Staging, link), other);
            Directory.CreateDirectory(Path.Combine(relay.Staging, folder));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Refused(() => relay.InstallNewAsync(fifo, www, "a", 4, Sha("page"), CancellationToken.None), "和 Studio 放进去的不一样");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), watch.Elapsed.ToString());
            await Refused(() => relay.InstallNewAsync(link, www, "b", 4, Sha("page"), CancellationToken.None), "和 Studio 放进去的不一样");
            await Refused(() => relay.UnpackNewAsync(folder, www, "c", 4, Sha("page"), CancellationToken.None), "和 Studio 放进去的不一样");
            Assert.Empty(Directory.EnumerateFileSystemEntries(www));
            Assert.Equal("page", System.IO.File.ReadAllText(other));
        }
        finally { Directory.Delete(parent, true); }
    }

    static string Gid(string path)
    {
        using var ls = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/ls", ["-ldn", path]) { RedirectStandardOutput = true })!;
        string line = ls.StandardOutput.ReadToEnd();
        ls.WaitForExit();
        return line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[3];
    }

    /// <summary>A directory its group may write is refused only where the login account is in that group (as id -G says);
    /// a group id that only begins the same is another group.</summary>
    [Fact]
    public async Task AGroupCountsOnlyWhereTheAccountIsInIt()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string shared = Path.Combine(parent, "shared");
            Directory.CreateDirectory(shared);
            System.IO.File.SetUnixFileMode(shared, (UnixFileMode)0x1FD);
            string gid = Gid(shared);
            using var shell = new ShellTerminal(gnuFind: true) { Groups = "4242 4343" };
            await using var relay = await Start(parent, shell, CancellationToken.None);
            await relay.MakeDirectoryAsync(shared, "a", CancellationToken.None);
            shell.Groups = gid + "1 1" + gid;
            await relay.MakeDirectoryAsync(shared, "b", CancellationToken.None);
            foreach (string groups in new[] { $"4242 {gid} 4343", gid, $"4242 {gid}" })
            {
                shell.Groups = groups;
                await Refused(() => relay.MakeDirectoryAsync(shared, "c", CancellationToken.None), "登录账号（或其他人）能改动");
            }
            // Unknown groups: any group counts.
            shell.Groups = null;
            await Refused(() => relay.MakeDirectoryAsync(shared, "c", CancellationToken.None), "登录账号（或其他人）能改动");
            Assert.Equal(["a", "b"], Directory.EnumerateDirectories(shared).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The user's root shell may have errexit, nounset, noglob and pipefail on, and be an interactive bash with
    /// history expansion: the lines do the same (and the shell stays open).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRootShellsOwnOptionsDoNotMatter(bool interactive)
    {
        Assert.SkipWhen(!HasShell || interactive && !System.IO.File.Exists("/bin/bash"), "没有 /bin/sh 或 /bin/bash");
        string parent = Temp();
        try
        {
            string dir = Path.Combine(parent, "etc"), tree = Path.Combine(parent, "old");
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(Path.Combine(tree, "sub"));
            foreach (string name in new[] { ".hidden", "-dash", "a b", "x!y" }) System.IO.File.WriteAllText(Path.Combine(dir, name), "x");
            System.IO.File.WriteAllText(Path.Combine(tree, "sub", "f"), "f");
            using var shell = new ShellTerminal(gnuFind: false) { Prelude = "set -e\nset -u\nset -f\nset -o pipefail\n", Interactive = interactive };
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(30);
            Assert.Equal(0, await relay.ProbeAsync(CancellationToken.None));
            Assert.Equal(new[] { "-dash", ".hidden", "a b", "x!y" }, (await relay.ListAsync(dir, CancellationToken.None)).Select(e => e.Name).Order(StringComparer.Ordinal));
            await Refused(() => relay.RemoveAsync(Path.Combine(dir, "a b"), new RootItem(RootKind.Regular, 9), CancellationToken.None), "确认之后变了");
            await relay.RenameAsync(Path.Combine(dir, "x!y"), Seen(Path.Combine(dir, "x!y")), "y!x", CancellationToken.None);
            await relay.InstallNewAsync(await Stage(relay, "new"), dir, "new!", 3, Sha("new"), CancellationToken.None);
            var plan = await relay.PlanAsync(tree, CancellationToken.None);
            await relay.RemoveTreeAsync(tree, plan.Fingerprint, CancellationToken.None);
            Assert.False(Directory.Exists(tree));
            Assert.Equal("new", System.IO.File.ReadAllText(Path.Combine(dir, "new!")));
            Assert.True(System.IO.File.Exists(Path.Combine(dir, "y!x")));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A folder with another file system mounted in it (here a disk image, macOS) is not deleted, changed or
    /// packed by root: rm -rf, chmod and tar would go into that file system.</summary>
    [Fact]
    public async Task AFolderWithAnotherFileSystemInItIsNotHandled()
    {
        Assert.SkipWhen(!HasShell || !OperatingSystem.IsMacOS(), "需要 macOS 的 hdiutil");
        string parent = Temp();
        string tree = Path.Combine(parent, "data"), mount = Path.Combine(tree, "disk"), image = Path.Combine(parent, "disk.dmg");
        Directory.CreateDirectory(mount);
        System.IO.File.WriteAllText(Path.Combine(tree, "a"), "a");
        static int Run(params string[] args)
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/hdiutil", args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit();
            return p.ExitCode;
        }
        Assert.SkipWhen(Run("create", "-quiet", "-size", "2m", "-fs", "HFS+", "-volname", "ft", image) != 0, "hdiutil 不能建立磁盘映像");
        Assert.SkipWhen(Run("attach", "-quiet", "-nobrowse", "-noautoopen", "-mountpoint", mount, image) != 0, "hdiutil 不能挂载");
        try
        {
            System.IO.File.WriteAllText(Path.Combine(mount, "on-the-disk"), "x");
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            await Refused(() => relay.PlanAsync(tree, CancellationToken.None), "挂载着别的文件系统");
            await Refused(() => relay.RemoveTreeAsync(tree, new string('a', 64), CancellationToken.None), "挂载着别的文件系统");
            await Refused(() => relay.CompressAsync(tree, Folder, CancellationToken.None), "挂载着别的文件系统");
            Assert.True(System.IO.File.Exists(Path.Combine(mount, "on-the-disk")));
            Assert.True(System.IO.File.Exists(Path.Combine(tree, "a")));
        }
        finally { Run("detach", "-quiet", "-force", mount); Directory.Delete(parent, true); }
    }

    /// <summary>A regular file with another name (a hard link, which may be another file altogether) is not read or
    /// changed by root, alone or in a folder; removing or renaming a name is still done.</summary>
    [Fact]
    public async Task AFileWithAnotherNameIsNeitherReadNorChanged()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string secret = Path.Combine(parent, "shadow"), www = Path.Combine(parent, "www"), copy = Path.Combine(www, "notes.txt");
            Directory.CreateDirectory(www);
            System.IO.File.WriteAllText(secret, "root:hash:");
            System.IO.File.SetUnixFileMode(secret, (UnixFileMode)0x180);
            Assert.Equal(0, HardLink(secret, copy));
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            await Refused(() => relay.FetchAsync(copy, 10, CancellationToken.None), "硬链接");
            await Refused(() => relay.ChangeModeAsync(copy, Seen(copy), 0x1A4, CancellationToken.None), "硬链接");
            await Refused(() => relay.CompressAsync(www, Folder, CancellationToken.None), "硬链接");
            var plan = await relay.PlanAsync(www, CancellationToken.None);
            await Refused(() => relay.ChangeTreeModeAsync(www, plan.Fingerprint, 0x1ED, 0x1A4, CancellationToken.None), "硬链接");
            await Refused(() => relay.PackAsync(www, plan.Fingerprint, 10, CancellationToken.None), "硬链接");
            Assert.Equal((UnixFileMode)0x180, System.IO.File.GetUnixFileMode(secret));
            Assert.False(System.IO.File.Exists(Path.Combine(parent, "www.tar.gz")));
            await relay.RenameAsync(copy, Seen(copy), "old.txt", CancellationToken.None);
            await relay.RemoveAsync(Path.Combine(www, "old.txt"), Seen(Path.Combine(www, "old.txt")), CancellationToken.None);
            Assert.Equal("root:hash:", System.IO.File.ReadAllText(secret));
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); }
    }

    static int HardLink(string target, string name)
    {
        using var p = System.Diagnostics.Process.Start("/bin/ln", [target, name])!;
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>A root shell from su without "-" (LOGNAME still the account's, or functions exported into it) is not
    /// taken for root: the probe says to use su -.</summary>
    [Fact]
    public async Task ARootShellWithTheAccountsEnvironmentIsNotUsed()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            Assert.Equal(0, await relay.ProbeAsync(CancellationToken.None));
            shell.LogName = "someone-else";
            Assert.Contains("su -", (await Assert.ThrowsAsync<RelayException>(() => relay.ProbeAsync(CancellationToken.None))).Message);
            shell.LogName = null;
            shell.Env["BASH_FUNC_test%%"] = "() { return 0; }";
            Assert.Contains("导出的 shell 函数", (await Assert.ThrowsAsync<RelayException>(() => relay.ProbeAsync(CancellationToken.None))).Message);
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The account is quick when root hands its directory over and makes <c>done</c> a link to a directory of its
    /// choice: done is already there by then, and nothing is moved into that directory.</summary>
    [Fact]
    public async Task DoneIsInPlaceBeforeTheDirectoryIsHandedOver()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string cron = Path.Combine(parent, "cron.hourly");
            Directory.CreateDirectory(cron);
            using var shell = new ShellTerminal(gnuFind: true) { DoneLink = cron };
            await using var relay = await Start(parent, shell, CancellationToken.None);
            Assert.Equal(0, await relay.ProbeAsync(CancellationToken.None));
            Assert.Empty(await relay.ListAsync(cron, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(cron));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A line that stops after root made its directory (here: it was not what root made) leaves that directory
    /// closed to the account; it is removed all the same when it is empty, and the staging directory goes away.</summary>
    [Fact]
    public async Task WhatAStoppedLineLeftIsRemoved()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string victim = Path.Combine(parent, "victim");
            System.IO.File.WriteAllText(victim, "keep");
            using var shell = new ShellTerminal(gnuFind: true) { SwapRootsDirectory = victim };
            var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(1);
            await Assert.ThrowsAnyAsync<RelayException>(() => relay.ProbeAsync(CancellationToken.None));
            Assert.Contains(Directory.EnumerateDirectories(relay.Staging), d => d.EndsWith(".root", StringComparison.Ordinal));
            // Root's directory of a line that stopped before handing it over: closed to the account, removed when empty.
            string closed = Path.Combine(relay.Staging, "r9-0123abcd");
            Directory.CreateDirectory(closed);
            System.IO.File.SetUnixFileMode(closed, (UnixFileMode)0x1C0);
            await relay.DisposeAsync();
            Assert.False(Directory.Exists(relay.Staging));
            Assert.Equal("keep", System.IO.File.ReadAllText(victim));
        }
        finally { Directory.Delete(parent, true); }
    }

    // ---------- without a shell (also on Windows) ----------

    /// <summary>ls's mode text into bits (with setuid, setgid, sticky; S and T without x), and chmod's words that set the
    /// permission bits and keep the special ones.</summary>
    [Fact]
    public void ModesAreReadAndWrittenAsChmodTakesThem()
    {
        Assert.Equal(0x1EDu, RootRelay.ModeOf("drwxr-xr-x"));
        Assert.Equal(0x1EDu, RootRelay.ModeOf("drwxr-xr-x."));
        Assert.Equal(0x9EDu, RootRelay.ModeOf("-rwsr-xr-x"));
        Assert.Equal(0x9A4u, RootRelay.ModeOf("-rwSr--r--+"));
        Assert.Equal(0x5EDu, RootRelay.ModeOf("drwxr-sr-x"));
        Assert.Equal(0x3FFu, RootRelay.ModeOf("drwxrwxrwt"));
        Assert.Equal(0x3FEu, RootRelay.ModeOf("drwxrwxrwT"));
        Assert.Null(RootRelay.ModeOf("drwxr-xr-"));
        Assert.Null(RootRelay.ModeOf("drwtr-xr-x"));
        Assert.Null(RootRelay.ModeOf("-rwxr-xr-s"));
        Assert.Equal("a-rwx,u+rwx,g+rx,o+rx", RootRelay.Symbolic(0x1ED));
        Assert.Equal("a-rwx,u+rw", RootRelay.Symbolic(0x180));
        Assert.Equal("a-rwx", RootRelay.Symbolic(0));
        Assert.Equal("a-rwx,u+r,g+w,o+x", RootRelay.Symbolic(0x111)); // 421
    }

    /// <summary>Progress reported on the caller's thread (Progress&lt;T&gt; posts it later).</summary>
    sealed class Sync(Action report) : IProgress<TransferProgress> { public void Report(TransferProgress value) => report(); }

    /// <summary>What root counted: fingerprint, counts (the folder itself not counted) and, when asked, the paths; a cut
    /// list says so; anything else is not read.</summary>
    [Fact]
    public void ACountIsReadAsItIsWritten()
    {
        string hash = new('a', 64);
        var tree = RootTree.Parse(Encoding.ASCII.GetBytes(hash + "\n3 4 1 2 123456789012\n./x\0./x/a b\0"), names: true);
        Assert.Equal((2, 4, 1, 2, 123456789012L, hash, false), (tree.Directories, tree.Files, tree.Links, tree.Others, tree.Bytes, tree.Fingerprint, tree.Cut));
        Assert.Equal(["./x", "./x/a b"], tree.Paths);
        Assert.Empty(RootTree.Parse(Encoding.ASCII.GetBytes(hash + "\n1 0 0 0 0\n"), names: false).Paths);
        Assert.Throws<RelayException>(() => RootTree.Parse(Encoding.ASCII.GetBytes(hash + "\n1 0 0 0\n"), false));
        Assert.Throws<RelayException>(() => RootTree.Parse(Encoding.ASCII.GetBytes("abc\n1 0 0 0 0\n"), false));
        Assert.Throws<RelayException>(() => RootTree.Parse(Encoding.ASCII.GetBytes(hash + "\n0 0 0 0 0\n"), false));
        Assert.Throws<RelayException>(() => RootTree.Parse(Encoding.ASCII.GetBytes(hash + "\n1 0 0 0 -5\n"), false));
    }

    /// <summary>Root's archive of a folder is unpacked here only into a new folder: directories and regular files (a
    /// second name of a file is a copy of the first), no link or special file, nothing outside the folder or with a name
    /// this machine cannot take safely, at most 2000 entries.</summary>
    [Fact]
    public async Task ADownloadedFolderIsUnpackedOnlyIntoItsOwnNewFolder()
    {
        string work = Directory.CreateTempSubdirectory("ft-unpack-").FullName;
        try
        {
            string Archive(string file, params TarEntry[] entries)
            {
                string path = Path.Combine(work, file);
                using var output = System.IO.File.Create(path);
                using var gzip = new GZipStream(output, CompressionLevel.Fastest);
                using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
                foreach (var e in entries) tar.WriteEntry(e);
                return path;
            }
            PaxTarEntry Dir(string name) => new(TarEntryType.Directory, name);
            PaxTarEntry Plain(string name, string text) => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };
            var progress = new Progress<TransferProgress>();

            string good = Archive("good.tar.gz", Dir("./site/"), Dir("./site/css/"), Plain("./site/css/a.css", "a"), Plain("site/index.html", "i"),
                new PaxTarEntry(TarEntryType.HardLink, "./site/copy.html") { LinkName = "site/index.html" },
                new PaxTarEntry(TarEntryType.SymbolicLink, "./site/ln") { LinkName = "/etc/passwd" },
                new PaxTarEntry(TarEntryType.Fifo, "./site/pipe"),
                new PaxTarEntry(TarEntryType.HardLink, "./site/stolen") { LinkName = "/etc/passwd" });
            string into = Path.Combine(work, "a", "site");
            Directory.CreateDirectory(Path.Combine(work, "a"));
            await RootFileActions.UnpackLocalAsync(good, "site", into, progress, 2, CancellationToken.None);
            Assert.Equal(new[] { "copy.html", "css", "index.html" }, Directory.EnumerateFileSystemEntries(into).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal));
            Assert.Equal(("a", "i", "i"), (System.IO.File.ReadAllText(Path.Combine(into, "css", "a.css")), System.IO.File.ReadAllText(Path.Combine(into, "index.html")), System.IO.File.ReadAllText(Path.Combine(into, "copy.html"))));
            Assert.Contains("已存在", (await Assert.ThrowsAsync<IOException>(() => RootFileActions.UnpackLocalAsync(good, "site", into, progress, 2, CancellationToken.None))).Message);

            foreach (var (file, entry) in new (string, TarEntry)[]
            {
                ("outside.tar.gz", Plain("./other/x", "x")),
                ("elsewhere.tar.gz", Plain("./elsewhere/x", "x")),
                ("prefix.tar.gz", Plain("./sitemap/x", "x")),
                ("up.tar.gz", Plain("./site/../x", "x")),
                ("absolute.tar.gz", Plain("/site/x", "x")),
                ("unsafe.tar.gz", Plain("./site/con", "x")),
            })
            {
                string target = Path.Combine(work, Path.GetFileNameWithoutExtension(file), "site");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await Assert.ThrowsAsync<IOException>(() => RootFileActions.UnpackLocalAsync(Archive(file, Dir("./site/"), Plain("./site/first", "1"), entry), "site", target, progress, 1, CancellationToken.None));
                // Nothing at all: not the folder, not what came before the bad entry, not the hidden folder it was unpacked in.
                Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target)!));
            }
            string twice = Archive("twice.tar.gz", Dir("site/"), Plain("site/a", "first"), Plain("site/a", "second"));
            Directory.CreateDirectory(Path.Combine(work, "twice"));
            await Assert.ThrowsAsync<IOException>(() => RootFileActions.UnpackLocalAsync(twice, "site", Path.Combine(work, "twice", "site"), progress, 0, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(work, "twice")));
            // A folder of that name that appears while it is unpacked is not merged into.
            string meanwhile = Path.Combine(work, "meanwhile", "site");
            Directory.CreateDirectory(Path.GetDirectoryName(meanwhile)!);
            await Assert.ThrowsAnyAsync<IOException>(() => RootFileActions.UnpackLocalAsync(good, "site", meanwhile, new Sync(() => Directory.CreateDirectory(meanwhile)), 2, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(meanwhile));
            string many = Archive("many.tar.gz", [Dir("site/"), .. Enumerable.Range(0, FileActions.MaxItems + 1).Select(i => (TarEntry)Plain($"site/{i}", ""))]);
            Directory.CreateDirectory(Path.Combine(work, "many"));
            Assert.Contains("超过", (await Assert.ThrowsAsync<IOException>(() => RootFileActions.UnpackLocalAsync(many, "site", Path.Combine(work, "many", "site"), progress, 0, CancellationToken.None))).Message);
        }
        finally { Directory.Delete(work, true); }
    }
}
