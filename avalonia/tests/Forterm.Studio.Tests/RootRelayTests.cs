using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>"root 模式" (alpha.22): the command lines Studio types into a terminal that the user switched to root, run by a
/// real /bin/sh in temporary directories, with stand-ins for <c>id</c> (the user the terminal says it is) and, where asked,
/// GNU find's -printf (macOS has neither; servers do). The file channel's part is the local file system here, and OpenSSH's
/// own sftp-server where it is installed. Nothing here is root, and nothing leaves 127.0.0.1.</summary>
public sealed class RootRelayTests
{
    internal static bool HasShell => !OperatingSystem.IsWindows() && File.Exists("/bin/sh");
    /// <summary>The login account as root's directory checks see it in tests: nobody (the test's directories are the test
    /// user's own, which root mode refuses to work in).</summary>
    internal const long Stranger = 2147000001;
    internal static readonly Lazy<long> Uid = new(() => long.Parse(RunText("/usr/bin/id", "-u").Trim(), System.Globalization.CultureInfo.InvariantCulture));
    internal static string? SftpServer() => new[] { "/usr/libexec/sftp-server", "/usr/lib/openssh/sftp-server", "/usr/libexec/openssh/sftp-server", "/usr/lib/ssh/sftp-server" }.FirstOrDefault(File.Exists);

    static string RunText(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return text;
    }

    /// <summary>A temporary directory by its real path (macOS: /private/var, as the sftp-server reports it).</summary>
    internal static string Temp()
    {
        string dir = Directory.CreateTempSubdirectory("ft-root-").FullName;
        dir = Path.GetFullPath(new DirectoryInfo(dir).ResolveLinkTarget(true)?.FullName ?? dir);
        if (OperatingSystem.IsMacOS() && dir.StartsWith("/var/", StringComparison.Ordinal)) dir = "/private" + dir;
        return dir;
    }

    internal static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    internal static string Sha(string text) => Sha(Encoding.UTF8.GetBytes(text));
    internal static UnixFileMode Mode(string path) => File.GetUnixFileMode(path) & (UnixFileMode)0x1FF;

    /// <summary>The terminal a test types into: /bin/sh -c for each line (or an interactive bash reading it, as a user's
    /// shell does: history expansion on), with <c>id -u</c> saying <see cref="User"/> and <c>id -G -- account</c> saying
    /// <see cref="Groups"/>.</summary>
    internal sealed class ShellTerminal : IRelayTerminal, IDisposable
    {
        readonly string bin = Directory.CreateTempSubdirectory("ft-root-bin-").FullName;
        /// <summary>Root's tools for <see cref="RootRelay.Tools"/>: the stand-ins, then the system's.</summary>
        public string Tools => bin + ":/usr/bin:/bin:/usr/sbin:/sbin";
        /// <summary>The login account the guard is given (<see cref="Stranger"/>), and its groups (null: no such user).</summary>
        public string Account { get; set; } = Stranger.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public string? Groups { get; set; }
        /// <summary>The account wins the race: root's new directory of a command is renamed and the account's own put in its
        /// place, with <c>out</c> a link to this path.</summary>
        public string? SwapRootsDirectory { get; set; }
        /// <summary>The same race, with a link in its place to an empty directory of this path (0700, the test's own: what
        /// root would see of an empty root-owned directory elsewhere).</summary>
        public string? LinkRootsDirectory { get; set; }
        /// <summary>An interactive bash reads the line (history expansion, the user's options).</summary>
        public bool Interactive { get; set; }
        /// <summary>LOGNAME in root's shell (null: the test's own, which is what id -un says).</summary>
        public string? LogName { get; set; }
        /// <summary>More of root's environment (what su without "-" keeps).</summary>
        public Dictionary<string, string> Env { get; } = new();
        /// <summary>The account is quick when root hands its directory over: when <c>.</c> is chowned, <c>done</c> becomes a
        /// link to this directory if it is not there yet.</summary>
        public string? DoneLink { get; set; }
        public List<string> Lines { get; } = new();
        /// <summary>What the terminal says it is: "0" is root.</summary>
        public string User { get; set; } = "0";
        /// <summary>The line is typed and nothing runs (a bastion that drops it, a shell that hangs).</summary>
        public bool Swallow { get; set; }
        /// <summary>Not typed at all: the reason the terminal gives.</summary>
        public string? Refuse { get; set; }
        /// <summary>Lines the shell has read before (root's .bashrc: aliases).</summary>
        public string Prelude { get; set; } = "";
        /// <summary>As a real terminal: the line is typed and the shell runs it while Studio goes on (polls); without it the
        /// test's terminal returns when the line has ended (or after <see cref="Hung"/>, when it is stopped).</summary>
        public bool Background { get; set; }
        /// <summary>Seconds <c>id -u</c> takes (root's line asks it in its own directory, before and after the operation).</summary>
        public string? SlowId { get; set; }
        /// <summary><c>ls -dn .</c> prints nothing (a tool that fails without a word).</summary>
        public bool EmptyLs { get; set; }
        /// <summary>A line that blocks (root opening a FIFO) is stopped after this, so a test fails instead of waiting for ever.</summary>
        static readonly TimeSpan Hung = TimeSpan.FromSeconds(60);
        readonly List<Process> running = new();

        public ShellTerminal(bool gnuFind)
        {
            Write("id", "#!/bin/sh\nif [ -n \"$RELAY_SLOW_ID\" ] && [ \"$1\" = -u ]; then sleep \"$RELAY_SLOW_ID\"; fi\nif [ \"$1\" = -u ]; then echo \"$RELAY_UID\"\n"
                + "elif [ \"$1\" = -G ] && [ \"$2\" = -- ] && [ \"$3\" = \"$RELAY_ACCOUNT\" ]; then if [ -n \"$RELAY_GROUPS\" ]; then echo \"$RELAY_GROUPS\"; else echo \"id: $3: no such user\" >&2; exit 1; fi\n"
                + "else exec /usr/bin/id \"$@\"; fi\n");
            Write("ls", "#!/bin/sh\nif [ -n \"$RELAY_LS_EMPTY\" ] && [ $# = 2 ] && [ \"$1\" = -dn ] && [ \"$2\" = . ]; then exit 0; fi\nexec /bin/ls \"$@\"\n");
            Write("chown", "#!/bin/sh\nfor a in \"$@\"; do if [ \"$a\" = . ] && [ -n \"$RELAY_DONE_LINK\" ] && [ ! -e done ] && [ ! -L done ]; then /bin/ln -s \"$RELAY_DONE_LINK\" done; fi; done\n"
                + "for c in /usr/sbin/chown /bin/chown /usr/bin/chown; do [ -x \"$c\" ] && exec \"$c\" \"$@\"; done; exit 1\n");
            Write("mkdir", "#!/bin/sh\nif [ -n \"$RELAY_SWAP\" ] && [ \"$1\" = -m ] && [ \"$2\" = 700 ]; then case \"$3\" in ./r*) /bin/mkdir -m 700 \"$3\" && /bin/mv \"$3\" \"$3.root\" && /bin/mkdir \"$3\" && /bin/ln -s \"$RELAY_SWAP\" \"$3/out\"; exit $?;; esac; fi\n"
                + "if [ -n \"$RELAY_SWAP_LINK\" ] && [ \"$1\" = -m ] && [ \"$2\" = 700 ]; then case \"$3\" in ./r*) /bin/mkdir -m 700 \"$3\" && /bin/mv \"$3\" \"$3.root\" && /bin/ln -s \"$RELAY_SWAP_LINK\" \"$3\"; exit $?;; esac; fi\nexec /bin/mkdir \"$@\"\n");
            if (gnuFind) Write("find", $"#!/bin/sh\nexec '{Paths.Python}' '{Path.Combine(Paths.Root, "tooling", "gnu_find_shim.py")}' \"$@\"\n");
        }

        void Write(string name, string script)
        {
            string path = Path.Combine(bin, name);
            File.WriteAllText(path, script);
            File.SetUnixFileMode(path, (UnixFileMode)0x1ED);
        }

        public string Title => "测试终端";

        public async Task<string?> TypeAsync(string line, CancellationToken ct)
        {
            Lines.Add(line);
            if (Refuse != null) return Refuse;
            if (Swallow) return null;
            var start = new ProcessStartInfo(Interactive ? "/bin/bash" : "/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = Interactive };
            if (Interactive) { start.ArgumentList.Add("--norc"); start.ArgumentList.Add("--noprofile"); start.ArgumentList.Add("-i"); }
            else { start.ArgumentList.Add("-c"); start.ArgumentList.Add(Prelude + line); }
            start.Environment["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");
            start.Environment["RELAY_UID"] = User;
            start.Environment["RELAY_ACCOUNT"] = Account;
            start.Environment["RELAY_GROUPS"] = Groups ?? "";
            if (SwapRootsDirectory != null) start.Environment["RELAY_SWAP"] = SwapRootsDirectory;
            if (DoneLink != null) start.Environment["RELAY_DONE_LINK"] = DoneLink;
            if (LinkRootsDirectory != null) start.Environment["RELAY_SWAP_LINK"] = LinkRootsDirectory;
            if (LogName != null) start.Environment["LOGNAME"] = LogName;
            foreach (var (k, v) in Env) start.Environment[k] = v;
            if (SlowId != null) start.Environment["RELAY_SLOW_ID"] = SlowId;
            if (EmptyLs) start.Environment["RELAY_LS_EMPTY"] = "1";
            var sh = Process.Start(start)!;
            var drain = Task.WhenAll(sh.StandardOutput.ReadToEndAsync(CancellationToken.None), sh.StandardError.ReadToEndAsync(CancellationToken.None));
            if (Interactive) { await sh.StandardInput.WriteAsync(Prelude + line + "\nexit\n"); sh.StandardInput.Close(); }
            if (Background) { lock (running) running.Add(sh); return null; }
            try
            {
                try { await sh.WaitForExitAsync(ct).WaitAsync(Hung, ct); }
                catch (TimeoutException) { Stop(sh); }
                try { await drain.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            }
            finally { sh.Dispose(); }
            return null;
        }

        /// <summary>The shell and every process it started (a subshell blocked on a FIFO holds the output open).</summary>
        static void Stop(Process sh)
        {
            try { if (!sh.HasExited) sh.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        public void Dispose()
        {
            lock (running)
            {
                foreach (var sh in running) { Stop(sh); sh.WaitForExit(5000); sh.Dispose(); }
                running.Clear();
            }
            try { Directory.Delete(bin, true); } catch (IOException) { }
        }
    }

    /// <summary>The file channel's part on the local file system, as the test's own user.</summary>
    internal sealed class LocalRelayFiles : IRelayFiles
    {
        /// <summary>Who the file channel says owns what (the test's own user unless a test pretends otherwise).</summary>
        public long Owner { get; init; } = Uid.Value;
        /// <summary>The mode a new directory gets (a server that does not take the requested 0700).</summary>
        public UnixFileMode MakeMode { get; init; } = (UnixFileMode)0x1C0;
        /// <summary>The boot id the file channel reads (null: there is none, as on macOS).</summary>
        public string? Boot { get; init; }
        /// <summary>As on a server, where root's directory of a command (0700, root's) is closed to the login account until
        /// it is handed over: here, until <c>done</c> is in it. Tests run as one user and would not see that otherwise.</summary>
        public bool RootsDirectoriesClosed { get; init; } = true;

        readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> handedOver = new(StringComparer.Ordinal);

        /// <summary>Root's directory of a command, not handed over yet: new (r…, 0700) and no done seen in it so far.</summary>
        bool IsClosed(string? dir)
        {
            if (!RootsDirectoriesClosed || dir == null || handedOver.ContainsKey(dir) || !Directory.Exists(dir) || new FileInfo(dir).LinkTarget != null) return false;
            if (!System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(dir), "^r[0-9]+-[0-9a-f]{8}$") || (File.GetUnixFileMode(dir) & (UnixFileMode)0x1FF) != (UnixFileMode)0x1C0) return false;
            if (File.Exists(Path.Combine(dir, "done"))) { handedOver[dir] = true; return false; }
            return true;
        }

        /// <summary>How often the account was refused a look into root's directory of a running command.</summary>
        public int Denied => Volatile.Read(ref denied);
        int denied;

        void Closed(string path)
        {
            if (IsClosed(Path.GetDirectoryName(path))) { Interlocked.Increment(ref denied); throw new UnauthorizedAccessException("Permission denied: " + path); }
        }

        public Task<string> HomeAsync(CancellationToken ct) => throw new RelayException("没有家目录");
        public Task<RelayNode?> StatAsync(string path, CancellationToken ct)
        {
            Closed(path);
            var info = new FileInfo(path);
            bool link = info.LinkTarget != null;
            if (!link && !info.Exists && !Directory.Exists(path)) return Task.FromResult<RelayNode?>(null);
            bool directory = !link && Directory.Exists(path);
            return Task.FromResult<RelayNode?>(new RelayNode(directory, link, Owner, link ? 0x1FFu : (uint)File.GetUnixFileMode(path), directory ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path)));
        }
        public Task MakeDirectoryAsync(string path, CancellationToken ct) { Directory.CreateDirectory(path); File.SetUnixFileMode(path, MakeMode); return Task.CompletedTask; }
        public Task SetModeAsync(string path, uint mode, CancellationToken ct) { File.SetUnixFileMode(path, (UnixFileMode)mode); return Task.CompletedTask; }
        public async Task WriteNewAsync(string path, byte[] content, CancellationToken ct) { await using var f = new FileStream(path, FileMode.CreateNew); await f.WriteAsync(content, ct); }
        public async Task<byte[]> ReadAsync(string path, int max, CancellationToken ct)
        {
            if (path == "/proc/sys/kernel/random/boot_id" && Boot != null) return Encoding.ASCII.GetBytes(Boot + "\n");
            Closed(path);
            var bytes = await File.ReadAllBytesAsync(path, ct);
            return bytes.Length > max ? throw new IOException("超过上限") : bytes;
        }
        public Task DeleteAsync(string path, CancellationToken ct) { if (!File.Exists(path) && new FileInfo(path).LinkTarget == null) throw new FileNotFoundException(path); File.Delete(path); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> NamesAsync(string directory, CancellationToken ct)
        {
            if (IsClosed(directory)) { Interlocked.Increment(ref denied); throw new UnauthorizedAccessException("Permission denied: " + directory); }
            return Task.FromResult<IReadOnlyList<string>>(Directory.EnumerateFileSystemEntries(directory).Select(p => Path.GetFileName(p)).ToList());
        }
        public Task RemoveDirectoryAsync(string path, CancellationToken ct) { Directory.Delete(path); return Task.CompletedTask; }
    }

    internal static async Task<RootRelay> Start(string parent, ShellTerminal shell, CancellationToken ct, LocalRelayFiles? files = null, long account = Stranger)
    {
        var relay = await RootRelay.StartAsync(files ?? new LocalRelayFiles(), shell, ct, parent, account: account);
        relay.Tools = shell.Tools;
        return relay;
    }

    internal static string[] Left(RootRelay relay) => Directory.EnumerateFileSystemEntries(relay.Staging).Select(p => Path.GetFileName(p)!).Order().ToArray();

    /// <summary>The staging directory is the login account's alone (0700, under a 0700 folder), nothing is typed to make it,
    /// staging directories a day old are removed and others are not, and it goes away at the end.</summary>
    [Fact]
    public async Task TheStagingDirectoryIsTheAccountsAloneAndGoesAway()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string top = Path.Combine(parent, RootRelay.Folder);
            Directory.CreateDirectory(top);
            File.SetUnixFileMode(top, (UnixFileMode)0x1ED);
            string old = Path.Combine(top, "0123456789abcdef"), recent = Path.Combine(top, "fedcba9876543210"), other = Path.Combine(top, "keep-me");
            foreach (var d in new[] { old, recent, other }) Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(old, "1.out"), "x");
            Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
            Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-2));
            using var shell = new ShellTerminal(gnuFind: true);
            // A file channel whose new directories come out 0755: the staging directory is made the account's alone all the same.
            var relay = await Start(parent, shell, CancellationToken.None, new LocalRelayFiles { MakeMode = (UnixFileMode)0x1ED });
            Assert.Empty(shell.Lines);
            Assert.StartsWith(top + "/", relay.Staging, StringComparison.Ordinal);
            Assert.Equal((UnixFileMode)0x1C0, Mode(relay.Staging));
            Assert.Equal((UnixFileMode)0x1C0, Mode(top));
            Assert.Equal(["token"], Left(relay));
            Assert.False(Directory.Exists(old));
            Assert.True(Directory.Exists(recent));
            Assert.True(Directory.Exists(other));
            Assert.Equal(Uid.Value, relay.Owner);
            await relay.DisposeAsync();
            Assert.False(Directory.Exists(relay.Staging));
            await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync("/", CancellationToken.None));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A directory as root sees it: every kind of name (spaces, quotes, tabs, a leading dash, hidden), links not
    /// followed, with GNU find (times too) and without it (POSIX sh, test and ls); only the token is left behind.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADirectoryIsListedAsRootSeesIt(bool gnuFind)
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp(), dir = Path.Combine(parent, "受保护 it's");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            Directory.CreateDirectory(Path.Combine(parent, "empty"));
            File.WriteAllText(Path.Combine(dir, "plain.txt"), "12345");
            foreach (var name in new[] { "with space", "it's", "tab\there", ".hidden", "-dash", "中文名" }) File.WriteAllText(Path.Combine(dir, name), "x");
            File.CreateSymbolicLink(Path.Combine(dir, "ln"), Path.Combine(dir, "sub"));
            using var shell = new ShellTerminal(gnuFind);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var entries = await relay.ListAsync(dir, CancellationToken.None);
            Assert.Equal(new[] { "-dash", ".hidden", "it's", "ln", "plain.txt", "sub", "tab\there", "with space", "中文名" }.Order(StringComparer.Ordinal), entries.Select(e => e.Name).Order(StringComparer.Ordinal));
            Assert.Equal("sub", entries[0].Name);
            var plain = entries.Single(e => e.Name == "plain.txt");
            Assert.Equal((true, false, false, 5L, dir + "/plain.txt"), (plain.Regular, plain.Directory, plain.Link, plain.Size, plain.Path));
            var ln = entries.Single(e => e.Name == "ln");
            Assert.Equal((false, true, false), (ln.Directory, ln.Link, ln.Regular));
            Assert.True(entries.Single(e => e.Name == "sub").Directory);
            Assert.Equal(gnuFind, plain.Modified != null);
            if (gnuFind) Assert.InRange(plain.Modified!.Value, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));
            Assert.Empty(await relay.ListAsync(Path.Combine(parent, "empty"), CancellationToken.None));
            Assert.Contains("目录不存在", (await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(Path.Combine(parent, "nowhere"), CancellationToken.None))).Message);
            Assert.Contains("目录不存在", (await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(Path.Combine(dir, "ln"), CancellationToken.None))).Message);
            Assert.Equal(4, shell.Lines.Count);
            Assert.All(shell.Lines, l => Assert.StartsWith(" ( set -C; set +euf; ", l, StringComparison.Ordinal));
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>Root copies a regular file for the login account (its own, 0600); a link or a directory is not read.</summary>
    [Fact]
    public async Task OnlyARegularFileIsRead()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string file = Path.Combine(parent, "secret conf");
            File.WriteAllText(file, "a=1\n");
            File.CreateSymbolicLink(Path.Combine(parent, "ln"), file);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            string staged = await relay.FetchAsync(file, 4, CancellationToken.None);
            string copy = Path.Combine(relay.Staging, staged);
            Assert.Equal("a=1\n", File.ReadAllText(copy));
            Assert.Equal((UnixFileMode)0x180, Mode(copy));
            await relay.ReleaseAsync(staged);
            Assert.False(File.Exists(copy));
            Assert.Contains("不是普通文件", (await Assert.ThrowsAsync<RelayException>(() => relay.FetchAsync(Path.Combine(parent, "ln"), 0, CancellationToken.None))).Message);
            Assert.Contains("不是普通文件", (await Assert.ThrowsAsync<RelayException>(() => relay.FetchAsync(parent, 0, CancellationToken.None))).Message);
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A new file is put only where its name is free (also not a dangling link), created exclusively, 0644.</summary>
    [Fact]
    public async Task ANewFileIsNeverPutOverAnother()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string dir = Path.Combine(parent, "etc");
            Directory.CreateDirectory(dir);
            File.CreateSymbolicLink(Path.Combine(dir, "dangling"), Path.Combine(parent, "nothing"));
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var files = new LocalRelayFiles();
            // Each staged content is used once (root takes it into its own directory), as Studio does.
            async Task<string> Fresh() { string s = relay.NewStaged(); await files.WriteNewAsync(Path.Combine(relay.Staging, s), Encoding.UTF8.GetBytes("新内容"), CancellationToken.None); return s; }
            string staged = await Fresh();
            await relay.InstallNewAsync(staged, dir, "app it's.conf", 9, Sha("新内容"), CancellationToken.None);
            Assert.Equal("新内容", File.ReadAllText(Path.Combine(dir, "app it's.conf")));
            Assert.Equal((UnixFileMode)0x1A4, Mode(Path.Combine(dir, "app it's.conf")));
            File.WriteAllText(Path.Combine(dir, "app it's.conf"), "kept");
            Assert.Contains("同名的已经存在", (await Assert.ThrowsAsync<RelayException>(async () => await relay.InstallNewAsync(await Fresh(), dir, "app it's.conf", 9, Sha("新内容"), CancellationToken.None))).Message);
            Assert.Equal("kept", File.ReadAllText(Path.Combine(dir, "app it's.conf")));
            Assert.Contains("同名的已经存在", (await Assert.ThrowsAsync<RelayException>(async () => await relay.InstallNewAsync(await Fresh(), dir, "dangling", 9, Sha("新内容"), CancellationToken.None))).Message);
            Assert.False(File.Exists(Path.Combine(parent, "nothing")));
            await Assert.ThrowsAsync<InvalidDataException>(() => relay.InstallNewAsync(staged, dir, "a/b", 9, Sha("新内容"), CancellationToken.None));
            await relay.MakeDirectoryAsync(dir, "新目录", CancellationToken.None);
            Assert.Equal((UnixFileMode)0x1ED, Mode(Path.Combine(dir, "新目录")));
            await relay.CreateEmptyAsync(dir, "empty.txt", CancellationToken.None);
            Assert.Equal(0, new FileInfo(Path.Combine(dir, "empty.txt")).Length);
            Assert.Contains("同名的已经存在", (await Assert.ThrowsAsync<RelayException>(() => relay.CreateEmptyAsync(dir, "empty.txt", CancellationToken.None))).Message);
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A save replaces only the version that was opened, only with what was staged, keeps the file's mode, and
    /// leaves nothing beside it.</summary>
    [Fact]
    public async Task ASaveReplacesOnlyTheVersionThatWasOpened()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string dir = Path.Combine(parent, "conf"), file = Path.Combine(dir, "my.cnf");
            Directory.CreateDirectory(dir);
            File.WriteAllText(file, "old\n");
            File.SetUnixFileMode(file, (UnixFileMode)0x1A0);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var files = new LocalRelayFiles();
            async Task<string> Stage(string text) { string s = relay.NewStaged(); await files.WriteNewAsync(Path.Combine(relay.Staging, s), Encoding.UTF8.GetBytes(text), CancellationToken.None); return s; }
            Assert.Contains("被改过", (await Assert.ThrowsAsync<RelayException>(async () => await relay.ReplaceAsync(await Stage("new\n"), file, Sha("other\n"), Sha("new\n"), 4, CancellationToken.None))).Message);
            Assert.Contains("和 Studio 放进去的不一样", (await Assert.ThrowsAsync<RelayException>(async () => await relay.ReplaceAsync(await Stage("new\n"), file, Sha("old\n"), Sha("newer\n"), 4, CancellationToken.None))).Message);
            Assert.Equal("old\n", File.ReadAllText(file));
            string staged = await Stage("new\n");
            await relay.ReplaceAsync(staged, file, Sha("old\n"), Sha("new\n"), 4, CancellationToken.None);
            Assert.Equal("new\n", File.ReadAllText(file));
            Assert.Equal((UnixFileMode)0x1A0, Mode(file));
            Assert.Equal(["my.cnf"], Directory.EnumerateFileSystemEntries(dir).Select(p => Path.GetFileName(p)));
            Assert.Contains("不是普通文件", (await Assert.ThrowsAsync<RelayException>(async () => await relay.ReplaceAsync(await Stage("new\n"), dir, Sha("old\n"), Sha("new\n"), 4, CancellationToken.None))).Message);
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The staging directory is the login account's: what it swaps in there after staging (a link to another of
    /// root's files) is never published or saved, and nothing is left beside the target.</summary>
    [Fact]
    public async Task WhatTheAccountSwapsInIsNeverPublished()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string dir = Path.Combine(parent, "www"), secret = Path.Combine(parent, "shadow"), file = Path.Combine(dir, "index.conf");
            Directory.CreateDirectory(dir);
            File.WriteAllText(secret, "root:secret-hash:\n");
            File.WriteAllText(file, "old\n");
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var files = new LocalRelayFiles();
            async Task<string> Swapped(string text)
            {
                string staged = relay.NewStaged(), path = Path.Combine(relay.Staging, staged);
                await files.WriteNewAsync(path, Encoding.UTF8.GetBytes(text), CancellationToken.None);
                File.Delete(path);
                File.CreateSymbolicLink(path, secret);
                return staged;
            }
            var install = await Assert.ThrowsAsync<RelayException>(async () => await relay.InstallNewAsync(await Swapped("page"), dir, "new.conf", 4, Sha("page"), CancellationToken.None));
            Assert.Contains("和 Studio 放进去的不一样", install.Message);
            Assert.False(File.Exists(Path.Combine(dir, "new.conf")));
            var save = await Assert.ThrowsAsync<RelayException>(async () => await relay.ReplaceAsync(await Swapped("new\n"), file, Sha("old\n"), Sha("new\n"), 4, CancellationToken.None));
            Assert.Contains("和 Studio 放进去的不一样", save.Message);
            Assert.Equal("old\n", File.ReadAllText(file));
            Assert.Equal(["index.conf"], Directory.EnumerateFileSystemEntries(dir).Select(p => Path.GetFileName(p)));
            Assert.Equal("root:secret-hash:\n", File.ReadAllText(secret));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>Root's aliases (RHEL's cp -i, mv -i, rm -i; any) do not apply, and nothing waits for an answer.</summary>
    [Fact]
    public async Task RootsAliasesDoNotApply()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            string dir = Path.Combine(parent, "conf"), file = Path.Combine(dir, "a.conf");
            Directory.CreateDirectory(dir);
            File.WriteAllText(file, "old\n");
            using var shell = new ShellTerminal(gnuFind: false) { Prelude = "alias cp='cp -i'\nalias mv='mv -i'\nalias rm='rm -i'\nalias cat='cat -n'\nalias ls='ls -F'\nalias find='false'\n" };
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(20);
            var files = new LocalRelayFiles();
            string staged = relay.NewStaged();
            await files.WriteNewAsync(Path.Combine(relay.Staging, staged), Encoding.UTF8.GetBytes("new\n"), CancellationToken.None);
            await relay.ReplaceAsync(staged, file, Sha("old\n"), Sha("new\n"), 4, CancellationToken.None);
            Assert.Equal("new\n", File.ReadAllText(file));
            string copy = await relay.FetchAsync(file, 4, CancellationToken.None);
            Assert.Equal("new\n", File.ReadAllText(Path.Combine(relay.Staging, copy)));
            Assert.Equal(["a.conf"], (await relay.ListAsync(dir, CancellationToken.None)).Select(e => e.Name));
            string again = relay.NewStaged();
            await files.WriteNewAsync(Path.Combine(relay.Staging, again), Encoding.UTF8.GetBytes("new\n"), CancellationToken.None);
            await relay.InstallNewAsync(again, dir, "b.conf", 4, Sha("new\n"), CancellationToken.None);
            Assert.Equal("new\n", File.ReadAllText(Path.Combine(dir, "b.conf")));
            Assert.Equal(["a.conf", "b.conf"], Directory.EnumerateFileSystemEntries(dir).Select(p => Path.GetFileName(p)!).Order());
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A path or name with a control character is never typed; a terminal that is not root stops every command;
    /// one that refuses to type says why.</summary>
    [Fact]
    public async Task WhatIsNeverTypedOrNotTakenFromAnotherUser()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            Assert.Contains("控制字符", (await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(parent + "/a\nb", CancellationToken.None))).Message);
            Assert.Contains("控制字符", (await Assert.ThrowsAsync<RelayException>(() => relay.FetchAsync(parent + "/a\u001b[2Jb", 0, CancellationToken.None))).Message);
            await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync("relative", CancellationToken.None));
            await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(parent + "/../etc", CancellationToken.None));
            Assert.Empty(shell.Lines);
            Assert.Equal(0, await relay.ProbeAsync(CancellationToken.None));
            shell.User = "1000";
            Assert.Equal(1000, await relay.ProbeAsync(CancellationToken.None));
            var notRoot = await Assert.ThrowsAsync<RelayNotRootException>(() => relay.ListAsync(parent, CancellationToken.None));
            Assert.Contains("su -", notRoot.Message);
            shell.User = "0";
            shell.Refuse = "不在提示符";
            Assert.Equal("不在提示符", (await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(parent, CancellationToken.None))).Message);
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The user is checked before the operation: a terminal that left su runs none of it (also not where the
    /// login account could write), and says so.</summary>
    [Fact]
    public async Task NothingRunsAsAnotherUser()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            using var shell = new ShellTerminal(gnuFind: true) { User = "1000" };
            await using var relay = await Start(parent, shell, CancellationToken.None);
            var files = new LocalRelayFiles();
            string staged = relay.NewStaged();
            await files.WriteNewAsync(Path.Combine(relay.Staging, staged), Encoding.UTF8.GetBytes("x"), CancellationToken.None);
            await Assert.ThrowsAsync<RelayNotRootException>(() => relay.MakeDirectoryAsync(parent, "made", CancellationToken.None));
            await Assert.ThrowsAsync<RelayNotRootException>(() => relay.CreateEmptyAsync(parent, "empty", CancellationToken.None));
            await Assert.ThrowsAsync<RelayNotRootException>(() => relay.InstallNewAsync(staged, parent, "installed", 1, Sha("x"), CancellationToken.None));
            Assert.Equal([RootRelay.Folder], Directory.EnumerateFileSystemEntries(parent).Select(p => Path.GetFileName(p)));
            Assert.Equal([staged, "token"], Left(relay).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>Root goes on only in a staging directory that is the login account's and holds the token: one that is not
    /// the account's (owner), or that was swapped for a link to another directory, gets nothing written into it.</summary>
    [Fact]
    public async Task RootWritesOnlyIntoTheAccountsOwnStagingDirectory()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            using var shell = new ShellTerminal(gnuFind: true);
            await using (var stranger = await Start(parent, shell, CancellationToken.None, new LocalRelayFiles { Owner = Uid.Value + 1 }))
            {
                stranger.Limit = TimeSpan.FromSeconds(1);
                Assert.Contains("没有在 1 秒内完成", (await Assert.ThrowsAsync<RelayException>(() => stranger.ListAsync(parent, CancellationToken.None))).Message);
                Assert.Equal(["token"], Left(stranger));
            }
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(1);
            string elsewhere = Path.Combine(parent, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            Directory.Move(relay.Staging, relay.Staging + ".moved");
            Directory.CreateSymbolicLink(relay.Staging, elsewhere);
            await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(parent, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
            Assert.Equal(["token"], Directory.EnumerateFileSystemEntries(relay.Staging + ".moved").Select(p => Path.GetFileName(p)));
            File.Delete(relay.Staging);
            Directory.Move(relay.Staging + ".moved", relay.Staging);
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>What root takes from the staging directory is read bounded: swapped for an endless device it ends at once,
    /// unpublished; the editor's 1 MiB is kept when root reads, not only by the size listed.</summary>
    [Fact]
    public async Task WhatRootReadsIsBounded()
    {
        Assert.SkipWhen(!HasShell || !File.Exists("/dev/zero"), "没有 /bin/sh 或 /dev/zero");
        string parent = Temp();
        try
        {
            string dir = Path.Combine(parent, "www"), big = Path.Combine(parent, "big.log");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(big, new byte[RemoteText.MaxBytes + 10]);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(20);
            string staged = relay.NewStaged();
            File.CreateSymbolicLink(Path.Combine(relay.Staging, staged), "/dev/zero");
            Assert.Contains("和 Studio 放进去的不一样", (await Assert.ThrowsAsync<RelayException>(() => relay.InstallNewAsync(staged, dir, "page", 4, Sha("page"), CancellationToken.None))).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
            Assert.Contains("超过 1 MiB", (await Assert.ThrowsAsync<RelayException>(() => relay.FetchAsync(big, 10, CancellationToken.None, RemoteText.MaxBytes))).Message);
            string whole = await relay.FetchAsync(big, RemoteText.MaxBytes + 10, CancellationToken.None);
            Assert.Equal(RemoteText.MaxBytes + 10, new FileInfo(Path.Combine(relay.Staging, whole)).Length);
            await relay.ReleaseAsync(whole);
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The lines typed stay short enough for a plain line editor: a probe and a listing under 1024 characters
    /// with a home of 30 characters.</summary>
    [Fact]
    public async Task TheLinesStayShort()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            await relay.ProbeAsync(CancellationToken.None);
            await relay.ListAsync(parent, CancellationToken.None);
            // Longer than on a server: the temporary paths, and the stand-ins' directory in front of the system's tools.
            int extra = Math.Max(0, relay.Staging.Length - (30 + 1 + RootRelay.Folder.Length + 1 + 16)) + Math.Max(0, parent.Length - 30) + (relay.Tools.Length - "/usr/sbin:/usr/bin:/sbin:/bin".Length);
            Assert.All(shell.Lines, l => Assert.True(l.Length - extra < 1024, $"{l.Length - extra} 个字符：{l}"));
            // On Linux the lines also compare the boot id (here only typed, not run: macOS has none).
            using var linux = new ShellTerminal(gnuFind: true) { Swallow = true };
            await using var booted = await Start(parent, linux, CancellationToken.None, new LocalRelayFiles { Boot = "0b9a5c1e-7d3f-4e2a-9c8b-1a2b3c4d5e6f" });
            Assert.NotNull(booted.Boot);
            booted.Limit = TimeSpan.FromMilliseconds(300);
            await Assert.ThrowsAnyAsync<RelayException>(() => booted.ProbeAsync(CancellationToken.None));
            await Assert.ThrowsAnyAsync<RelayException>(() => booted.ListAsync(parent, CancellationToken.None));
            Assert.Equal(2, linux.Lines.Count);
            Assert.All(linux.Lines, l => Assert.Contains("cmp -s boot", l));
            Assert.All(linux.Lines, l => Assert.True(l.Length - extra < 1024, $"Linux：{l.Length - extra} 个字符：{l}"));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>A command that does not end in time: a read is said, a write is uncertain (it may still take effect); a
    /// staging directory that lost its token (another machine, removed meanwhile) gets nothing.</summary>
    [Fact]
    public async Task ACommandWithoutAnEndIsSaidAndAWriteIsUncertain()
    {
        Assert.SkipWhen(!HasShell, "没有 /bin/sh");
        string parent = Temp();
        try
        {
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await Start(parent, shell, CancellationToken.None);
            relay.Limit = TimeSpan.FromSeconds(1);
            shell.Swallow = true;
            Assert.Contains("没有在 1 秒内完成", (await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(parent, CancellationToken.None))).Message);
            var write = await Assert.ThrowsAsync<CommitUncertainException>(() => relay.MakeDirectoryAsync(parent, "d", CancellationToken.None));
            Assert.Contains("可能已经生效", write.Message);
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            relay.Limit = TimeSpan.FromSeconds(30);
            Assert.Contains("已取消", (await Assert.ThrowsAsync<CommitUncertainException>(() => relay.CreateEmptyAsync(parent, "f", cancel.Token))).Message);
            // Without its token the staging directory is not this root mode's: nothing is written into it.
            shell.Swallow = false;
            relay.Limit = TimeSpan.FromSeconds(1);
            File.Delete(Path.Combine(relay.Staging, "token"));
            Assert.Contains("没有在 1 秒内完成", (await Assert.ThrowsAsync<RelayException>(() => relay.ListAsync(parent, CancellationToken.None))).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(relay.Staging));
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>The records of a listing: a name may hold a tab; "." and ".." are left out; a time with or without one; a
    /// record that is cut, or a name the file column does not take, stops the listing.</summary>
    [Fact]
    public void TheListingIsReadAsItIsWritten()
    {
        byte[] Bytes(params string[] records) => Encoding.UTF8.GetBytes(string.Concat(records.Select(r => r + "\0")));
        var entries = RootRelay.Parse("/etc", Bytes("f\t12\t1700000000.1234567890\ta\tb", "d\t4096\t\tconf.d", "l\t7\t1700000000.5\tlink", "d\t0\t\t.", "p\t0\t\tfifo"));
        Assert.Equal(["conf.d", "a\tb", "fifo", "link"], entries.Select(e => e.Name));
        Assert.Equal("/etc/a\tb", entries[1].Path);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_123), entries[1].Modified);
        Assert.Null(entries[0].Modified);
        Assert.Equal((false, false, false), (entries[2].Directory, entries[2].Link, entries[2].Regular));
        Assert.Equal("/x", RootRelay.Parse("/", Bytes("f\t1\t\tx"))[0].Path);
        // GNU find that failed part way, then the POSIX loop: each name once, as first listed.
        Assert.Equal([("x", true)], RootRelay.Parse("/", Bytes("f\t1\t1.5\tx", "f\t1\t\tx")).Select(e => (e.Name, e.Modified != null)));
        Assert.Throws<RelayException>(() => RootRelay.Parse("/etc", Encoding.UTF8.GetBytes("f\t1\t\tcut")));
        Assert.Throws<RelayException>(() => RootRelay.Parse("/etc", Bytes("f\tbig\t\tx")));
        Assert.Throws<IOException>(() => RootRelay.Parse("/etc", Bytes("f\t1\t\ta\nb")));
        Assert.Throws<IOException>(() => RootRelay.Parse("/etc", Bytes("f\t1\t\ta\\b")));
        Assert.Throws<IOException>(() => RootRelay.Parse("/etc", Bytes("f\t1\t\t ")));
    }

    // ---------- through the file channel (OpenSSH's sftp-server) ----------

    internal static Dictionary<string, string> RealSftp() => new() { ["FIXTURE_REAL_SFTP"] = SftpServer()! };

    internal static async Task Pump(Func<bool> until, int seconds = 20)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(30); }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Opening, saving (only over the version opened, with its mode), saving as a new name, downloading and
    /// uploading (only new names), with the contents through the staging directory over the file channel.</summary>
    [AvaloniaFact]
    public async Task ContentsGoThroughTheFileChannelAndRootPutsThemInPlace()
    {
        Assert.SkipWhen(!HasShell || SftpServer() == null, "没有 /bin/sh 或 OpenSSH 的 sftp-server");
        string parent = Temp(), local = Temp();
        try
        {
            string dir = Path.Combine(parent, "protected"), file = Path.Combine(dir, "app.conf");
            Directory.CreateDirectory(dir);
            File.WriteAllText(file, "a=1\n");
            File.SetUnixFileMode(file, (UnixFileMode)0x1A0);
            using var fixture = LoopbackFixture.Ssh(RealSftp());
            using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var session = await SharedSshSession.ConnectAsync("127.0.0.1", fixture.Port, "synthetic", "synthetic-only", (_, _) => Task.FromResult(true), ct.Token);
            using var sftp = await session.OpenFilesAsync(ct.Token);
            using var shell = new ShellTerminal(gnuFind: true);
            await using var relay = await RootRelay.StartAsync(new SftpRelayFiles(sftp), shell, ct.Token, parent, account: Stranger);
            relay.Tools = shell.Tools;
            using var queue = new TransferQueue();
            var ui = new ScriptedInteraction();
            var refreshed = new List<string>();
            var root = new RootFileActions(relay, sftp, queue, ui, "测试", refreshed.Add);
            DirectoryLister none = (_, _, _) => throw new InvalidOperationException();
            FileNodeViewModel Node(string path, long size) => new(new RemoteEntry(path, Path.GetFileName(path), false, false, true, size), none, ct.Token);

            var document = (RootTextDocument)await root.OpenTextAsync(Node(file, 4), () => root, ct.Token);
            Assert.Equal(("a=1\n", file), (document.Text, document.Path));
            Assert.Same(sftp, document.Source);
            // Saved through root mode as it is then: none, said, and nothing typed.
            int before = shell.Lines.Count;
            Assert.Contains("root 模式没有开启", (await Assert.ThrowsAsync<RelayException>(() => (document with { Current = () => null }).SaveAsync("x", new Progress<TransferProgress>(), ct.Token))).Message);
            // A root mode of another file channel is not this one's.
            using var otherChannel = await session.OpenFilesAsync(ct.Token);
            var other = new RootFileActions(relay, otherChannel, queue, ui, "测试", refreshed.Add);
            Assert.Contains("root 模式没有开启", (await Assert.ThrowsAsync<RelayException>(() => (document with { Current = () => other }).SaveAsync("x", new Progress<TransferProgress>(), ct.Token))).Message);
            Assert.Equal(before, shell.Lines.Count);
            var saved = await document.SaveAsync("a=2\n", new Progress<TransferProgress>(), ct.Token);
            Assert.Equal("a=2\n", File.ReadAllText(file));
            Assert.Equal((UnixFileMode)0x1A0, Mode(file));
            // The version opened first is no longer there: not saved over.
            Assert.Contains("被改过", (await Assert.ThrowsAsync<RelayException>(() => document.SaveAsync("a=3\n", new Progress<TransferProgress>(), ct.Token))).Message);
            await saved.SaveAsync("a=3\n", new Progress<TransferProgress>(), ct.Token);
            Assert.Equal("a=3\n", File.ReadAllText(file));
            var copy = await saved.SaveAsNewAsync("app.conf.bak", "copy\n", new Progress<TransferProgress>(), ct.Token);
            Assert.Equal((dir + "/app.conf.bak", "copy\n"), (copy.Path, File.ReadAllText(Path.Combine(dir, "app.conf.bak"))));
            await Assert.ThrowsAsync<IOException>(() => root.OpenTextAsync(Node(file, RemoteText.MaxBytes + 1), () => root, ct.Token));

            string downloaded = Path.Combine(local, "app.conf");
            Assert.True(await root.DownloadFileAsync(Node(file, 4), downloaded, ct.Token));
            string upload = Path.Combine(local, "new it's.txt");
            File.WriteAllText(upload, "上传的内容");
            Assert.Equal(1, await root.UploadFilesAsync(dir, [upload], ct.Token));
            await Pump(() => queue.Snapshot().Count == 2 && queue.Snapshot().All(s => s.State is TransferState.Completed or TransferState.Failed or TransferState.Uncertain));
            Assert.All(queue.Snapshot(), s => Assert.Equal(TransferState.Completed, s.State));
            Assert.Equal("a=3\n", File.ReadAllText(downloaded));
            Assert.Equal("上传的内容", File.ReadAllText(Path.Combine(dir, "new it's.txt")));
            Assert.Contains(dir, refreshed);
            var again = await Assert.ThrowsAsync<IOException>(() => root.UploadFilesAsync(dir, [upload], ct.Token));
            Assert.Contains("已经存在", again.Message);
            await Assert.ThrowsAsync<IOException>(() => root.UploadFilesAsync(dir, [local], ct.Token));
            Assert.Equal(["token"], Left(relay));
        }
        finally { Directory.Delete(parent, true); Directory.Delete(local, true); }
    }

    /// <summary>Drawn in the main window: the shield button in the file column's toolbar, and the bar of root mode
    /// (waiting for su, then on) inside the column, its buttons too.</summary>
    [AvaloniaFact]
    public async Task TheRootBarFitsTheFileColumn()
    {
        Assert.SkipWhen(!HasShell || SftpServer() == null, "没有 /bin/sh 或 OpenSSH 的 sftp-server");
        string parent = Temp();
        using var fixture = LoopbackFixture.Ssh(RealSftp());
        using var h = new StudioHarness();
        var window = new Forterm.Studio.Views.MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        void Settle() { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }
        try
        {
            var p = new StudioProfile { Name = "root 测试", Protocol = "ssh", Host = "127.0.0.1", Port = fixture.Port, User = "synthetic", HasPassword = true };
            await h.Credentials.SavePasswordAsync(p.Id, "synthetic-only", CancellationToken.None);
            h.Store.Upsert(p);
            var w = await h.Model.OpenProfileAsync(p);
            await Pump(() => w.ActiveTerminal is { HasConnection: true } && w.FileRoots.Count > 0);
            using var shell = new ShellTerminal(gnuFind: true);
            w.RelayTerminalFor = (_, _) => shell;
            w.RelayParent = parent;
            w.RelayAccount = Stranger;
            w.RelayTools = shell.Tools;
            Settle();
            var visuals = () => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Control>();
            var shield = visuals().OfType<Avalonia.Controls.Button>().Single(b => b.Name == "RootButton" && b.IsEffectivelyVisible);
            var column = visuals().Single(c => c.Name == "FilesBody");
            void Inside(Avalonia.Controls.Control c, string what)
            {
                var right = Avalonia.VisualExtensions.TranslatePoint(c, new Avalonia.Point(c.Bounds.Width, 0), column)!.Value.X;
                Assert.True(c.Bounds.Width > 0 && right <= column.Bounds.Width + 0.5, $"{what} 超出文件栏：{right} > {column.Bounds.Width}");
            }
            Inside(shield, "root 按钮");
            w.RootModeCommand.Execute(null);
            await Pump(() => w.IsRootWaiting);
            Settle();
            var bar = visuals().Single(c => c.Name == "RootBar");
            Assert.True(bar.IsEffectivelyVisible);
            Inside(bar, "root 栏");
            Inside(visuals().OfType<Avalonia.Controls.Button>().Single(b => b.Content as string == "已切换" && b.IsEffectivelyVisible), "已切换");
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "root-mode-waiting.png"));
            w.RootReadyCommand.Execute(null);
            await Pump(() => w.IsRootOn);
            await Pump(() => w.RootLoading.IsCompleted);
            Settle();
            Assert.DoesNotContain(visuals().OfType<Avalonia.Controls.Button>(), b => b.Content as string == "已切换" && b.IsEffectivelyVisible);
            Inside(visuals().OfType<Avalonia.Controls.Button>().Single(b => b.Content as string == "退出" && b.IsEffectivelyVisible), "退出");
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "root-mode-on.png"));
            w.RootExitCommand.Execute(null);
            await Pump(() => !w.IsRootMode);
            foreach (var x in h.Model.Workspaces.ToList()) h.Model.Close(x);
        }
        finally { window.Close(); Directory.Delete(parent, true); }
    }

    /// <summary>The file column: root mode is offered with an SSH terminal beside SFTP files, is asked before anything is
    /// typed, waits for su, lists and opens as root, uploads and makes folders as root, says what it does not do, notices
    /// when the terminal is no longer root, and on its end lists as the account again and removes its staging directory.</summary>
    [AvaloniaFact]
    public async Task TheFileColumnWorksAsRootThroughTheTerminal()
    {
        Assert.SkipWhen(!HasShell || SftpServer() == null, "没有 /bin/sh 或 OpenSSH 的 sftp-server");
        string parent = Temp(), local = Temp();
        try
        {
            string dir = Path.Combine(parent, "protected");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "secret.conf"), "k=v\n");
            using var fixture = LoopbackFixture.Ssh(RealSftp());
            using var h = new StudioHarness();
            var p = new StudioProfile { Name = "root 测试", Protocol = "ssh", Host = "127.0.0.1", Port = fixture.Port, User = "synthetic", HasPassword = true };
            await h.Credentials.SavePasswordAsync(p.Id, "synthetic-only", CancellationToken.None);
            h.Store.Upsert(p);
            var w = await h.Model.OpenProfileAsync(p);
            Assert.True(w.HasFiles, w.FileMessage);
            await Pump(() => w.ActiveTerminal is { HasConnection: true });
            using var shell = new ShellTerminal(gnuFind: true) { User = "1000" };
            w.RelayTerminalFor = (_, _) => shell;
            w.RelayParent = parent;
            w.RelayAccount = Stranger;
            w.RelayTools = shell.Tools;
            Assert.True(w.CanRootMode);

            // Asked first; declined, nothing happens.
            h.Interaction.ConfirmAnswer = false;
            w.RootModeCommand.Execute(null);
            await Pump(() => h.Interaction.Confirms.Count > 0);
            Assert.False(w.IsRootMode);
            Assert.False(Directory.Exists(Path.Combine(parent, RootRelay.Folder)));
            h.Interaction.ConfirmAnswer = true;
            w.RootModeCommand.Execute(null);
            await Pump(() => w.IsRootWaiting);
            Assert.True(w.IsRootWaiting, w.FileNotice);
            Assert.Contains("su -", w.RootText);
            Assert.Empty(shell.Lines);
            // Waiting for su: what root mode does waits too; what it does not do says so.
            w.NewFolderCommand.Execute(null);
            Assert.Contains("等终端切换到 root", w.FileNotice);
            w.DeleteCommand.Execute(null);
            Assert.Contains("等终端切换到 root", w.FileNotice);
            // Not root yet.
            w.RootReadyCommand.Execute(null);
            await Pump(() => w.CanRootReady && w.RootText.Contains("还不是 root"));
            Assert.Contains("id -u 是 1000", w.RootText);
            Assert.False(w.IsRootOn);
            shell.User = "0";
            w.RootReadyCommand.Execute(null);
            await Pump(() => w.IsRootOn);
            Assert.True(w.IsRootOn, w.RootText);
            await Pump(() => w.RootLoading.IsCompleted);

            // Listed and opened as root.
            int typed = shell.Lines.Count;
            w.NavigateCommand.Execute(new PathSegment("protected", dir));
            await Pump(() => w.SelectedNode?.Path == dir && w.SelectedNode.Children.Any(c => c.Name == "secret.conf"));
            Assert.Contains(shell.Lines, l => l.Contains("d='" + dir + "'", StringComparison.Ordinal));
            Assert.True(w.SelectedNode?.Path == dir, $"selected {w.SelectedNode?.Path} children [{string.Join(",", w.SelectedNode?.Children.Select(c => c.Name) ?? [])}] notice {w.FileNotice} root {w.RootText} roots [{string.Join(",", w.FileRoots.Select(c => c.Name))}] lines {shell.Lines.Count}");
            var secret = w.SelectedNode!.Children.Single(c => c.Name == "secret.conf");
            var editor = await w.OpenEditorAsync(secret);
            Assert.NotNull(editor);
            Assert.Equal("k=v\n", editor!.Document.Text);

            // Uploaded and a folder made as root.
            string upload = Path.Combine(local, "added.txt");
            File.WriteAllText(upload, "added");
            await w.DropAsync(dir, [upload, local]);
            // The folder too, since alpha.25 (packed here, unpacked by root).
            Assert.Contains("1 个文件、1 个文件夹", w.FileNotice);
            string folder = Path.Combine(dir, Path.GetFileName(local));
            await Pump(() => File.Exists(Path.Combine(dir, "added.txt")) && File.Exists(Path.Combine(folder, "added.txt")) && w.Transfers!.Visible.All(i => !i.IsActive));
            Assert.Equal("added", File.ReadAllText(Path.Combine(dir, "added.txt")));
            Assert.Equal("added", File.ReadAllText(Path.Combine(folder, "added.txt")));
            Assert.Contains(h.Interaction.Confirms, c => c.StartsWith("上传文件夹（root）", StringComparison.Ordinal));
            h.Interaction.PromptAnswer = "新目录";
            w.NavigateCommand.Execute(new PathSegment("protected", dir));
            await Pump(() => w.SelectedNode?.Path == dir);
            w.NewFolderCommand.Execute(null);
            await Pump(() => Directory.Exists(Path.Combine(dir, "新目录")) && w.FileNotice.Contains("已新建文件夹"));
            // Renamed and deleted as root (alpha.25).
            async Task SelectChild(string name)
            {
                w.NavigateCommand.Execute(new PathSegment("protected", dir));
                await Pump(() => w.SelectedNode?.Path == dir && w.SelectedNode.Children.Any(c => c.Name == name));
                w.SelectedNode = w.SelectedNode!.Children.Single(c => c.Name == name);
            }
            await SelectChild("added.txt");
            h.Interaction.PromptAnswer = "renamed.txt";
            w.RenameCommand.Execute(null);
            await Pump(() => File.Exists(Path.Combine(dir, "renamed.txt")) && w.Transfers!.Visible.All(i => !i.IsActive));
            Assert.False(File.Exists(Path.Combine(dir, "added.txt")));
            await SelectChild("renamed.txt");
            w.DeleteCommand.Execute(null);
            await Pump(() => !File.Exists(Path.Combine(dir, "renamed.txt")) && w.Transfers!.Visible.All(i => !i.IsActive));
            Assert.False(File.Exists(Path.Combine(dir, "renamed.txt")));
            Assert.Contains(h.Interaction.Confirms, c => c.StartsWith("删除（root）", StringComparison.Ordinal));

            // su ended: the next listing says so, root mode waits again, and the rows list as the account (nothing typed).
            shell.User = "1000";
            w.RefreshDirectoryCommand.Execute(null);
            await Pump(() => w.IsRootWaiting);
            Assert.Contains("不是 root", w.RootText);
            await Pump(() => w.RootLoading.IsCompleted);
            typed = shell.Lines.Count;
            w.NavigateCommand.Execute(new PathSegment("新目录", Path.Combine(dir, "新目录")));
            await Pump(() => w.SelectedNode?.Path == Path.Combine(dir, "新目录"));
            Assert.Equal(typed, shell.Lines.Count);
            shell.User = "0";
            w.RootReadyCommand.Execute(null);
            await Pump(() => w.IsRootOn);
            await Pump(() => w.RootLoading.IsCompleted);
            // The editor opened before saves through root mode as it is now.
            editor.Document.Text = "k=v2\n";
            editor.SaveCommand.Execute(null);
            await Pump(() => File.ReadAllText(Path.Combine(dir, "secret.conf")) == "k=v2\n" && !editor.IsSaving);
            Assert.Equal("k=v2\n", File.ReadAllText(Path.Combine(dir, "secret.conf")));

            // Ended: the account lists again (no more lines typed), the staging directory is gone.
            string before = w.CurrentDirectory;
            w.RootExitCommand.Execute(null);
            await Pump(() => !w.IsRootMode && !Directory.EnumerateDirectories(Path.Combine(parent, RootRelay.Folder)).Any());
            Assert.False(w.IsRootMode);
            await Pump(() => w.RootLoading.IsCompleted);
            Assert.Contains("已退出 root 模式", w.FileNotice);
            Assert.True(before == w.CurrentDirectory, $"before {before} after {w.CurrentDirectory} notice {w.FileNotice}");
            typed = shell.Lines.Count;
            w.RefreshDirectoryCommand.Execute(null);
            await Pump(() => false, 1);
            Assert.Equal(typed, shell.Lines.Count);
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(parent, RootRelay.Folder)));
            foreach (var x in h.Model.Workspaces.ToList()) h.Model.Close(x);
        }
        finally { Directory.Delete(parent, true); Directory.Delete(local, true); }
    }
}
