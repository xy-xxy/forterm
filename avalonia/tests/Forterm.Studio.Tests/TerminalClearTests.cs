using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Core;
using Forterm.Studio.Controls;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Iciclecreek.Terminal;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>Clearing the terminal empties the page, not the session (user, 2026-12-29): with "清空显示" as with what a program
/// sends (clear, Ctrl+L, cls, reset), what was on the screen goes into the scrollback and everything can be scrolled back
/// to (<see cref="TerminalView.KeepScrollbackOnClear"/>, a patch that is off by default).</summary>
public sealed class TerminalClearTests
{
    static void Settle(Window window) { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }

    static async Task Pump(Func<bool> until, int seconds = 10)
    {
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!until() && DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
        Dispatcher.UIThread.RunJobs();
    }

    static string Row(StudioTerminalControl t, int row) => t.Terminal.Buffer.GetLine(row)?.TranslateToString(true) ?? "";
    /// <summary>Everything above the page.</summary>
    static string[] History(StudioTerminalControl t) => Enumerable.Range(0, t.Terminal.Buffer.YBase).Select(i => Row(t, i)).ToArray();
    static string[] Page(StudioTerminalControl t) => Enumerable.Range(t.Terminal.Buffer.YBase, t.Terminal.Rows).Select(i => Row(t, i)).ToArray();
    /// <summary>The rows the user is looking at.</summary>
    static string[] Seen(StudioTerminalControl t) => Enumerable.Range(t.ViewportY, t.Terminal.Rows).Select(i => Row(t, i)).ToArray();
    static ScrollBar Bar(StudioTerminalControl t) => t.GetVisualDescendants().OfType<ScrollBar>().Single();
    static string[] Lines(int count, string name = "line") => Enumerable.Range(0, count).Select(i => $"{name} {i:000}").ToArray();
    static string Text(IEnumerable<string> lines) => string.Concat(lines.Select(l => l + "\r\n"));

    static void AssertPage(StudioTerminalControl t, params string[] expected) =>
        Assert.Equal(expected.Concat(Enumerable.Repeat("", t.Terminal.Rows - expected.Length)), Page(t));

    /// <summary>A terminal on screen whose output comes through a connection, which keeps what the terminal writes to it.</summary>
    sealed class Scene : IDisposable
    {
        public StudioTerminalControl Terminal { get; }
        public CommandHintsTests.ScreenPty Pty { get; } = new();
        public Window Window { get; }
        public int Rows => Terminal.Terminal.Rows;

        public Scene(int scrollback = 5000)
        {
            Appearance.Apply(new StudioPreferences { CursorBlink = false, Scrollback = scrollback });
            Terminal = new StudioTerminalControl(); // takes the scrollback as it is made
            Window = new Window { Width = 700, Height = 400, Content = Terminal };
            Window.Show();
            Settle(Window);
            Terminal.AttachWhenReady(Pty);
            Settle(Window);
            Assert.True(Rows > 8 && Terminal.Terminal.Cols > 40);
        }

        public void Print(string text)
        {
            long until = Terminal.OutputWritten + Encoding.UTF8.GetByteCount(text);
            Pty.Send(text);
            var end = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (Terminal.OutputWritten < until && DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); }
            Settle(Window);
            Assert.True(Terminal.OutputWritten >= until, "the view did not read the output");
        }

        public void Dispose() { Window.Close(); Terminal.Dispose(); Appearance.Apply(new StudioPreferences()); }
    }

    // ---------- "清空显示" ----------

    /// <summary>Less than a screen, exactly one, and several: the page is empty at once, the scroll bar has its new way up before
    /// anything else is printed, every line can be scrolled back to and copied, and nothing was sent.</summary>
    [AvaloniaFact]
    public async Task ClearingTheDisplayKeepsTheSessionAboveThePage()
    {
        foreach (int kind in new[] { 0, 1, 2 })
        {
            using var s = new Scene();
            var t = s.Terminal;
            Assert.True(t.KeepScrollbackOnClear && t.Terminal.KeepScrollbackOnClear);
            var lines = Lines(kind == 0 ? 3 : kind == 1 ? s.Rows - 1 : s.Rows * 4);
            s.Print(Text(lines) + "root@web:~# ");
            string[] all = [.. lines, "root@web:~#"];
            int before = t.MaxScrollback;

            t.ClearScreen();
            // Before the dispatcher runs anything: this is what the user sees next.
            Assert.Equal(all.Length, t.MaxScrollback);
            Assert.True(t.MaxScrollback > before);
            Assert.Equal(t.MaxScrollback, Bar(t).Maximum);
            Assert.Equal(t.MaxScrollback, Bar(t).Value);
            Assert.True(Bar(t).IsEnabled);
            Assert.Equal(t.MaxScrollback, t.ViewportY);
            AssertPage(t);
            Assert.All(Seen(t), l => Assert.Equal("", l));
            Assert.Equal((0, 0), (t.Terminal.Buffer.X, t.Terminal.Buffer.Y));
            Assert.Equal(all, History(t));

            // Up again: the wheel, a page, the top.
            var over = t.TranslatePoint(new Point(60, 60), s.Window)!.Value;
            s.Window.MouseWheel(over, new Vector(0, 1));
            Settle(s.Window);
            Assert.True(t.ViewportY < t.MaxScrollback);
            Assert.Equal(all[^1], Seen(t).Last(l => l.Length > 0));
            t.ScrollToBottom();
            var view = t.FindDescendantOfType<TerminalView>()!;
            view.ScrollPageUp();
            Assert.Equal(all.TakeLast(s.Rows), Seen(t).Where(l => l.Length > 0));
            view.ScrollToTop();
            Assert.Equal(0, t.ViewportY);
            Assert.Equal(all.Take(s.Rows), Seen(t).Take(Math.Min(s.Rows, all.Length)));
            Assert.Equal(0, Bar(t).Value);

            // Selected with the mouse up there, and copied.
            var row = view.TranslatePoint(new Point(2, 6), s.Window)!.Value;
            s.Window.MouseDown(row, MouseButton.Left);
            s.Window.MouseMove(row + new Point(200, 0), RawInputModifiers.LeftMouseButton);
            s.Window.MouseUp(row + new Point(200, 0), MouseButton.Left);
            Assert.True(t.HasSelection);
            await t.CopyAsync();
            Assert.Equal(all[0], (await s.Window.Clipboard!.TryGetTextAsync())!.TrimEnd());
            t.SelectAll();
            await t.CopyAsync();
            Assert.Equal(all, (await s.Window.Clipboard!.TryGetTextAsync())!.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r', ' ')));

            // What comes next starts at the top of the page.
            t.Terminal.Selection.ClearSelection();
            t.ScrollToBottom();
            s.Print("root@web:~# ");
            AssertPage(t, "root@web:~#");
            Assert.Equal(t.MaxScrollback, t.ViewportY);
            Assert.Equal("", s.Pty.Typed);
        }
    }

    /// <summary>Clearing an empty page adds nothing; clearing while scrolled back shows the empty page.</summary>
    [AvaloniaFact]
    public void ClearingAgainAddsNothingAndReturnsToThePage()
    {
        using var s = new Scene();
        var t = s.Terminal;
        t.ClearScreen();
        Assert.Equal(0, t.MaxScrollback);
        var lines = Lines(s.Rows * 3);
        s.Print(Text(lines));
        for (int i = 0; i < 5; i++) t.ClearScreen();
        Assert.Equal(lines, History(t));

        t.ScrollToTop();
        Assert.Equal(lines[0], Seen(t)[0]);
        s.Print("$ ");
        Assert.Equal(0, t.ViewportY); // reading, not following
        t.ClearScreen();
        Assert.Equal(t.MaxScrollback, t.ViewportY);
        Assert.Equal(t.MaxScrollback, Bar(t).Value);
        Assert.Equal([.. lines, "$"], History(t));
        // And it follows again.
        s.Print(Text(Lines(s.Rows + 5, "more")));
        Assert.Equal(t.MaxScrollback, t.ViewportY);
        Assert.Equal("", s.Pty.Typed);
    }

    /// <summary>In a session a controller opened: from the menu of the terminal and from the command palette. The server gets
    /// not one byte.</summary>
    [AvaloniaFact]
    public async Task TheMenuAndThePaletteSendNothingToTheServer()
    {
        Appearance.Apply(new StudioPreferences { CursorBlink = false });
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
        using var h = new StudioHarness();
        var window = new MainWindow { Width = 1280, Height = 760, DataContext = h.Model };
        window.Show();
        try
        {
            var w = await window.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-newtab", "唤醒", "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"]));
            var t = w!.Terminal!;
            await Pump(() => t.IsLive && Page(t).Any(l => l.Contains("SYNTHETIC")));
            Settle(window);
            string[] greeting = Page(t).Reverse().SkipWhile(l => l.Length == 0).Reverse().ToArray();
            Assert.NotEmpty(greeting);
            int typed = fixture.Stats().GetProperty("input").GetArrayLength();

            var at = t.TranslatePoint(new Point(120, 60), window)!.Value;
            window.MouseMove(at);
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            Settle(window);
            var menu = window.GetVisualDescendants().OfType<WorkspaceView>().Single().FindControl<ContextMenu>("TerminalMenu")!;
            Assert.True(menu.IsOpen);
            var item = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == "清空显示");
            item.Command!.Execute(null);
            menu.Close();
            Settle(window);
            AssertPage(t);
            Assert.Equal(greeting, History(t));
            Assert.Equal(greeting.Length, Bar(t).Maximum);

            t.Terminal.Write("second\r\n");
            h.Model.Palette.Open();
            h.Model.Palette.Matches.Single(m => m.Title == "清空显示").Run();
            Settle(window);
            AssertPage(t);
            Assert.Equal([.. greeting, "second"], History(t));
            t.ScrollToTop();
            Assert.Equal(greeting[0], Seen(t)[0]);

            await Pump(() => false, 1);
            Assert.Equal(typed, fixture.Stats().GetProperty("input").GetArrayLength());
            Assert.True(w.IsConnected, w.Status);
        }
        finally { window.Close(); Appearance.Apply(new StudioPreferences()); }
    }

    // ---------- what programs send ----------

    /// <summary>What programs send to clear the screen, in whatever pieces it arrives: only the new prompt is on the page, and
    /// every line is above it, in order, without blank pages in between however often it is done.</summary>
    [AvaloniaFact]
    public void AClearInTheTerminalKeepsWhatWasOnTheScreen()
    {
        (string Name, string Sequence)[] clears =
        [
            ("clear", "\u001b[H\u001b[2J\u001b[3J"), ("clear of macOS, cls", "\u001b[3J\u001b[H\u001b[2J"), ("Ctrl+L", "\u001b[H\u001b[2J"),
            ("clear of vt100", "\u001b[H\u001b[J"), ("with colours and modes between", "\u001b[1;1H\u001b[0m\u001b[?25l\u001b[0J\u001b[?25h"), ("reset", "\u001bc"),
        ];
        foreach (var (name, sequence) in clears)
        {
            foreach (bool split in new[] { false, true })
            {
                using var s = new Scene();
                var t = s.Terminal;
                var expected = new List<string>();
                for (int round = 0; round < 4; round++)
                {
                    // Less than a screen, more than one, and nothing but the prompt.
                    var lines = Lines(round switch { 0 => 4, 1 => s.Rows * 2 + 3, 2 => 0, _ => 2 }, "round " + round);
                    s.Print(Text(lines) + "root@web:~# clear\r\n");
                    expected.AddRange(lines);
                    expected.Add(round == 0 ? "root@web:~# clear" : "root@web:~# root@web:~# clear");
                    if (round > 0 && lines.Length > 0) { expected[^(lines.Length + 1)] = "root@web:~# " + lines[0]; expected[^1] = "root@web:~# clear"; }
                    if (split) foreach (char c in sequence) s.Print(c.ToString()); else s.Print(sequence);
                    s.Print("root@web:~# ");
                    AssertPage(t, "root@web:~#");
                    Assert.True(expected.SequenceEqual(History(t)), name + ", round " + round + ":\n" + string.Join('\n', History(t)));
                    Assert.Equal(expected.Count, t.MaxScrollback);
                    Assert.Equal(t.MaxScrollback, t.ViewportY);
                    Assert.Equal(t.MaxScrollback, Bar(t).Maximum);
                }
                t.ScrollToTop();
                Assert.Equal(expected.Take(s.Rows), Seen(t));
            }
        }
    }

    /// <summary>A shell that draws its prompt again on the first row (zsh: a clock in the prompt, a resize) clears nothing: no
    /// copies of the prompt in the history. Taken from what zsh 5.9 sends.</summary>
    [AvaloniaFact]
    public void APromptThatIsDrawnAgainIsNotAClear()
    {
        using var s = new Scene();
        var t = s.Terminal;
        s.Print("before\r\nz% \u001b[H\u001b[2J\u001b[0m\u001b[27m\u001b[24m\u001b[Jz% \u001b[K");
        for (int i = 0; i < 50; i++) s.Print("\r\r\u001b[0m\u001b[27m\u001b[24m\u001b[Jz% echo a\u001b[K");
        AssertPage(t, "z% echo a");
        Assert.Equal(["before", "z%"], History(t));
    }

    /// <summary>What a program left behind does not matter: margins, a colour for the background, a saved cursor. A line that
    /// wrapped is still one line up there.</summary>
    [AvaloniaFact]
    public async Task MarginsColoursAndWrappedLinesDoNotMatter()
    {
        using var s = new Scene();
        var t = s.Terminal;
        string longLine = new('w', t.Terminal.Cols + 10);
        s.Print(longLine + "\r\nplain\r\n");
        // DECSTBM and DECSLRM; the cursor saved at row 6, column 9; a red background.
        s.Print("\u001b[2;4r\u001b[?69h\u001b[3;12s\u001b[6;9H\u001b7\u001b[41m\u001b[H\u001b[2J");
        Assert.Equal([longLine[..t.Terminal.Cols], longLine[t.Terminal.Cols..], "plain"], History(t));
        AssertPage(t);
        Assert.NotEqual(257, t.Terminal.Buffer.GetLine(t.Terminal.Buffer.YBase)![0].Attributes.GetBgColor()); // erased in the colour that was set
        s.Print("\u001b8");
        Assert.Equal((8, 5), (t.Terminal.Buffer.X, t.Terminal.Buffer.Y)); // where it was saved on the screen
        s.Print("\u001b[?69l\u001b[r\u001b[0m\u001b[H\u001b[2J");
        t.Terminal.Selection.SelectAll();
        await t.CopyAsync();
        Assert.StartsWith(longLine + "\n", (await s.Window.Clipboard!.TryGetTextAsync())!.Replace("\r", ""));
    }

    // ---------- full-screen programs ----------

    /// <summary>vim, htop, less, tmux: what they draw and erase on the alternate screen never gets among the lines of the shell,
    /// and the shell's screen is back as it was.</summary>
    [AvaloniaFact]
    public void AFullScreenProgramStaysOutOfTheHistory()
    {
        foreach (string mode in new[] { "1049", "1047", "47" })
        {
            using var s = new Scene();
            var t = s.Terminal;
            var lines = Lines(s.Rows + 5);
            s.Print(Text(lines) + "$ vim");
            var history = History(t);
            var page = Page(t);
            s.Print($"\u001b[?{mode}h\u001b[H\u001b[2J" + Text(Lines(s.Rows - 1, "vim")));
            for (int i = 0; i < 5; i++) s.Print("\u001b[H\u001b[2J\u001b[3Jvim redraws\u001b[H\u001b[Jvim again");
            Assert.True(t.Terminal.IsAlternateBufferActive);
            t.ClearScreen(); // "清空显示" while it runs: its page, nothing else
            Assert.Equal(0, t.MaxScrollback);
            s.Print("vim\u001b[2J\u001b[?" + mode + "l");
            Assert.False(t.Terminal.IsAlternateBufferActive);
            Assert.Equal(history, History(t));
            Assert.Equal(page, Page(t));
            Assert.Equal(history.Length, t.MaxScrollback);
            Assert.Equal(history.Length, Bar(t).Maximum);
            Assert.Equal("", s.Pty.Typed);
        }
    }

    /// <summary>"reset" after a program died and left its screen behind: the lines of the shell are there, its own are not, and
    /// the scroll bar works again.</summary>
    [AvaloniaFact]
    public void AResetOutOfAFullScreenProgramKeepsTheShell()
    {
        using var s = new Scene();
        var t = s.Terminal;
        var lines = Lines(s.Rows + 5);
        s.Print(Text(lines) + "$ vim");
        s.Print("\u001b[?1049h\u001b[H\u001b[2Jvim");
        s.Print("\u001bc$ ");
        AssertPage(t, "$");
        Assert.Equal([.. lines, "$ vim"], History(t));
        Assert.Equal(t.MaxScrollback, Bar(t).Maximum);
        Assert.Equal(t.MaxScrollback, t.ViewportY);
        var over = t.TranslatePoint(new Point(60, 60), s.Window)!.Value;
        s.Window.MouseWheel(over, new Vector(0, 1));
        Settle(s.Window);
        Assert.True(t.ViewportY < t.MaxScrollback);
        Assert.Equal("", s.Pty.Typed); // the wheel scrolls; it is not given to the program as keys
        s.Print(Text(Lines(s.Rows * 2, "after")));
        t.ScrollToTop();
        Assert.Equal(lines[0], Seen(t)[0]);
    }

    // ---------- find, and a full scrollback ----------

    [AvaloniaFact]
    public void FindReachesWhatWasCleared()
    {
        using var s = new Scene();
        var t = s.Terminal;
        s.Print("needle one\r\n" + Text(Lines(s.Rows * 2)) + "needle two\r\n$ ");
        t.ClearScreen();
        s.Print("$ ");
        var find = new TerminalFindViewModel(() => t) { Text = "needle" };
        find.Open();
        Assert.Equal("2/2", find.Summary);
        Assert.Contains("needle two", Seen(t));
        find.PreviousCommand.Execute(null);
        Assert.Equal("1/2", find.Summary);
        Assert.Contains("needle one", Seen(t));
        // Cleared again while it is open: the matches stay where they are.
        s.Print("needle three\r\n\u001b[H\u001b[2J\u001b[3J$ ");
        find.NextCommand.Execute(null);
        Assert.Equal("2/3", find.Summary);
        Assert.Contains("needle two", Seen(t));
        find.NextCommand.Execute(null);
        Assert.Equal("3/3", find.Summary);
        Assert.Contains("$ needle three", Seen(t));
        find.Close();
    }

    /// <summary>A scrollback that is full drops its oldest lines, on a clear as on any output: as many as it holds stay, the
    /// selection and the matches go with their text, and what fell off is simply gone.</summary>
    [AvaloniaFact]
    public async Task AFullScrollbackDropsItsOldestLines()
    {
        using var s = new Scene(scrollback: 100); // the least the settings allow
        var t = s.Terminal;
        var lines = Lines(300);
        s.Print(Text(lines));
        Assert.Equal(100, t.MaxScrollback);
        var find = new TerminalFindViewModel(() => t) { Text = "line 2" };
        find.Open();
        // On the page: it moves up with its text.
        t.ScrollToBottom();
        var view = t.FindDescendantOfType<TerminalView>()!;
        double height = view.CursorCell()!.Value.Height;
        var row = view.TranslatePoint(new Point(2, height * 2.5), s.Window)!.Value;
        string selected = Seen(t)[2];
        s.Window.MouseDown(row, MouseButton.Left);
        s.Window.MouseMove(row + new Point(200, 0), RawInputModifiers.LeftMouseButton);
        s.Window.MouseUp(row + new Point(200, 0), MouseButton.Left);

        t.ClearScreen();
        AssertPage(t);
        Assert.Equal(100, t.MaxScrollback);
        Assert.Equal(lines.TakeLast(100), History(t));
        await t.CopyAsync();
        Assert.Equal(selected, (await s.Window.Clipboard!.TryGetTextAsync())!.TrimEnd());
        find.PreviousCommand.Execute(null);
        Assert.EndsWith("/100", find.Summary);
        Assert.Contains(Seen(t), l => l.StartsWith("line 2", StringComparison.Ordinal));

        // Until all of it has fallen off, by clearing alone.
        for (int i = 0; i < 30; i++)
        {
            s.Print(Text(Lines(5, "new " + i)) + (i % 2 == 0 ? "\u001b[H\u001b[2J\u001b[3J" : "\u001bc"));
            t.ClearScreen();
            find.NextCommand.Execute(null);
            _ = t.HasSelection;
            s.Window.CaptureRenderedFrame();
        }
        Assert.Equal("无匹配", find.Summary);
        Assert.Equal(100, t.MaxScrollback);
        Assert.Equal(Enumerable.Range(10, 20).SelectMany(i => Lines(5, "new " + i)), History(t));
        t.ScrollToTop();
        Assert.Equal("new 10 000", Seen(t)[0]);
        find.Close();
    }

    /// <summary>Someone who is reading further up is not moved by a clear: the same lines stay in front of them, also when the
    /// full scrollback drops lines at the top.</summary>
    [AvaloniaFact]
    public void AClearDoesNotMoveSomeoneReadingFurtherUp()
    {
        foreach (int scrollback in new[] { 1000, 100 })
        {
            using var s = new Scene(scrollback);
            var t = s.Terminal;
            s.Print(Text(Lines(300)));
            Assert.Equal(scrollback == 100, t.MaxScrollback == 100);
            t.ViewportY = t.MaxScrollback - 5;
            var seen = Seen(t);
            s.Print("\u001b[H\u001b[2J\u001b[3J$ ");
            Assert.Equal(seen, Seen(t));
            Assert.Equal(t.ViewportY, Bar(t).Value);
            Assert.Equal(t.MaxScrollback, Bar(t).Maximum);
        }
    }

    // ---------- another size ----------

    /// <summary>A cleared page stays cleared when the terminal gets another size (a panel opens, the window grows): the prompt
    /// stays at its top, and nothing of the history comes back or is lost, whether the scrollback is full or not.</summary>
    [AvaloniaFact]
    public void AClearedPageKeepsItsPlaceInAnotherSize()
    {
        foreach (int scrollback in new[] { 1000, 100 })
        {
            using var s = new Scene(scrollback);
            var t = s.Terminal;
            s.Print(Text(Lines(300)));
            t.ClearScreen();
            Assert.Equal(scrollback == 100, t.MaxScrollback == 100);
            s.Print("$ ");
            var history = History(t);
            int rows = s.Rows;
            foreach (int height in new[] { 220, 400, 640, 180, 400 })
            {
                s.Window.Height = height;
                Settle(s.Window);
                Assert.True(height == 400 ? s.Rows == rows : s.Rows != rows);
                AssertPage(t, "$");
                Assert.Equal(history, History(t));
                Assert.Equal(history.Length, t.MaxScrollback);
                Assert.Equal((2, 0), (t.Terminal.Buffer.X, t.Terminal.Buffer.Y));
            }
        }
    }

    // ---------- what it looks like ----------

    [AvaloniaFact]
    public void ScreenshotsOfAClearedPageAndOfTheWayBack()
    {
        using var s = new Scene();
        s.Print(Text(Lines(60)) + "root@web:~# ");
        s.Terminal.ClearScreen();
        s.Print("root@web:~# ");
        void Shot(string name) { Settle(s.Window); s.Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, name + ".png")); }
        Shot("terminal-cleared");
        s.Terminal.FindDescendantOfType<TerminalView>()!.ScrollPageUp();
        Shot("terminal-cleared-scrolled-back");
    }
}
