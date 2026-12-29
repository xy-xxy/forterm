using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
using Renci.SshNet;
using Xunit;

namespace Forterm.Studio.Tests;

/// <summary>"默认打开文件方式": files opened in a program of this computer, and what is saved there going back by itself. The
/// editors are stand-ins (nothing of this computer is started); the files are on a loopback server.</summary>
public sealed class ExternalEditorTests
{
    // On Windows only an .exe is started.
    static readonly ExternalEditor Code = new("vscode", "VS Code", OperatingSystem.IsWindows() ? @"C:\Stand-in\Code.exe" : "/Applications/Stand-in Code.app"),
        Notes = new("system", ExternalEditors.Title("system"), OperatingSystem.IsWindows() ? @"C:\Stand-in\notepad.exe" : "/stand-in/notes");

    static async Task Pump(Func<bool> until, double seconds = 15)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end && !until()) { Dispatcher.UIThread.RunJobs(); await Task.Delay(15); }
        Dispatcher.UIThread.RunJobs();
    }

    sealed class Scene : IDisposable
    {
        readonly StudioPreferences before = Appearance.Current;
        public readonly StudioHarness Harness = new();
        public readonly List<ProcessStartInfo> Started = new();
        public LoopbackFixture Fixture = null!;
        public MainWindow Window = null!;
        public WorkspaceViewModel Files = null!;
        public string? StartFails;

        /// <summary>The session is open; nothing was put on the server.</summary>
        public static async Task<Scene> OpenSessionAsync(IDictionary<string, string> environment, string opener = "vscode", StudioPreferences? preferences = null)
        {
            var s = new Scene();
            try
            {
                Appearance.Apply((preferences ?? new StudioPreferences()) with { CursorBlink = false, FileOpener = opener });
                ExternalEditors.ForgetForTest();
                ExternalEditors.Detect = () => [Code, Notes];
                ExternalEditors.Start = p => { s.Started.Add(p); return Task.FromResult(s.StartFails); };
                await ExternalEditors.LookAsync();
                s.Fixture = LoopbackFixture.Ssh(environment);
                s.Window = new MainWindow { Width = 1300, Height = 720, DataContext = s.Harness.Model };
                s.Window.Show();
                var w = s.Files = await s.Harness.Model.OpenProfileAsync(s.Harness.Ssh(s.Fixture.Port, "回环主机") with { DisablePwdFollow = true, DisableListMonitor = true });
                await Pump(() => w.HasFiles && w.FileRoots.Count > 0 && w.ActiveTerminal is { HasConnection: true });
                Assert.True(w.HasFiles, w.FileMessage);
                return s;
            }
            catch { s.Dispose(); throw; }
        }

        /// <summary>/proj (open) with a.conf and in (open) with b.conf, "k=v\n" in both; /top.txt.</summary>
        public static async Task<Scene> OpenAsync(string opener = "vscode", IDictionary<string, string>? environment = null, StudioPreferences? preferences = null)
        {
            var s = await OpenSessionAsync(environment ?? new Dictionary<string, string> { ["FIXTURE_POSIX"] = "1", ["FIXTURE_LSTAT_LIST"] = "1" }, opener, preferences);
            try
            {
                foreach (string d in new[] { "/proj", "/proj/in" }) s.Client.CreateDirectory(d);
                foreach (string f in new[] { "/proj/a.conf", "/proj/in/b.conf", "/top.txt" }) s.Client.WriteAllText(f, "k=v\n");
                await s.Files.ReloadDirectoryAsync("/");
                foreach (string d in new[] { "/proj", "/proj/in" }) { s.Row(d).IsExpanded = true; await s.Row(d).EnsureLoadedAsync(); }
                s.Settle();
                return s;
            }
            catch { s.Dispose(); throw; }
        }

        public SftpClient Client => ((SftpLease)Files.Actions!.Source).Client;
        static IEnumerable<FileNodeViewModel> All(IEnumerable<FileNodeViewModel> level) => level.SelectMany(n => new[] { n }.Concat(All(n.Children)));
        public FileNodeViewModel Row(string path) => All(Files.FileRoots).First(n => n.Path == path);
        public TreeView Tree => Window.GetVisualDescendants().OfType<TreeView>().First(t => t.Name == "FileTree");
        public TreeViewItem Item(string path) => Tree.GetVisualDescendants().OfType<TreeViewItem>().First(i => (i.DataContext as FileNodeViewModel)?.Path == path);
        public Point OnRow(string path)
        {
            var band = Item(path).GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_LayoutRoot");
            return band.TranslatePoint(new Point(80, 12), Window)!.Value;
        }
        public void Settle() { for (int i = 0; i < 4; i++) { Window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); } Window.CaptureRenderedFrame(); }
        public void Click(Point at, MouseButton button = MouseButton.Left) { Window.MouseMove(at); Window.MouseDown(at, button); Window.MouseUp(at, button); Dispatcher.UIThread.RunJobs(); }
        public void Press(Key key) { Window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null); Dispatcher.UIThread.RunJobs(); }
        public void Release(Key key) { Window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null); Dispatcher.UIThread.RunJobs(); }

        /// <summary>Opens it as the menu does, and waits until the editor was started with it.</summary>
        public async Task<ExternalEdit> EditAsync(string path, string opener = "vscode")
        {
            int before = Started.Count;
            Files.SelectedNode = Row(path);
            Files.OpenWithCommand.Execute(opener);
            await Pump(() => Started.Count > before);
            Assert.True(Started.Count == before + 1, Files.FileNotice);
            var edit = Files.ExternalEdits.Single(e => e.RemotePath == path && e.LocalPath == Started[^1].ArgumentList[^1]);
            await Pump(() => Files.FileNotice.StartsWith("已用", StringComparison.Ordinal));
            return edit;
        }
        public string Remote(string path) => Encoding.UTF8.GetString(Client.ReadAllBytes(path));
        public int Sent => Files.Transfers!.Visible.Count(t => t.Name.Contains("外部编辑回传"));
        public async Task Arrives(string path, string content)
        {
            string hash = Sha(Encoding.UTF8.GetBytes(content));
            await Pump(() => Files.ExternalEdits.Any(e => e.RemotePath == path && e.SyncedHash == hash && !e.MayBeUnsent));
            Assert.True(Remote(path) == content, $"{path}: “{Remote(path)}” instead of “{content}”. {Files.FileNotice}");
        }
        public string[] Errors => Harness.Interaction.Toasts.Where(t => t.Kind == ToastKind.Error).Select(t => t.Text).ToArray();
        public string Edits => Path.Combine(LocalStamp.FullPath(Harness.Data), ExternalEditStore.Folder);

        public void Dispose()
        {
            // The window, the harness, the fixture: each whatever became of the one before. What all tests share is put back in any case.
            try { using (Fixture) using (Harness) Window?.Close(); }
            finally { ExternalEditors.ForgetForTest(); Appearance.Apply(before); }
        }
    }

    static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    /// <summary>As IDEA ("safe write") and others save: the new version beside the file, then moved over it.</summary>
    static void SaveByMove(string file, string content, string beside = "___jb_tmp___")
    {
        File.WriteAllText(file + beside, content);
        File.Move(file + beside, file, overwrite: true);
    }

    // ---------- settings, backup ----------

    [AvaloniaFact]
    public async Task TheSettingsChooseWhatOpensAFile()
    {
        var before = Appearance.Current;
        using var h = new StudioHarness();
        SettingsWindow? window = null;
        try
        {
            Appearance.Apply(new StudioPreferences());
            ExternalEditors.ForgetForTest();
            ExternalEditors.Detect = () => [Code, Notes];
            var settings = new SettingsViewModel(h.Data, interaction: h.Interaction) { Section = "editor" };
            window = new SettingsWindow { DataContext = settings };
            window.Show();
            await Pump(() => settings.Openers.Length == 4);
            Assert.Equal(["内置编辑器", "VS Code", Notes.Title, "自定义程序"], settings.Openers);
            Assert.Equal("内置编辑器", settings.Opener);
            Assert.False(settings.HasOpenerText);

            var box = window.GetVisualDescendants().OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == "默认打开文件方式");
            Assert.True(box.IsEffectivelyVisible);
            box.SelectedItem = "VS Code";
            await Pump(() => settings.HasOpenerText);
            Assert.Equal(("vscode", "vscode"), (Appearance.Current.FileOpener, Appearance.Load(h.Data).FileOpener));
            Assert.Equal((true, false), (settings.OpenerText.Contains(Code.Program), settings.OpenerIsBad));

            // Its own program: chosen in the system's panel, kept, and the choice goes with it.
            string program = Path.Combine(h.Data, OperatingSystem.IsWindows() ? "my editor.exe" : "my editor");
            File.WriteAllText(program, "");
            h.Interaction.Program = program;
            settings.ChooseEditorCommand.Execute(null);
            await Pump(() => settings.OpenerText.Contains(program));
            Assert.Equal((ExternalEditors.Custom, program, "自定义程序"), (Appearance.Current.FileOpener, Appearance.Load(h.Data).CustomEditorPath, settings.Opener));
            Assert.False(settings.OpenerIsBad);
            Assert.Equal("自定义程序", box.SelectedItem);
            // Cancelled, or not a path at all: nothing changes.
            h.Interaction.Program = null;
            settings.ChooseEditorCommand.Execute(null);
            h.Interaction.Program = "relative/editor.exe";
            settings.ChooseEditorCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(program, Appearance.Current.CustomEditorPath);
            Assert.True(settings.OpenerIsBad);
            Assert.Contains("路径不完整", settings.OpenerText);
            // Gone since: said so, not changed.
            File.Delete(program);
            settings.Opener = "内置编辑器";
            Assert.False(settings.OpenerIsBad);
            settings.Opener = "自定义程序";
            await Pump(() => settings.OpenerIsBad);
            Assert.Contains("找不到自定义程序", settings.OpenerText);

            // An editor that was chosen and is not here (any more) stays in the list, and says so.
            Appearance.Apply(Appearance.Current with { FileOpener = "sublime" });
            await Pump(() => settings.Opener == "Sublime Text（未安装）");
            Assert.Equal("Sublime Text（未安装）", settings.Opener);
            await Pump(() => settings.OpenerIsBad);
            Assert.Contains("本机没有找到 Sublime Text", settings.OpenerText);
            Assert.Equal("sublime", Appearance.Current.FileOpener);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "external-editor-settings.png"));

            foreach (string words in new[] { "打开方式", "外部编辑器", "vscode", "idea", "notepad++", "记事本", "sublime", "cursor", "自动回传", "自定义" })
            {
                settings.SearchText = words;
                Assert.True(settings.Shown["edopen"], words);
            }
        }
        finally { window?.Close(); ExternalEditors.ForgetForTest(); Appearance.Apply(before); }
    }

    [AvaloniaFact]
    public void ProgramsThatAreNotUsedAreRefused()
    {
        foreach (string batch in new[] { @"C:\Tools\code.cmd", @"C:\Tools\RUN.BAT", @"C:\Tools\code.cmd ", @"C:\Tools\code.cmd.", @"C:/Tools/a.bat" })
            Assert.Contains(".exe 主程序", ExternalEditors.CustomProblem(batch, windows: true));
        Assert.Contains("批处理", ExternalEditors.CustomProblem(@"C:\Tools\code.cmd", windows: true));
        foreach (string other in new[] { @"C:\Tools\editor", @"C:\Tools\editor.lnk", @"C:\Tools\editor.ps1", @"C:\exe\readme.txt" })
            Assert.Contains(".exe", ExternalEditors.CustomProblem(other, windows: true));
        Assert.Null(ExternalEditors.CustomProblem(@"C:\Program Files\Editor\Editor.EXE", windows: true));
        Assert.Null(ExternalEditors.CustomProblem("/usr/local/bin/subl", windows: false));
        Assert.Contains("还没有选择", ExternalEditors.CustomProblem("", windows: false));

        string good = OperatingSystem.IsWindows() ? @"C:\Program Files\Editor\editor.exe" : "/Applications/我的 Editor.app";
        StudioPreferences Valid(string opener, string path) => new StudioPreferences { FileOpener = opener, CustomEditorPath = path }.Validated();
        Assert.Equal((ExternalEditors.Custom, good), (Valid("custom", good).FileOpener, Valid("custom", good).CustomEditorPath));
        foreach (string bad in new[] { "editor", "./editor", good + "\n", good + "\0x", good + new string('a', 1024) }) Assert.Equal("", Valid("custom", bad).CustomEditorPath);
        foreach (string id in new[] { "builtin", "vscode", "idea", "notepad++", "sublime", "cursor", "system", "custom" }) Assert.Equal(id, Valid(id, "").FileOpener);
        foreach (string? id in new[] { "", "VSCODE", "/bin/sh", null }) Assert.Equal("builtin", Valid(id!, "").FileOpener);
    }

    [AvaloniaFact]
    public void ABackupOfSomebodyElseDoesNotChooseAProgram()
    {
        var before = Appearance.Current;
        using var h = new StudioHarness();
        string theirs = OperatingSystem.IsWindows() ? @"C:\theirs\editor.exe" : "/theirs/editor", mine = OperatingSystem.IsWindows() ? @"C:\mine\editor.exe" : "/mine/editor", file = Path.Combine(h.Data, "backup.json");
        try
        {
            StudioBackup.Write(file, StudioBackup.Create(new StudioPreferences { FileOpener = "custom", CustomEditorPath = theirs, EditorTab = 8 }, new QuickCommandStore(null), h.Store, DateTimeOffset.Now));
            void Restore(bool trusted) => StudioBackup.Read(file).Restore(new RestoreChoice(Settings: true, QuickCommands: false, Connections: false, Trusted: trusted), new QuickCommandStore(null), h.Store, h.Data, DateTime.Now);
            Appearance.Apply(new StudioPreferences { FileOpener = "system", CustomEditorPath = mine });
            var plan = StudioBackup.Read(file).Preview(new RestoreChoice(Settings: true, QuickCommands: false, Connections: false, Trusted: false), new QuickCommandStore(null), h.Store);
            Assert.Equal(1, plan.Stripped);
            Restore(trusted: false);
            Assert.Equal(("system", mine, 8), (Appearance.Current.FileOpener, Appearance.Current.CustomEditorPath, Appearance.Current.EditorTab));
            Assert.Equal(("system", mine), (Appearance.Load(h.Data).FileOpener, Appearance.Load(h.Data).CustomEditorPath));
            Restore(trusted: true);
            Assert.Equal(("custom", theirs), (Appearance.Current.FileOpener, Appearance.Current.CustomEditorPath));
        }
        finally { Appearance.Apply(before); }
    }

    // ---------- which editors there are, and how one is started ----------

    [AvaloniaFact]
    public void EditorsAreFoundWhereTheyAreInstalled()
    {
        // Windows, played by lists: PATH leads to VS Code's "bin", where there is only code.cmd.
        var environment = new Dictionary<string, string>
        {
            ["LOCALAPPDATA"] = @"C:\Users\me\AppData\Local", ["ProgramFiles"] = @"C:\Program Files", ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["SystemRoot"] = @"C:\Windows",
            ["PATH"] = @"C:\Windows\system32;""D:\Portable\Microsoft VS Code\bin"";\\server\share\tools;relative;D:\Sublime\",
        };
        var asked = new List<string>();
        IReadOnlyList<ExternalEditor> Windows(Dictionary<string, string[]>? folders = null, params string[] files) =>
            ExternalEditors.FindOnWindows(n => environment.GetValueOrDefault(n), f => { asked.Add(f); return files.Contains(f); }, d => folders?.GetValueOrDefault(d) ?? []);
        string? Program(IReadOnlyList<ExternalEditor> found, string id) => found.FirstOrDefault(f => f.Id == id)?.Program;

        Assert.Empty(Windows());
        Assert.DoesNotContain(asked, f => f.StartsWith(@"\\", StringComparison.Ordinal) || f.StartsWith("relative", StringComparison.Ordinal) || !f.EndsWith(".exe", StringComparison.Ordinal));
        var found = Windows(new()
        {
            [@"C:\Program Files\JetBrains"] = ["PyCharm 2025.3", "IntelliJ IDEA 2024.3.1", "IntelliJ IDEA 2025.2", "IntelliJ IDEA Community Edition 2023.1"],
        }, @"D:\Portable\Microsoft VS Code\Code.exe", @"D:\Portable\Microsoft VS Code\bin\code.cmd", @"C:\Program Files\JetBrains\IntelliJ IDEA 2024.3.1\bin\idea64.exe", @"C:\Program Files\JetBrains\IntelliJ IDEA 2025.2\bin\idea64.exe",
            @"C:\Program Files (x86)\Notepad++\notepad++.exe", @"D:\Sublime\sublime_text.exe", @"C:\Users\me\AppData\Local\Programs\cursor\Cursor.exe", @"C:\Windows\System32\notepad.exe");
        Assert.Equal(["vscode", "idea", "notepad++", "sublime", "cursor", "system"], found.Select(f => f.Id));
        Assert.Equal(@"D:\Portable\Microsoft VS Code\Code.exe", Program(found, "vscode"));
        Assert.Equal(@"C:\Program Files\JetBrains\IntelliJ IDEA 2025.2\bin\idea64.exe", Program(found, "idea"));
        Assert.Equal(@"C:\Program Files (x86)\Notepad++\notepad++.exe", Program(found, "notepad++"));
        // The user's own installation first; JetBrains Toolbox.
        Assert.Equal(@"C:\Users\me\AppData\Local\Programs\Microsoft VS Code\Code.exe", Program(Windows(null, @"C:\Users\me\AppData\Local\Programs\Microsoft VS Code\Code.exe", @"C:\Program Files\Microsoft VS Code\Code.exe"), "vscode"));
        const string apps = @"C:\Users\me\AppData\Local\JetBrains\Toolbox\apps";
        Assert.Equal(apps + @"\IDEA-U\ch-0\252.1\bin\idea64.exe", Program(Windows(new() { [apps] = ["PyCharm-P", "IDEA-U"], [apps + @"\IDEA-U"] = ["ch-0"], [apps + @"\IDEA-U\ch-0"] = ["243.9", "252.1"] },
            apps + @"\IDEA-U\ch-0\243.9\bin\idea64.exe", apps + @"\IDEA-U\ch-0\252.1\bin\idea64.exe"), "idea"));

        string[] there = ["/Applications/IntelliJ IDEA CE.app", "/Users/me/Applications/IntelliJ IDEA Ultimate.app", "/Applications/Visual Studio Code.app", "/Users/me/Applications/Cursor.app", "/System/Applications/TextEdit.app"];
        var mac = ExternalEditors.FindOnMac("/Users/me", there.Contains);
        Assert.Equal(["vscode", "idea", "cursor", "system"], mac.Select(f => f.Id));
        Assert.Equal("/Users/me/Applications/IntelliJ IDEA Ultimate.app", Program(mac, "idea"));
    }

    [AvaloniaFact]
    public async Task ANameIsOnlyEverAnArgument()
    {
        string[] names = ["a b.txt", "$(touch x);`id`&&'\"|.sh", "-rf", "%PATH%^&.log", "名字 (1).conf"];
        foreach (string name in names)
        {
            string file = Path.Combine(Path.GetTempPath(), name);
            var app = ExternalEditors.Plan("/Applications/My Editor.app", file);
            Assert.Equal(("/usr/bin/open", false, ""), (app.FileName, app.UseShellExecute, app.Arguments));
            Assert.Equal(["-a", "/Applications/My Editor.app", file], app.ArgumentList);
            foreach (string program in new[] { @"C:\Program Files\Notepad++\notepad++.exe", "/usr/local/bin/subl" })
            {
                var plain = ExternalEditors.Plan(program, file);
                Assert.Equal((program, false, ""), (plain.FileName, plain.UseShellExecute, plain.Arguments));
                Assert.Equal([file], plain.ArgumentList);
            }
        }
        Assert.Contains("路径不完整", await ExternalEditors.OpenAsync(Code, "-rf"));
        if (OperatingSystem.IsWindows() || !RootRelayTests.HasShell) return;
        // Really started: a script of this test that writes down what it was given.
        string dir = Paths.TempDirectory();
        try
        {
            string program = Path.Combine(dir, "my editor"), said = Path.Combine(dir, "said");
            File.WriteAllText(program, "#!/bin/sh\nprintf '%s|' \"$#\" \"$1\" > \"$0.part\" && mv \"$0.part\" '" + said + "'\n");
            File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string odd = Path.Combine(dir, names[1].Replace("/", ""));
            Assert.Null(await ExternalEditors.OpenAsync(new("custom", "x", program), odd));
            await Pump(() => File.Exists(said), 5);
            Assert.Equal("1|" + odd + "|", File.ReadAllText(said));
            Assert.NotNull(await ExternalEditors.OpenAsync(new("custom", "x", Path.Combine(dir, "nothing")), odd));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------- the tree: double click, Enter, the menu ----------

    [AvaloniaFact]
    public async Task ADoubleClickAndEnterOpenAsChosen()
    {
        using var s = await Scene.OpenAsync();
        s.Click(s.OnRow("/proj/a.conf"));
        s.Click(s.OnRow("/proj/a.conf"));
        await Pump(() => s.Started.Count == 1);
        Assert.Equal(("a.conf", "k=v\n"), (Path.GetFileName(s.Started.Single().ArgumentList[^1]), File.ReadAllText(s.Started[0].ArgumentList[^1])));
        // An application of macOS is an argument of open(1), an .exe is started itself.
        if (ExternalEditors.IsBundle(Code.Program)) Assert.Contains(Code.Program, s.Started[0].ArgumentList);
        else Assert.Equal(Code.Program, s.Started[0].FileName);
        Assert.Empty(s.Files.Editors);
        await Pump(() => s.Files.FileNotice.StartsWith("已用 VS Code 打开", StringComparison.Ordinal));
        Assert.StartsWith("已用 VS Code 打开“a.conf”", s.Files.FileNotice);

        // A file two folders down: Enter opens it, and its folder stays open. Held down, it is one Enter.
        s.Settle();
        s.Click(s.OnRow("/proj/in/b.conf"));
        s.Settle();
        Assert.Equal("/proj/in/b.conf", s.Files.SelectedNode?.Path);
        for (int i = 0; i < 5; i++) s.Press(Key.Enter);
        await Pump(() => s.Started.Count == 2);
        for (int i = 0; i < 5; i++) s.Press(Key.Enter);
        await Pump(() => s.Started.Count > 2, 0.5);
        s.Release(Key.Enter);
        Assert.Equal(2, s.Started.Count);
        Assert.Equal("b.conf", Path.GetFileName(s.Started[1].ArgumentList[^1]));
        Assert.Equal((true, true, "/proj/in/b.conf"), (s.Row("/proj").IsExpanded, s.Row("/proj/in").IsExpanded, s.Files.SelectedNode?.Path));
        // The next one opens it once more: the same copy, and nothing goes over the line to the server.
        await Pump(() => s.Files.FileNotice.StartsWith("已用", StringComparison.Ordinal));
        s.Press(Key.Enter); s.Release(Key.Enter);
        await Pump(() => s.Started.Count == 3);
        Assert.Equal(s.Started[1].ArgumentList, s.Started[2].ArgumentList);
        Assert.Equal((2, 0), (s.Files.ExternalEdits.Count, s.Sent));

        // Enter on a folder is still the tree's.
        s.Click(s.OnRow("/proj/in"));
        s.Settle();
        s.Press(Key.Enter); s.Release(Key.Enter);
        Assert.False(s.Row("/proj/in").IsExpanded);
        s.Press(Key.Enter); s.Release(Key.Enter);
        Assert.True(s.Row("/proj/in").IsExpanded);

        // The built-in editor is the default: both ways, in the folder too.
        Appearance.Apply(Appearance.Current with { FileOpener = "builtin" });
        s.Client.WriteAllText("/proj/in/c.conf", "c\n");
        await s.Files.ReloadDirectoryAsync("/proj/in");
        s.Settle();
        s.Click(s.OnRow("/proj/in/c.conf"));
        s.Settle();
        s.Press(Key.Enter); s.Release(Key.Enter);
        await Pump(() => s.Files.Editors.Any());
        Assert.Equal("/proj/in/c.conf", Assert.Single(s.Files.Editors).Path);
        Assert.True(s.Row("/proj/in").IsExpanded);
        Assert.Equal(3, s.Started.Count);
    }

    [AvaloniaFact]
    public async Task AnEditorThatIsNotThereIsSaid()
    {
        using var s = await Scene.OpenAsync("idea");
        s.Click(s.OnRow("/top.txt"));
        s.Click(s.OnRow("/top.txt"));
        await Pump(() => s.Files.FileNotice.Contains("没有找到"));
        Assert.Contains("本机没有找到 IntelliJ IDEA", s.Files.FileNotice);
        Assert.Contains("系统配置 → 编辑器", s.Files.FileNotice);
        Assert.Equal("idea", Appearance.Current.FileOpener);
        Assert.Empty(s.Started);
        Assert.Empty(s.Files.ExternalEdits);
        Assert.Empty(s.Files.Transfers!.Visible);
        // Found, but the system does not start it: said, and nothing is left behind.
        s.StartFails = "拒绝访问（错误 5）";
        s.Files.SelectedNode = s.Row("/top.txt");
        s.Files.OpenWithCommand.Execute("vscode");
        await Pump(() => s.Files.FileNotice.Contains("拒绝访问"));
        Assert.Contains("没有打开“top.txt”：拒绝访问（错误 5）", s.Files.FileNotice);
        Assert.Empty(s.Files.ExternalEdits);
        Assert.Empty(Directory.EnumerateFiles(s.Edits, "*", SearchOption.AllDirectories));
    }

    [AvaloniaFact]
    public async Task TheMenuShowsTheWaysToOpen()
    {
        string program = OperatingSystem.IsWindows() ? @"C:\tools\my_editor.exe" : "/tools/my_editor";
        using var s = await Scene.OpenAsync(preferences: new StudioPreferences { CustomEditorPath = program });
        MenuItem Entry() => s.Tree.ContextMenu!.GetVisualDescendants().OfType<MenuItem>().Single(m => m.Name == "OpenWith");
        // What the open submenu draws, not what its Items hold.
        async Task<IReadOnlyList<MenuItem>> ShownAsync()
        {
            s.Settle();
            s.Click(s.OnRow("/proj/a.conf"), MouseButton.Right);
            s.Settle();
            Assert.True(s.Tree.ContextMenu!.IsOpen);
            var entry = Entry();
            Assert.True(entry.IsEffectivelyVisible);
            entry.IsSubMenuOpen = true;
            s.Settle();
            await Pump(() => false, 0.1);
            var popup = entry.GetVisualDescendants().OfType<Popup>().First();
            Assert.True(popup.IsOpen);
            var drawn = ((Visual)popup.Child!).GetVisualDescendants().OfType<MenuItem>().ToList();
            Assert.All(drawn, d => Assert.True(d.Bounds is { Width: > 60, Height: > 15 } && d.IsEffectivelyVisible, $"{Menus.Text(d)}: {d.Bounds}"));
            Assert.All(drawn, d => Assert.Equal(Menus.Text(d), AutomationProperties.GetName(d)));
            return drawn;
        }

        var shown = await ShownAsync();
        Assert.Equal(["内置编辑器", "VS Code（默认）", Notes.Title, "my_editor"], shown.Select(Menus.Text));
        Assert.All(shown, m => Assert.True(m.IsEffectivelyEnabled));
        s.Window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "external-editor-menu.png"));
        shown[2].Command!.Execute(null);
        s.Tree.ContextMenu!.Close();
        await Pump(() => s.Started.Count == 1);
        Assert.Equal((Notes.Program, "a.conf"), (s.Started[0].FileName, Path.GetFileName(s.Started[0].ArgumentList.Single())));

        // Another default, one that is gone, and one that came: as it is when the menu opens.
        ExternalEditors.Detect = () => [Notes, new("cursor", "Cursor", OperatingSystem.IsWindows() ? @"C:\Stand-in\Cursor.exe" : "/stand-in/cursor")];
        s.Tree.ContextMenu.Open(s.Tree);
        await Pump(() => ExternalEditors.Found.Any(f => f.Id == "cursor"));
        s.Tree.ContextMenu.Close();
        shown = await ShownAsync();
        Assert.Equal(["内置编辑器", "VS Code（未安装）（默认）", "Cursor", Notes.Title, "my_editor"], shown.Select(Menus.Text));
        Assert.False(shown[1].IsEffectivelyEnabled);
        s.Tree.ContextMenu.Close();
        Appearance.Apply(Appearance.Current with { FileOpener = "builtin" });
        shown = await ShownAsync();
        Assert.Equal(["内置编辑器（默认）", "Cursor", Notes.Title, "my_editor"], shown.Select(Menus.Text));
        shown[0].Command!.Execute(null);
        s.Tree.ContextMenu.Close();
        await Pump(() => s.Files.Editors.Any());
        Assert.Equal("/proj/a.conf", Assert.Single(s.Files.Editors).Path);

        // On a folder there is nothing to choose.
        s.Settle();
        s.Click(s.OnRow("/proj/in"), MouseButton.Right);
        s.Settle();
        Assert.DoesNotContain(s.Tree.ContextMenu.GetVisualDescendants().OfType<MenuItem>(), m => m.Name == "OpenWith" && m.IsEffectivelyVisible);
    }

    // ---------- what is saved goes back ----------

    [AvaloniaFact]
    public async Task EverySaveGoesBackInWhicheverWayItIsWritten()
    {
        using var s = await Scene.OpenAsync();
        s.Client.ChangePermissions("/proj/a.conf", 640);
        await s.Files.ReloadDirectoryAsync("/proj");
        var edit = await s.EditAsync("/proj/a.conf");
        Assert.Equal(("a.conf", "k=v\n"), (Path.GetFileName(edit.LocalPath), File.ReadAllText(edit.LocalPath)));
        Assert.StartsWith(s.Edits, edit.LocalPath);
        Assert.Equal(edit.Slot, Path.GetDirectoryName(edit.LocalPath));
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode folder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Assert.Equal((folder, folder, folder, UnixFileMode.UserRead | UnixFileMode.UserWrite), (File.GetUnixFileMode(s.Edits), File.GetUnixFileMode(Path.GetDirectoryName(edit.Slot)!), File.GetUnixFileMode(edit.Slot), File.GetUnixFileMode(edit.LocalPath)));
        }
        // The other file of that name has a folder of its own.
        Assert.NotEqual(edit.Slot, (await s.EditAsync("/proj/in/b.conf")).Slot);

        // Written in place: each save starts from the one before.
        for (int i = 1; i <= 3; i++)
        {
            File.WriteAllText(edit.LocalPath, $"in place {i}\n");
            await s.Arrives("/proj/a.conf", $"in place {i}\n");
            Assert.Equal(i, s.Sent);
        }
        // Written beside it and moved over it.
        for (int i = 1; i <= 3; i++)
        {
            SaveByMove(edit.LocalPath, $"moved {i}\n", i == 2 ? ".tmp" : "___jb_tmp___");
            await s.Arrives("/proj/a.conf", $"moved {i}\n");
            Assert.Equal(3 + i, s.Sent);
        }
        // The old one put away first, as some editors do.
        File.Move(edit.LocalPath, edit.LocalPath + "~");
        File.WriteAllText(edit.LocalPath, "put away\n");
        await s.Arrives("/proj/a.conf", "put away\n");
        Assert.Equal(7, s.Sent);

        // Not UTF-8, and nothing is done to it.
        byte[] raw = [0xC4, 0xE3, 0xBA, 0xC3, 0x0D, 0x0A, 0x00, 0xFF, 0xFE, 0x0A];
        File.WriteAllBytes(edit.LocalPath, raw);
        await Pump(() => edit.SyncedHash == Sha(raw));
        Assert.Equal(raw, s.Client.ReadAllBytes("/proj/a.conf"));

        // Saved without a change, touched, and what editors put beside it: nothing is sent.
        int sent = s.Sent;
        File.WriteAllBytes(edit.LocalPath, raw);
        File.SetLastWriteTimeUtc(edit.LocalPath, DateTime.UtcNow.AddMinutes(1));
        foreach (string beside in new[] { ".a.conf.swp", "a.conf~", "4913", "a.conf___jb_old___" }) File.WriteAllText(Path.Combine(edit.Slot, beside), "x");
        await Pump(() => false, 1.2);
        Assert.Equal(sent, s.Sent);

        // The server's file has its permissions, nothing is left beside it, and the row shows the new size.
        Assert.Equal((true, true, false), (s.Client.GetAttributes("/proj/a.conf") is { OwnerCanWrite: true, GroupCanRead: true, OthersCanRead: false }, s.Client.ListDirectory("/proj").All(f => !f.Name.StartsWith(".forterm", StringComparison.Ordinal)), s.Files.Transfers!.Visible.Any(t => t.IsFailed)));
        await Pump(() => s.Row("/proj/a.conf").Size == raw.Length);
        Assert.Equal(raw.Length, s.Row("/proj/a.conf").Size);
        Assert.Empty(s.Errors);
        Assert.Contains(s.Harness.Interaction.Toasts, t => t.Kind == ToastKind.Success && t.Text.Contains("“a.conf”的外部修改已回传"));
        Assert.DoesNotContain(s.Harness.Interaction.Toasts, t => t.Text.Contains("已完成上传"));
        Assert.Contains("已回传", s.Files.FileNotice);
        var shown = s.Files.Transfers.Visible.First(t => t.Name == "a.conf · 外部编辑回传");
        Assert.Equal((true, true), (shown.IsUpload, shown.IsDone));
    }

    [AvaloniaFact]
    public async Task ASaveDuringAnUploadIsNotLeftBehind()
    {
        using var s = await Scene.OpenAsync();
        var edit = await s.EditAsync("/proj/a.conf");
        // The server stops in the middle: the first save is under way, and more are made.
        s.Fixture.Command("stall-sftp");
        File.WriteAllText(edit.LocalPath, "first\n");
        await Pump(() => edit.IsSending);
        Assert.True(edit.IsSending);
        Assert.True(s.Files.NeedsCloseConfirmation);
        for (int i = 0; i < 5; i++) { File.WriteAllText(edit.LocalPath, $"later {i}\n"); await Pump(() => false, 0.12); }
        await Pump(() => false, 0.5);
        Assert.Equal(1, s.Sent);
        s.Fixture.Command("resume-sftp");
        await s.Arrives("/proj/a.conf", "later 4\n");
        Assert.Equal(2, s.Sent);
        Assert.Empty(s.Errors);
        Assert.False(await edit.IsUnsentAsync());
    }

    [AvaloniaFact]
    public async Task AFileSomebodyElseChangedIsNotReplaced()
    {
        using var s = await Scene.OpenAsync();
        var edit = await s.EditAsync("/proj/a.conf");
        File.WriteAllText(edit.LocalPath, "mine 1\n");
        await s.Arrives("/proj/a.conf", "mine 1\n");
        // Only its permissions: it is still the version that was saved, and keeps the new ones.
        s.Client.ChangePermissions("/proj/a.conf", 600);
        File.WriteAllText(edit.LocalPath, "mine 2\n");
        await s.Arrives("/proj/a.conf", "mine 2\n");
        Assert.False(s.Client.GetAttributes("/proj/a.conf").GroupCanRead);

        // Another content, of the same length, and the time put back.
        var time = s.Client.GetLastWriteTimeUtc("/proj/a.conf");
        s.Client.WriteAllText("/proj/a.conf", "your 2\n");
        s.Client.SetLastWriteTimeUtc("/proj/a.conf", time);
        File.WriteAllText(edit.LocalPath, "mine 3\n");
        await Pump(() => s.Errors.Length > 0);
        string error = Assert.Single(s.Errors);
        Assert.Contains("没有回传", error);
        Assert.Contains("变化", error);
        Assert.Contains(edit.LocalPath, error);
        Assert.Contains(edit.LocalPath, s.Files.FileNotice);
        Assert.Equal(("your 2\n", "mine 3\n"), (s.Remote("/proj/a.conf"), File.ReadAllText(edit.LocalPath)));
        // Longer now.
        s.Client.WriteAllText("/proj/a.conf", "somebody else's\n");
        File.WriteAllText(edit.LocalPath, "mine 4\n");
        await Pump(() => s.Errors.Length > 1);
        Assert.Contains("版本冲突", s.Errors[1]);
        Assert.Equal(("somebody else's\n", "mine 4\n"), (s.Remote("/proj/a.conf"), File.ReadAllText(edit.LocalPath)));
        Assert.True(await edit.IsUnsentAsync());
        Assert.Contains(s.Files.Transfers!.Visible, t => t.IsFailed && t.StateText.Contains("版本冲突"));

        // Opened again: the user decides. The local one goes on, or the server's is fetched and the other stays.
        s.Harness.Interaction.ConfirmAnswer = false;
        Assert.Same(edit, await s.EditAsync("/proj/a.conf"));
        Assert.Contains(s.Harness.Interaction.Confirms, c => c.Contains("版本冲突") && c.Contains(edit.LocalPath));
        Assert.Equal("mine 4\n", File.ReadAllText(edit.LocalPath));
        s.Harness.Interaction.ConfirmAnswer = true;
        var afresh = await s.EditAsync("/proj/a.conf");
        Assert.NotSame(edit, afresh);
        Assert.Equal(("somebody else's\n", "mine 4\n"), (File.ReadAllText(afresh.LocalPath), File.ReadAllText(edit.LocalPath)));
        File.WriteAllText(edit.LocalPath, "no longer followed\n");
        File.WriteAllText(afresh.LocalPath, "merged\n");
        await s.Arrives("/proj/a.conf", "merged\n");

        // Deleted there: not made again.
        s.Client.DeleteFile("/proj/a.conf");
        File.WriteAllText(afresh.LocalPath, "merged 2\n");
        await Pump(() => s.Errors.Length > 2);
        Assert.Contains("已经没有这个文件", s.Errors[2]);
        Assert.False(s.Client.Exists("/proj/a.conf"));
        Assert.Equal("merged 2\n", File.ReadAllText(afresh.LocalPath));
    }

    [AvaloniaFact]
    public async Task OpenedAgainItIsWhatTheServerHasNow()
    {
        using var s = await Scene.OpenAsync();
        var edit = await s.EditAsync("/proj/a.conf");
        s.Client.WriteAllText("/proj/a.conf", "from the server\n");
        Assert.Same(edit, await s.EditAsync("/proj/a.conf", "system"));
        Assert.Equal("from the server\n", File.ReadAllText(edit.LocalPath));
        Assert.Equal(edit.LocalPath, s.Started[1].ArgumentList.Single());
        await Pump(() => false, 0.8);
        Assert.Equal(0, s.Sent);
        File.WriteAllText(edit.LocalPath, "and back\n");
        await s.Arrives("/proj/a.conf", "and back\n");
        // The editor (or somebody) deleted the copy: there is another.
        File.Delete(edit.LocalPath);
        await s.EditAsync("/proj/a.conf");
        Assert.Equal("and back\n", File.ReadAllText(edit.LocalPath));
        Assert.Equal(1, s.Sent);
    }

    [AvaloniaFact]
    public async Task ALinkPutInItsPlaceIsNotFollowed()
    {
        if (OperatingSystem.IsWindows()) return; // links need a privilege there
        using var s = await Scene.OpenAsync();
        var edit = await s.EditAsync("/proj/a.conf");
        string secret = Path.Combine(s.Harness.Data, "secret");
        File.WriteAllText(secret, "not for the server\n");
        File.CreateSymbolicLink(edit.LocalPath + ".new", secret);
        File.Move(edit.LocalPath + ".new", edit.LocalPath, overwrite: true);
        await Pump(() => s.Errors.Length > 0);
        Assert.Contains("链接", s.Errors[0]);
        Assert.Equal((0, "k=v\n"), (s.Sent, s.Remote("/proj/a.conf")));
    }

    // ---------- beside the built-in editor; where it is not possible ----------

    [AvaloniaFact]
    public async Task TheTwoEditorsDoNotWriteOverEachOther()
    {
        using var s = await Scene.OpenAsync();
        var draft = (await s.Files.OpenEditorAsync(s.Row("/proj/a.conf")))!;
        draft.Document.Text = "draft\n";
        Assert.True(draft.IsDirty);
        s.Files.SelectedNode = s.Row("/proj/a.conf");
        s.Files.OpenWithCommand.Execute("vscode");
        await Pump(() => s.Files.FileNotice.Contains("内置编辑器"));
        Assert.Contains("未保存的修改，请先保存或关闭", s.Files.FileNotice);
        Assert.Empty(s.Started);
        Assert.Empty(s.Files.ExternalEdits);
        draft.SaveCommand.Execute(null);
        await Pump(() => !draft.IsDirty && !draft.IsSaving);
        var edit = await s.EditAsync("/proj/a.conf");
        Assert.Equal("draft\n", File.ReadAllText(edit.LocalPath));
        draft.CloseCommand!.Execute(null);
        await Pump(() => !s.Files.Editors.Any());

        // The other way round: asked while there is something that has not gone back.
        s.Client.WriteAllText("/proj/a.conf", "theirs\n");
        File.WriteAllText(edit.LocalPath, "outside\n");
        await Pump(() => s.Errors.Length > 0);
        s.Harness.Interaction.ConfirmAnswer = false;
        Assert.Null(await s.Files.OpenEditorAsync(s.Row("/proj/a.conf")));
        Assert.Contains(s.Harness.Interaction.Confirms, c => c.StartsWith("外部编辑器里有未回传的修改", StringComparison.Ordinal) && c.Contains(edit.LocalPath));
        s.Harness.Interaction.ConfirmAnswer = true;
        Assert.Equal("theirs\n", (await s.Files.OpenEditorAsync(s.Row("/proj/a.conf")))!.Document.Text);
        // Nothing open anywhere: not asked.
        int asked = s.Harness.Interaction.Confirms.Count;
        await s.Files.OpenEditorAsync(s.Row("/top.txt"));
        Assert.Equal(asked, s.Harness.Interaction.Confirms.Count);
    }

    [AvaloniaFact]
    public async Task WhereNothingCanGoBackSafelyNothingIsOpened()
    {
        // No posix-rename: nothing can be replaced in one step.
        using (var s = await Scene.OpenAsync(environment: new Dictionary<string, string> { ["FIXTURE_LSTAT_LIST"] = "1" }))
        {
            s.Files.SelectedNode = s.Row("/top.txt");
            s.Files.OpenFileCommand.Execute(null);
            await Pump(() => s.Files.FileNotice.Length > 0);
            Assert.Contains("不支持安全的原子替换", s.Files.FileNotice);
            Assert.Empty(s.Started);
        }
        using (var s = await Scene.OpenAsync())
        {
            s.Fixture.Command("symlink top.txt link.txt");
            s.Fixture.Command($"seed-bytes big.bin {WorkspaceViewModel.MostExternal + 1} 1");
            await s.Files.ReloadDirectoryAsync("/");
            s.Files.SelectedNode = s.Row("/link.txt");
            s.Files.OpenFileCommand.Execute(null);
            await Pump(() => s.Files.FileNotice.Contains("不跟随"));
            Assert.Contains("只能用外部编辑器打开普通文件", s.Files.FileNotice);
            s.Files.SelectedNode = s.Row("/big.bin");
            s.Files.OpenFileCommand.Execute(null);
            await Pump(() => s.Files.FileNotice.Contains("32.0 MB"));
            Assert.Contains("请直接下载编辑", s.Files.FileNotice);
            Assert.Empty(s.Started);
            Assert.Empty(s.Files.Transfers!.Visible);
        }
        var before = Appearance.Current;
        using var ftp = LoopbackFixture.Ftp();
        using var h = new StudioHarness();
        try
        {
            Appearance.Apply(new StudioPreferences { FileOpener = "vscode" });
            int started = 0;
            ExternalEditors.Detect = () => [Code];
            ExternalEditors.Start = _ => { started++; return Task.FromResult<string?>(null); };
            var p = new StudioProfile { Name = "FTP", Protocol = "ftp", Host = "127.0.0.1", Port = ftp.Port, User = "synthetic", HasPassword = true };
            await h.Credentials.SavePasswordAsync(p.Id, "synthetic-only", CancellationToken.None);
            h.Store.Upsert(p);
            var w = await h.Model.OpenProfileAsync(p);
            Assert.True(w.HasFiles, w.FileMessage);
            await Pump(() => w.FileRoots.Any(n => n.IsFile));
            w.SelectedNode = w.FileRoots.First(n => n.IsFile);
            w.OpenFileCommand.Execute(null);
            await Pump(() => w.FileNotice.Length > 0);
            Assert.Equal("FTP 不支持安全的自动覆盖回传；请使用内置编辑器（另存为）或下载编辑", w.FileNotice);
            Assert.Equal((0, 0), (started, w.ExternalEdits.Count));
        }
        finally { ExternalEditors.ForgetForTest(); Appearance.Apply(before); }
    }

    // ---------- closing, and what stays ----------

    [AvaloniaFact]
    public async Task ClosingAsksAboutWhatHasNotGoneBackAndTidiesTheRest()
    {
        using var s = await Scene.OpenAsync();
        var clean = await s.EditAsync("/top.txt");
        var kept = await s.EditAsync("/proj/a.conf");
        File.WriteAllText(clean.LocalPath, "sent\n");
        await s.Arrives("/top.txt", "sent\n");
        Assert.False(s.Files.NeedsCloseConfirmation);
        Assert.True(await s.Files.ConfirmCloseAsync());
        Assert.Empty(s.Harness.Interaction.Confirms);

        // Just saved: it counts before anything was noticed.
        File.WriteAllText(clean.LocalPath, "sent at the last moment\n");
        Assert.True(s.Files.NeedsCloseConfirmation);
        await s.Arrives("/top.txt", "sent at the last moment\n");
        // A conflict that was not settled.
        s.Client.WriteAllText("/proj/a.conf", "theirs\n");
        File.WriteAllText(kept.LocalPath, "only here\n");
        await Pump(() => s.Errors.Length > 0);
        Assert.True(s.Files.NeedsCloseConfirmation);
        s.Harness.Interaction.ConfirmAnswer = false;
        Assert.False(await s.Files.ConfirmCloseAsync());
        string question = Assert.Single(s.Harness.Interaction.Confirms);
        Assert.Contains("外部编辑器里的修改还没有回传", question);
        Assert.Contains("/proj/a.conf", question);
        Assert.Contains(kept.LocalPath, question);
        Assert.DoesNotContain("/top.txt", question);

        s.Harness.Interaction.ConfirmAnswer = true;
        s.Files.CloseCommand!.Execute(null);
        await Pump(() => s.Harness.Model.Workspaces.Count == 0);
        Assert.Empty(s.Harness.Model.Workspaces);
        Assert.Equal((false, false), (File.Exists(clean.LocalPath), Directory.Exists(clean.Slot)));
        Assert.Equal("only here\n", File.ReadAllText(kept.LocalPath));
        // Nobody follows it any more.
        File.WriteAllText(kept.LocalPath, "later\n");
        await Pump(() => false, 0.6);
        Assert.Single(s.Errors);
    }

    [AvaloniaFact]
    public async Task ASaveAfterTheConnectionEndedStaysAndIsSaid()
    {
        using var s = await Scene.OpenAsync();
        var edit = await s.EditAsync("/proj/a.conf");
        var clean = await s.EditAsync("/top.txt");
        string session = Path.GetDirectoryName(edit.Slot)!;
        s.Fixture.Dispose();
        await Pump(() => !edit.Source.IsAvailable);
        Assert.False(edit.Source.IsAvailable);
        File.WriteAllText(edit.LocalPath, "after the end\n");
        await Pump(() => s.Errors.Length > 0);
        string error = Assert.Single(s.Errors);
        Assert.Contains("连接已断开，外部保存未能回传；本地修改保留在 " + edit.LocalPath, error);
        Assert.Contains("连接已断开，外部保存未能回传", s.Files.FileNotice);
        Assert.True(s.Files.NeedsCloseConfirmation);
        s.Harness.Model.Close(s.Files);
        Assert.Equal((true, false, true), (File.Exists(edit.LocalPath), File.Exists(clean.LocalPath), Directory.Exists(session)));
        Assert.Equal("after the end\n", File.ReadAllText(edit.LocalPath));
    }

    [AvaloniaFact]
    public async Task WhatEarlierSessionsLeftIsTidied()
    {
        string data = LocalStamp.FullPath(Paths.TempDirectory()), root = ExternalEditStore.RootOf(data);
        try
        {
            var now = DateTime.UtcNow;
            string Slot(string session, string slot, string content, string? synced, double days)
            {
                string folder = Path.Combine(root, session, slot), file = Path.Combine(folder, "x.conf");
                Directory.CreateDirectory(folder);
                File.WriteAllText(file, content);
                if (synced != null) { File.WriteAllText(folder + ".synced", Sha(Encoding.UTF8.GetBytes(synced))); File.SetLastWriteTimeUtc(folder + ".synced", now.AddDays(-days)); }
                File.SetLastWriteTimeUtc(file, now.AddDays(-days));
                Directory.SetLastWriteTimeUtc(folder, now.AddDays(-days));
                return file;
            }
            string old = Slot("0000000000a1", "0000000000b1", "same", "same", 1.5), cut = Slot("0000000000a1", "0000000000b2", "half", null, 1.5), unsent = Slot("0000000000a2", "0000000000b3", "changed", "same", 20),
                forgotten = Slot("0000000000a3", "0000000000b4", "changed", "same", 31), recent = Slot("0000000000a4", "0000000000b5", "same", "same", 0.5), foreign = Slot("my own folder", "0000000000b6", "same", "same", 90);
            string outside = Path.Combine(data, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "x"), "x");
            if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(root, "0000000000a5"), outside);
            using var store = new ExternalEditStore(data);
            // One that is open, however old it looks.
            string open = Path.Combine(store.NewSlot(), "x.conf");
            File.WriteAllText(open, "open");
            foreach (string path in new[] { open, Path.GetDirectoryName(open)!, store.Session }) { if (File.Exists(path)) File.SetLastWriteTimeUtc(path, now.AddDays(-9)); else Directory.SetLastWriteTimeUtc(path, now.AddDays(-9)); }
            await Task.Run(() => ExternalEditStore.Clean(root, now));
            Assert.Equal([false, false, true, false, true, true, true], new[] { old, cut, unsent, forgotten, recent, foreign, open }.Select(File.Exists));
            Assert.Equal((false, false), (Directory.Exists(Path.Combine(root, "0000000000a1")), Directory.Exists(Path.Combine(root, "0000000000a3"))));
            Assert.True(File.Exists(Path.Combine(outside, "x")));
        }
        finally { Directory.Delete(data, true); }
    }

    // ---------- root ----------

    [AvaloniaFact]
    public async Task InRootModeRootFetchesAndPutsBack()
    {
        Assert.SkipWhen(!RootRelayTests.HasShell || RootRelayTests.SftpServer() == null, "没有 /bin/sh 或 OpenSSH 的 sftp-server");
        string parent = RootRelayTests.Temp();
        try
        {
            string dir = Path.Combine(parent, "protected"), conf = Path.Combine(dir, "secret.conf");
            Directory.CreateDirectory(dir);
            byte[] first = [0xC4, 0xE3, 0x0A]; // not UTF-8: the built-in editor would not open it
            File.WriteAllBytes(conf, first);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(conf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            // OpenSSH's own server on the real file system; only this test's temporary directory is touched.
            using var s = await Scene.OpenSessionAsync(RootRelayTests.RealSftp());
            var w = s.Files;
            using var shell = new RootRelayTests.ShellTerminal(gnuFind: true) { User = "0" };
            w.RelayTerminalFor = (_, _) => shell;
            w.RelayParent = parent;
            w.RelayAccount = RootRelayTests.Stranger;
            w.RelayTools = shell.Tools;
            async Task RootOn()
            {
                w.RootModeCommand.Execute(null);
                await Pump(() => w.IsRootWaiting);
                w.RootReadyCommand.Execute(null);
                await Pump(() => w.IsRootOn);
                Assert.True(w.IsRootOn, w.RootText);
                await Pump(() => w.RootLoading.IsCompleted);
            }
            async Task<FileNodeViewModel> Row()
            {
                w.NavigateCommand.Execute(new PathSegment("protected", dir));
                await Pump(() => w.SelectedNode?.Path == dir && w.SelectedNode.Children.Any(c => c.Name == "secret.conf"));
                return w.SelectedNode!.Children.Single(c => c.Name == "secret.conf");
            }
            await RootOn();
            w.SelectedNode = await Row();
            w.OpenFileCommand.Execute(null);
            await Pump(() => s.Started.Count == 1);
            Assert.True(s.Started.Count == 1, w.FileNotice);
            var edit = Assert.Single(w.ExternalEdits);
            Assert.True(edit.IsRoot);
            Assert.Equal(first, File.ReadAllBytes(edit.LocalPath));

            for (int i = 1; i <= 3; i++)
            {
                string text = $"root {i}\n";
                if (i == 2) SaveByMove(edit.LocalPath, text); else File.WriteAllText(edit.LocalPath, text);
                await Pump(() => edit.SyncedHash == RootRelayTests.Sha(text), 30);
                Assert.True(File.ReadAllText(conf) == text, w.FileNotice);
            }
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, RootRelayTests.Mode(conf));
            Assert.Empty(s.Errors);

            // Changed there meanwhile: root does not replace it.
            File.WriteAllText(conf, "theirs\n");
            File.WriteAllText(edit.LocalPath, "root 4\n");
            await Pump(() => s.Errors.Length > 0, 30);
            Assert.Contains("被改过", s.Errors[0]);
            Assert.DoesNotContain("草稿", s.Errors[0]);
            Assert.Equal(("theirs\n", "root 4\n"), (File.ReadAllText(conf), File.ReadAllText(edit.LocalPath)));
            File.WriteAllText(conf, "root 3\n");

            // Root mode was left: nothing is typed, and once it is back another save goes up.
            w.RootExitCommand.Execute(null);
            await Pump(() => !w.IsRootMode);
            await Pump(() => w.RootLoading.IsCompleted);
            int typed = shell.Lines.Count;
            File.WriteAllText(edit.LocalPath, "root 5\n");
            await Pump(() => s.Errors.Length > 1);
            Assert.Contains("重新开启 root 模式后再保存", s.Errors[1]);
            Assert.Equal((typed, "root 3\n", "root 5\n"), (shell.Lines.Count, File.ReadAllText(conf), File.ReadAllText(edit.LocalPath)));
            await RootOn();
            File.WriteAllText(edit.LocalPath, "root 5\n");
            await Pump(() => edit.SyncedHash == RootRelayTests.Sha("root 5\n"), 30);
            Assert.True(File.ReadAllText(conf) == "root 5\n", w.FileNotice);
            // Nothing of it is left in the staging directory (once the listing that follows a save is over; its own two marks stay) or here.
            string[] Staged() => Directory.EnumerateFiles(Path.Combine(parent, RootRelay.Folder), "*", new EnumerationOptions { RecurseSubdirectories = true }).Where(f => Path.GetFileName(f) is not ("boot" or "token")).ToArray();
            await Pump(() => w.FileNotice.Contains("已回传") && Staged().Length == 0);
            Assert.True(Staged().Length == 0, w.FileNotice + "\n" + string.Join("\n", Staged().Select(f => Path.GetRelativePath(parent, f) + ": " + new FileInfo(f).Length)));
            s.Harness.Model.Close(w);
            Assert.False(File.Exists(edit.LocalPath));
        }
        finally { Directory.Delete(parent, true); }
    }
}
