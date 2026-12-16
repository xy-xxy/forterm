using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forterm.Core;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>0.4.0-alpha.35: where a click in the file tree lands, and what it does. Real pointer positions in a real window.</summary>
public sealed class FileTreeClickTests
{
    sealed class Scene : IDisposable
    {
        readonly LoopbackFixture fixture;
        public readonly StudioHarness Harness = new();
        public readonly MainWindow Window;
        public WorkspaceViewModel Files = null!;

        Scene(double height)
        {
            Appearance.Apply(new StudioPreferences { CursorBlink = false });
            fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
            Window = new MainWindow { Width = 1300, Height = height, DataContext = Harness.Model };
            Window.Show();
        }

        /// <summary>/proj (open) with empty (open), in, other, a.txt and b.txt; /zeta.</summary>
        public static async Task<Scene> OpenAsync(double height = 720, int more = 0)
        {
            var scene = new Scene(height);
            try
            {
                var w = scene.Files = await scene.Harness.Model.OpenProfileAsync(scene.Harness.Ssh(scene.fixture.Port, "回环主机") with { DisablePwdFollow = true, DisableListMonitor = true });
                await Pump(() => w.HasFiles && w.FileRoots.Count > 0);
                var client = ((SftpLease)w.Actions!.Source).Client;
                foreach (string d in new[] { "/proj", "/proj/in", "/proj/other", "/proj/empty", "/zeta" }) if (!client.Exists(d)) client.CreateDirectory(d);
                foreach (string f in new[] { "/proj/a.txt", "/proj/b.txt", "/proj/in/z.txt" }) client.WriteAllText(f, f);
                for (int i = 0; i < more; i++) client.WriteAllText($"/proj/f{i:00}.txt", "f");
                await w.ReloadDirectoryAsync("/");
                foreach (string d in new[] { "/proj", "/proj/empty" }) { scene.Row(d).IsExpanded = true; await scene.Row(d).EnsureLoadedAsync(); }
                scene.Settle();
                return scene;
            }
            catch { scene.Dispose(); throw; }
        }

        public static async Task Pump(Func<bool> until, double seconds = 10)
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>Headless hit tests see what was drawn last.</summary>
        public void Settle()
        {
            for (int i = 0; i < 4; i++) { Window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
            Window.CaptureRenderedFrame();
        }

        public TreeView Tree => Window.GetVisualDescendants().OfType<TreeView>().First(t => t.Name == "FileTree");
        static IEnumerable<FileNodeViewModel> All(IEnumerable<FileNodeViewModel> level) => level.SelectMany(n => new[] { n }.Concat(All(n.Children)));
        public FileNodeViewModel Row(string path) => All(Files.FileRoots).First(n => n.Path == path);
        public FileNodeViewModel Note(string directory) => Assert.Single(Row(directory).Children, n => n.IsPlaceholder);
        public string[] Marked => All(Files.FileRoots).Where(n => n.IsSelected).Select(n => n.IsPlaceholder ? n.Name : n.Path).ToArray();
        public TreeViewItem Item(FileNodeViewModel node) => Tree.GetVisualDescendants().OfType<TreeViewItem>().First(i => ReferenceEquals(i.DataContext, node));
        /// <summary>The row itself, without the rows below it that belong to it.</summary>
        public Border Band(FileNodeViewModel node) => Item(node).GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_LayoutRoot");
        Visual Chevron(FileNodeViewModel node) => Band(node).GetVisualDescendants().OfType<ToggleButton>().First();
        Visual Header(FileNodeViewModel node) => Band(node).GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_HeaderPresenter");

        Point At(Visual visual, double x, double y) => visual.TranslatePoint(new Point(x, y), Window)!.Value;
        public Point OnChevron(FileNodeViewModel node) { var c = Chevron(node); return At(c, c.Bounds.Width / 2, c.Bounds.Height / 2); }
        public Point OnName(FileNodeViewModel node) { var b = Header(node); return At(b, node.IsPlaceholder ? 12 : 30, b.Bounds.Height / 2); }
        /// <summary>Behind the name, where the row shows nothing.</summary>
        public Point BehindName(FileNodeViewModel node)
        {
            var header = Header(node);
            var name = header.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == node.Name);
            double end = name.TranslatePoint(new Point(name.Bounds.Width, 0), header)!.Value.X;
            Assert.True(header.Bounds.Width - end > 40, $"no room behind the name: {end} of {header.Bounds.Width}");
            return At(header, (end + header.Bounds.Width) / 2, header.Bounds.Height / 2);
        }
        /// <summary>In front of the arrow: the space by which the row is moved in.</summary>
        public Point InFront(FileNodeViewModel node)
        {
            var arrow = OnChevron(node);
            var band = At(Band(node), 0, 0);
            Assert.True(arrow.X - 9 - band.X > 6, "the row is not moved in");
            return new Point((band.X + arrow.X - 9) / 2, arrow.Y);
        }
        /// <summary>The strip beside the rounded band, still at the height of the row.</summary>
        public Point BesideBand(FileNodeViewModel node) => At(Band(node), -2, 14);
        public Point BelowRows { get { var t = Tree; return At(t, 60, t.Bounds.Height - 6); } }

        public void Press(Point at, MouseButton button = MouseButton.Left, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            Settle();
            Click(at, button, modifiers);
            Settle();
        }
        public void Click(Point at, MouseButton button, RawInputModifiers modifiers) { Window.MouseMove(at, modifiers); Window.MouseDown(at, button, modifiers); Window.MouseUp(at, button, modifiers); }

        /// <summary>As fast as a hand does it.</summary>
        public void DoublePress(Point at) { Settle(); Click(at, MouseButton.Left, 0); Dispatcher.UIThread.RunJobs(); Click(at, MouseButton.Left, 0); Settle(); }

        /// <summary>What the tip of a row belongs to.</summary>
        public Control TipOwner(FileNodeViewModel node) => Band(node).GetVisualDescendants().OfType<Control>().First(c => ToolTip.GetTip(c) is string tip && tip == node.Tip);
        /// <summary>Rest on the name until the row's tip is there. <paramref name="over"/>: where tips open by themselves, below
        /// the pointer and so over the next rows, whatever the file column asks for.</summary>
        public async Task<ToolTip> OpenTipAsync(FileNodeViewModel node, bool over)
        {
            Settle();
            var owner = TipOwner(node);
            if (over) { ToolTip.SetPlacement(owner, PlacementMode.Pointer); ToolTip.SetHorizontalOffset(owner, -10); ToolTip.SetVerticalOffset(owner, -4); }
            Window.MouseMove(OnName(node));
            await Pump(() => false, 0.8);
            Assert.True(ToolTip.GetIsOpen(owner), "no tip");
            Settle();
            var tip = Assert.IsType<ToolTip>(owner.GetValue(Avalonia.Controls.Diagnostics.ToolTipDiagnostics.ToolTipProperty));
            if (TopLevel.GetTopLevel(tip) is { } root && !ReferenceEquals(root, Window))
            {
                root.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
            return tip;
        }
        public Rect Area(Visual visual)
        {
            if (visual.TransformToVisual(Window) is { } m) return new Rect(visual.Bounds.Size).TransformToAABB(m);
            if (TopLevel.GetTopLevel(visual) is PopupRoot popup)
            {
                var origin = Window.PointToClient(popup.PointToScreen(default)) + (visual.TranslatePoint(default, popup) ?? default);
                return new Rect(origin, visual.Bounds.Size);
            }
            throw new InvalidOperationException($"Unsupported visual root: {TopLevel.GetTopLevel(visual)?.GetType().FullName}");
        }
        /// <summary>A place in this row that the tip lies over.</summary>
        public Point Within(ToolTip tip, FileNodeViewModel node)
        {
            var both = Area(tip).Intersect(Area(Band(node)));
            Assert.True(both.Width > 20 && both.Height > 4, $"{Area(tip)} is not over {Area(Band(node))}");
            return both.Center;
        }

        /// <summary>The next press is not the second of a double click. The pointer waits beside the rows, where no tip opens.</summary>
        public Task Pause() { Window.MouseMove(new Point(Window.Width - 3, Window.Height - 3)); return Pump(() => false, 0.7); }

        public Color Colour(string name) { Assert.True(Window.TryFindResource(name, Window.ActualThemeVariant, out object? found)); return Assert.IsAssignableFrom<ISolidColorBrush>(found).Color; }
        public Color Back(FileNodeViewModel node) => Assert.IsAssignableFrom<ISolidColorBrush>(Band(node).Background).Color;

        public void Is(string? selected, string directory)
        {
            Settle();
            Assert.Equal((selected, directory), (Files.SelectedNode?.Path, Files.CurrentDirectory));
            Assert.Equal(directory, "/" + string.Join('/', Files.PathSegments.Select(x => x.Name)));
            Assert.Equal(selected != null, Files.HasSelection);
        }

        public void Dispose()
        {
            Window.Close();
            Harness.Dispose();
            fixture.Dispose();
            Appearance.Apply(new StudioPreferences());
        }
    }

    /// <summary>Two quick clicks on the arrow are two: open, and closed again. (The double click was a third.)</summary>
    [AvaloniaFact]
    public async Task TwoQuickClicksOnTheArrowOpenAndClose()
    {
        using var s = await Scene.OpenAsync();
        var directory = s.Row("/proj/in");
        Assert.False(directory.IsExpanded);
        int turns = 0;
        directory.PropertyChanged += (_, e) => turns += e.PropertyName == nameof(FileNodeViewModel.IsExpanded) ? 1 : 0;
        s.DoublePress(s.OnChevron(directory));
        Assert.Equal(2, turns);
        Assert.False(directory.IsExpanded);
        await s.Pause();
        s.Press(s.OnChevron(directory));
        Assert.True(directory.IsExpanded);
        await s.Pause();
        s.DoublePress(s.OnChevron(directory)); // closed, and open
        Assert.Equal(5, turns);
        Assert.True(directory.IsExpanded);
        // A file has an arrow too, which is not shown: there it is the row.
        await s.Pause();
        s.DoublePress(s.OnChevron(s.Row("/proj/b.txt")));
        await Scene.Pump(() => s.Files.Editors.Any());
        Assert.Single(s.Files.Editors);
    }

    /// <summary>A row is a row from one side to the other.</summary>
    [AvaloniaTheory]
    [InlineData("name")]
    [InlineData("behind")]
    [InlineData("front")]
    [InlineData("beside")]
    public async Task TheWholeRowIsTheRow(string where)
    {
        using var s = await Scene.OpenAsync();
        Point At(FileNodeViewModel node) => where switch { "name" => s.OnName(node), "behind" => s.BehindName(node), "front" => s.InFront(node), _ => s.BesideBand(node) };
        var (directory, file) = (s.Row("/proj/in"), s.Row("/proj/a.txt"));
        s.Press(At(file));
        s.Is("/proj/a.txt", "/proj");
        Assert.Equal(["/proj/a.txt"], s.Marked);
        Assert.Equal(s.Colour("St.Selected"), s.Back(file));
        await s.Pause();
        s.Press(At(directory));
        s.Is("/proj/in", "/proj/in");
        Assert.False(directory.IsExpanded);
        await s.Pause();
        int turns = 0;
        directory.PropertyChanged += (_, e) => turns += e.PropertyName == nameof(FileNodeViewModel.IsExpanded) ? 1 : 0;
        s.DoublePress(At(directory));
        Assert.Equal((1, true), (turns, directory.IsExpanded));
        await Scene.Pump(() => directory.Children.Any(n => n.Name == "z.txt"));
        await s.Pause();
        s.DoublePress(At(directory));
        Assert.Equal((2, false), (turns, directory.IsExpanded));
        s.Is("/proj/in", "/proj/in");
        // One inside another: only the one that was clicked.
        Assert.True(s.Row("/proj").IsExpanded);
        Assert.Empty(s.Files.Editors);
        await s.Pause();
        s.DoublePress(At(file));
        await Scene.Pump(() => s.Files.Editors.Any());
        Assert.Single(s.Files.Editors);
        s.Is("/proj/a.txt", "/proj");
        // The menu is for the row under the pointer.
        await s.Pause();
        s.Press(At(directory), MouseButton.Right);
        s.Is("/proj/in", "/proj/in");
    }

    /// <summary>What a row says about itself, it says over its whole width.</summary>
    [AvaloniaFact]
    public async Task TheTipShowsBehindTheNameToo()
    {
        using var s = await Scene.OpenAsync();
        var file = s.Row("/proj/a.txt");
        s.Settle();
        s.Window.MouseMove(s.BehindName(file));
        Control? Tip() => s.Band(file).GetVisualDescendants().OfType<Control>().FirstOrDefault(ToolTip.GetIsOpen);
        await Scene.Pump(() => Tip() != null, 4);
        Assert.Equal(file.Tip, ToolTip.GetTip(Assert.IsAssignableFrom<Control>(Tip())));
        Assert.StartsWith("/proj/a.txt\n", file.Tip);
    }

    /// <summary>The tip of a row is open, and the pointer goes straight on to a click: the first one counts, on the same row
    /// and on the next. Also where the tip lies over the place that is clicked.</summary>
    [AvaloniaTheory]
    [InlineData("/proj/a.txt", "/proj/b.txt", false)]
    [InlineData("/proj/a.txt", "/proj/b.txt", true)]
    [InlineData("/proj/in", "/proj/other", false)]
    [InlineData("/proj/in", "/proj/other", true)]
    public async Task AnOpenTipTakesNoClick(string hovered, string next, bool over)
    {
        using var s = await Scene.OpenAsync();
        // Nothing is chosen before, so that a click that did nothing shows. (Below, the row itself, beside its name, and the next.)
        foreach (var (row, behind) in new[] { (hovered, false), (hovered, true), (next, false), (next, true) })
        {
            s.Files.SelectNothing();
            s.Is(null, "/");
            var tip = await s.OpenTipAsync(s.Row(hovered), over);
            Assert.False(tip.IsHitTestVisible);
            Assert.Null(tip.InputHitTest(new Point(tip.Bounds.Width / 2, tip.Bounds.Height / 2)));
            var at = behind ? s.BehindName(s.Row(row)) : s.OnName(s.Row(row));
            // The place that is clicked is under the tip: where the pointer is, and what is below it.
            if (over) { at = row == hovered ? s.Within(tip, s.Row(row)) : s.Within(tip, s.Row(next)); }
            else Assert.False(s.Area(tip).Contains(at), $"{s.Area(tip)} over {at}");
            Assert.True(ToolTip.GetIsOpen(s.TipOwner(s.Row(hovered))));
            s.Click(at, MouseButton.Left, RawInputModifiers.None);
            s.Is(row, row.EndsWith(".txt", StringComparison.Ordinal) ? "/proj" : row);
            Assert.Equal([row], s.Marked);
            await s.Pause();
        }
    }

    /// <summary>The tip opens beside the column. Where tips are windows of their own, nothing but their place keeps them off the
    /// rows above and below.</summary>
    [AvaloniaFact]
    public async Task TheTipOfARowIsBesideTheRows()
    {
        using var s = await Scene.OpenAsync();
        foreach (string path in new[] { "/proj", "/proj/in", "/proj/a.txt" })
        {
            var row = s.Row(path);
            var linkIcon = s.Band(row).GetVisualDescendants().OfType<Control>().First(c => ToolTip.GetTip(c) as string == "符号链接（不跟随）");
            Assert.Equal((PlacementMode.Right, 8d, 0d), (ToolTip.GetPlacement(linkIcon), ToolTip.GetHorizontalOffset(linkIcon), ToolTip.GetVerticalOffset(linkIcon)));
            var tip = s.Area(await s.OpenTipAsync(row, over: false));
            var tree = s.Area(s.Tree);
            Assert.True(tip.X >= s.Area(s.TipOwner(row)).Right + 7.5, $"{tip} beside {s.Area(s.TipOwner(row))}");
            Assert.False(tip.Intersects(tree), $"{tip} over {tree}");
            Assert.InRange(tip.Center.Y, s.Area(s.Band(row)).Top, s.Area(s.Band(row)).Bottom);
            if (path == "/proj/a.txt") s.Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "file-tree-tip.png"));
            await s.Pause();
        }
    }

    /// <summary>A click below the rows leaves the directory, as the right button always did.</summary>
    [AvaloniaTheory]
    [InlineData(MouseButton.Left)]
    [InlineData(MouseButton.Right)]
    public async Task BelowTheRowsIsTheTop(MouseButton button)
    {
        using var s = await Scene.OpenAsync();
        s.Press(s.OnName(s.Row("/proj/a.txt")));
        s.Is("/proj/a.txt", "/proj");
        await s.Pause();
        // With a key held it is the beginning of something else.
        if (button == MouseButton.Left)
        {
            foreach (var key in new[] { RawInputModifiers.Shift, RawInputModifiers.Control, RawInputModifiers.Alt, RawInputModifiers.Meta })
            {
                s.Press(s.BelowRows, button, key);
                s.Is("/proj/a.txt", "/proj");
                await s.Pause();
            }
        }
        s.Press(s.BelowRows, button);
        s.Is(null, "/");
        Assert.Empty(s.Files.PathSegments);
        Assert.Empty(s.Marked);
        Assert.Null(s.Tree.SelectedItem);
        if (button == MouseButton.Right) { s.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null); s.Settle(); }
        // From a directory, and from a row that only says something.
        foreach (var node in new[] { s.Row("/proj/in"), s.Note("/proj/empty") })
        {
            await s.Pause();
            s.Press(s.OnName(node));
            Assert.NotEqual("/", s.Files.CurrentDirectory);
            await s.Pause();
            s.Press(s.BelowRows, button);
            s.Is(null, "/");
            Assert.Empty(s.Marked);
            if (button == MouseButton.Right) { s.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null); s.Settle(); }
        }
        Assert.True(s.Row("/proj").IsExpanded);
    }

    /// <summary>Scrolling is not choosing.</summary>
    [AvaloniaFact]
    public async Task TheScrollBarChangesNothing()
    {
        using var s = await Scene.OpenAsync(height: 620, more: 60);
        s.Press(s.OnName(s.Row("/proj/a.txt")));
        s.Is("/proj/a.txt", "/proj");
        await s.Pause();
        var scroll = s.Tree.GetVisualDescendants().OfType<ScrollViewer>().First();
        var bar = scroll.GetVisualDescendants().OfType<ScrollBar>().First(b => b.Orientation == Avalonia.Layout.Orientation.Vertical);
        Assert.True(bar.IsEffectivelyVisible && scroll.Extent.Height > scroll.Viewport.Height * 2, $"{scroll.Extent} in {scroll.Viewport}");
        // The trough below the thumb, the thumb, and the very end.
        foreach (double part in new[] { 0.9, 0.5, 0.05, 0.995 })
        {
            s.Settle();
            var at = bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height * part), s.Window)!.Value;
            Assert.NotNull((s.Window.InputHitTest(at) as Visual)?.FindAncestorOfType<ScrollBar>(includeSelf: true));
            foreach (var button in new[] { MouseButton.Left, MouseButton.Right })
            {
                s.Press(at, button);
                s.Is("/proj/a.txt", "/proj");
                if (button == MouseButton.Right) { s.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null); s.Settle(); }
                await s.Pause();
            }
        }
        Assert.Equal(["/proj/a.txt"], s.Marked);
    }

    /// <summary>"空目录" is where the user is, not something that is chosen: it does not look chosen.</summary>
    [AvaloniaFact]
    public async Task ARowThatOnlySaysSomethingDoesNotLookChosen()
    {
        using var s = await Scene.OpenAsync();
        var note = s.Note("/proj/empty");
        Assert.Equal("空目录", note.Name);
        s.Press(s.OnName(note));
        s.Is(null, "/proj/empty");
        s.Window.MouseMove(s.BelowRows); // the colour of the row itself, not of the pointer over it
        s.Settle();
        Assert.Equal(["空目录"], s.Marked); // the keys are there
        Assert.NotEqual(s.Colour("St.Selected"), s.Back(note));
        Assert.Equal(s.Colour("St.Hover"), s.Back(note));
        Assert.Equal(s.Colour("St.TextDim"), Assert.IsAssignableFrom<ISolidColorBrush>(s.Item(note).Foreground).Color);
        s.Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "file-tree-empty-directory.png"));
        // A row that stands for something looks as it did.
        await s.Pause();
        s.Press(s.OnName(s.Row("/proj/empty")));
        s.Is("/proj/empty", "/proj/empty");
        Assert.Equal(s.Colour("St.Selected"), s.Back(s.Row("/proj/empty")));
        Assert.Equal(["/proj/empty"], s.Marked);
        Assert.NotEqual(s.Colour("St.Hover"), s.Back(note));
    }

    /// <summary>The menu that opens on "空目录" is for that directory, not for the file chosen before.</summary>
    [AvaloniaFact]
    public async Task TheMenuOfAnEmptyDirectoryIsForThatDirectory()
    {
        using var s = await Scene.OpenAsync();
        s.Press(s.OnName(s.Row("/proj/a.txt")));
        s.Is("/proj/a.txt", "/proj");
        // Already as the button goes down: the menu is made from this. (On its way to the row, after the tree has seen it.)
        var row = s.Item(s.Note("/proj/empty"));
        var at = s.OnName(s.Note("/proj/empty"));
        (string? Selected, string Directory, bool Has)? first = null;
        row.AddHandler(InputElement.PointerPressedEvent, (_, _) => first ??= (s.Files.SelectedNode?.Path, s.Files.CurrentDirectory, s.Files.HasSelection), Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        s.Press(at, MouseButton.Right);
        Assert.Equal((null, "/proj/empty", false), first);
        s.Is(null, "/proj/empty");
        Assert.False(s.Files.HasSelection);
        Assert.DoesNotContain("/proj/a.txt", s.Marked);
        var delete = s.Tree.ContextMenu!.Items.OfType<MenuItem>().First(i => (string?)i.Header == "删除");
        Assert.True(s.Tree.ContextMenu.IsOpen);
        Assert.False(delete.IsVisible);
    }

    /// <summary>A mark left on a row that is not shown would choose it again as soon as it is.</summary>
    [AvaloniaTheory]
    [InlineData("/proj/empty", false)]
    [InlineData("/proj/empty", true)]
    [InlineData("/proj", false)]
    [InlineData("/proj", true)]
    public async Task AnEmptyDirectoryThatOpensAgainTakesNothing(string closed, bool byMouse)
    {
        using var s = await Scene.OpenAsync();
        string other = closed == "/proj" ? "/zeta" : "/proj/a.txt", at = closed == "/proj" ? "/zeta" : "/proj";
        void Turn() { if (byMouse) s.Press(s.OnChevron(s.Row(closed))); else { s.Row(closed).IsExpanded = !s.Row(closed).IsExpanded; s.Settle(); } }
        s.Press(s.OnName(s.Note("/proj/empty")));
        s.Is(null, "/proj/empty");
        await s.Pause();
        Turn();
        Assert.False(s.Row(closed).IsExpanded);
        s.Press(s.OnName(s.Row(other)));
        s.Is(other, at);
        await s.Pause();
        Turn();
        Assert.True(s.Row(closed).IsExpanded);
        for (int i = 0; i < 4; i++) s.Settle();
        s.Is(other, at);
        Assert.Equal([other], s.Marked);
        Assert.Same(s.Row(other), s.Tree.SelectedItem);
        // Listed again, it is another row; and choosing by code leaves no mark behind either.
        await s.Pause();
        s.Press(s.OnName(s.Note("/proj/empty")));
        s.Is(null, "/proj/empty");
        await s.Files.ReloadDirectoryAsync("/proj/empty");
        s.Is(null, "/proj/empty");
        s.Files.SelectedNode = s.Row(other);
        s.Is(other, at);
        Assert.Equal([other], s.Marked);
    }

    /// <summary>The same while the session is not in front, or its files are not shown: nobody tells the row then that it is
    /// no longer the one.</summary>
    [AvaloniaTheory]
    [InlineData("home", "/proj/a.txt")]
    [InlineData("home", "/proj/other")]
    [InlineData("home", null)]
    [InlineData("pane", "/proj/a.txt")]
    [InlineData("closed", "/proj/a.txt")]
    public async Task AnEmptyDirectoryThatComesBackTakesNothing(string how, string? other)
    {
        using var s = await Scene.OpenAsync();
        var w = s.Files;
        s.Press(s.OnName(s.Note("/proj/empty")));
        s.Is(null, "/proj/empty");
        void Away(bool away)
        {
            if (how == "home") s.Harness.Model.Selected = away ? s.Harness.Model.Home : w;
            else if (how == "pane") w.ShowFiles = !away;
            else s.Row("/proj").IsExpanded = !away;
            s.Settle();
            s.Settle();
        }
        // Only away and back: the user is still there.
        Away(true);
        Assert.Equal((null, "/proj/empty"), (w.SelectedNode?.Path, w.CurrentDirectory));
        Away(false);
        s.Is(null, "/proj/empty");
        s.Press(s.OnName(s.Note("/proj/empty")));
        Away(true);
        if (other == null) w.SelectNothing(); else w.SelectedNode = s.Row(other);
        s.Settle();
        Away(false);
        s.Is(other, other == null ? "/" : other.EndsWith(".txt", StringComparison.Ordinal) ? "/proj" : other);
        Assert.Equal(other == null ? [] : [other], s.Marked);
        Assert.Equal(other, (s.Tree.SelectedItem as FileNodeViewModel)?.Path);
    }
}
