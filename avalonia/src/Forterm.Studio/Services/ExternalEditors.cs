using System.ComponentModel;
using System.Diagnostics;

namespace Forterm.Studio.Services;

/// <summary>An editor of this computer: what it is called and the program (an .exe, an executable file or a macOS .app).</summary>
public sealed record ExternalEditor(string Id, string Title, string Program);

/// <summary>"默认打开文件方式": which editors there are on this computer, and starting one with a file. Never through a shell:
/// the program and the file are separate arguments, so a name from a server is only ever a name.</summary>
public static class ExternalEditors
{
    public const string BuiltIn = "builtin", Custom = "custom";
    public const string BuiltInTitle = "内置编辑器";

    /// <summary>The editors Studio looks for, in the order they are offered.</summary>
    public static readonly (string Id, string Title)[] Known =
    [
        ("vscode", "VS Code"), ("idea", "IntelliJ IDEA"), ("notepad++", "Notepad++"), ("sublime", "Sublime Text"), ("cursor", "Cursor"),
        ("system", OperatingSystem.IsMacOS() ? "文本编辑" : "系统记事本"),
    ];

    /// <summary>A value of <see cref="StudioPreferences.FileOpener"/>.</summary>
    public static bool IsKnown(string? id) => id is BuiltIn or Custom || Known.Any(k => k.Id == id);
    public static string Title(string id) => id == BuiltIn ? BuiltInTitle : id == Custom ? "自定义程序" : Known.First(k => k.Id == id).Title;

    /// <summary>Tests: what is on the computer, and what starts a program (null: started, otherwise why not).</summary>
    internal static Func<IReadOnlyList<ExternalEditor>> Detect { get; set; } = DetectHere;
    internal static Func<ProcessStartInfo, Task<string?>> Start { get; set; } = StartHereAsync;
    internal static void ForgetForTest() { Detect = DetectHere; Start = StartHereAsync; Found = []; looking = null; }

    // ---------- which there are ----------

    /// <summary>What the last look found; empty before the first.</summary>
    public static IReadOnlyList<ExternalEditor> Found { get; private set; } = [];
    static Task? looking;

    /// <summary>Looks again, off the UI thread (a folder of PATH may be slow to answer). Several at once are one. Call it on the
    /// UI thread.</summary>
    public static Task LookAsync()
    {
        return looking ??= Look();
        static async Task Look()
        {
            try
            {
                var detect = Detect;
                var found = await Task.Run(detect);
                if (ReferenceEquals(detect, Detect)) Found = found;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { }
            finally { looking = null; }
        }
    }

    /// <summary>The editor behind a <see cref="StudioPreferences.FileOpener"/>; an exception says why there is none.</summary>
    public static async Task<ExternalEditor> ResolveAsync(string id, string customPath)
    {
        if (id == Custom)
        {
            if (CustomProblem(customPath, OperatingSystem.IsWindows()) is { } why) throw new IOException(why);
            if (!await Task.Run(() => Exists(customPath))) throw new IOException($"找不到自定义程序 {customPath}");
            return new(Custom, CustomTitle(customPath), customPath);
        }
        if (Found.FirstOrDefault(f => f.Id == id) is { } known && await Task.Run(() => Exists(known.Program))) return known;
        await LookAsync();
        return Found.FirstOrDefault(f => f.Id == id) ?? throw new IOException("本机没有找到 " + Title(id));
    }

    /// <summary>Why a chosen program is not used; null when it can be. A batch file is always run by cmd.exe, which reads the
    /// file's name as a command line of its own.</summary>
    public static string? CustomProblem(string path, bool windows)
    {
        if (path.Length == 0) return "还没有选择自定义程序";
        if (!windows) return null;
        string name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..].TrimEnd('.', ' ');
        if (name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            return "不能使用 .bat / .cmd 批处理（文件名会被 cmd.exe 当作命令解释），请选择编辑器的 .exe 主程序";
        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? null : "请选择编辑器的 .exe 主程序";
    }

    /// <summary>"Zed" for /Applications/Zed.app.</summary>
    public static string CustomTitle(string path) => Path.GetFileNameWithoutExtension(path) is { Length: > 0 } name ? name : path;

    /// <summary>An application of macOS is a folder.</summary>
    public static bool IsBundle(string program) => program.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
    public static bool Exists(string program) => File.Exists(program) || IsBundle(program) && Directory.Exists(program);

    static IReadOnlyList<ExternalEditor> DetectHere() => OperatingSystem.IsWindows()
        ? FindOnWindows(Environment.GetEnvironmentVariable, File.Exists, Folders)
        : OperatingSystem.IsMacOS() ? FindOnMac(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory.Exists) : [];

    /// <summary>The names of the folders in a folder; none where there is no such folder.</summary>
    static IEnumerable<string> Folders(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.EnumerateDirectories(folder).Select(d => Path.GetFileName(d)).Take(200).ToArray() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return []; }
    }

    internal static IReadOnlyList<ExternalEditor> FindOnMac(string home, Func<string, bool> exists)
    {
        (string Id, string[] Names)[] applications =
        [
            ("vscode", ["Visual Studio Code.app"]), ("idea", ["IntelliJ IDEA.app", "IntelliJ IDEA Ultimate.app", "IntelliJ IDEA CE.app"]),
            ("sublime", ["Sublime Text.app"]), ("cursor", ["Cursor.app"]),
        ];
        var found = new List<ExternalEditor>();
        foreach (var (id, names) in applications)
            if (names.SelectMany(n => new[] { "/Applications/" + n, home.TrimEnd('/') + "/Applications/" + n }).FirstOrDefault(exists) is { } program) found.Add(new(id, Title(id), program));
        if (exists("/System/Applications/TextEdit.app")) found.Add(new("system", Title("system"), "/System/Applications/TextEdit.app"));
        return found;
    }

    /// <summary>Only .exe files, never the .cmd beside them that PATH usually leads to. <paramref name="folders"/> gives the names
    /// of the folders in a folder.</summary>
    internal static IReadOnlyList<ExternalEditor> FindOnWindows(Func<string, string?> environment, Func<string, bool> exists, Func<string, IEnumerable<string>> folders)
    {
        static string Join(params string[] parts) => string.Join('\\', parts.Select((p, i) => i == 0 ? p.TrimEnd('\\', '/') : p));
        string[] Roots(params string[] names) => names.Select(environment).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string[] programs = Roots("ProgramW6432", "ProgramFiles"), older = Roots("ProgramFiles(x86)"), local = Roots("LOCALAPPDATA");
        // Local drives only: a share that is gone would be waited for.
        string[] path = (environment("PATH") ?? "").Split(';').Select(p => p.Trim().Trim('"')).Where(p => p.Length > 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] is '\\' or '/').Take(200).ToArray();
        // VS Code and Cursor put their "bin" there, with only a .cmd in it; the program is one up.
        IEnumerable<string> OnPath(string file) => path.SelectMany(p => p.TrimEnd('\\', '/') is var folder && folder.EndsWith("\\bin", StringComparison.OrdinalIgnoreCase) ? new[] { Join(folder, file), Join(folder[..^4], file) } : [Join(folder, file)]);
        // "IntelliJ IDEA 2025.2" before "IntelliJ IDEA 2024.3".
        static Version Newest(string name) => Version.TryParse(name.Split(' ')[^1], out var v) ? v : int.TryParse(name.Split(' ')[^1], out int year) ? new(year, 0) : new(0, 0);
        IEnumerable<string> Ideas(string folder) => folders(folder).Where(n => n.StartsWith("IntelliJ IDEA", StringComparison.OrdinalIgnoreCase)).OrderByDescending(Newest).Select(n => Join(folder, n, "bin", "idea64.exe"));
        IEnumerable<string> Toolbox(string apps) => folders(apps).Where(n => n.StartsWith("IDEA", StringComparison.OrdinalIgnoreCase) || n.StartsWith("intellij-idea", StringComparison.OrdinalIgnoreCase)).SelectMany(n =>
            new[] { Join(apps, n, "bin", "idea64.exe") }.Concat(folders(Join(apps, n)).Where(c => c.StartsWith("ch-", StringComparison.OrdinalIgnoreCase))
                .SelectMany(c => folders(Join(apps, n, c)).OrderByDescending(Newest).Select(build => Join(apps, n, c, build, "bin", "idea64.exe")))));

        (string Id, IEnumerable<string> Places)[] editors =
        [
            ("vscode", local.Select(l => Join(l, "Programs", "Microsoft VS Code", "Code.exe")).Concat(programs.Select(p => Join(p, "Microsoft VS Code", "Code.exe"))).Concat(OnPath("Code.exe"))),
            ("idea", programs.SelectMany(p => Ideas(Join(p, "JetBrains"))).Concat(local.SelectMany(l => Ideas(Join(l, "Programs")))).Concat(local.SelectMany(l => Toolbox(Join(l, "JetBrains", "Toolbox", "apps")))).Concat(OnPath("idea64.exe"))),
            ("notepad++", programs.Concat(older).Concat(local).Select(p => Join(p, "Notepad++", "notepad++.exe")).Concat(OnPath("notepad++.exe"))),
            ("sublime", programs.SelectMany(p => new[] { Join(p, "Sublime Text", "sublime_text.exe"), Join(p, "Sublime Text 3", "sublime_text.exe") }).Concat(OnPath("sublime_text.exe"))),
            ("cursor", local.Select(l => Join(l, "Programs", "cursor", "Cursor.exe")).Concat(programs.Select(p => Join(p, "cursor", "Cursor.exe"))).Concat(OnPath("Cursor.exe"))),
            ("system", Roots("SystemRoot", "windir").Select(w => Join(w, "System32", "notepad.exe"))),
        ];
        var found = new List<ExternalEditor>();
        foreach (var (id, places) in editors)
            if (places.FirstOrDefault(exists) is { } program) found.Add(new(id, Title(id), program));
        return found;
    }

    // ---------- starting one ----------

    /// <summary>The program with the file as one argument of its own; an application of macOS through open(1).</summary>
    internal static ProcessStartInfo Plan(string program, string file)
    {
        bool bundle = IsBundle(program);
        // Not in the file's folder: on Windows that could not be removed as long as the editor runs.
        var start = new ProcessStartInfo(bundle ? "/usr/bin/open" : program) { UseShellExecute = false, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        if (bundle) { start.ArgumentList.Add("-a"); start.ArgumentList.Add(program); }
        start.ArgumentList.Add(file);
        return start;
    }

    /// <summary>Null when the system started it, otherwise what it said.</summary>
    public static Task<string?> OpenAsync(ExternalEditor editor, string file)
    {
        if (CustomProblem(editor.Program, OperatingSystem.IsWindows()) is { } why) return Task.FromResult<string?>(why);
        return Path.IsPathFullyQualified(file) ? Start(Plan(editor.Program, file)) : Task.FromResult<string?>("本地文件的路径不完整");
    }

    static Task<string?> StartHereAsync(ProcessStartInfo start) => Task.Run(async () =>
    {
        try
        {
            using var process = Process.Start(start);
            if (process == null) return "系统没有启动它";
            // The editor stays; only open(1) ends at once, and says whether there was such an application.
            if (start.FileName != "/usr/bin/open") return null;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { return "open 20 秒没有结束"; }
            return process.ExitCode == 0 ? null : $"open 没有打开它（退出码 {process.ExitCode}）";
        }
        catch (Win32Exception e) { return $"{new Win32Exception(e.NativeErrorCode).Message}（错误 {e.NativeErrorCode}）"; }
        catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException or IOException) { return "系统没有启动它"; }
    });
}
