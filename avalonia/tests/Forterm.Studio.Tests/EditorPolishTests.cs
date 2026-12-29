using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Rendering;
using Forterm.Core;
using Forterm.Studio.Controls;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>The built-in editor: line numbers set apart from the text, indentation guides, the files of a server it
/// recognises, columns with the middle button, and brackets that belong together. Real pointer and key events; what is
/// drawn is read from the rendered frame.</summary>
public sealed class EditorPolishTests
{
    sealed class FakeDocument(string path, string text) : IRemoteTextDocument
    {
        sealed class FakeSource : IRemoteFileSource
        {
            public Guid SourceId { get; } = Guid.NewGuid();
            public FileResource Resource => throw new NotSupportedException();
            public bool IsAvailable => true;
            public CancellationToken Closed => CancellationToken.None;
            public WorkspaceProtocol Protocol => WorkspaceProtocol.Sftp;
            public string? CloseReason => null;
            public void Dispose() { }
        }
        public IRemoteFileSource Source { get; } = new FakeSource();
        public string Path => path; public string Text => text; public bool HasBom => false; public bool Exists => true; public bool CanReplace => true;
        public Task<IRemoteTextDocument> SaveAsync(string text, IProgress<TransferProgress> progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<IRemoteTextDocument> SaveAsNewAsync(string name, string text, IProgress<TransferProgress> progress, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>One editor in a window of its own. The preferences of before come back at the end.</summary>
    sealed class Scene : IDisposable
    {
        readonly StudioPreferences before = Appearance.Current;
        public readonly Window Window;
        public readonly EditorView View;
        public readonly TextEditor Editor;
        public TextArea Area => Editor.TextArea;
        public TextView Text => Area.TextView;
        public IndentGuides Guides => Text.BackgroundRenderers.OfType<IndentGuides>().Single();
        public EditorGutter Gutter => Area.LeftMargins.OfType<EditorGutter>().Single();
        public string Position => View.FindControl<TextBlock>("PositionText")!.Text!;
        public string Selected => View.FindControl<TextBlock>("SelectionText")!.Text!;
        public string[] Lines => Editor.Text.Split('\n');

        public Scene(string path, string text, StudioPreferences? preferences = null, int width = 900, int height = 520)
        {
            try
            {
                Appearance.Apply(preferences ?? new StudioPreferences());
                View = new EditorView { DataContext = new EditorTabViewModel(new FakeDocument(path, text), "回环主机", new TransferQueue(), new ScriptedInteraction(), (_, _) => { }, _ => { }) };
                Editor = View.FindControl<TextEditor>("Editor")!;
                Window = new Window { Width = width, Height = height, Content = View };
                Window.Show();
                Settle();
                Area.Focus();
                Settle();
            }
            catch { Dispose(); throw; }
        }

        public void Settle() { EditorPolishTests.Settle(Window); }
        public void Shot(string name) { Settle(); Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, name + ".png")); }
        public void CaretAt(string part, int beyond = 0) { Area.ClearSelection(); Editor.CaretOffset = Editor.Text.IndexOf(part, StringComparison.Ordinal) + beyond; Settle(); }

        /// <summary>In the window: the middle of a line, at the boundary before a column (also one behind the end of the line).</summary>
        public Point At(int line, int column) => Text.TranslatePoint(new Point((column - 1) * Text.WideSpaceWidth + 0.5 - Text.HorizontalOffset,
            Text.GetVisualTopByDocumentLine(line) + Text.DefaultLineHeight / 2 - Text.VerticalOffset), Window)!.Value;
        public void Down(Point at) { Window.MouseMove(at); Window.MouseDown(at, MouseButton.Middle); }
        public void Move(Point at) => Window.MouseMove(at, RawInputModifiers.MiddleMouseButton);
        public void Up(Point at) => Window.MouseUp(at, MouseButton.Middle);
        public void Drag(Point from, Point to) { Down(from); Move(new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2)); Move(to); Up(to); Settle(); }
        public void Type(string text) { Window.KeyTextInput(text); Settle(); }
        public void Press(PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None) { Window.KeyPressQwerty(key, modifiers); Window.KeyReleaseQwerty(key, modifiers); Settle(); }

        public void Dispose() { Window?.Close(); Appearance.Apply(before); }
    }

    static readonly RawInputModifiers Main = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
    static void Settle(Window window) { for (int i = 0; i < 3; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } window.CaptureRenderedFrame(); }
    static async Task Pump(Func<bool> until, double seconds = 10)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The colours of what a window shows.</summary>
    sealed class Picture
    {
        readonly byte[] bytes;
        readonly int stride, width, height;
        readonly bool bgra;
        public Picture(Window window)
        {
            using var frame = window.CaptureRenderedFrame()!;
            using var buffer = frame.Lock();
            (stride, width, height, bgra) = (buffer.RowBytes, buffer.Size.Width, buffer.Size.Height, buffer.Format == Avalonia.Platform.PixelFormat.Bgra8888);
            bytes = new byte[stride * height];
            Marshal.Copy(buffer.Address, bytes, 0, bytes.Length);
        }
        public Color this[double x, double y]
        {
            get
            {
                int at = (int)y * stride + (int)x * 4;
                Assert.InRange((int)x, 0, width - 1);
                Assert.InRange((int)y, 0, height - 1);
                return bgra ? Color.FromRgb(bytes[at + 2], bytes[at + 1], bytes[at]) : Color.FromRgb(bytes[at], bytes[at + 1], bytes[at + 2]);
            }
        }
        /// <summary>How much what is written there stands out from what is behind it (its upper left corner).</summary>
        public double Contrast(Rect area)
        {
            var behind = this[area.X, area.Y];
            double most = 1;
            for (int y = (int)area.Y; y < area.Bottom - 1; y++) for (int x = (int)area.X; x < area.Right - 1; x++) most = Math.Max(most, TerminalSchemes.Contrast(this[x, y], behind));
            return most;
        }
    }

    /// <summary>The colour of a selection without a width lies over the carets of its lines.</summary>
    static bool Near(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) < 80;
    static Color Of(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    const string Script = """
        #!/bin/bash
        function deploy() {
            local app="$1"

            if [ -d "/opt/$app" ]; then
                for host in 10.0.0.11 10.0.0.12; do
                    rsync -az "/opt/$app/" "root@$host:/opt/$app/"

                    ssh "$host" systemctl restart "$app"
                done
            fi
        }

        export APP_HOME=/opt/app
        export APP_PORT=8080
        export APP_USER=app
        export APP_LOGS=/var/log
        deploy "$APP_HOME"
        """;

    // ---------- line numbers ----------

    /// <summary>For reading the colour of the numbers from the frame. With thin strokes (13 px, and the fonts differ from system to
    /// system) no pixel may be covered whole, and how much a digit stands out depends on where its strokes fall. All of the text
    /// fits into the window: no scroll bar lies over the line beside the numbers.</summary>
    static Scene Large(StudioPreferences preferences) => new("/root/deploy.sh", Script, preferences with { EditorFontSize = 24 }, 1300, 900);

    /// <summary>What the numbers of the lines look like: how far each stands out from what is behind it (its strongest pixel).</summary>
    static double Number(Scene s, Picture picture, int line)
    {
        var at = s.Gutter.TranslatePoint(new Point(1, s.Text.GetVisualTopByDocumentLine(line) - s.Text.VerticalOffset + 1), s.Window)!.Value;
        return picture.Contrast(new Rect(at, new Size(s.Gutter.LineAt - 3, s.Text.DefaultLineHeight - 1)));
    }

    [AvaloniaTheory]
    [InlineData("暗夜")]
    [InlineData("明亮")]
    public void TheNumbersAreSetApartAndTheLineOfTheCaretStandsOut(string theme)
    {
        using var s = Large(new StudioPreferences { Theme = theme });
        // Ours takes the place of the component's margin and its dotted line.
        Assert.Same(s.Gutter, Assert.Single(s.Area.LeftMargins));
        s.CaretAt("local app");
        Assert.Equal("行 3，列 5", s.Position);
        var picture = new Picture(s.Window);
        Color back = Of(s.Editor.Background), line = Of(s.Gutter.Colours.Line);

        // A line one pixel wide from the top of the editor to its end, also under the last line of the text, with room on both sides.
        var at = s.Gutter.TranslatePoint(new Point(s.Gutter.LineAt, 0), s.Window)!.Value;
        var editor = s.Editor.TranslatePoint(default, s.Window)!.Value;
        double x = Math.Round(at.X);
        for (double y = editor.Y + 1; y < editor.Y + s.Editor.Bounds.Height - 1; y++) Assert.Equal(line, picture[x, y]);
        double below = s.Text.TranslatePoint(new Point(0, s.Text.DocumentHeight + 20), s.Window)!.Value.Y;
        Assert.Equal((back, back), (picture[x - 1, below], picture[x + 1, below]));
        Assert.NotEqual(back, line);
        Assert.InRange(TerminalSchemes.Contrast(line, back), 1.15, 4); // seen, and not louder than the text
        Assert.True(s.Text.TranslatePoint(default, s.Window)!.Value.X - x > EditorGutter.Gap - 1);

        // The numbers can be read; the one of the caret's line more easily than the others.
        double plain = Number(s, picture, 2), own = Number(s, picture, 3);
        Assert.InRange(plain, 3.5, own - 2);
        Assert.InRange(Number(s, picture, 5), plain - 1, plain + 1);
        // It follows the caret.
        s.CaretAt("done");
        picture = new Picture(s.Window);
        Assert.InRange(Number(s, picture, 3), plain - 1, plain + 1);
        Assert.InRange(Number(s, picture, 10), own - 1, own + 1);
        if (theme != "明亮") return;
        using var usual = new Scene("/root/deploy.sh", Script, new StudioPreferences { Theme = theme });
        usual.CaretAt("(", 1);
        usual.Shot("editor-polish-light");
    }

    [AvaloniaFact]
    public void TheNumbersOfAllSelectedLinesStandOut()
    {
        using var s = Large(new StudioPreferences());
        bool[] Marked() { var picture = new Picture(s.Window); double caret = Number(s, picture, s.Area.Caret.Line); return Enumerable.Range(1, 18).Select(i => Number(s, picture, i) > caret - 1.5).ToArray(); }
        void Are(int first, int last) { s.Settle(); Assert.Equal(Enumerable.Range(1, 18).Select(i => i >= first && i <= last), Marked()); }
        var text = s.Editor.Document;
        s.Editor.CaretOffset = 0;
        Are(1, 1);
        s.Editor.Select(text.GetOffset(3, 5), text.GetOffset(6, 3) - text.GetOffset(3, 5));
        Are(3, 6);
        Assert.EndsWith("，4 行", s.Selected);
        // Backwards: from the end to the beginning.
        s.Area.Selection = Selection.Create(s.Area, text.GetOffset(6, 3), text.GetOffset(3, 5));
        s.Area.Caret.Offset = text.GetOffset(3, 5);
        Are(3, 6);
        Assert.EndsWith("，4 行", s.Selected);
        // A column, too.
        s.Drag(s.At(14, 8), s.At(17, 12));
        Are(14, 17);
        s.CaretAt("deploy()");
        Are(2, 2);
    }

    [AvaloniaFact]
    public void TheNumbersCanBeReadInEveryScheme()
    {
        using var s = new Scene("/root/deploy.sh", Script);
        foreach (string theme in new[] { "暗夜", "明亮" })
            foreach (string scheme in TerminalSchemes.All.Select(x => x.Name).Append(TerminalSchemes.Auto))
            {
                Appearance.Apply(new StudioPreferences { Theme = theme, TerminalScheme = scheme });
                var back = Of(s.Editor.Background);
                double plain = TerminalSchemes.Contrast(Of(s.Gutter.Colours.Plain), back), strong = TerminalSchemes.Contrast(Of(s.Gutter.Colours.Strong), back), line = TerminalSchemes.Contrast(Of(s.Gutter.Colours.Line), back);
                Assert.True(plain >= EditorSyntax.LeastContrast && strong >= plain + 1.5, $"{theme} {scheme}: {plain:0.0} {strong:0.0}");
                Assert.True(line is > 1.1 and < 4, $"{theme} {scheme}: line {line:0.0}");
                double soft = TerminalSchemes.Contrast(Of(s.Guides.Soft), back), bright = TerminalSchemes.Contrast(Of(s.Guides.Strong), back);
                Assert.True(soft > 1.05 && bright > soft + 0.5, $"{theme} {scheme}: guides {soft:0.0} {bright:0.0}");
            }
    }

    // ---------- the switches ----------

    [AvaloniaFact]
    public async Task TheStatusBarAndTheSettingsAreTheSameSwitches()
    {
        var before = Appearance.Current;
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
        using var h = new StudioHarness();
        using var model = new MainWindowViewModel(h.Interaction, h.KnownHosts, h.Store, h.Credentials, settingsDirectory: h.Data);
        var window = new MainWindow { Width = 1240, Height = 720, DataContext = model };
        SettingsWindow? settings = null;
        try
        {
            Appearance.Apply(new StudioPreferences());
            window.Show();
            var w = await model.OpenProfileAsync(h.Ssh(fixture.Port, "回环主机") with { DisablePwdFollow = true, DisableListMonitor = true });
            string local = Path.Combine(h.Data, "deploy.sh");
            File.WriteAllText(local, Script);
            await w.DropAsync("/", [local]);
            await Pump(() => w.FileRoots.Any(n => n.Name == "deploy.sh"), 15);
            var tab = (await w.OpenEditorAsync(w.FileRoots.First(n => n.Name == "deploy.sh")))!;
            Settle(window);
            var view = window.GetVisualDescendants().OfType<EditorView>().Single();
            var editor = view.FindControl<TextEditor>("Editor")!;
            var guides = editor.TextArea.TextView.BackgroundRenderers.OfType<IndentGuides>().Single();
            void Click(Window on, Control control, MouseButton button = MouseButton.Left)
            {
                Settle(on);
                var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), on)!.Value;
                on.MouseMove(at); on.MouseDown(at, button); on.MouseUp(at, button);
                Settle(on);
            }
            string Text(string name) => view.FindControl<TextBlock>(name)!.Text!;
            StudioPreferences Kept() => Appearance.Load(h.Data);
            var (numbersButton, guidesButton, wrapButton) = (view.FindControl<Button>("NumbersButton")!, view.FindControl<Button>("GuidesButton")!, view.FindControl<Button>("WrapButton")!);
            Assert.Equal(("行号：开", "缩进线：开"), (Text("NumbersText"), Text("GuidesText")));
            Assert.True(numbersButton.Bounds.Right <= guidesButton.Bounds.X && guidesButton.Bounds.Right <= wrapButton.Bounds.X && wrapButton.Bounds.Right <= window.Width);
            Assert.NotEmpty(guides.Drawn);

            // The buttons change the settings, at once, on the disk and in the settings window that is open.
            var chosen = new SettingsViewModel(h.Data);
            settings = new SettingsWindow { DataContext = chosen };
            settings.Show();
            Click(window, numbersButton);
            Assert.Equal((false, false, false, "行号：关"), (Appearance.Current.EditorLineNumbers, Kept().EditorLineNumbers, chosen.EditorLineNumbers, Text("NumbersText")));
            Assert.Empty(editor.TextArea.LeftMargins);
            Click(window, guidesButton);
            Assert.Equal((false, false, false, "缩进线：关"), (Appearance.Current.EditorIndentGuides, Kept().EditorIndentGuides, chosen.EditorIndentGuides, Text("GuidesText")));
            Assert.Empty(guides.Drawn);

            // And the other way round, found by what it is called.
            foreach (string words in new[] { "缩进线", "参考线", "行号" }) { chosen.SearchText = words; Assert.True(chosen.Shown["edshow"], words); }
            chosen.SearchText = "缩进参考线";
            Settle(settings);
            ToggleSwitch Switch(string name) => settings.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => AutomationProperties.GetName(t) == name);
            Assert.Equal((false, false), (Switch("显示行号").IsChecked, Switch("显示缩进参考线").IsChecked));
            Click(settings, Switch("显示缩进参考线"));
            Settle(window);
            Assert.Equal((true, true, "缩进线：开"), (Appearance.Current.EditorIndentGuides, Kept().EditorIndentGuides, Text("GuidesText")));
            Assert.NotEmpty(guides.Drawn);
            Click(settings, Switch("显示行号"));
            Settle(window);
            Assert.Equal((true, true, "行号：开"), (Appearance.Current.EditorLineNumbers, Kept().EditorLineNumbers, Text("NumbersText")));
            Assert.IsType<EditorGutter>(Assert.Single(editor.TextArea.LeftMargins));
            settings.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "editor-polish-settings.png"));

            // The middle button selects in the text; on a tab it closes the tab as before.
            view.FocusText();
            var middle = editor.TextArea.TextView.TranslatePoint(new Point(60, 30), window)!.Value;
            window.MouseDown(middle, MouseButton.Middle);
            window.MouseMove(middle + new Point(40, 60), RawInputModifiers.MiddleMouseButton);
            window.MouseUp(middle + new Point(40, 60), MouseButton.Middle);
            Settle(window);
            Assert.IsType<RectangleSelection>(editor.TextArea.Selection);
            Assert.Contains(tab, w.Editors);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "editor-polish-window.png"));
            CloseGuard.ForgetForTest();
            Click(window, window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("chip-tab") && ReferenceEquals(b.DataContext, tab)), MouseButton.Middle);
            await Pump(() => !w.Editors.Any(), 3);
            Assert.Empty(w.Editors);
        }
        finally { settings?.Close(); window.Close(); Appearance.Apply(before); }
    }

    // ---------- indentation guides ----------

    static (int, int)[] Steps(Scene s) { s.Settle(); return s.Guides.Drawn.Select(d => (d.Line, d.Step)).ToArray(); }

    /// <summary>They are where they are said to be: in the picture, one pixel wide, and in the white space of the line.</summary>
    static void AreInThePicture(Scene s)
    {
        var picture = new Picture(s.Window);
        foreach (var (line, step, place, strong) in s.Guides.Drawn)
        {
            Assert.Equal((1, Math.Round(place.X), Math.Round(place.Y)), (place.Width, place.X, place.Y));
            var at = s.Text.TranslatePoint(place.Center, s.Window)!.Value;
            Assert.Equal(Of(strong ? s.Guides.Strong : s.Guides.Soft), picture[at.X, at.Y]);
            var shown = s.Text.GetVisualLine(line)!;
            string text = s.Editor.Document.GetText(shown.FirstDocumentLine);
            if (text.Trim().Length > 0) Assert.True(place.X < shown.GetVisualPosition(shown.GetVisualColumn(text.Length - text.TrimStart().Length), VisualYPosition.LineTop).X - s.Text.HorizontalOffset, $"{line}/{step} is in the text");
        }
    }

    [AvaloniaFact]
    public void GuidesFollowSpacesTabsAndEmptyLines()
    {
        //                  1     2      3          4  5            6    7        8  9
        const string text = "a:\n    b\n        c\n\n        d\n    e\n\t\tf\n\ng\n  h\n\n";
        using var s = new Scene("/root/x.sh", text);
        s.Editor.CaretOffset = 0;
        // Line 4 is empty and goes on between 3 and 5; 8 belongs to the block that ends above it; 11 and 12 are the end of the file.
        Assert.Equal([(2, 0), (3, 0), (3, 1), (4, 0), (4, 1), (5, 0), (5, 1), (6, 0), (7, 0), (7, 1), (8, 0), (10, 0)], Steps(s));
        AreInThePicture(s);
        // Rows meet: nothing is between the guide of one line and that of the next.
        var first = s.Guides.Drawn.Where(d => d.Step == 0 && d.Line <= 8).Select(d => d.Place).ToArray();
        for (int i = 1; i < first.Length; i++) Assert.Equal((first[0].X, first[i - 1].Bottom), (first[i].X, first[i].Y));
        // Twice as many steps with half the width.
        Appearance.Apply(Appearance.Current with { EditorTab = 2 });
        Assert.Equal(4, Steps(s).Count(d => d.Item1 == 3));
        Assert.Equal(2, Steps(s).Count(d => d.Item1 == 7)); // two tabs are two steps, whatever they are wide
        AreInThePicture(s);
        // Off: nothing is drawn, and the place is as it was behind.
        var where = s.Text.TranslatePoint(s.Guides.Drawn.First(d => d.Line == 3 && d.Step == 1).Place.Center, s.Window)!.Value;
        Appearance.Apply(Appearance.Current with { EditorIndentGuides = false });
        Assert.Empty(Steps(s));
        Assert.Equal(Of(s.Editor.Background), new Picture(s.Window)[where.X, where.Y]);
    }

    [AvaloniaFact]
    public void TheGuideOfTheBlockTheCaretIsInStandsOut()
    {
        using var s = new Scene("/root/deploy.sh", Script);
        (int Step, int From, int To)? Block()
        {
            var strong = s.Guides.Drawn.Where(d => d.Strong).ToArray();
            if (strong.Length == 0) return null;
            Assert.Single(strong.Select(d => d.Step).Distinct());
            Assert.Equal(Enumerable.Range(strong[0].Line, strong.Length), strong.Select(d => d.Line));
            return (strong[0].Step, strong[0].Line, strong[^1].Line);
        }
        s.CaretAt("rsync");
        Assert.Equal((2, 7, 9), Block()); // with the empty line in it
        AreInThePicture(s);
        s.CaretAt("done"); // the line that ends a block is about that block
        Assert.Equal((2, 7, 9), Block());
        s.CaretAt("local");
        Assert.Equal((0, 3, 11), Block());
        s.CaretAt("export");
        Assert.Null(Block());
        // The blank line itself.
        s.Editor.CaretOffset = s.Editor.Document.GetLineByNumber(8).Offset;
        s.Settle();
        Assert.Equal((2, 7, 9), Block());
        s.CaretAt("(", 1);
        s.Shot("editor-polish-dark");
    }

    [AvaloniaFact]
    public void GuidesKeepOutOfTheTextOfWrappedLinesAndOtherFonts()
    {
        string text = "a:\n    - b: " + string.Concat(Enumerable.Repeat("lorem ipsum ", 40)) + "\n        c: 1\n";
        using var s = new Scene("/root/x.yml", text, new StudioPreferences { EditorWrap = true }, 600, 400);
        s.Editor.CaretOffset = 0;
        s.Settle();
        var wrapped = s.Text.GetVisualLine(2)!;
        Assert.True(wrapped.TextLines.Count > 3);
        // Its other rows begin at the left, where the guide would go through the text.
        var own = Assert.Single(s.Guides.Drawn, d => d.Line == 2);
        Assert.Equal((0, s.Text.DefaultLineHeight), (own.Step, own.Place.Height), (a, b) => a.Item1 == b.Item1 && Math.Abs(a.Item2 - b.Item2) <= 1);
        AreInThePicture(s);
        // What follows it is where it is drawn, not where it would be without the wrapping.
        var next = s.Guides.Drawn.First(d => d.Line == 3);
        Assert.InRange(next.Place.Y - (s.Text.GetVisualLine(3)!.VisualTop - s.Text.VerticalOffset), -1, 1);
        // A font whose letters are not all as wide.
        Appearance.Apply(new StudioPreferences { EditorFont = "Helvetica" });
        s.Settle();
        Assert.NotEmpty(s.Guides.Drawn);
        AreInThePicture(s);
        // Scrolled to the side: they go with the text.
        Appearance.Apply(new StudioPreferences());
        s.Settle();
        double x = s.Guides.Drawn.First(d => d.Line == 3 && d.Step == 1).Place.X;
        ((Avalonia.Controls.Primitives.ILogicalScrollable)s.Text).Offset = new Vector(20, 0);
        s.Settle();
        Assert.Equal(20, s.Text.HorizontalOffset);
        Assert.InRange(s.Guides.Drawn.First(d => d.Line == 3 && d.Step == 1).Place.X, x - 21, x - 19);
        Assert.DoesNotContain(s.Guides.Drawn, d => d.Line == 3 && d.Step == 0);
        AreInThePicture(s);
    }

    [AvaloniaFact]
    public void GuidesCannotHoldUpTheWindow()
    {
        // Lines that begin with ten thousand spaces, and twenty thousand empty ones.
        string deep = new string(' ', 10_000) + new string('x', 2_000) + "\n", tabs = new string('\t', 10_000) + "x\n";
        foreach (string text in new[] { string.Concat(Enumerable.Repeat(deep, 40)), string.Concat(Enumerable.Repeat(tabs, 40)), "    a\n" + new string('\n', 20_000) + "    b\n", string.Concat(Enumerable.Repeat("    a\n\n", 10_000)) })
        {
            using var s = new Scene("/root/big.txt", text);
            s.Editor.CaretOffset = s.Editor.Document.GetLineByNumber(10).Offset;
            s.Editor.ScrollToLine(20);
            s.Settle();
            using var target = new RenderTargetBitmap(new PixelSize(900, 500));
            using var context = target.CreateDrawingContext();
            s.Guides.Draw(s.Text, context); // compiled
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 10; i++) s.Guides.Draw(s.Text, context);
            Assert.True(clock.ElapsedMilliseconds < 400, $"{clock.ElapsedMilliseconds} ms for 10 times"); // 15 ms each at most, and what a slow machine adds
        }
        // Only the beginning of a line is read, and only so many empty lines are gone over.
        Assert.Equal(Indents.Longest / 4, new Indents(new TextDocument(deep), 4, false, 8, 8).Steps(1));
        foreach (int empty in new[] { 1, Indents.Reach, Indents.Reach + 1, 3 * Indents.Reach })
        {
            var indents = new Indents(new TextDocument("    a\n" + new string('\n', empty) + "    b\n"), 4, false, 8, 8);
            Assert.All(Enumerable.Range(2, empty), i => Assert.Equal(empty <= Indents.Reach ? 1 : 0, indents.Steps(i)));
        }
    }

    // ---------- languages ----------

    [Theory]
    [InlineData("/root/.cshrc", "Shell")]
    [InlineData("/root/.tcshrc", "Shell")]
    [InlineData("/home/app/.kshrc", "Shell")]
    [InlineData("/etc/csh.cshrc", "Shell")]
    [InlineData("/etc/csh.login", "Shell")]
    [InlineData("/opt/a.csh", "Shell")]
    [InlineData("/opt/a.tcsh", "Shell")]
    [InlineData("/opt/config.fish", "Shell")]
    [InlineData("/opt/a.ksh", "Shell")]
    [InlineData("/opt/a.ash", "Shell")]
    [InlineData("/opt/test.bats", "Shell")]
    [InlineData("/root/.vimrc", "INI")]
    [InlineData("/root/_vimrc", "INI")]
    [InlineData("/etc/vimrc", "INI")]
    [InlineData("/etc/tmux.conf", "INI")]
    [InlineData("/root/.tmux.conf", "INI")]
    [InlineData("/root/.inputrc", "INI")]
    [InlineData("/root/.screenrc", "INI")]
    [InlineData("/var/www/.htaccess", "INI")]
    [InlineData("/etc/security/limits.conf", "INI")]
    [InlineData("/etc/sysctl.conf", "INI")]
    [InlineData("/etc/chrony.conf", "INI")]
    [InlineData("/etc/keepalived/keepalived.conf", "INI")]
    [InlineData("/etc/haproxy/haproxy.cfg", "INI")]
    [InlineData("/etc/haproxy/haproxy.cfg.bak", "INI")]
    [InlineData("/root/anaconda-ks.cfg", "INI")]
    public void FilesOfAServerAreRecognisedByName(string path, string language) => Assert.Equal(language, EditorSyntax.Detect(path, "").Id);

    [Theory]
    [InlineData("#!/bin/bash", "Shell")]
    [InlineData("#!/usr/bin/env bash", "Shell")]
    [InlineData("#!/usr/bin/env -S bash -e", "Shell")]
    [InlineData("#!/bin/zsh -f", "Shell")]
    [InlineData("#!/usr/bin/ksh93", "Shell")]
    [InlineData("#!/bin/csh -f", "Shell")]
    [InlineData("#! /bin/tcsh", "Shell")]
    [InlineData("#!/usr/bin/fish", "Shell")]
    [InlineData("#!/bin/dash", "Shell")]
    [InlineData("#!/bin/ash", "Shell")]
    [InlineData("#!/usr/bin/awk -f", "Shell")]
    [InlineData("#!/usr/bin/env python3", "Python")]
    [InlineData("#!/home/bash/bin/perl", "Perl")] // the program, not where it lies
    [InlineData("#version=RHEL8\nignoredisk --only-use=sda", "INI")]
    [InlineData("# made by hand\ninstall\n%packages\n@core\n%end", "INI")]
    [InlineData("text\n%post --log=/root/post.log\necho hi\n%end", "INI")]
    [InlineData("[main]\nname = value", "INI")]
    [InlineData("# settings\nuser = app\nport = 8080", "INI")]
    [InlineData("# environment\nexport JAVA_HOME=/opt/java", "Shell")]
    [InlineData("setenv PATH /usr/bin", "Shell")]
    [InlineData("\n\nif [ -f ~/.bashrc ]; then\n  . ~/.bashrc\nfi", "Shell")]
    [InlineData("", "Plain")]
    [InlineData("Dear all,\nthe export is ready.\nIf a = b, then call me.\nBye", "Plain")]
    [InlineData("[1] first\n[2] second", "Plain")]
    public void FilesWithoutAnEndingAreRecognisedByWhatIsInThem(string text, string language) => Assert.Equal(language, EditorSyntax.Detect("/opt/app/current", text).Id);

    [Fact]
    public void RecognisingAFileTakesNoTime()
    {
        EditorSyntax.Detect("/opt/current", "x"); // compiled
        foreach (string unit in new[] { " ", "a", "a=", "[", "[a", "%", "export ", "case ", "case a in", "a()", "if [", "#!", "# \n", "=\n", "a \n", "\t\n" })
        {
            string text = string.Concat(Enumerable.Repeat(unit, (1 << 20) / unit.Length));
            var clock = Stopwatch.StartNew();
            EditorSyntax.Detect("/opt/current", text);
            EditorSyntax.Detect("/opt/current", "#!" + text);
            Assert.True(clock.ElapsedMilliseconds < 200, $"{unit}: {clock.ElapsedMilliseconds} ms");
        }
    }

    static string RoleOf(string language, string text, string part)
    {
        var palette = TerminalSchemes.StudioDark();
        var document = new TextDocument(text);
        using var highlighter = new DocumentHighlighter(document, EditorSyntax.Definition(EditorSyntax.Find(language), palette, "test-dark")!);
        int at = text.IndexOf(part, StringComparison.Ordinal);
        Assert.True(at >= 0, part);
        var colour = highlighter.HighlightLine(document.GetLineByOffset(at).LineNumber).Sections.LastOrDefault(x => x.Offset <= at && x.Offset + x.Length >= at + part.Length)?.Color.Foreground?.GetColor(null);
        // Magenta is both what a keyword and what a heading looks like, yellow a number and a warning.
        return colour == null ? "" : new[] { "Comment", "Keyword", "String", "Number", "Key", "Type", "Bad" }.FirstOrDefault(r => EditorSyntax.ColorOf(palette, r) == colour) ?? "?";
    }

    [AvaloniaTheory] // the editor's document belongs to a thread
    [InlineData("Shell", "setenv PATH /usr/bin", "setenv=Keyword PATH=Key")]
    [InlineData("Shell", "set prompt = \"%m\"", "set=Keyword prompt=Key")]
    [InlineData("Shell", "foreach f (a b)", "foreach=Keyword")]
    [InlineData("Shell", "switch ($x)", "switch=Keyword $x=Type")]
    [InlineData("Shell", "  default:", "default=Keyword")]
    [InlineData("Shell", "breaksw", "breaksw=Keyword")]
    [InlineData("Shell", "endsw", "endsw=Keyword")]
    [InlineData("Shell", "if ($?prompt) then", "if=Keyword then=Keyword")]
    [InlineData("Shell", "git switch main", "git=Key switch=")] // a word of another command
    [InlineData("INI", "%packages --ignoremissing", "%packages=Keyword --ignoremissing=Type")]
    [InlineData("INI", "%post --nochroot", "%post=Keyword --nochroot=Type")]
    [InlineData("INI", "%pre", "%pre=Keyword")]
    [InlineData("INI", "%end", "%end=Keyword")]
    [InlineData("INI", "rootpw --plaintext x", "rootpw=Keyword --plaintext=Type")]
    [InlineData("INI", "clearpart --all --initlabel", "clearpart=Keyword --initlabel=Type")]
    [InlineData("INI", "bind-key -n C-a send-prefix", "bind-key=Keyword -n=Type")]
    [InlineData("INI", "frontend web", "frontend=Keyword")]
    [InlineData("INI", "vrrp_instance VI_1 {", "vrrp_instance=Keyword")]
    [InlineData("INI", "server 10.0.0.1:80 check", "server=Keyword 10.0.0.1:80=Number")]
    [InlineData("INI", "server = db", "server=Key")] // a name like any other
    [InlineData("INI", "\" vim comment", "vim=Comment")]
    [InlineData("INI", "<Directory /var/www>", "<Directory=Keyword")]
    [InlineData("Log", "2026-12-29 10:00:01.123 FATAL x", "2026-12-29=Type 10:00:01.123=Type FATAL=Bad")]
    [InlineData("Log", "2026-12-29T10:00:01Z ERROR x", "2026-12-29T10:00:01Z=Type ERROR=Bad")]
    [InlineData("Log", "Dec 29 10:00:01 web sshd[12]: WARN x", "10:00:01=Type WARN=Number")]
    [InlineData("Log", "10:00:01 INFO listen 10.0.0.1:8080", "INFO=Key 10.0.0.1:8080=Number")]
    [InlineData("Log", "10:00:01 [DEBUG] x", "DEBUG=Keyword")]
    [InlineData("Log", "10:00:01 [ERROR] x", "ERROR=Bad")]
    public void TheNewRulesColourWhatTheyAreFor(string language, string text, string parts)
    {
        foreach (string part in parts.Split(' '))
        {
            int cut = part.LastIndexOf('=');
            Assert.Equal($"{part[..cut]}: {part[(cut + 1)..]}", $"{part[..cut]}: {RoleOf(language, text, part[..cut])}");
        }
    }

    /// <summary>How often a pattern repeats something without a limit.</summary>
    static int Unlimited(string pattern)
    {
        int count = 0;
        bool set = false;
        for (int i = 0; i < pattern.Length; i++)
            if (pattern[i] == '\\') i++;
            else if (set) set = pattern[i] != ']';
            else if (pattern[i] == '[') set = true;
            else if (pattern[i] is '*' or '+' || pattern[i] == '{' && pattern.IndexOf('}', i) is var end and > 0 && pattern[end - 1] == ',') count++;
        return count;
    }

    [AvaloniaFact]
    public void HostileLinesCannotHoldUpTheNewRules()
    {
        var palette = TerminalSchemes.StudioDark();
        string[] units = [" ", "a", "-", "--", "--a", " --a", " -a", "%", "%packages ", "%packages", "<", "<a ", "</a", "<a>", "\" ", "!", "set ", "set a ", "setenv ", "setenv a", "unsetenv\t", "default", "default :", "begin ", ";begin", "then begin ", "|let", "bind", "bind-key ", "server ", "if ", "ifif", "a=", "[", "[a", "[a:", "[ERROR", "[a:ERROR]", "2026-12-29 ", "2026-12-29T10:00:01.", "10:00:01.", "10:", "Mon Dec ", "[ 1", "[1.", "1.1.1.1:", "+", "\t", "é", "$", "${"];
        foreach (string id in new[] { "Shell", "INI", "Log" })
        {
            var definition = EditorSyntax.Definition(EditorSyntax.Find(id), palette, "test-dark")!;
            foreach (string unit in units)
                foreach (string start in new[] { "", " ", "a ", new string(' ', 200) })
                {
                    string line = (start + string.Concat(Enumerable.Repeat(unit, EditorSyntax.LongestLine / unit.Length + 1)))[..(EditorSyntax.LongestLine - 1)] + "x";
                    using var highlighter = new GuardedHighlighter(new TextDocument(line), definition, _ => { });
                    var clock = Stopwatch.StartNew();
                    highlighter.BeginHighlighting();
                    highlighter.HighlightLine(1);
                    highlighter.EndHighlighting();
                    Assert.True(clock.ElapsedMilliseconds < 600, $"{id} “{start.Length} {unit}”: {clock.ElapsedMilliseconds} ms");
                }
        }
        // Every repetition of a new rule has a limit. These are the ones that were there before: \w* of a variable, digits, addresses.
        foreach (var (id, known) in new[] { ("Shell", 9), ("INI", 7), ("Log", 10) })
        {
            var rules = System.Xml.Linq.XDocument.Load(Path.Combine(Paths.Root, "src", "Forterm.Studio", "Syntax", id + ".xshd")).Descendants().Where(e => e.Name.LocalName is "Rule" or "Begin" or "End" && !e.HasElements).Select(e => e.Value);
            Assert.Equal((id, known), (id, rules.Sum(Unlimited)));
        }
    }

    [AvaloniaFact]
    public void FilesOfAServerLookLikeThis()
    {
        const string kickstart = "#version=RHEL8\nignoredisk --only-use=sda\nclearpart --none --initlabel\nlang en_US.UTF-8\nkeyboard --vckeymap=us\nnetwork  --bootproto=static --ip=10.0.0.21 --netmask=255.255.255.0\nrootpw --iscrypted $6$example\nselinux --enforcing\ntimezone Asia/Shanghai --isUtc\n\n%packages --ignoremissing\n@^minimal-environment\nchrony\n%end\n\n%post --log=/root/post.log\n    if [ -f /etc/motd ]; then\n        echo ready\n    fi\n%end\n";
        const string log = "2026-12-29 10:00:01.120 DEBUG [main] c.f.App - loading /opt/app/conf\n2026-12-29 10:00:01.532 INFO  [main] c.f.App - listening on 10.0.0.21:8080\n2026-12-29 10:00:03.004 WARN  [pool-1] c.f.Db - slow query took 812 ms\n2026-12-29 10:00:04.777 ERROR [pool-1] c.f.Db - java.sql.SQLException: Connection refused 10.0.0.31:3306\n\tat com.forterm.Db.open(Db.java:42)\n2026-12-29 10:00:05.000 FATAL [main] c.f.App - stopped\nDec 29 10:00:06 web01 sshd[812]: Accepted publickey for app from 10.0.0.9 port 50122\n10.0.0.9 - - [29/Dec/2026:10:00:07 +0800] \"GET /health HTTP/1.1\" 200 15\n";
        const string csh = "# csh\nset path = (/usr/local/bin /usr/bin)\nsetenv EDITOR vim\nif ($?prompt) then\n    set prompt = \"%n@%m\"\n    foreach f (~/.csh.d/*)\n        source $f\n    end\nendif\nswitch ($HOST)\n    case web*:\n        alias ll 'ls -l'\n        breaksw\n    default:\n        umask 022\nendsw\n";
        foreach (var (path, text, language, name) in new[] { ("/root/anaconda-ks.cfg", kickstart, "INI", "kickstart"), ("/var/log/app/app.log", log, "Log", "log"), ("/root/.cshrc", csh, "Shell", "csh") })
        {
            using var s = new Scene(path, text, height: 440);
            Assert.Equal(language, ((EditorTabViewModel)s.View.DataContext!).ColouredLanguage.Id);
            Assert.NotNull(s.View.Definition);
            s.Shot("editor-polish-" + name);
        }
    }

    // ---------- columns with the middle button ----------

    const string Exports = "export A_ONE=1\nexport B_TWO=2\nexport C_SIX=3\nexport D_TEN=4\nlast\n";

    [AvaloniaFact]
    public async Task TheMiddleButtonSelectsAColumnThatIsEditedAsOne()
    {
        using var s = new Scene("/root/env.sh", Exports);
        s.Down(s.At(1, 8));
        s.Move(s.At(2, 10));
        // While it moves: the selection, the caret, the numbers and what the bar says.
        var column = Assert.IsType<RectangleSelection>(s.Area.Selection);
        Assert.Equal("A_\nB_", column.GetText().ReplaceLineEndings("\n"));
        s.Move(s.At(4, 13));
        Assert.Equal("A_ONE\nB_TWO\nC_SIX\nD_TEN", s.Area.Selection.GetText().ReplaceLineEndings("\n"));
        Assert.Equal((4, 13), (s.Area.Caret.Line, s.Area.Caret.Column));
        s.Settle();
        Assert.Equal(("行 4，列 13", "列选 4 行，20 个字符"), (s.Position, s.Selected));
        s.Up(s.At(4, 13));
        s.Settle();
        // It stays, and the pointer is free again.
        Assert.IsType<RectangleSelection>(s.Area.Selection);
        Assert.True(s.Area.IsFocused);
        s.Window.MouseMove(s.At(1, 1));
        s.Settle();
        Assert.Equal("列选 4 行，20 个字符", s.Selected);
        s.Shot("editor-polish-columns");

        // Copied, typed over in every line, and the next letters too.
        s.Press(PhysicalKey.C, Main);
        await Pump(() => false, 0.05);
        Assert.Equal("A_ONE\nB_TWO\nC_SIX\nD_TEN", (await s.Window.Clipboard!.TryGetTextAsync())!.ReplaceLineEndings("\n"));
        s.Type("V");
        Assert.Equal("列选 4 行，同时输入", s.Selected);
        s.Type("_");
        s.Type("9");
        Assert.Equal(["export V_9=1", "export V_9=2", "export V_9=3", "export V_9=4", "last", ""], s.Lines);
        // A caret in each of the lines, not only in the last.
        var picture = new Picture(s.Window);
        var caret = Of(s.Area.Caret.CaretBrush);
        for (int line = 1; line <= 3; line++)
        {
            var at = s.At(line, 11) - new Point(0, s.Text.DefaultLineHeight / 2 - 1.5); // above the letters
            Assert.Contains(Enumerable.Range(-2, 5), i => Near(picture[at.X + i, at.Y], caret));
        }
        Assert.DoesNotContain(Enumerable.Range(-2, 5), i => Near(picture[s.At(5, 11).X + i, s.At(5, 11).Y - s.Text.DefaultLineHeight / 2 + 1.5], caret));
        s.Shot("editor-polish-typing");
        s.Press(PhysicalKey.Backspace);
        s.Press(PhysicalKey.Backspace);
        Assert.Equal(["export V=1", "export V=2", "export V=3", "export V=4", "last", ""], s.Lines);
        s.Press(PhysicalKey.Delete);
        Assert.Equal(["export V1", "export V2", "export V3", "export V4", "last", ""], s.Lines);

        // One line goes into all of them; as many as there are lines, one into each.
        await s.Window.Clipboard!.SetTextAsync("=x");
        s.Press(PhysicalKey.V, Main);
        await Pump(() => s.Lines[0].Contains("=x"));
        Assert.Equal(["export V=x1", "export V=x2", "export V=x3", "export V=x4", "last", ""], s.Lines);
        s.Drag(s.At(1, 8), s.At(4, 11));
        await s.Window.Clipboard!.SetTextAsync("one\ntwo\nthree\nfour");
        s.Press(PhysicalKey.V, Main);
        await Pump(() => s.Lines[0].Contains("one"));
        Assert.Equal(["export one1", "export two2", "export three3", "export four4", "last", ""], s.Lines);
        // Every step is undone as one.
        s.Press(PhysicalKey.Z, Main);
        Assert.Equal(["export V=x1", "export V=x2", "export V=x3", "export V=x4", "last", ""], s.Lines);
        for (int i = 0; i < 20 && s.Editor.CanUndo; i++) s.Press(PhysicalKey.Z, Main);
        Assert.Equal(Exports, s.Editor.Text);
    }

    [AvaloniaFact]
    public void AColumnGoesUpwardsLeftwardsAndBehindTheEndsOfLines()
    {
        using var s = new Scene("/root/a.txt", "abcdef\nab\n\nabcdefgh\n");
        // From the lower right to the upper left.
        s.Drag(s.At(4, 5), s.At(1, 3));
        Assert.Equal("cd\n\n\ncd", s.Area.Selection.GetText().ReplaceLineEndings("\n"));
        Assert.Equal((1, "列选 4 行，4 个字符"), (s.Area.Caret.Line, s.Selected));
        // Straight down, behind the ends of the short lines: they are filled up to the column.
        s.Drag(s.At(1, 5), s.At(4, 5));
        Assert.Equal((0, "列选 4 行，同时输入"), (s.Area.Selection.Length, s.Selected));
        s.Type("#");
        Assert.Equal(["abcd#ef", "ab  #", "\t#", "abcd#efgh", ""], s.Lines); // with tabs where the settings say so
        s.Press(PhysicalKey.Z, Main);
        Assert.Equal(["abcdef", "ab", "", "abcdefgh", ""], s.Lines);
        Appearance.Apply(Appearance.Current with { EditorSpaces = true });
        s.Drag(s.At(1, 5), s.At(4, 5));
        s.Type("#");
        Assert.Equal(["abcd#ef", "ab  #", "    #", "abcd#efgh", ""], s.Lines);
        s.Press(PhysicalKey.Z, Main);
        // Back to where it began: nothing is selected.
        s.Down(s.At(1, 3));
        s.Move(s.At(2, 5));
        Assert.IsType<RectangleSelection>(s.Area.Selection);
        s.Move(s.At(1, 3));
        Assert.True(s.Area.Selection is not RectangleSelection && s.Area.Selection.IsEmpty);
        s.Up(s.At(1, 3));
        // A text that is not to be changed is not.
        s.Editor.IsReadOnly = true;
        s.Drag(s.At(1, 2), s.At(4, 4));
        Assert.IsType<RectangleSelection>(s.Area.Selection);
        s.Type("x");
        s.Press(PhysicalKey.Backspace);
        Assert.Equal(["abcdef", "ab", "", "abcdefgh", ""], s.Lines);
    }

    [AvaloniaFact]
    public async Task AClickWithTheMiddleButtonOnlyPlacesTheCaret()
    {
        using var s = new Scene("/root/env.sh", Exports);
        await s.Window.Clipboard!.SetTextAsync("pasted");
        s.Editor.Select(0, 6);
        s.Settle();
        Assert.Equal("已选 6 个字符", s.Selected);
        var at = s.At(3, 8);
        s.Down(at);
        s.Move(at + new Point(2, -2)); // a hand is not still
        s.Up(at + new Point(2, -2));
        s.Settle();
        Assert.Equal((3, 8), (s.Area.Caret.Line, s.Area.Caret.Column));
        Assert.True(s.Area.Selection is not RectangleSelection && s.Area.Selection.IsEmpty);
        Assert.Equal(("行 3，列 8", ""), (s.Position, s.Selected));
        Assert.True(s.Area.IsFocused);
        // Behind the end of a line: at its end.
        s.Down(s.At(5, 30));
        s.Up(s.At(5, 30));
        Assert.Equal((5, 5), (s.Area.Caret.Line, s.Area.Caret.Column));
        await Pump(() => false, 0.1);
        Assert.Equal(Exports, s.Editor.Text); // nothing pasted, as X11 programs do
        s.Type("!");
        Assert.Equal("last!", s.Lines[4]);
        // A column that is there goes away with it.
        s.Drag(s.At(1, 8), s.At(3, 10));
        Assert.IsType<RectangleSelection>(s.Area.Selection);
        s.Down(s.At(2, 3));
        s.Up(s.At(2, 3));
        Assert.True(s.Area.Selection is not RectangleSelection && s.Area.Selection.IsEmpty);
        Assert.Equal((2, 3), (s.Area.Caret.Line, s.Area.Caret.Column));
    }

    [AvaloniaFact]
    public async Task AColumnScrollsAtTheEdgeAndEndsWhenThePointerIsTaken()
    {
        using var s = new Scene("/root/env.sh", string.Concat(Enumerable.Range(1, 200).Select(i => $"export N{i:000}={i}\n")));
        var below = new Point(s.At(1, 12).X, s.Text.TranslatePoint(new Point(0, s.Text.Bounds.Height), s.Window)!.Value.Y + 12);
        s.Down(s.At(3, 8));
        s.Move(below);
        // The pointer stays where it is, and the text goes on.
        await Pump(() => s.Area.Caret.Line > 60);
        Assert.True(s.Area.Caret.Line > 60 && s.Text.VerticalOffset > 0, $"line {s.Area.Caret.Line}");
        Assert.Equal(3, s.Area.Selection.StartPosition.Line);
        s.Up(below);
        int reached = s.Area.Selection.EndPosition.Line;
        await Pump(() => false, 0.2);
        Assert.Equal(reached, s.Area.Selection.EndPosition.Line); // let go: it stands still
        s.Settle();
        Assert.StartsWith($"列选 {reached - 2} 行，", s.Selected);
        s.Type("M");
        Assert.All(s.Lines[2..reached], l => Assert.StartsWith("export M=", l));
        Assert.StartsWith("export N002", s.Lines[1]);
        Assert.StartsWith($"export N{reached + 1:000}", s.Lines[reached]);

        // The pointer is taken away (a menu, another window): what is selected stays, and moving on selects no more.
        s.Editor.ScrollToHome();
        s.Settle();
        IPointer? held = null;
        s.Area.AddHandler(InputElement.PointerMovedEvent, (_, e) => held = e.Pointer, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        s.Down(s.At(1, 8));
        s.Move(s.At(4, 9));
        Assert.Same(s.Area, held!.Captured);
        held.Capture(null);
        s.Move(s.At(8, 12));
        Assert.Equal((1, 4), (s.Area.Selection.StartPosition.Line, s.Area.Selection.EndPosition.Line));
        s.Up(s.At(8, 12));
        // The left button selects text as ever.
        s.Window.MouseDown(s.At(1, 1), MouseButton.Left);
        s.Window.MouseMove(s.At(2, 3), RawInputModifiers.LeftMouseButton);
        s.Window.MouseUp(s.At(2, 3), MouseButton.Left);
        Assert.True(s.Area.Selection is not RectangleSelection && s.Area.Selection.IsMultiline);
    }

    [AvaloniaFact]
    public void ATallColumnIsLimitedAndTypedIntoAtOnce()
    {
        using var s = new Scene("/root/env.sh", string.Concat(Enumerable.Range(1, 6000).Select(i => $"export N{i:0000}={i}\n")));
        // Down to the end of the file by the scroll bar while the button is held.
        s.Down(s.At(2, 8));
        s.Move(s.At(3, 12));
        s.Editor.ScrollToEnd();
        s.Settle();
        var end = s.Text.TranslatePoint(new Point(12 * s.Text.WideSpaceWidth, s.Text.Bounds.Height / 2), s.Window)!.Value;
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 6; i++) s.Move(end + new Point(i % 3 * 10, 0));
        s.Up(end);
        s.Settle();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"selecting took {clock.ElapsedMilliseconds} ms");
        Assert.Equal((2, 1 + ColumnSelecting.Most), (s.Area.Selection.StartPosition.Line, s.Area.Selection.EndPosition.Line));
        Assert.StartsWith($"列选 {ColumnSelecting.Most} 行（最多），", s.Selected);
        clock.Restart();
        s.Type("M");
        s.Type("M");
        s.Press(PhysicalKey.Backspace);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"typing took {clock.ElapsedMilliseconds} ms"); // about 1 s; it was minutes
        Assert.All(s.Lines[1..(1 + ColumnSelecting.Most)], l => Assert.StartsWith("export M", l));
        Assert.StartsWith("export N0001", s.Lines[0]);
        Assert.StartsWith($"export N{2 + ColumnSelecting.Most}", s.Lines[1 + ColumnSelecting.Most]);
        for (int i = 0; i < 3; i++) s.Press(PhysicalKey.Z, Main);
        Assert.StartsWith("export N0002=2", s.Lines[1]);
        Assert.IsType<RectangleSelection>(s.Area.Selection);
    }

    // ---------- brackets ----------

    [AvaloniaFact]
    public void BracketsThatBelongTogetherAreFound()
    {
        static (int, int)? Find(string text) { int caret = text.IndexOf('^'); return BracketPair.Find(new TextDocument(text.Remove(caret, 1)), caret); }
        foreach (var (text, pair) in new (string, (int, int)?)[]
        {
            ("^(a)", (0, 2)), ("(^a)", (0, 2)), ("(a^)", (0, 2)), ("(a)^", (0, 2)),
            ("^{[()]}", (0, 5)), ("{^[()]}", (1, 4)), ("{[()^]}", (2, 3)), ("{[()]}^", (0, 5)),
            ("((a)^)", (1, 3)), ("(a)^(b)", (0, 2)), ("[a\n{\n}\n]^", (0, 7)),
            ("(a^b)", null), ("^(a", null), ("a)^", null), ("^(a]", null), ("^", null), ("a^", null), ("<^a>", null),
        }) Assert.True(Find(text) == pair, $"{text}: {Find(text)}");
        // No further than so many characters, both ways.
        string within = "(" + new string('x', BracketPair.Reach - 1) + ")", beyond = "(" + new string('x', BracketPair.Reach) + ")";
        Assert.Equal((0, BracketPair.Reach), BracketPair.Find(new TextDocument(within), 0));
        Assert.Equal((0, BracketPair.Reach), BracketPair.Find(new TextDocument(within), within.Length));
        Assert.Null(BracketPair.Find(new TextDocument(beyond), 0));
        Assert.Null(BracketPair.Find(new TextDocument(beyond), beyond.Length));
        // Nothing but brackets, a mebibyte of them.
        foreach (char c in "([{)]}")
        {
            var document = new TextDocument(new string(c, 1 << 20));
            BracketPair.Find(document, 1 << 19);
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 10; i++) Assert.Null(BracketPair.Find(document, (1 << 19) + i));
            Assert.True(clock.ElapsedMilliseconds < 100, $"{c}: {clock.ElapsedMilliseconds} ms for 10 times");
        }
    }

    [AvaloniaFact]
    public void BracketsThatBelongTogetherAreMarked()
    {
        // The last one has its other half too far away.
        using var s = new Scene("/root/a.txt", "x\nfn (one, [two], {three})\nlast\n(" + new string('\n', 9000) + ")\n");
        Color back = Of(s.Editor.Background);
        // Beside the caret, near the top of the line: there is only what is drawn behind the text.
        bool Marked(int line, int column) { var picture = new Picture(s.Window); var at = s.At(line, column); return Enumerable.Range(2, (int)s.Text.WideSpaceWidth - 3).Any(i => picture[at.X + i, at.Y - s.Text.DefaultLineHeight / 2 + 1] is var c && c != back && !IsHighlight(c)); }
        bool IsHighlight(Color c) { var at = s.Text.TranslatePoint(new Point(s.Text.Bounds.Width - 30, s.Text.GetVisualTopByDocumentLine(s.Area.Caret.Line) + 3 - s.Text.VerticalOffset), s.Window)!.Value; return new Picture(s.Window)[at.X, at.Y] == c; }
        s.CaretAt("(one");
        Assert.Equal((true, true, false, false), (Marked(2, 4), Marked(2, 24), Marked(2, 10), Marked(2, 17)));
        s.CaretAt("two]", 4);
        Assert.Equal((false, false, true, true), (Marked(2, 4), Marked(2, 24), Marked(2, 10), Marked(2, 14)));
        s.CaretAt("three");
        Assert.Equal((true, true), (Marked(2, 17), Marked(2, 23)));
        s.CaretAt("one");
        Assert.True(Marked(2, 4)); // behind the opening one
        s.CaretAt("ne,");
        Assert.False(Marked(2, 4) || Marked(2, 24));
        s.CaretAt("last\n(", 5);
        Assert.Equal(4, s.Area.Caret.Line);
        Assert.False(Marked(4, 1));
        // The text changes while the caret stays: the pair is another one.
        s.CaretAt("(one");
        s.Editor.Document.Remove(s.Editor.Text.IndexOf("})", StringComparison.Ordinal) + 1, 1);
        s.Settle();
        Assert.False(Marked(2, 4));
    }
}
