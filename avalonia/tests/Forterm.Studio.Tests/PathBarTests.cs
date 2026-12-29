using Avalonia;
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
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>The path bar of the file column: copying the current directory, and going to a path that is typed or pasted.
/// Real pointer and key events in a real window, files on a loopback server that lists links as OpenSSH does.</summary>
public sealed class PathBarTests
{
    sealed class Scene : IDisposable
    {
        /// <summary>What was set before: other tests go on with that, whatever happens to this one.</summary>
        readonly StudioPreferences before = Appearance.Current;
        public readonly LoopbackFixture Fixture;
        public readonly StudioHarness Harness = new();
        public readonly MainWindow Window;
        public WorkspaceViewModel Files = null!;

        Scene(IDictionary<string, string>? more)
        {
            try
            {
                Appearance.Apply(new StudioPreferences { CursorBlink = false, ShowHidden = false });
                var environment = new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1", ["FIXTURE_LSTAT_LIST"] = "1" };
                foreach (var (k, v) in more ?? new Dictionary<string, string>()) environment[k] = v;
                Fixture = LoopbackFixture.Ssh(environment);
                Window = new MainWindow { Width = 1300, Height = 720, DataContext = Harness.Model };
                Window.Show();
            }
            catch { Dispose(); throw; }
        }

        /// <summary>/proj with in/deep/note.txt, .hidden/sub, a.txt and the links link-in (to in) and link-a (to a.txt); /zeta.
        /// Nothing is open yet, and hidden names are not shown.</summary>
        public static async Task<Scene> OpenAsync(IDictionary<string, string>? environment = null, Action<LoopbackFixture>? prepare = null, string start = "")
        {
            var scene = new Scene(environment);
            try
            {
                foreach (string d in new[] { "proj/in/deep", "proj/.hidden/sub", "proj/other", "zeta" }) scene.Fixture.Command("mkdir " + d);
                scene.Fixture.Command("seed-bytes proj/in/deep/note.txt 5 1");
                scene.Fixture.Command("seed-bytes proj/a.txt 7 1");
                scene.Fixture.Command("symlink in proj/link-in");
                scene.Fixture.Command("symlink a.txt proj/link-a");
                prepare?.Invoke(scene.Fixture);
                var w = scene.Files = await scene.Harness.Model.OpenProfileAsync(scene.Harness.Ssh(scene.Fixture.Port, "回环主机") with { DisablePwdFollow = true, DisableListMonitor = true, DefaultPath = start });
                await Pump(() => w.HasFiles && (w.FileRoots.Count > 0 || w.NeedsDirectory));
                Assert.True(w.HasFiles, w.FileMessage);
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

        public T Part<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);
        public TreeView Tree => Part<TreeView>("FileTree");
        public TextBox Box => Part<TextBox>("PathBox");
        public ScrollViewer Crumbs => Part<ScrollViewer>("PathCrumbs");
        public Control? Focused => Window.FocusManager?.GetFocusedElement() as Control;
        static IEnumerable<FileNodeViewModel> All(IEnumerable<FileNodeViewModel> level) => level.SelectMany(n => new[] { n }.Concat(All(n.Children)));
        public FileNodeViewModel? Find(string path) => All(Files.FileRoots).FirstOrDefault(n => n.Path == path);
        public FileNodeViewModel Row(string path) => Find(path) ?? throw new InvalidOperationException("no row " + path);
        public TreeViewItem Item(string path) => Tree.GetVisualDescendants().OfType<TreeViewItem>().First(i => (i.DataContext as FileNodeViewModel)?.Path == path);
        Border Band(string path) => Item(path).GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_LayoutRoot");
        /// <summary>The row is within what the tree shows.</summary>
        public bool InSight(string path)
        {
            var scroller = Tree.GetVisualDescendants().OfType<ScrollViewer>().First();
            double top = Band(path).TranslatePoint(default, scroller)!.Value.Y;
            return top >= -0.5 && top + Band(path).Bounds.Height <= scroller.Viewport.Height + 0.5;
        }

        public Point Middle(Visual visual) => visual.TranslatePoint(new Point(visual.Bounds.Width / 2, visual.Bounds.Height / 2), Window)!.Value;
        /// <summary>In the path bar, behind the last step.</summary>
        public Point BesideCrumbs { get { var bar = Part<Panel>("PathBar"); return bar.TranslatePoint(new Point(bar.Bounds.Width - 8, bar.Bounds.Height / 2), Window)!.Value; } }
        public Point OnRow(string path) => Band(path).TranslatePoint(new Point(60, 12), Window)!.Value;
        public void Click(Point at, MouseButton button = MouseButton.Left) { Settle(); Window.MouseMove(at); Window.MouseDown(at, button); Window.MouseUp(at, button); Settle(); }
        public void Click(string name) => Click(Middle(Part<Button>(name)));
        public void Press(Key key) { Window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null); Dispatcher.UIThread.RunJobs(); }
        public void Release(Key key) { Window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null); Dispatcher.UIThread.RunJobs(); }

        /// <summary>Opens the field as a user does and types over what is selected there.</summary>
        public void Type(string text)
        {
            if (!Files.IsEditingPath) Click("EditPathButton");
            Assert.True(Files.IsEditingPath);
            Assert.Same(Box, Focused);
            Box.SelectAll();
            Window.KeyTextInput(text);
            Settle();
            Assert.Equal(text, Files.PathInput);
        }
        public async Task Go(string text)
        {
            Type(text);
            await Enter();
        }
        public async Task Enter()
        {
            Press(Key.Enter);
            Release(Key.Enter);
            await Pump(() => !Files.IsGoingToPath);
            Settle();
        }

        public void Is(string? selected, string directory)
        {
            Settle();
            Assert.Equal((selected, directory), (Files.SelectedNode?.Path, Files.CurrentDirectory));
            Assert.Equal(directory, "/" + string.Join('/', Files.PathSegments.Select(x => x.Name)));
            Assert.Equal(selected, (Tree.SelectedItem as FileNodeViewModel)?.Path);
        }
        /// <summary>The steps are shown again, and nothing went wrong.</summary>
        public void Arrived(string? selected, string directory)
        {
            Is(selected, directory);
            Assert.False(Files.IsEditingPath);
            Assert.Equal("", Files.FileNotice);
            Assert.True(Crumbs.IsEffectivelyVisible);
            Assert.False(Box.IsEffectivelyVisible);
            if (selected != null) Assert.True(InSight(selected), selected + " is out of sight");
        }

        public int Lists(string path) => Fixture.Stats().GetProperty("lists").EnumerateArray().Count(x => x.GetString() == path);

        /// <summary>Press and release in one go, as the platform hands them over after the program was busy: nothing that was
        /// put off until later is done in between, as it is around every key of the headless platform's own methods.</summary>
        public void AtOnce(Key key, Action between)
        {
            object impl = Window.PlatformImpl!;
            var keys = impl.GetType().GetInterfaces().Single(i => i.Name == "IHeadlessWindow");
            void Send(string what) => keys.GetMethod(what)!.Invoke(impl, [key, RawInputModifiers.None, PhysicalKey.None, null]);
            Send("KeyPress");
            between();
            Send("KeyRelease");
        }
        /// <summary>What the platform says when the user turns to another program ("Deactivated", "LostFocus") and comes back ("Activated").</summary>
        public void Platform(string signal) { object impl = Window.PlatformImpl!; ((Action?)impl.GetType().GetProperty(signal)!.GetValue(impl))!(); }

        static readonly System.Reflection.FieldInfo lister = typeof(WorkspaceViewModel).GetField("lister", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        /// <summary>What lists for the tree now; exchanged as root mode does it.</summary>
        public DirectoryLister Lister { get => (DirectoryLister)lister.GetValue(Files)!; set => lister.SetValue(Files, value); }
        /// <summary>A slow server, exactly as slow as the test wants it: the next listing of this directory is only asked for once it is let go.</summary>
        public HeldList Hold(string path)
        {
            var (held, list) = (new HeldList(), Lister);
            Lister = async (p, refresh, ct) =>
            {
                if (p != path || held.Asked) return await list(p, refresh, ct);
                (held.Asked, held.Token) = (true, ct);
                await held.Gate.Task;
                try { return await list(p, refresh, ct); }
                finally { held.Answered = true; }
            };
            return held;
        }
        public sealed class HeldList
        {
            public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public volatile bool Asked, Answered;
            public CancellationToken Token;
        }
        /// <summary>The answer is here, and whoever still waited for it has had time to do something with it.</summary>
        public async Task LetGo(HeldList held)
        {
            held.Gate.SetResult();
            await Pump(() => held.Answered);
            Assert.True(held.Answered);
            await Pump(() => false, 0.2);
            Settle();
        }
        /// <summary>Types a path and leaves the server thinking about it.</summary>
        public async Task<HeldList> SetOut(string text, string held)
        {
            var list = Hold(held);
            Type(text);
            Press(Key.Enter);
            Release(Key.Enter);
            await Pump(() => list.Asked);
            Assert.True(list.Asked && Files.IsGoingToPath);
            return list;
        }

        /// <summary>Also of a scene that was only half set.</summary>
        public void Dispose()
        {
            try
            {
                Window?.Close();
                Harness.Dispose();
                Fixture?.Dispose();
            }
            finally { Appearance.Apply(before); }
        }
    }

    [AvaloniaFact]
    public async Task TheButtonCopiesTheDirectoryAndTheMenuTheFile()
    {
        using var s = await Scene.OpenAsync();
        async Task Copied(string path)
        {
            int toasts = s.Harness.Interaction.Toasts.Count;
            await s.Harness.Interaction.CopyTextAsync("");
            s.Click("CopyDirectoryPathButton");
            await Scene.Pump(() => s.Harness.Interaction.Toasts.Count > toasts);
            Assert.Equal(path, s.Harness.Interaction.Clipboard);
            Assert.Equal("已复制路径：" + path, Assert.Single(s.Harness.Interaction.Toasts.Skip(toasts)).Text);
        }
        s.Is(null, "/");
        await Copied("/");
        await s.Go("/proj/in");
        await Copied("/proj/in");
        await s.Go("/proj/in/deep/note.txt");
        await Copied("/proj/in/deep");
        s.Files.CopyPathCommand.Execute(null);
        await Scene.Pump(() => s.Harness.Interaction.Clipboard.EndsWith("note.txt", StringComparison.Ordinal));
        Assert.Equal("/proj/in/deep/note.txt", s.Harness.Interaction.Clipboard);
        // While a path is being typed it is still the current one, and the typing goes on.
        s.Type("/ze");
        await Copied("/proj/in/deep");
        Assert.True(s.Files.IsEditingPath);
        Assert.Same(s.Box, s.Focused);
        Assert.Equal("/ze", s.Files.PathInput);
    }

    [AvaloniaFact]
    public async Task AClickBesideTheStepsAndTheButtonOpenTheField()
    {
        using var s = await Scene.OpenAsync();
        await s.Go("/proj/in");
        double top = s.Tree.TranslatePoint(default, s.Window)!.Value.Y;
        s.Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "path-bar.png"));
        foreach (bool button in new[] { false, true })
        {
            if (button) s.Click("EditPathButton"); else s.Click(s.BesideCrumbs);
            Assert.True(s.Files.IsEditingPath);
            Assert.True(s.Box.IsEffectivelyVisible);
            Assert.False(s.Crumbs.IsEffectivelyVisible);
            Assert.False(s.Part<Button>("EditPathButton").IsEffectivelyVisible);
            Assert.True(s.Part<Button>("GoPathButton").IsEffectivelyVisible);
            Assert.Same(s.Box, s.Focused);
            Assert.Equal(("/proj/in", "/proj/in"), (s.Box.Text, s.Box.SelectedText));
            // The tree does not move.
            Assert.Equal(top, s.Tree.TranslatePoint(default, s.Window)!.Value.Y);
            Assert.Equal(24, s.Box.Bounds.Height);
            if (button) s.Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "path-bar-edit.png"));
            s.Window.KeyTextInput("/zeta");
            s.Press(Key.Escape);
            s.Arrived("/proj/in", "/proj/in");
            // The keyboard is back in the tree, at the row.
            Assert.Same(s.Item("/proj/in"), s.Focused);
            Assert.Equal(top, s.Tree.TranslatePoint(default, s.Window)!.Value.Y);
        }
        // The next edit begins with where one is, not with what was given up.
        s.Click(s.BesideCrumbs);
        Assert.Equal("/proj/in", s.Box.Text);
        s.Press(Key.Escape);
        // A step is a step, and the right button is not for this.
        s.Click(s.BesideCrumbs, MouseButton.Right);
        Assert.False(s.Files.IsEditingPath);
        s.Click(s.Middle(s.Crumbs.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "proj")));
        await Scene.Pump(() => s.Files.CurrentDirectory == "/proj");
        s.Arrived("/proj", "/proj");
        // An empty field is nothing to go to.
        await s.Go(" ");
        s.Arrived("/proj", "/proj");
    }

    [AvaloniaFact]
    public async Task LeavingTheFieldEndsTheEdit()
    {
        using var s = await Scene.OpenAsync();
        await s.Go("/proj/in");
        s.Type("/zeta");
        s.Click(s.Middle(s.Part<Button>("FileViewButton")));
        Assert.False(s.Files.IsEditingPath);
        s.Is("/proj/in", "/proj/in");
        s.Press(Key.Escape);
        // A row that is clicked is gone to, not the path.
        s.Type("/zeta");
        s.Click(s.OnRow("/proj/a.txt"));
        s.Arrived("/proj/a.txt", "/proj");
        // Below the rows nothing takes the keyboard, but the click is for the tree.
        s.Type("/zeta");
        s.Click(s.Tree.TranslatePoint(new Point(60, s.Tree.Bounds.Height - 6), s.Window)!.Value);
        s.Arrived(null, "/");
    }

    /// <summary>"粘贴" in the field's own menu, and another window where the path is copied: the field waits.</summary>
    [AvaloniaFact]
    public async Task TheMenuOfTheFieldAndAnotherWindowDoNotEndTheEdit()
    {
        using var s = await Scene.OpenAsync();
        s.Type("/pro");
        var menu = s.Box.ContextFlyout!;
        s.Click(s.Middle(s.Box), MouseButton.Right);
        Assert.True(menu.IsOpen);
        Assert.True(s.Files.IsEditingPath);
        menu.Hide();
        s.Settle();
        Assert.True(s.Files.IsEditingPath);
        Assert.Same(s.Box, s.Focused);
        Assert.Equal("/pro", s.Box.Text);

        s.Platform("Deactivated");
        s.Platform("LostFocus");
        s.Settle();
        Assert.False(s.Window.IsActive);
        Assert.Null(s.Focused);
        Assert.True(s.Files.IsEditingPath);
        s.Platform("Activated");
        s.Settle();
        Assert.Same(s.Box, s.Focused);
        Assert.Equal("/pro", s.Box.Text);
        await s.Go("/proj");
        s.Arrived("/proj", "/proj");
        s.Type("/zeta");
        s.Click(s.OnRow("/proj/other"));
        s.Arrived("/proj/other", "/proj/other");
    }

    [AvaloniaTheory]
    [InlineData("/proj/in/deep", "/proj/in/deep")]
    [InlineData("  /proj/in/deep/  ", "/proj/in/deep")]
    [InlineData("//proj///in//deep", "/proj/in/deep")]
    [InlineData("/proj/.hidden", "/proj/.hidden")]
    [InlineData("/proj/.hidden/sub", "/proj/.hidden/sub")]
    public async Task ATypedDirectoryIsOpenedAndSelected(string typed, string directory)
    {
        using var s = await Scene.OpenAsync();
        Assert.False(Appearance.Current.ShowHidden);
        s.Type(typed);
        if (typed == directory) await s.Enter();
        else
        {
            s.Click("GoPathButton");
            await Scene.Pump(() => !s.Files.IsGoingToPath);
        }
        s.Arrived(directory, directory);
        Assert.True(s.Row(directory).IsExpanded);
        // The keyboard goes on in the tree.
        Assert.Same(s.Item(directory), s.Focused);
        // Back to the top.
        await s.Go("/");
        s.Arrived(null, "/");
    }

    [AvaloniaTheory]
    [InlineData("/proj/in/deep/note.txt", "/proj/in/deep")]
    [InlineData("/proj/link-in", "/proj")]
    [InlineData("/proj/link-a", "/proj")]
    public async Task ATypedFileOrLinkIsSelectedInItsDirectory(string typed, string directory)
    {
        using var s = await Scene.OpenAsync();
        await s.Go(typed);
        s.Arrived(typed, directory);
        Assert.Same(s.Item(typed), s.Focused);
        Assert.False(s.Row(typed).IsExpanded);
        Assert.Empty(s.Files.Editors);
    }

    /// <summary>In the tree Enter opens and closes rows. The one that went to the path does not, however long it is held.</summary>
    [AvaloniaTheory]
    [InlineData("/proj/in", "/proj/in")]
    [InlineData("/proj/in/deep/note.txt", "/proj/in/deep")]
    public async Task AHeldEnterIsOneEnter(string typed, string directory)
    {
        using var s = await Scene.OpenAsync();
        s.Type(typed);
        s.Press(Key.Enter);
        await Scene.Pump(() => !s.Files.IsGoingToPath);
        s.Settle();
        Assert.Same(s.Item(typed), s.Focused);
        for (int i = 0; i < 3; i++)
        {
            s.Press(Key.Enter);
            Assert.True(s.Row(directory).IsExpanded);
        }
        s.Release(Key.Enter);
        s.Arrived(typed, directory);
        Assert.Same(s.Item(typed), s.Focused);
        Assert.Empty(s.Files.Editors);
        // The next one is the tree's.
        if (typed != directory) return;
        s.Press(Key.Enter);
        Assert.False(s.Row(directory).IsExpanded);
    }

    /// <summary>A path whose rows are all there is gone to at once: the field is put away with the key still down, and nothing has
    /// the keyboard until the row gets it. Let go just then, Enter is let go.</summary>
    [AvaloniaFact]
    public async Task AnEnterThatIsLetGoBetweenTheFieldAndTheRowIsOver()
    {
        using var s = await Scene.OpenAsync();
        await s.Go("/proj/in");
        await s.Go("/zeta");
        s.Type("/proj/in");
        s.AtOnce(Key.Enter, () =>
        {
            Assert.False(s.Files.IsEditingPath);
            Assert.False(s.Files.IsGoingToPath);
            Assert.Null(s.Focused);
        });
        s.Arrived("/proj/in", "/proj/in");
        Assert.Same(s.Item("/proj/in"), s.Focused);
        foreach (bool open in new[] { false, true })
        {
            s.Press(Key.Enter);
            s.Release(Key.Enter);
            Assert.Equal(open, s.Row("/proj/in").IsExpanded);
        }
    }

    /// <summary>Let go where nobody hears it (in another program), or before another edit that is given up.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEnterThatWasLetGoUnheardIsOver(bool elsewhere)
    {
        using var s = await Scene.OpenAsync();
        s.Type("/proj/in");
        s.Press(Key.Enter);
        await Scene.Pump(() => !s.Files.IsGoingToPath);
        s.Settle();
        s.Press(Key.Enter);
        Assert.True(s.Row("/proj/in").IsExpanded); // still down
        if (elsewhere)
        {
            s.Platform("Deactivated");
            s.Platform("LostFocus");
            s.Settle();
            s.Platform("Activated");
        }
        else
        {
            s.Click("EditPathButton");
            Assert.True(s.Files.IsEditingPath);
            s.Press(Key.Escape);
        }
        s.Arrived("/proj/in", "/proj/in");
        Assert.Same(s.Item("/proj/in"), s.Focused);
        s.Press(Key.Enter);
        Assert.False(s.Row("/proj/in").IsExpanded);
    }

    /// <summary>The next path is typed while the last one is being looked for: it is gone to, or refused, like any other.</summary>
    [AvaloniaFact]
    public async Task ThePathTypedMeanwhileHasTheKeyboardLikeAnyOther()
    {
        using var s = await Scene.OpenAsync();
        void TypedOn(string? at, string directory, string text)
        {
            s.Is(at, directory);
            Assert.False(s.Files.IsGoingToPath);
            Assert.True(s.Files.IsEditingPath);
            Assert.Same(s.Box, s.Focused);
            // What is being typed is not selected: the next key would take its place.
            Assert.Equal((text, ""), (s.Box.Text, s.Box.SelectedText ?? ""));
        }
        // The first is reached, and so is the next: the keyboard goes on in the tree.
        var held = await s.SetOut("/proj/in", "/proj/in");
        s.Type("/zeta");
        await s.LetGo(held);
        TypedOn("/proj/in", "/proj/in", "/zeta");
        await s.Enter();
        s.Arrived("/zeta", "/zeta");
        Assert.Same(s.Item("/zeta"), s.Focused);
        // The first is reached, and the next is not there: it is all selected, for another try.
        held = await s.SetOut("/proj/other", "/proj/other");
        s.Type("/proj/nothing");
        await s.LetGo(held);
        TypedOn("/proj/other", "/proj/other", "/proj/nothing");
        await s.Enter();
        Assert.Equal("没有找到路径：/proj/nothing", s.Files.FileNotice);
        s.Is("/proj/other", "/proj/other");
        Assert.True(s.Files.IsEditingPath);
        Assert.Same(s.Box, s.Focused);
        Assert.Equal("/proj/nothing", s.Box.SelectedText);
        // The first is not there: what is being typed by then stays as it is.
        held = await s.SetOut("/proj/none", "/proj");
        s.Type("/proj/");
        await s.LetGo(held);
        Assert.Equal("没有找到路径：/proj/none", s.Files.FileNotice);
        TypedOn("/proj/other", "/proj/other", "/proj/");
        s.Window.KeyTextInput("in");
        Assert.Equal("/proj/in", s.Box.Text);
        await s.Enter();
        s.Arrived("/proj/in", "/proj/in");
        Assert.Same(s.Item("/proj/in"), s.Focused);
    }

    /// <summary>A path outside the tree, or the first one of all: while the server is still asked, and when it is given up or
    /// something else comes in between, the rows (or the question for a directory) are what they were.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UntilTheServerHasListedItNothingChanges(bool question)
    {
        Assert.SkipWhen(!question && OperatingSystem.IsWindows(), "the fixture denies nothing there");
        using var s = question
            ? await Scene.OpenAsync(new Dictionary<string, string> { ["FIXTURE_DENY_REALPATH"] = "1" })
            : await Scene.OpenAsync(prepare: f => f.Command("chmod 311 ."), start: "/proj/in");
        try
        {
            if (!question) await s.Go("/proj/in/deep");
            var rows = s.Files.FileRoots.ToArray();
            var (selected, directory, message) = (s.Files.SelectedNode?.Path, s.Files.CurrentDirectory, s.Files.FileMessage);
            Assert.Equal((question, question), (s.Files.NeedsDirectory, message.Length > 0));
            void Unchanged()
            {
                s.Is(selected, directory);
                Assert.Equal((question, message), (s.Files.NeedsDirectory, s.Files.FileMessage));
                Assert.Equal(rows, s.Files.FileRoots);
                Assert.Equal(!question, s.Part<Button>("CopyDirectoryPathButton").IsEffectivelyEnabled);
            }
            // Esc.
            var held = await s.SetOut("/zeta", "/zeta");
            Unchanged();
            s.Press(Key.Escape);
            Assert.False(s.Files.IsGoingToPath);
            Assert.False(s.Files.IsEditingPath);
            Unchanged();
            // The request itself is not broken off: that would end an FTP connection.
            Assert.False(held.Token.IsCancellationRequested);
            await s.LetGo(held);
            Unchanged();
            Assert.False(s.Files.IsEditingPath);
            Assert.Equal("", s.Files.FileNotice);

            // Another lister (root mode begins or ends): said, and the path stays for another try.
            held = await s.SetOut("/zeta", "/zeta");
            var list = s.Lister;
            s.Lister = (path, refresh, ct) => list(path, refresh, ct);
            await s.LetGo(held);
            Unchanged();
            Assert.False(s.Files.IsGoingToPath);
            Assert.True(s.Files.IsEditingPath);
            Assert.Equal("文件列表刚刚重新读取，没有跳转；请再试一次", s.Files.FileNotice);
            Assert.Same(s.Box, s.Focused);
            Assert.Equal("/zeta", s.Box.SelectedText);

            // A row that is clicked meanwhile.
            if (!question)
            {
                held = await s.SetOut("/zeta", "/zeta");
                s.Click(s.OnRow("/proj/in/deep/note.txt"));
                (selected, directory) = ("/proj/in/deep/note.txt", "/proj/in/deep");
                await s.LetGo(held);
                Unchanged();
                Assert.False(s.Files.IsEditingPath);
            }

            // Another path: the answer for the first one comes too late.
            held = await s.SetOut("/zeta", "/zeta");
            s.Type("/proj");
            await s.Enter();
            Assert.Equal(("/proj", false, ""), (s.Files.CurrentDirectory, s.Files.NeedsDirectory, s.Files.FileMessage));
            s.Arrived(null, "/proj");
            await s.LetGo(held);
            s.Arrived(null, "/proj");
            Assert.Contains(s.Files.FileRoots, n => n.Path == "/proj/a.txt");
            Assert.True(s.Part<Button>("CopyDirectoryPathButton").IsEffectivelyEnabled);
            await s.Go("/zeta");
            s.Arrived(null, "/zeta");
        }
        finally { if (!question) s.Fixture.Command("chmod 700 ."); }
    }

    /// <summary>The path is listed once, not for finding out and then again for showing it; nor is "/" asked for, which the
    /// server does not list.</summary>
    [AvaloniaFact]
    public async Task APathOutsideTheTreeIsListedOnce()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the fixture denies nothing there");
        using var s = await Scene.OpenAsync(prepare: f => f.Command("chmod 311 ."), start: "/proj/in");
        try
        {
            var asked = new List<string>();
            var list = s.Lister;
            s.Lister = (path, refresh, ct) => { asked.Add(path); return list(path, refresh, ct); };
            await s.Go("/zeta");
            s.Arrived(null, "/zeta");
            Assert.Equal(["/zeta"], asked);
        }
        finally { s.Fixture.Command("chmod 700 ."); }
    }

    /// <summary>The directory is named in the question's own dialog while a typed path is on its way, and the other way round.</summary>
    [AvaloniaFact]
    public async Task TheQuestionAndTheFieldDoNotGetInEachOthersWay()
    {
        using var s = await Scene.OpenAsync(new Dictionary<string, string> { ["FIXTURE_DENY_REALPATH"] = "1" });
        var first = await s.SetOut("/proj/in", "/proj/in");
        var second = s.Hold("/zeta");
        s.Harness.Interaction.PromptAnswer = "/zeta";
        s.Files.EnterDirectoryCommand.Execute(null);
        await Scene.Pump(() => second.Asked);
        Assert.False(s.Files.IsGoingToPath);
        Assert.False(s.Files.IsEditingPath);
        await s.LetGo(first);
        Assert.Empty(s.Files.FileRoots);
        // The tree is on its way: where a path is in it, nobody knows yet.
        await s.Go("/proj");
        Assert.Equal("正在打开另一个目录，请稍候", s.Files.FileNotice);
        Assert.True(s.Files.IsEditingPath);
        await s.LetGo(second);
        s.Is(null, "/zeta");
        await s.Enter();
        s.Arrived(null, "/proj");
    }

    /// <summary>Made in the terminal after its directory was listed: found without refreshing by hand, at any depth.</summary>
    [AvaloniaFact]
    public async Task WhatWasMadeSinceTheListingIsFound()
    {
        using var s = await Scene.OpenAsync();
        await s.Go("/proj/in");
        s.Fixture.Command("mkdir proj/in/fresh/below");
        s.Fixture.Command("mkdir top-new");
        s.Fixture.Command("mkdir proj/.later");
        Assert.Null(s.Find("/proj/in/fresh"));
        await s.Go("/proj/in/fresh");
        s.Arrived("/proj/in/fresh", "/proj/in/fresh");
        s.Fixture.Command("mkdir proj/in/second/below");
        await s.Go("/proj/in/second/below");
        s.Arrived("/proj/in/second/below", "/proj/in/second/below");
        await s.Go("/top-new");
        s.Arrived("/top-new", "/top-new");
        await s.Go("/proj/.later");
        s.Arrived("/proj/.later", "/proj/.later");
    }

    [AvaloniaFact]
    public async Task WhatCannotBeGoneToLeavesTheSelectionAndTheField()
    {
        using var s = await Scene.OpenAsync();
        await s.Go("/proj/in");
        async Task Refused(string typed, string why, bool asked = false)
        {
            await s.Go(typed);
            Assert.Equal(why, s.Files.FileNotice);
            s.Is("/proj/in", "/proj/in");
            Assert.True(s.Files.IsEditingPath);
            Assert.Same(s.Box, s.Focused);
            Assert.Equal(typed, s.Box.Text);
            if (asked) Assert.Equal(typed, s.Box.SelectedText);
        }
        await Refused("proj/in", "必须是以 / 开头的绝对路径");
        await Refused("~/x", "必须是以 / 开头的绝对路径");
        await Refused("/proj/../zeta", "路径不能包含 . 或 ..，请输入完整绝对路径");
        await Refused("/proj/./in", "路径不能包含 . 或 ..，请输入完整绝对路径");
        int lists = s.Lists("/proj");
        await Refused("/proj/nothing", "没有找到路径：/proj/nothing", asked: true);
        Assert.Equal(lists + 1, s.Lists("/proj")); // looked for once more, not again and again
        await Refused("/nothing/below/here", "没有找到路径：/nothing/below/here", asked: true);
        // Never through a link, wherever it points, and not through a file.
        await Refused("/proj/link-in/deep", "“/proj/link-in”是符号链接，不跟随展开", asked: true);
        await Refused("/proj/link-a/x", "“/proj/link-a”是符号链接，不跟随展开", asked: true);
        await Refused("/proj/a.txt/x", "“/proj/a.txt”不是目录", asked: true);
        Assert.Equal(0, s.Lists("/proj/link-in"));
        // Control characters do not get through the field, but they may come from elsewhere.
        s.Files.PathInput = "/proj/a\tb";
        await s.Enter();
        Assert.Equal("路径不能包含控制字符", s.Files.FileNotice);
        s.Files.PathInput = "/proj/a\u001b[2Jb";
        await s.Enter();
        Assert.Equal("路径不能包含控制字符", s.Files.FileNotice);
        s.Is("/proj/in", "/proj/in");
        // Corrected, it goes on, and what was wrong is no longer said.
        await s.Go("/proj/other");
        s.Arrived("/proj/other", "/proj/other");
        // What something else said stays.
        s.Files.RenameCommand.Execute(null);
        s.Files.OpenEditorCommand.Execute(null);
        Assert.Equal("请选择一个文件", s.Files.FileNotice);
        await s.Go("/zeta");
        Assert.Equal(("请选择一个文件", "/zeta"), (s.Files.FileNotice, s.Files.CurrentDirectory));
    }

    [AvaloniaFact]
    public async Task ADirectoryThatCannotBeReadIsNamed()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the fixture denies nothing there");
        using var s = await Scene.OpenAsync(prepare: f => { f.Command("mkdir proj/closed/below"); f.Command("chmod 0 proj/closed"); });
        try
        {
            await s.Go("/proj/in");
            await s.Go("/proj/closed/below");
            Assert.StartsWith("“/proj/closed”读取失败：", s.Files.FileNotice);
            s.Is("/proj/in", "/proj/in");
            Assert.True(s.Files.IsEditingPath);
            // As the last one it is there, and says itself that it cannot be read.
            await s.Go("/proj/closed");
            s.Arrived("/proj/closed", "/proj/closed");
            Assert.StartsWith("读取失败：", Assert.Single(s.Row("/proj/closed").Children).Name);
            s.Fixture.Command("chmod 755 proj/closed");
            await s.Go("/proj/closed/below");
            s.Arrived("/proj/closed/below", "/proj/closed/below");
        }
        finally { s.Fixture.Command("chmod 755 proj/closed"); }
    }

    /// <summary>The end of a long path is in sight, also when the column is narrow, and the row far down in the list too.</summary>
    [AvaloniaFact]
    public async Task TheLastStepAndTheRowAreInSight()
    {
        const string deep = "a-rather-long-name/another-rather-long-name/and-one-more-of-them/the-end";
        using var s = await Scene.OpenAsync(prepare: f =>
        {
            f.Command("mkdir zeta/" + deep);
            for (int i = 0; i < 60; i++) { f.Command($"mkdir proj/n{i:00}"); f.Command($"mkdir zeta/full/n{i:00}"); }
        });
        void AtTheEnd()
        {
            s.Settle();
            var last = s.Crumbs.GetVisualDescendants().OfType<Button>().Last();
            double right = last.TranslatePoint(new Point(last.Bounds.Width, 0), s.Crumbs)!.Value.X;
            Assert.InRange(right, last.Bounds.Width - 0.5, s.Crumbs.Bounds.Width + 0.5);
        }
        await s.Go("/zeta/" + deep);
        s.Arrived("/zeta/" + deep, "/zeta/" + deep);
        Assert.True(s.Crumbs.Offset.X > 0);
        AtTheEnd();
        s.Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "path-bar-deep.png"));
        // The buttons are there although no space beside the steps is left.
        s.Click("EditPathButton");
        Assert.Equal("/zeta/" + deep, s.Box.SelectedText);
        s.Press(Key.Escape);
        AtTheEnd();
        await s.Go("/proj/n55");
        s.Arrived("/proj/n55", "/proj/n55");
        AtTheEnd();
        await s.Go("/proj/n02");
        s.Arrived("/proj/n02", "/proj/n02");
        // A directory with more rows than fit: its own row is what is shown, also when it was not open before.
        await s.Go("/proj");
        s.Arrived("/proj", "/proj");
        await s.Go("/zeta/full");
        s.Arrived("/zeta/full", "/zeta/full");
        await s.Go("/proj/n55");
        var scroller = s.Tree.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.True(scroller.Offset.Y > 0);
        await s.Go("/");
        s.Arrived(null, "/");
        Assert.Equal(0, scroller.Offset.Y);
    }

    [AvaloniaFact]
    public async Task TheShellsDirectoryDoesNotTouchWhatIsBeingTyped()
    {
        using var s = await Scene.OpenAsync(new Dictionary<string, string> { ["FIXTURE_LIST_DELAY"] = "0.25" });
        await s.Go("/proj");
        s.Type("/zet");
        s.Files.OnTerminalDirectory(s.Files.Terminals[0], "/proj/in");
        await Scene.Pump(() => s.Files.CurrentDirectory == "/proj/in");
        s.Settle();
        Assert.True(s.Files.IsEditingPath);
        Assert.Equal(("/zet", "/zet"), (s.Files.PathInput, s.Box.Text));
        Assert.Same(s.Box, s.Focused);
        s.Window.KeyTextInput("a");
        Assert.Equal("/zeta", s.Box.Text);
        // On the way to a typed path the shell does not lead elsewhere either, also when it set out before.
        s.Files.OnTerminalDirectory(s.Files.Terminals[0], "/proj/in/deep");
        s.Press(Key.Enter);
        Assert.True(s.Files.IsGoingToPath);
        s.Files.OnTerminalDirectory(s.Files.Terminals[0], "/proj/other");
        await Scene.Pump(() => !s.Files.IsGoingToPath);
        await Scene.Pump(() => false, 0.8);
        s.Arrived("/zeta", "/zeta");
    }

    /// <summary>A slow server: what the user asked for last is where they get.</summary>
    [AvaloniaFact]
    public async Task TheLatestWishWins()
    {
        using var s = await Scene.OpenAsync(new Dictionary<string, string> { ["FIXTURE_LIST_DELAY"] = "0.3" });
        s.Type("/proj/in/deep");
        s.Press(Key.Enter);
        s.Press(Key.Enter); // the same again is the same
        Assert.True(s.Files.IsGoingToPath);
        s.Box.SelectAll();
        s.Window.KeyTextInput("/zeta");
        await s.Enter();
        s.Arrived("/zeta", "/zeta");
        await Scene.Pump(() => false, 0.8);
        s.Arrived("/zeta", "/zeta");
        // A row that is clicked meanwhile.
        s.Type("/proj/.hidden/sub");
        s.Press(Key.Enter);
        s.Click(s.OnRow("/zeta"));
        s.Click(s.OnRow("/proj"));
        await Scene.Pump(() => !s.Files.IsGoingToPath);
        await Scene.Pump(() => false, 0.8);
        s.Arrived("/proj", "/proj");
        // Esc.
        s.Type("/proj/other");
        s.Press(Key.Enter);
        s.Press(Key.Escape);
        await Scene.Pump(() => false, 0.8);
        s.Arrived("/proj", "/proj");
        // Somebody already typing the next one keeps the field.
        s.Type("/proj/in/deep");
        s.Press(Key.Enter);
        s.Window.KeyTextInput("/no");
        await Scene.Pump(() => !s.Files.IsGoingToPath);
        s.Is("/proj/in/deep", "/proj/in/deep");
        Assert.True(s.Files.IsEditingPath);
        Assert.Same(s.Box, s.Focused);
        Assert.Equal("/proj/in/deep/no", s.Box.Text);
        // Refused while the user has gone elsewhere: the field does not stay open for nobody.
        s.Type("/proj/other/none");
        s.Press(Key.Enter);
        s.Part<Button>("FileViewButton").Focus();
        s.Settle();
        Assert.True(s.Files.IsEditingPath);
        await Scene.Pump(() => !s.Files.IsEditingPath);
        Assert.False(s.Files.IsEditingPath);
        Assert.Equal("没有找到路径：/proj/other/none", s.Files.FileNotice);
    }

    [AvaloniaFact]
    public async Task LinkedFilesAreTheOnesCopiedAndGoneThrough()
    {
        using var shell = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
        using var files = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1" });
        files.Command("mkdir only-here/below");
        shell.Command("mkdir only-there/below");
        using var h = new StudioHarness();
        var window = new MainWindow { Width = 1300, Height = 720, DataContext = h.Model };
        window.Show();
        try
        {
            async Task<WorkspaceViewModel> Open(string entry, string title, int port) =>
                (await h.Model.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=" + entry, "-newtab", title, "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{port}"])))!;
            void Settle() { for (int i = 0; i < 4; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } window.CaptureRenderedFrame(); }
            T Part<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);
            void Click(string name)
            {
                Settle();
                var button = Part<Button>(name);
                var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                window.MouseMove(at); window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left);
                Settle();
            }
            var terminal = await Open("xshell", "终端会话", shell.Port);
            var source = await Open("xftp", "文件会话", files.Port);
            h.Model.Selected = terminal;
            await Scene.Pump(() => terminal.HasFiles && source.HasFiles);
            // What was begun for one's own files does not go on for the others.
            Click("EditPathButton");
            Assert.True(terminal.IsEditingPath);
            terminal.Link(source);
            Settle();
            Assert.Same(source, terminal.FileView);
            Assert.False(terminal.IsEditingPath);
            Assert.False(source.IsEditingPath);
            Assert.True(Part<ScrollViewer>("PathCrumbs").IsEffectivelyVisible);

            Click("EditPathButton");
            Assert.Equal((false, true), (terminal.IsEditingPath, source.IsEditingPath));
            window.KeyTextInput("/only-here/below");
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            await Scene.Pump(() => source.CurrentDirectory == "/only-here/below" && !source.IsEditingPath);
            Assert.Equal(("/only-here/below", "/"), (source.SelectedNode?.Path, terminal.CurrentDirectory));
            Assert.False(source.IsEditingPath);
            Click("CopyDirectoryPathButton");
            await Scene.Pump(() => h.Interaction.Clipboard.Length > 0);
            Assert.Equal("/only-here/below", h.Interaction.Clipboard);
            // Its own files are elsewhere.
            Click("EditPathButton");
            window.KeyTextInput("/only-there/below");
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            await Scene.Pump(() => source.FileNotice.Length > 0);
            Assert.Equal(("没有找到路径：/only-there/below", ""), (source.FileNotice, terminal.FileNotice));
            terminal.Unlink();
            Settle();
            Assert.False(source.IsEditingPath);
            Assert.False(terminal.IsEditingPath);
        }
        finally { window.Close(); }
    }

    /// <summary>The server does not say where one is (REALPATH refused): the path bar is another way to name the directory.</summary>
    [AvaloniaFact]
    public async Task WithoutADirectoryFromTheServerTheFieldNamesOne()
    {
        using var s = await Scene.OpenAsync(new Dictionary<string, string> { ["FIXTURE_DENY_REALPATH"] = "1" });
        Assert.True(s.Files.NeedsDirectory);
        string message = s.Files.FileMessage;
        // There is no directory yet that could be copied, "/" only stands for it.
        s.Settle();
        Assert.Equal((false, true), (s.Part<Button>("CopyDirectoryPathButton").IsEffectivelyEnabled, s.Part<Button>("EditPathButton").IsEffectivelyEnabled));
        s.Click("CopyDirectoryPathButton");
        Assert.Equal("", s.Harness.Interaction.Clipboard);
        s.Click(s.BesideCrumbs);
        Assert.Equal(("/", "/"), (s.Box.Text, s.Box.SelectedText));
        await s.Go("/none");
        Assert.StartsWith("无法打开 /none：", s.Files.FileNotice);
        // The question stays open, in the field and with its button.
        Assert.True(s.Files.IsEditingPath);
        Assert.Equal((true, message), (s.Files.NeedsDirectory, s.Files.FileMessage));
        await s.Go("/proj/in/");
        Assert.False(s.Files.NeedsDirectory);
        Assert.False(s.Files.IsEditingPath);
        Assert.Equal(("/proj/in", "", ""), (s.Files.CurrentDirectory, s.Files.FileNotice, s.Files.FileMessage));
        Assert.Equal(["deep"], s.Files.FileRoots.Select(n => n.Name));
        s.Click("CopyDirectoryPathButton");
        Assert.Equal("/proj/in", s.Harness.Interaction.Clipboard);
        // Elsewhere: only what the user names, and what cannot be opened changes nothing.
        await s.Go("/none");
        Assert.StartsWith("无法打开 /none：", s.Files.FileNotice);
        Assert.Equal(("/proj/in", true), (s.Files.CurrentDirectory, s.Files.IsEditingPath));
        await s.Go("/proj/in/deep");
        s.Arrived("/proj/in/deep", "/proj/in/deep");
        await s.Go("/zeta");
        Assert.Equal(("/zeta", false, ""), (s.Files.CurrentDirectory, s.Files.IsEditingPath, s.Files.FileNotice));
    }

    /// <summary>"/" is not listed, and the tree begins at the start directory: a path outside it makes another tree.</summary>
    [AvaloniaFact]
    public async Task APathOutsideTheTreeBeginsAnother()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the fixture denies nothing there");
        using var s = await Scene.OpenAsync(prepare: f => f.Command("chmod 311 ."), start: "/proj/in");
        try
        {
            Assert.Equal(["deep"], s.Files.FileRoots.Select(n => n.Name));
            await s.Go("/proj/in/deep");
            s.Arrived("/proj/in/deep", "/proj/in/deep");
            var rows = s.Files.FileRoots.ToArray();
            await s.Go("/zeta/none");
            Assert.StartsWith("无法打开 /zeta/none：", s.Files.FileNotice);
            Assert.True(s.Files.IsEditingPath);
            s.Is("/proj/in/deep", "/proj/in/deep");
            Assert.Equal(rows, s.Files.FileRoots);
            await s.Go("/proj");
            s.Is(null, "/proj");
            Assert.False(s.Files.IsEditingPath);
            Assert.Contains(s.Files.FileRoots, n => n.Path == "/proj/a.txt");
            await s.Go("/proj/in/deep/note.txt");
            s.Arrived("/proj/in/deep/note.txt", "/proj/in/deep");
        }
        finally { s.Fixture.Command("chmod 700 ."); }
    }

    /// <summary>Waiting for "su -": nothing is listed as the login account instead, and the path stays for later.</summary>
    [AvaloniaFact]
    public async Task WhileRootModeWaitsNothingIsGoneTo()
    {
        using var s = await Scene.OpenAsync();
        await s.Go("/proj/in");
        s.Files.RootModeCommand.Execute(null);
        await Scene.Pump(() => s.Files.IsRootWaiting);
        Assert.True(s.Files.IsRootWaiting, s.Files.FileNotice);
        int lists = s.Lists("/zeta");
        await s.Go("/zeta");
        Assert.StartsWith("root 模式还在等终端切换到 root", s.Files.FileNotice);
        s.Is("/proj/in", "/proj/in");
        Assert.True(s.Files.IsEditingPath);
        Assert.Equal(lists, s.Lists("/zeta"));
        s.Files.RootExitCommand.Execute(null);
        await Scene.Pump(() => !s.Files.IsRootMode && s.Files.RootLoading.IsCompleted);
        await s.Go("/zeta");
        s.Is("/zeta", "/zeta");
    }

    /// <summary>The terminal is root by now: what was said about waiting for it is over with the next path.</summary>
    [AvaloniaFact]
    public async Task WhatWasSaidAboutWaitingForRootGoesWithTheNextPath()
    {
        Assert.SkipWhen(!RootRelayTests.HasShell || RootRelayTests.SftpServer() == null, "没有 /bin/sh 或 OpenSSH 的 sftp-server");
        string parent = Directory.CreateTempSubdirectory("forterm-path-").FullName;
        try
        {
            using var shell = new RootRelayTests.ShellTerminal(gnuFind: true);
            using var s = await Scene.OpenAsync(RootRelayTests.RealSftp());
            var w = s.Files;
            (w.RelayTerminalFor, w.RelayParent, w.RelayAccount, w.RelayTools) = ((_, _) => shell, parent, RootRelayTests.Stranger, shell.Tools);
            w.RootModeCommand.Execute(null);
            await Scene.Pump(() => w.IsRootWaiting);
            Assert.True(w.IsRootWaiting, w.FileNotice);
            await s.Go("/usr/share");
            Assert.StartsWith("root 模式还在等终端切换到 root", w.FileNotice);
            w.RootReadyCommand.Execute(null);
            await Scene.Pump(() => w.IsRootOn, 30);
            Assert.True(w.IsRootOn, w.RootText);
            await Scene.Pump(() => w.RootLoading.IsCompleted, 30);
            Assert.StartsWith("root 模式还在等终端切换到 root", w.FileNotice);
            Assert.True(w.IsEditingPath);
            s.Box.Focus();
            s.Press(Key.Enter);
            s.Release(Key.Enter);
            await Scene.Pump(() => !w.IsGoingToPath, 30);
            s.Arrived("/usr/share", "/usr/share");
            w.RootExitCommand.Execute(null);
            await Scene.Pump(() => !w.IsRootMode && w.RootLoading.IsCompleted, 30);
        }
        finally { Directory.Delete(parent, true); }
    }

    /// <summary>Enter takes a candidate, and Esc drops it, while an input method is composing in the field.</summary>
    [AvaloniaFact]
    public async Task AnInputMethodHasEnterAndEscFirst()
    {
        using var s = await Scene.OpenAsync();
        s.Type("/proj");
        var composing = s.Box.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>().First();
        composing.PreeditText = "zhong";
        foreach (var key in new[] { Key.Enter, Key.Escape })
        {
            s.Press(key);
            s.Release(key);
            Assert.False(s.Files.IsGoingToPath);
            Assert.True(s.Files.IsEditingPath);
            Assert.Null(s.Files.SelectedNode);
        }
        composing.PreeditText = null;
        await s.Enter();
        s.Arrived("/proj", "/proj");
    }

    [AvaloniaFact]
    public async Task WithoutFilesThereIsNothingToTypeOrCopy()
    {
        using var fixture = LoopbackFixture.Ssh(new Dictionary<string, string> { ["FIXTURE_DENY_SFTP"] = "1" });
        using var h = new StudioHarness();
        var window = new MainWindow { Width = 1300, Height = 720, DataContext = h.Model };
        window.Show();
        try
        {
            var w = await h.Model.OpenProfileAsync(h.Ssh(fixture.Port) with { DisablePwdFollow = true, DisableListMonitor = true });
            Assert.False(w.HasFiles);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            foreach (string name in new[] { "EditPathButton", "CopyDirectoryPathButton" })
                Assert.False(window.GetVisualDescendants().OfType<Button>().First(b => b.Name == name).IsEffectivelyEnabled);
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "path-bar-disabled.png"));
            w.BeginEditPathCommand.Execute(null);
            Assert.False(w.IsEditingPath);
            await w.GoToPathAsync("/proj");
            Assert.Equal("文件通道不可用", w.FileNotice);
        }
        finally { window.Close(); }
    }
}
