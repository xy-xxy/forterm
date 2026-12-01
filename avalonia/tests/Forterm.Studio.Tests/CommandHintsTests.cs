using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Controls;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Porta.Pty;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>"命令提示" (alpha.23): what was typed after a shell's prompt is read from the screen; the best suggestion is
/// drawn grey after the cursor and Tab types its rest; more are listed under it and a left click types theirs; Enter at a
/// prompt records the command (per host, never what looks like a secret); nothing at a question, in a full-screen
/// program, with text after the cursor or at the last column. The screen lags behind the keyboard, so nothing is
/// suggested, taken or recorded before it has caught up.</summary>
public sealed class CommandHintsTests
{
    static void Settle(Window window) { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }

    [Theory]
    [InlineData("[root@web ~]# ls -la", "ls -la")]
    [InlineData("deploy@web:~$ git st", "git st")]
    [InlineData("root@web:/etc# ", "")]
    [InlineData("bash-5.1$ echo a # b", "echo a # b")]
    [InlineData("[root@web my dir]# cd x", "cd x")]
    [InlineData("web% tail -f", "tail -f")]
    [InlineData("➜  web git:(main) ✗ git st", "git st")]
    [InlineData("➜  web ls", "ls")]
    [InlineData("# ", "")]
    [InlineData("Password: ", null)]
    [InlineData("[sudo] password for deploy: ", null)]
    [InlineData("Overwrite? [Y/n] y", null)]
    [InlineData("mysql> select", null)]
    [InlineData("", null)]
    public void WhatWasTypedIsWhatFollowsThePrompt(string line, string? input) => Assert.Equal(input, CommandHints.Split(line)?.Input);

    [Theory]
    [InlineData("mysql -uroot -pX db")]
    [InlineData("export AWS_SECRET_ACCESS_KEY=abc")]
    [InlineData("export DB_PASS=abc")]
    [InlineData("MYSQL_PWD=x mysql -u root")]
    [InlineData("PGPASSWORD=x psql -h db")]
    [InlineData("curl -u admin:pw http://x")]
    [InlineData("curl -H 'Authorization: Basic x' http://x")]
    [InlineData("curl -b 'Cookie: s=x' http://x")]
    [InlineData("git clone https://me:pw@host/repo.git")]
    [InlineData("git clone https://ghp_x@github.com/a/b.git")]
    [InlineData("curl 'https://h/x?sig=abc&se=1'")]
    [InlineData("sshpass -p x ssh web")]
    [InlineData("app --password=abc")]
    [InlineData("app --password abc")]
    [InlineData("echo $TOKEN")]
    [InlineData("passwd deploy")]
    [InlineData("echo x | passwd --stdin deploy")]
    [InlineData("echo x | sudo -S whoami")]
    [InlineData("mongo -u a -p x admin")]
    [InlineData("docker login -u me -p x registry")]
    [InlineData("oc login -u me -p x")]
    [InlineData("redis-cli -a x")]
    [InlineData("sqlplus scott/x@orcl")]
    [InlineData("sqlcmd -S db -U sa -P x")]
    [InlineData("ipmitool -I lanplus -H h -U u -P x power status")]
    [InlineData("zip -P x a.zip f")]
    [InlineData("ldapsearch -x -D cn=a -w x")]
    [InlineData("smbclient //h/s -U me%x")]
    [InlineData("lftp -u me,x sftp://h")]
    [InlineData("etcdctl --user root:x get /")]
    [InlineData("snmpwalk -v2c -c x h")]
    [InlineData("ssh-keygen -N x -f k")]
    [InlineData("openssl enc -k x -in f")]
    [InlineData("usermod -p x deploy")]
    [InlineData("htpasswd -b f u x")]
    [InlineData("snmp-server community x RO")]
    [InlineData("crypto isakmp key x address 0.0.0.0")]
    public void WhatLooksLikeASecretIsNeverKept(string command)
    {
        Assert.True(CommandHistory.IsSecret(command), command);
        Assert.False(new CommandHistory(null).Add("local", command));
    }

    [Theory]
    [InlineData("mkdir -p /a/b")]
    [InlineData("ls -la")]
    [InlineData("ls -S")]
    [InlineData("ps -p 1")]
    [InlineData("ping -c 4 h")]
    [InlineData("docker ps -a")]
    [InlineData("docker run -p 8080:80 nginx")]
    [InlineData("grep -rn error /var/log")]
    [InlineData("tail -f /var/log/nginx/access.log")]
    [InlineData("systemctl restart nginx")]
    [InlineData("cd /etc && ls")]
    public void OrdinaryCommandsAreKept(string command)
    {
        Assert.False(CommandHistory.IsSecret(command), command);
        Assert.True(new CommandHistory(null).Add("local", command));
    }

    /// <summary>Typed before on that host first (most recent first), then quick commands, then common ones; each once,
    /// only those that begin with what was typed and go on; at most five more under the best.</summary>
    [Fact]
    public void SuggestionsBeginWithWhatWasTyped()
    {
        var history = new CommandHistory(null);
        string web = CommandHistory.Key("198.51.100.7", 22), db = CommandHistory.Key("198.51.100.8", 22);
        history.Add(web, "systemctl restart nginx");
        history.Add(web, "systemctl status nginx");
        history.Add(db, "systemctl status mysqld");
        var hints = new CommandHints(history);
        var quick = new[] { new QuickCommand { Name = "重载", Text = "systemctl reload nginx" }, new QuickCommand { Name = "两行", Text = "systemctl a\nsystemctl b" } };
        var found = hints.Suggest(web, "systemctl ", quick)!;
        Assert.Equal("systemctl status nginx", found.Best.Text);
        Assert.Equal("status nginx", found.Ghost);
        Assert.Equal(["systemctl restart nginx", "systemctl reload nginx", "systemctl status ", "systemctl restart ", "systemctl start "], found.Others.Select(h => h.Text));
        Assert.Equal("输入过", found.Best.Note);
        Assert.Equal("快速命令：重载", found.Others[1].Note);
        Assert.DoesNotContain(found.Others, h => h.Text.Contains("mysqld"));
        Assert.Equal("systemctl status mysqld", hints.Suggest(db, "systemctl s", null)!.Best.Text);
        Assert.Equal("systemctl status ", hints.Suggest(web, "systemctl s", null, remembered: false)!.Best.Text);
        Assert.Null(hints.Suggest(web, "  ", null));
        Assert.Null(hints.Suggest(web, "systemctl status nginx", null));
        Assert.Null(hints.Suggest(web, "zzz", null));
        Assert.Equal("df -h", hints.Suggest(null, "df", null)!.Best.Text);
        Assert.DoesNotContain(CommandHints.Common, c => c.Text.StartsWith("rm ", StringComparison.Ordinal) || c.Text.Contains("mkfs") || c.Text.StartsWith("dd ", StringComparison.Ordinal) || c.Text.Contains("shutdown"));
        Assert.All(CommandHints.Common, c => Assert.False(CommandHistory.IsSecret(c.Text) && !c.Text.StartsWith("ssh-keygen", StringComparison.Ordinal), c.Text));
    }

    /// <summary>Most recent first and once; a line that begins with a space or holds a control character is not kept;
    /// kept in the data directory by a hash of the host, in UTF-8, within its size, read again, and cleared; one history
    /// per directory, so a clear in one window is a clear in all; a file that cannot be read is never overwritten.</summary>
    [Fact]
    public async Task TheHistoryIsKeptPerHostSharedAndCanBeCleared()
    {
        string directory = Directory.CreateTempSubdirectory("ft-history-").FullName;
        var delay = CommandHistory.Delay;
        CommandHistory.Delay = TimeSpan.FromHours(1);
        try
        {
            string key = CommandHistory.Key("Web.Example", 2222, "资产 01");
            Assert.NotEqual(key, CommandHistory.Key("web.example", 2222));
            Assert.Equal(key, CommandHistory.Key(" web.example ", 2222, "资产 01"));
            var history = CommandHistory.For(directory);
            Assert.Same(history, CommandHistory.For(directory + "/"));
            Assert.True(history.Add(key, "ls -la"));
            Assert.True(history.Add(key, "echo 中文"));
            Assert.True(history.Add(key, "ls -la  "));
            Assert.False(history.Add(key, " ls -la /tmp"));
            Assert.False(history.Add(key, "echo a\u0001b"));
            Assert.False(history.Add(key, new string('x', CommandHistory.Longest + 1)));
            Assert.False(history.Add("not-a-key", "ls"));
            Assert.Equal(["ls -la", "echo 中文"], history.Recent(key));
            await history.FlushAsync();
            string file = Path.Combine(directory, "command-history.json");
            string text = File.ReadAllText(file);
            Assert.DoesNotContain("web.example", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("资产", text);
            Assert.Contains("echo 中文", text);
            Assert.Equal(["ls -la", "echo 中文"], new CommandHistory(directory).Recent(key));
            for (int i = 0; i < CommandHistory.MostPerHost + 10; i++) history.Add(key, "echo " + i);
            Assert.Equal(CommandHistory.MostPerHost, history.Recent(key).Count);
            // Within its size on disk: the hosts used longest ago go first.
            for (int h = 0; h < CommandHistory.MostHosts; h++)
                for (int i = 0; i < 60; i++) history.Add(CommandHistory.Key("198.51.100." + h, 22), "echo " + i + " " + new string('长', 300));
            await history.FlushAsync();
            Assert.InRange(new FileInfo(file).Length, 1, CommandHistory.MostBytes);
            // One window clears: every window's history is empty, the file is gone, and stays gone.
            history.Clear();
            Assert.Empty(CommandHistory.For(directory).Recent(key));
            Assert.False(File.Exists(file));
            await history.FlushAsync();
            Assert.False(File.Exists(file));
            // A file that cannot be read stays as it is, until it is cleared.
            File.WriteAllText(file, "{ not json");
            var broken = new CommandHistory(directory);
            Assert.True(broken.Add(key, "uptime"));
            await broken.FlushAsync();
            Assert.Equal("{ not json", File.ReadAllText(file));
            broken.Clear();
            broken.Add(key, "uptime");
            await broken.FlushAsync();
            Assert.Equal(["uptime"], new CommandHistory(directory).Recent(key));
        }
        finally { CommandHistory.Delay = delay; Directory.Delete(directory, true); }
    }

    /// <summary>A connection that shows what a test sends as a server's output (through the view's reader, as output
    /// arrives), and keeps what the terminal writes.</summary>
    internal sealed class ScreenPty : IPtyConnection
    {
        readonly System.IO.Pipelines.Pipe output = new();
        readonly MemoryStream written = new();
        sealed class Sink(MemoryStream into) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override long Seek(long offset, SeekOrigin origin) => 0;
            public override void SetLength(long value) { }
            public override void Write(byte[] buffer, int offset, int count) { lock (into) into.Write(buffer, offset, count); }
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { lock (into) into.Write(buffer.Span); return ValueTask.CompletedTask; }
        }
        public ScreenPty() { ReaderStream = output.Reader.AsStream(); WriterStream = new Sink(written); }
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; }
        public long Sent { get; private set; }
        public string Typed { get { lock (written) return System.Text.Encoding.UTF8.GetString(written.ToArray()); } }
        public void Send(string text)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            output.Writer.WriteAsync(bytes).AsTask().GetAwaiter().GetResult();
            Sent += bytes.Length;
        }
        public bool SupportsCancellableRead => true;
        public int Pid => 1;
        public int ExitCode => 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited { add { } remove { } }
        public void Resize(int cols, int rows) { }
        public bool WaitForExit(int milliseconds) => false;
        public void Kill() { }
        public void Dispose() => output.Writer.Complete();
    }

    sealed class Recorder
    {
        public List<string> Accepted { get; } = new();
        public List<string> Entered { get; } = new();
        public ScreenPty Pty { get; } = new();
    }

    static (StudioTerminalControl Terminal, Window Window, Recorder Seen) Terminal(CommandHints hints)
    {
        var terminal = new StudioTerminalControl();
        var window = new Window { Width = 800, Height = 420, Content = terminal };
        var seen = new Recorder();
        terminal.Suggest = input => hints.Suggest("local", input, null);
        terminal.AcceptHint = text => { seen.Accepted.Add(text); return Task.CompletedTask; };
        terminal.CommandEntered = seen.Entered.Add;
        window.Show();
        Settle(window);
        terminal.AttachWhenReady(seen.Pty);
        Settle(window);
        terminal.FocusTerminal();
        Settle(window);
        return (terminal, window, seen);
    }

    /// <summary>What the server prints: through the connection, and seen by the view once it has read it.</summary>
    static void Echo(StudioTerminalControl terminal, Window window, Recorder seen, string text)
    {
        long before = terminal.OutputWritten;
        seen.Pty.Send(text);
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (terminal.OutputWritten < before + System.Text.Encoding.UTF8.GetByteCount(text) && DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Settle(window);
        Assert.True(terminal.OutputWritten >= before + System.Text.Encoding.UTF8.GetByteCount(text), "the view did not read the output");
    }

    /// <summary>Two looks at a screen that stayed the same, and a frame drawn: what the timer and the screen do.</summary>
    static void Look(StudioTerminalControl terminal, Window window)
    {
        terminal.RefreshHints();
        terminal.RefreshHints();
        Settle(window);
        window.CaptureRenderedFrame();
    }

    static void Press(Window window, Key key, PhysicalKey physical, string? text)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, text);
        if (text is { Length: > 0 } && !text.Any(char.IsControl)) window.KeyTextInput(text);
        window.KeyRelease(key, RawInputModifiers.None, physical, text);
    }

    /// <summary>At a prompt: the grey rest of the best suggestion; Tab takes it (and only it); until the screen shows what
    /// Tab typed, nothing more is suggested and a second Tab goes to the shell; a held Tab takes once; Enter records
    /// the line once the screen shows it.</summary>
    [AvaloniaFact]
    public void TabTakesTheGreySuggestionOnceTheScreenHasCaughtUp()
    {
        var history = new CommandHistory(null);
        history.Add("local", "git status");
        var (terminal, window, seen) = Terminal(new CommandHints(history));
        try
        {
            Echo(terminal, window, seen, "root@web:~# git st");
            // One look is not yet steady.
            terminal.RefreshHints();
            Assert.Null(terminal.Hinted);
            Look(terminal, window);
            Assert.Equal("atus", terminal.GhostShown);
            Assert.Equal("git status", terminal.Hinted!.Best.Text);
            Assert.False(terminal.IsHintListShown);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "hints-ghost.png"));
            Press(window, Key.Tab, PhysicalKey.Tab, "\t");
            Assert.Equal(["atus"], seen.Accepted);
            Assert.Null(terminal.GhostShown);
            // The echo has not come: looks find nothing, and the next Tab is the shell's.
            Look(terminal, window);
            Look(terminal, window);
            Assert.Null(terminal.Hinted);
            Press(window, Key.Tab, PhysicalKey.Tab, "\t");
            Assert.Equal(["atus"], seen.Accepted);
            Echo(terminal, window, seen, "atus");
            Look(terminal, window);
            Assert.Null(terminal.Hinted);
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            Assert.Equal(["git status"], seen.Entered);

            // A held Tab takes once, also when a new suggestion comes while it is held.
            history.Add("local", "git status -s");
            history.Add("local", "git status");
            Echo(terminal, window, seen, "\r\nroot@web:~# git s");
            Look(terminal, window);
            Assert.Equal("tatus", terminal.GhostShown);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
            Echo(terminal, window, seen, "tatus");
            Look(terminal, window);
            Assert.Equal(" -s", terminal.GhostShown);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
            Assert.Equal(["atus", "tatus"], seen.Accepted);
        }
        finally { window.Close(); terminal.Dispose(); }
    }

    /// <summary>A key the screen has not shown yet: no suggestion for the line without it, none from what came part of
    /// the way, and Enter does not record a line that is not all there.</summary>
    [AvaloniaFact]
    public void NothingIsSuggestedOrRecordedBeforeTheEchoArrives()
    {
        var history = new CommandHistory(null);
        history.Add("local", "git status");
        var (terminal, window, seen) = Terminal(new CommandHints(history));
        try
        {
            Echo(terminal, window, seen, "root@web:~# g");
            Look(terminal, window);
            Assert.Equal("it status", terminal.GhostShown);
            Press(window, Key.I, PhysicalKey.I, "i");
            Assert.Null(terminal.Hinted);
            Look(terminal, window);
            Assert.Null(terminal.Hinted);
            Press(window, Key.Tab, PhysicalKey.Tab, "\t");
            Assert.Empty(seen.Accepted);
            Echo(terminal, window, seen, "i");
            Look(terminal, window);
            Assert.Equal("t status", terminal.GhostShown);
            // Two keys, one echoed so far.
            Press(window, Key.T, PhysicalKey.T, "t");
            Press(window, Key.Space, PhysicalKey.Space, " ");
            Echo(terminal, window, seen, "t");
            Look(terminal, window);
            Assert.Null(terminal.Hinted);
            Press(window, Key.Enter, PhysicalKey.Enter, "\r");
            Assert.Empty(seen.Entered);
            Echo(terminal, window, seen, " \r\nroot@web:~# ");
            Look(terminal, window);
            // After a key that is no character, the screen alone tells: Backspace, then its echo.
            Echo(terminal, window, seen, "gix");
            Look(terminal, window);
            Press(window, Key.Back, PhysicalKey.Backspace, "\b");
            Look(terminal, window);
            Assert.Null(terminal.Hinted);
            Echo(terminal, window, seen, "\b \b");
            Look(terminal, window);
            Assert.Equal("t status", terminal.GhostShown);
        }
        finally { window.Close(); terminal.Dispose(); }
    }

    /// <summary>More than one: the list under the line. ↓ goes into it and down, ↑ back up; the grey text is the one
    /// chosen and Tab types its rest; from the best, ↑ is the shell's (history); the mouse does nothing to the list; without
    /// a list ↓ is the shell's too.</summary>
    [AvaloniaFact]
    public void TheArrowsChooseFromTheList()
    {
        var (terminal, window, seen) = Terminal(new CommandHints(new CommandHistory(null)));
        try
        {
            Echo(terminal, window, seen, "[root@web ~]# systemctl s");
            Look(terminal, window);
            Assert.Equal("tatus ", terminal.GhostShown);
            Assert.True(terminal.IsHintListShown);
            Assert.Equal(["systemctl start ", "systemctl stop "], terminal.Hinted!.Others.Select(h => h.Text));
            Assert.Equal(-1, terminal.Chosen);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "hints-list.png"));
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            Assert.Equal((0, "tart "), (terminal.Chosen, terminal.GhostShown));
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            Assert.Equal((1, "top "), (terminal.Chosen, terminal.GhostShown));
            // At the end it stays.
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            Assert.Equal((1, "top "), (terminal.Chosen, terminal.GhostShown));
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "hints-list-chosen.png"));
            Press(window, Key.Up, PhysicalKey.ArrowUp, null);
            Assert.Equal((0, "tart "), (terminal.Chosen, terminal.GhostShown));
            // The arrows went nowhere: the shell saw none of them.
            Assert.Equal("", seen.Pty.Typed);
            // The mouse does nothing to the list.
            var row = terminal.HintRows[1];
            var point = Avalonia.VisualExtensions.TranslatePoint(row, new Avalonia.Point(4, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.Empty(seen.Accepted);
            terminal.FocusTerminal();
            Settle(window);
            window.CaptureRenderedFrame();
            Press(window, Key.Tab, PhysicalKey.Tab, "\t");
            Assert.Equal(["tart "], seen.Accepted);
            Assert.False(terminal.IsHintListShown);

            // From the best, ↑ is the shell's history again.
            Echo(terminal, window, seen, "tart \r\n[root@web ~]# systemctl s");
            Look(terminal, window);
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            Press(window, Key.Up, PhysicalKey.ArrowUp, null);
            Assert.Equal((-1, "tatus "), (terminal.Chosen, terminal.GhostShown));
            Press(window, Key.Up, PhysicalKey.ArrowUp, null);
            Assert.NotEqual("", seen.Pty.Typed);
            Assert.Null(terminal.Hinted);

            // Without a list (one suggestion only), ↓ is the shell's.
            Echo(terminal, window, seen, "\r\n[root@web ~]# df");
            Look(terminal, window);
            Assert.Equal(" -h", terminal.GhostShown);
            Assert.False(terminal.IsHintListShown);
            string before = seen.Pty.Typed;
            Press(window, Key.Down, PhysicalKey.ArrowDown, null);
            Assert.NotEqual(before, seen.Pty.Typed);
            Assert.Null(terminal.Hinted);
        }
        finally { window.Close(); terminal.Dispose(); }
    }

    /// <summary>Nowhere but at a prompt with the cursor at the end, before the last column: a question, a password, text
    /// after the cursor (a shell's own suggestion), a full-screen program, nothing typed, a full row (where the grey rest
    /// could not be drawn).</summary>
    [AvaloniaFact]
    public void NothingIsSuggestedButAtAPrompt()
    {
        var (terminal, window, seen) = Terminal(new CommandHints(new CommandHistory(null)));
        try
        {
            int cols = terminal.Terminal.Cols;
            foreach (string screen in new[] { "Password: ", "Overwrite? [Y/n] ", "root@web:~# ", "root@web:~# df\u001b7 -h\u001b8", "\u001b[?1049hroot@web:~# df", "root@web:~# df " + new string('a', cols - 15) })
            {
                Echo(terminal, window, seen, "\u001b[2J\u001b[H" + screen);
                Look(terminal, window);
                Assert.Null(terminal.Hinted);
                Assert.Null(terminal.GhostShown);
                Press(window, Key.Enter, PhysicalKey.Enter, "\r");
                Echo(terminal, window, seen, "\u001b[?1049l");
            }
            Assert.Empty(seen.Entered);
            Assert.Empty(seen.Accepted);
            Echo(terminal, window, seen, "\u001b[2J\u001b[Hroot@web:~# df");
            terminal.RefreshHints();
            terminal.RefreshHints();
            Assert.Equal(" -h", terminal.GhostShown);
        }
        finally { window.Close(); terminal.Dispose(); }
    }

    /// <summary>The workspace wires it: the local terminal's key; what Enter records is suggested again; "命令提示" off
    /// suggests nothing, "记住输入过的命令" off records nothing and offers nothing kept.</summary>
    [AvaloniaFact]
    public void TheWorkspaceRemembersAndFollowsTheSettings()
    {
        using var h = new StudioHarness();
        var w = WorkspaceViewModel.ForLocal(h.Interaction, h.KnownHosts);
        try
        {
            w.Hints = new CommandHints(new CommandHistory(null));
            Assert.Equal("local", w.HistoryKey);
            var control = w.Terminals[0].Control;
            control.CommandEntered!("echo forterm-hints");
            Assert.Equal("echo forterm-hints", control.Suggest!("echo f")!.Best.Text);
            Appearance.Apply(new StudioPreferences { TerminalHints = false });
            Assert.Null(control.Suggest("echo f"));
            // Not remembering: nothing recorded, and what was kept is not offered either.
            Appearance.Apply(new StudioPreferences { RememberCommands = false });
            control.CommandEntered("echo other-thing");
            Assert.Equal("echo $PATH", control.Suggest("echo ")!.Best.Text);
            Assert.Equal(["echo forterm-hints"], w.Hints.History.Recent("local"));
        }
        finally { Appearance.Apply(new StudioPreferences()); w.Dispose(); }
    }

    /// <summary>Somebody's backup does not switch on keeping typed commands; one's own may.</summary>
    [AvaloniaFact]
    public void ABackupDoesNotSwitchOnRememberingCommands()
    {
        string data = Paths.TempDirectory();
        try
        {
            var library = new LibraryStore(data);
            var quick = new QuickCommandStore(data);
            string file = Path.Combine(data, "b.json");
            StudioBackup.Write(file, StudioBackup.Create(new StudioPreferences { RememberCommands = true, TerminalHints = true }, quick, library, DateTimeOffset.Now));
            Appearance.Apply(new StudioPreferences { RememberCommands = false, TerminalHints = false });
            StudioBackup.Read(file).Restore(new RestoreChoice(true, true, true, false), quick, library, null, DateTime.Now);
            Assert.False(Appearance.Current.RememberCommands);
            Assert.True(Appearance.Current.TerminalHints);
            Appearance.Apply(new StudioPreferences { RememberCommands = false });
            StudioBackup.Read(file).Restore(new RestoreChoice(true, true, true, true), quick, library, null, DateTime.Now);
            Assert.True(Appearance.Current.RememberCommands);
        }
        finally { Appearance.Apply(new StudioPreferences()); Directory.Delete(data, true); }
    }
}
