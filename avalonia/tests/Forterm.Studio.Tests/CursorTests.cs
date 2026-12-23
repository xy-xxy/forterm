using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Studio.Controls;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Iciclecreek.Terminal;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>A blinking cursor stays lit while it moves and until it has stood still for a whole period (alpha.37): in the
/// terminal (<see cref="TerminalView.SteadyCursorOnMove"/>, a patch that is off by default) and in the editor (what
/// AvaloniaEdit does by itself). Judged from the frames that are drawn. The tests run on a real clock; a moment at which
/// the machine stood still for as long as a period proves nothing and is left out.</summary>
public sealed class CursorTests
{
    /// <summary>A frame has come by then (the view draws at most 30 a second), and a dark half lasts far longer.</summary>
    const int Looks = 12;
    static readonly TimeSpan Look = TimeSpan.FromMilliseconds(12);

    static void Settle(Window window) { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } }

    static bool Near(Color pixel, Color colour) => Math.Abs(pixel.R - colour.R) < 12 && Math.Abs(pixel.G - colour.G) < 12 && Math.Abs(pixel.B - colour.B) < 12;

    static bool AnyPixel(Window window, Color colour, Rect area)
    {
        using var frame = window.CaptureRenderedFrame();
        if (frame is null) return false;
        using var buffer = frame.Lock();
        bool bgra = buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888;
        int rOff = bgra ? 2 : 0, bOff = bgra ? 0 : 2;
        int x0 = Math.Max(0, (int)area.X), x1 = Math.Min(buffer.Size.Width, (int)Math.Ceiling(area.Right));
        int y0 = Math.Max(0, (int)area.Y), y1 = Math.Min(buffer.Size.Height, (int)Math.Ceiling(area.Bottom));
        if (x1 <= x0 || y1 <= y0) return false;
        byte[] row = new byte[buffer.RowBytes];
        for (int y = y0; y < y1; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (int x = x0; x < x1; x++)
            {
                int o = x * 4;
                if (Math.Abs(row[o + rOff] - colour.R) < 12 && Math.Abs(row[o + 1] - colour.G) < 12 && Math.Abs(row[o + bOff] - colour.B) < 12)
                    return true;
            }
        }
        return false;
    }

    /// <summary>How much of an area of the window (0 to 1) is drawn in a colour.</summary>
    static double Share(Window window, Color colour, Rect area) => Share(window, p => Near(p, colour), area);
    static double Share(Window window, Func<Color, bool> counts, Rect area)
    {
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        bool bgra = buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888;
        byte[] row = new byte[buffer.RowBytes];
        int count = 0, all = 0;
        for (int y = Math.Max(0, (int)area.Y); y < Math.Min(buffer.Size.Height, (int)Math.Ceiling(area.Bottom)); y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (int x = Math.Max(0, (int)area.X); x < Math.Min(buffer.Size.Width, (int)Math.Ceiling(area.Right)); x++, all++)
            {
                if (counts(Color.FromRgb(row[x * 4 + (bgra ? 2 : 0)], row[x * 4 + 1], row[x * 4 + (bgra ? 0 : 2)]))) count++;
            }
        }
        return all == 0 ? 0 : (double)count / all;
    }

    sealed class Screen : IDisposable
    {
        static readonly Color Cursor = Color.Parse("#00FF40");
        public StudioTerminalControl Terminal { get; } = new();
        public CommandHintsTests.ScreenPty Pty { get; } = new();
        public Button Elsewhere { get; } = new() { Content = "别处" };
        public Window Window { get; }
        public TimeSpan Rate { get; }

        public Screen(int rate)
        {
            Rate = TimeSpan.FromMilliseconds(rate);
            DockPanel.SetDock(Elsewhere, Dock.Bottom);
            Window = new Window { Width = 800, Height = 420, Content = new DockPanel { Children = { Elsewhere, Terminal } } };
            Terminal.CursorStyle = XTerm.Common.CursorStyle.Block;
            Terminal.CursorColor = Cursor;
            Terminal.CursorBlink = true;
            Terminal.CursorBlinkRate = rate;
            Window.Show();
            Settle(Window);
            Terminal.AttachWhenReady(Pty);
            Settle(Window);
            Terminal.FocusTerminal();
            Settle(Window);
        }

        TerminalView View => Terminal.FindDescendantOfType<TerminalView>()!;
        Rect Cell() => View.CursorCell() is { } cell && View.TranslatePoint(cell.Position, Window) is { } at ? new Rect(at, cell.Size) : default;
        /// <summary>A filled block where the cursor is (among blanks: a character in it would be drawn over it).</summary>
        public bool IsLit => Share(Window, Cursor, Cell()) > 0.6;
        /// <summary>Its outline: how a terminal without the keyboard shows it.</summary>
        public bool IsOutlined => !IsLit && Share(Window, p => p.G > p.R + 50 && p.G > p.B + 30, Cell().Inflate(1)) > 0.1; // half-covered pixels
        public double Text(Func<Color, bool> counts, int columns) =>
            View.CursorCell() is { } cell && View.TranslatePoint(new Point(0, cell.Y), Window) is { } at
                ? Share(Window, counts, new Rect(at, new Size(cell.Width * columns, cell.Height)))
                : 0;

        /// <summary>What the server prints, once the view has read it.</summary>
        public void Print(string text)
        {
            long until = Terminal.OutputWritten + System.Text.Encoding.UTF8.GetByteCount(text);
            Pty.Send(text);
            var clock = Stopwatch.StartNew();
            while (Terminal.OutputWritten < until && clock.Elapsed < TimeSpan.FromSeconds(10)) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(1); }
            Assert.True(Terminal.OutputWritten >= until, "the view did not read the output");
        }

        /// <summary>Waits until the cursor has gone dark in front of us; the clock runs from then.</summary>
        public async Task<Stopwatch> GoesDark()
        {
            var clock = Stopwatch.StartNew();
            while (!IsLit) { Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the cursor is never lit"); await Task.Delay(Look); }
            while (IsLit) { Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the cursor never goes dark"); await Task.Delay(Look); }
            return Stopwatch.StartNew();
        }

        /// <summary>Lit within a few frames and in every frame after, for as long as we look; null when the machine was too
        /// slow to tell.</summary>
        public async Task<bool?> LightsUp(Stopwatch since)
        {
            bool seen = false;
            for (int i = 0; i < Looks; i++)
            {
                await Task.Delay(Look);
                bool lit = IsLit;
                if (since.Elapsed >= Rate * 0.8) return null;
                if (seen && !lit) return false;
                seen |= lit;
            }
            return seen;
        }

        public void Dispose() { Terminal.Dispose(); Window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    /// <summary>Moves the cursor back and forth with a short rest after each step, far longer than a period in all.</summary>
    static async Task<(int Lit, int NotLit)> Walk(Screen screen, int steps)
    {
        int lit = 0, notLit = 0;
        for (int i = 0; i < steps; i++)
        {
            var since = Stopwatch.StartNew();
            // Left and right as the shell answers the arrow keys, and up and down as vim does.
            screen.Print((i % 4) switch { 0 => "\u001b[D", 1 => "\u001b[A", 2 => "\u001b[C", _ => "\u001b[B" });
            switch (await screen.LightsUp(since)) { case true: lit++; break; case false: notLit++; break; }
        }
        return (lit, notLit);
    }

    [AvaloniaFact]
    public async Task AMovingCursorStaysLitAndBlinksAgainOnceItStands()
    {
        using var screen = new Screen(600);
        screen.Print("\r\n\r\n[root@web ~]# cat /etc/hosts      ");
        // It blinks while it stands; moved in the dark half, it is lit at once.
        await screen.GoesDark();
        var (lit, notLit) = await Walk(screen, 24);
        Assert.Equal(0, notLit);
        Assert.True(lit >= 8, $"only {lit} steps could be judged");

        // Never dark before a whole period has passed since the last step; then it blinks as before.
        var clock = Stopwatch.StartNew();
        screen.Print("\u001b[D");
        await screen.GoesDark();
        Assert.True(clock.Elapsed >= screen.Rate, $"dark after {clock.Elapsed}");
        Assert.True(clock.Elapsed < screen.Rate * 2 + TimeSpan.FromSeconds(3), $"dark only after {clock.Elapsed}");
        await screen.GoesDark();
    }

    /// <summary>What the view does unless the host asks for more, and what Forterm.Desktop keeps.</summary>
    [AvaloniaFact]
    public async Task WithoutTheSwitchTheCursorBlinksWhereverItIs()
    {
        Assert.False(new TerminalControl().SteadyCursorOnMove);
        Assert.False(new TerminalView().SteadyCursorOnMove);
        using var screen = new Screen(600);
        Assert.True(screen.Terminal.SteadyCursorOnMove);
        screen.Terminal.SteadyCursorOnMove = false;
        screen.Print("\r\n\r\n[root@web ~]# cat /etc/hosts      ");
        await screen.GoesDark();
        var (_, notLit) = await Walk(screen, 16);
        Assert.True(notLit > 0, "it did not go dark while it moved");
    }

    /// <summary>A key lights the cursor before the server has answered; a modifier alone does not.</summary>
    [AvaloniaFact]
    public async Task AKeyLightsTheCursorBeforeItsEcho()
    {
        using var screen = new Screen(1500);
        screen.Print("[root@web ~]# ls");
        async Task<bool?> After(Action act)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var dark = await screen.GoesDark();
                act();
                if (await screen.LightsUp(dark) is { } known) return known;
            }
            return null;
        }
        long printed = screen.Terminal.OutputWritten;
        Assert.True(await After(() => { screen.Window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null); screen.Window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null); }));
        Assert.Contains("\u001b[D", screen.Pty.Typed);
        // As an input method commits it: text without a key.
        Assert.True(await After(() => screen.Window.KeyTextInput("中")));
        Assert.Contains("中", screen.Pty.Typed);
        Assert.False(await After(() => { screen.Window.KeyPress(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null); screen.Window.KeyRelease(Key.LeftShift, RawInputModifiers.None, PhysicalKey.ShiftLeft, null); }));
        Assert.Equal(printed, screen.Terminal.OutputWritten);
    }

    [AvaloniaFact]
    public async Task WithoutBlinkingOrTheKeyboardItIsAsBefore()
    {
        using var screen = new Screen(300);
        screen.Print("[root@web ~]# ");
        async Task Always(Func<bool> what, string otherwise)
        {
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < Looks && !what(); i++) await Task.Delay(Look);
            while (clock.Elapsed < screen.Rate * 3.5) { Assert.True(what(), otherwise); await Task.Delay(Look); }
        }
        // Another control has the keyboard: an outline that does not blink, also when it was dark at that moment.
        await screen.GoesDark();
        screen.Elsewhere.Focus();
        await Always(() => screen.IsOutlined, "no steady outline without the keyboard");
        screen.Terminal.FocusTerminal();
        await screen.GoesDark();
        // "光标闪烁" off: always there; on again: it blinks.
        screen.Terminal.CursorBlink = false;
        await Always(() => screen.IsLit, "dark although blinking is off");
        screen.Terminal.CursorBlink = true;
        await screen.GoesDark();
    }

    /// <summary>Blinking text (SGR 5) keeps its own rhythm while the cursor moves.</summary>
    [AvaloniaFact]
    public async Task BlinkingTextGoesOnBlinkingWhileTheCursorMoves()
    {
        using var screen = new Screen(300);
        screen.Print("\u001b[5;38;2;255;0;255m\u2588\u2588\u2588\u2588\u2588\u2588\u2588\u2588\u001b[0m   ");
        int shown = 0, hidden = 0;
        var clock = Stopwatch.StartNew();
        for (int i = 0; (shown < 3 || hidden < 3) && clock.Elapsed < TimeSpan.FromSeconds(20); i++)
        {
            screen.Print(i % 2 == 0 ? "\u001b[D" : "\u001b[C");
            await Task.Delay(Look * 4);
            if (screen.Text(p => p.R > p.G + 60 && p.B > p.G + 60, 8) > 0.01) shown++; else hidden++;
        }
        Assert.True(shown >= 3 && hidden >= 3, $"shown {shown}, hidden {hidden}");
    }

    /// <summary>6 MiB at once with <see cref="TerminalView.SteadyCursorOnMove"/> on: the window goes on answering.</summary>
    [AvaloniaFact]
    public async Task AFloodDoesNotHoldUpTheWindow()
    {
        Appearance.Apply(new StudioPreferences()); // an earlier test may have left the blinking off
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
        using var h = new StudioHarness();
        var window = new MainWindow { Width = 1240, Height = 720, DataContext = h.Model };
        window.Show();
        try
        {
            var p = new StudioProfile { Name = "洪水", Protocol = "ssh", Host = "127.0.0.1", Port = fixture.Port, User = "synthetic", HasPassword = true };
            await h.Credentials.SavePasswordAsync(p.Id, "synthetic-only", CancellationToken.None);
            h.Store.Upsert(p);
            var w = await h.Model.OpenProfileAsync(p);
            Assert.True(w.IsConnected, w.Status);
            Settle(window);
            var terminal = window.GetVisualDescendants().OfType<StudioTerminalControl>().Single();
            Assert.True(terminal.SteadyCursorOnMove && terminal.CursorBlink);
            terminal.FocusTerminal();
            long before = terminal.OutputWritten, all = 6L * 1024 * 1024;
            fixture.Command("flood");
            var clock = Stopwatch.StartNew();
            var longest = TimeSpan.Zero;
            int answers = 0;
            while (terminal.OutputWritten < before + all && clock.Elapsed < TimeSpan.FromSeconds(60))
            {
                // What a click or a key waits for: a place in the window's own queue.
                var asked = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
                if (asked.Elapsed > longest) longest = asked.Elapsed;
                answers++;
                window.CaptureRenderedFrame()?.Dispose();
                await Task.Delay(5);
            }
            Assert.True(terminal.OutputWritten >= before + all, $"{terminal.OutputWritten - before} bytes after {clock.Elapsed}");
            Assert.True(longest < TimeSpan.FromSeconds(2), $"the window did not answer for {longest} ({answers} answers)");
        }
        finally { foreach (var w in h.Model.Workspaces.ToList()) h.Model.Close(w); window.Close(); Dispatcher.UIThread.RunJobs(); }
    }

    /// <summary>The editor's caret: AvaloniaEdit starts its blinking anew whenever it moves, with keys, the mouse or typing.</summary>
    [AvaloniaFact]
    public async Task TheEditorsCaretStaysLitWhileItMoves()
    {
        var caret = Color.Parse("#00FF40");
        var view = new EditorView();
        var window = new Window { Width = 800, Height = 420, Content = view };
        window.Show();
        try
        {
            var editor = view.FindControl<AvaloniaEdit.TextEditor>("Editor")!;
            editor.Document = new AvaloniaEdit.Document.TextDocument(string.Join("\n", Enumerable.Repeat("              ", 30)));
            Settle(window);
            editor.TextArea.Caret.CaretBrush = new SolidColorBrush(caret);
            editor.TextArea.Focus();
            Settle(window);
            Rect textViewArea = editor.TextArea.TextView.TranslatePoint(default, window) is { } origin && editor.TextArea.TextView.Bounds.Size is { Width: > 0, Height: > 0 } size
                ? new Rect(origin, size)
                : new Rect(window.ClientSize);
            bool Lit() => AnyPixel(window, caret, textViewArea);
            async Task Until(bool lit) { var clock = Stopwatch.StartNew(); while (Lit() != lit) { Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), "the caret does not blink"); await Task.Delay(Look); } }
            await Until(true);
            await Until(false);
            var period = TimeSpan.FromMilliseconds(500);
            var sampleBudget = TimeSpan.FromMilliseconds(220);
            int judged = 0;
            var at = editor.TextArea.TextView.TranslatePoint(new Point(30, 30), window)!.Value;
            for (int i = 0; i < 24; i++)
            {
                var since = Stopwatch.StartNew();
                switch (i % 4)
                {
                    case 0: window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null); break;
                    case 1: window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null); break;
                    case 2: window.MouseDown(at + new Point(i * 2, i), MouseButton.Left); window.MouseUp(at + new Point(i * 2, i), MouseButton.Left); break;
                    default: window.KeyTextInput(" "); break;
                }
                bool seen = false, all = true;
                int samples = 0;
                while (since.Elapsed < sampleBudget && samples < Looks)
                {
                    await Task.Delay(Look);
                    bool lit = Lit();
                    if (since.Elapsed >= period * 0.8) break;
                    samples++;
                    if (seen && !lit) all = false;
                    seen |= lit;
                }
                if (samples >= 4)
                {
                    judged++;
                    Assert.True(seen && all, $"dark after step {i}");
                }
            }
            Assert.True(judged >= 8, $"only {judged} steps could be judged");
            await Until(false); // and it blinks again
        }
        finally { window.Close(); Dispatcher.UIThread.RunJobs(); }
    }
}
