using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Media;
using Forterm.Core;

namespace Forterm.Studio;

internal static class Program
{
    internal static readonly Channel<LaunchPlan> LaunchInbox = Channel.CreateBounded<LaunchPlan>(128);
    static readonly LaunchGate Gate = new();
    static readonly Stopwatch Clock = Stopwatch.StartNew();

    /// <summary>Accepts one launch (initial argv or one forwarded by a later entry).
    /// Identical controller launches within three seconds are acknowledged but not queued.</summary>
    internal static bool Accept(string[] args, bool initial = false)
    {
        var plan = LaunchPlan.Parse(args);
        if (!Gate.Accept(plan, Clock.Elapsed))
        {
            if (plan.Connection != null) plan.Connection.Password = "";
            return true;
        }
        if (initial) plan.NewWindow = false;
        if (LaunchInbox.Writer.TryWrite(plan)) return true;
        if (plan.Connection != null) plan.Connection.Password = "";
        return false;
    }

    internal static (InstanceBroker? Primary, bool Forwarded) StartBroker(string dataDirectory, string[] args, Func<string[], bool> accept) =>
        InstanceBroker.StartAsync(InstanceBroker.ForDataDirectory(dataDirectory), args, accept, CancellationToken.None, acrossSessions: true, queue: true, allowForeground: true).GetAwaiter().GetResult();

    internal const string WakeFailureTitle = "Forterm";
    internal const string WakeFailureMessage = "正在运行的 Forterm 没有响应唤醒请求。\n\n请先关闭或结束现有的 Forterm 进程后再启动。";

    internal static string UnwrapQuotes(string? arg)
    {
        if (string.IsNullOrEmpty(arg)) return "";
        return arg.Length > 1 && arg[0] == '"' && arg[^1] == '"' ? arg[1..^1] : arg;
    }

    internal static (bool RawDiagnose, bool FromLauncherEntry, string? LauncherEntry) ScanRawFlags(IReadOnlyList<string> args)
    {
        bool rawDiagnose = false;
        string? launcherEntry = null;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = UnwrapQuotes(args[i]);
            if (arg.Equals("--diagnose", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--entry=diagnose", StringComparison.OrdinalIgnoreCase))
                rawDiagnose = true;
            else if (arg.Equals("--entry=xshell", StringComparison.OrdinalIgnoreCase))
                launcherEntry = "xshell";
            else if (arg.Equals("--entry=xftp", StringComparison.OrdinalIgnoreCase))
                launcherEntry = "xftp";
        }
        return (rawDiagnose, launcherEntry != null, launcherEntry);
    }

    internal static LaunchPlan ParseInitialPlan(IReadOnlyList<string> args, out bool rawDiagnose, out bool fromLauncherEntry)
    {
        (rawDiagnose, fromLauncherEntry, string? launcherEntry) = ScanRawFlags(args);
        var initial = LaunchPlan.Parse(args);
        if (initial.Connection != null) initial.Connection.Password = "";
        if (launcherEntry != null && initial.Entry == "forterm")
            initial.Entry = launcherEntry;
        if (rawDiagnose)
            initial.Diagnose = true;
        return initial;
    }

    internal static bool ShouldShowWakeFailureBox(
        LaunchPlan initial,
        bool windows,
        bool interactive,
        string? ci,
        string? noErrorBox,
        bool fromLauncher = false,
        bool isDiagnose = false) =>
        windows
        && interactive
        && !fromLauncher
        && !isDiagnose
        && !initial.Diagnose
        && initial.Entry == "forterm"
        && string.IsNullOrEmpty(ci)
        && string.IsNullOrEmpty(noErrorBox);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--runtime-check"])
        {
            using var bitmap = new SkiaSharp.SKBitmap(32, 32);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                Version = StudioPaths.Version,
                Edition = "Studio",
                Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                Skia = bitmap.Width,
                TerminalEnginePatch = PatchId(typeof(XTerm.Terminal).Assembly),
                TerminalControlPatch = PatchId(typeof(Iciclecreek.Terminal.TerminalControl).Assembly),
                VisibleWindowsCreated = 0,
            }));
            return 0;
        }
        var initial = ParseInitialPlan(args, out bool rawDiagnose, out bool fromLauncher);
        bool isDiagnose = initial.Diagnose || rawDiagnose;
        if (isDiagnose)
        {
            initial.Diagnose = true;
            Console.WriteLine(initial.ToString());
            Array.Clear(args);
            return initial.Error.Length == 0 ? 0 : 2;
        }
        try
        {
            (InstanceBroker? Primary, bool Forwarded) result;
            try
            {
                result = StartBroker(StudioPaths.DataDirectory, args, envelope => Accept(envelope));
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException)
            {
                // The running instance did not acknowledge. Report failure to the entry
                // (and so to the controller) instead of opening a second, competing primary.
                Array.Clear(args);
                Console.Error.WriteLine("Forterm: 现有实例没有确认转交，请重新从控制器发起连接。");
                if (OperatingSystem.IsWindows() && ShouldShowWakeFailureBox(
                        initial,
                        windows: true,
                        Environment.UserInteractive,
                        Environment.GetEnvironmentVariable("CI"),
                        Environment.GetEnvironmentVariable("FORTERM_NO_ERROR_BOX"),
                        fromLauncher: fromLauncher,
                        isDiagnose: isDiagnose))
                    ShowWakeFailureBox();
                return 4;
            }
            if (result.Forwarded) return 0;
            using var broker = result.Primary!;
            Accept(args, true);
            Array.Clear(args);
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(Array.Empty<string>());
            return 0;
        }
        finally
        {
            Array.Clear(args);
            Gate.Dispose();
        }
    }

    static string PatchId(Assembly assembly) =>
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(a => a.Key == "FortermPatchId")?.Value ?? "";

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().With(Fonts(OperatingSystem.IsWindows())).LogToTrace();

    /// <summary>Windows: Chinese text that the font in use does not have comes from the font for simplified Chinese. Left
    /// to the system it may be one for traditional Chinese or Japanese, with other forms and punctuation.</summary>
    internal static FontManagerOptions Fonts(bool windows) => new()
    {
        FontFallbacks = !windows ? null : new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimSun" }
            .Select(f => new FontFallback { FontFamily = new FontFamily(f), UnicodeRange = UnicodeRange.Parse("U+2E80-2FDF, U+3000-303F, U+31C0-31EF, U+3400-4DBF, U+4E00-9FFF, U+F900-FAFF, U+FF00-FFEF") }).ToArray(),
    };

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void ShowWakeFailureBox()
    {
        try
        {
            TakeHiddenStart();
            var box = new Thread(() => _ = MessageBoxW(0, WakeFailureMessage, WakeFailureTitle, 0x10 | 0x10000 | 0x40000)) { IsBackground = true };
            box.Start();
            box.Join(TimeSpan.FromSeconds(60));
        }
        catch { }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void TakeHiddenStart()
    {
        var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        GetStartupInfoW(ref info);
        if ((info.Flags & 1) == 0 || info.ShowWindow is not (0 or 2 or 6 or 7 or 11)) return;
        nint window = CreateWindowExW(0x80, "STATIC", "", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
        if (window == 0) return;
        _ = ShowWindow(window, 1);
        _ = DestroyWindow(window);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(nint owner, string text, string caption, uint type);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern void GetStartupInfoW(ref StartupInfo info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShowWindow(nint window, int show);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyWindow(nint window);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }
}
