using System.Globalization;

namespace Forterm.Studio.Services;

public sealed record OsInfo(string Name, string Version, string Pretty);
public sealed record MountInfo(string Source, string Type, ulong SizeBytes, ulong UsedBytes, ulong AvailableBytes, string Mount);
public sealed record DiskCounters(ulong SectorsRead, ulong SectorsWritten);
/// <summary><see cref="StartRaw"/> is ps's <c>lstart</c> (C locale, single-spaced); signals re-check it so
/// a PID reused since the list was read is never signalled.</summary>
public sealed record ProcessInfo(int Pid, string User, string State, double Cpu, ulong RssBytes, string Started, string Command, string StartRaw = "");

public sealed record HostSystemInfo(
    string Architecture = "",
    string Kernel = "",
    string Hostname = "",
    string CpuModel = "",
    string CpuVendor = "",
    int? Sockets = null,
    int? CoresPerSocket = null,
    int? ThreadsPerCore = null,
    double? CpuMaxMhz = null,
    string Virtualization = "")
{
    public static HostSystemInfo Empty { get; } = new();
}

public sealed record MonitorSample(
    OsInfo? Os, string TimeZone, double? Uptime, double[]? Load,
    IReadOnlyDictionary<string, ulong[]> Cpu,
    IReadOnlyDictionary<string, ulong> MemoryKb,
    IReadOnlyList<MountInfo> Mounts,
    IReadOnlyDictionary<string, DiskCounters> Disks,
    IReadOnlyDictionary<string, string> DeviceMapper,
    IReadOnlyDictionary<string, (ulong Rx, ulong Tx)> Network,
    IReadOnlyList<ProcessInfo>? Processes)
{
    public HostSystemInfo System { get; init; } = HostSystemInfo.Empty;
}

public sealed record MemoryReading(ulong Total, ulong Used, ulong Cache, ulong Free, ulong Available, ulong SwapTotal, ulong SwapUsed);
public sealed record MountReading(MountInfo Info, double? ReadPerSecond, double? WritePerSecond)
{
    /// <summary>As df counts it: blocks reserved for root are neither used nor available, so a file system
    /// that is full for everyone else says 100%.</summary>
    public double UsedPercent => Info.UsedBytes + Info.AvailableBytes == 0 ? 0 : 100d * Info.UsedBytes / (Info.UsedBytes + Info.AvailableBytes);
    /// <summary>Images that are full by nature say nothing about the host.</summary>
    public bool IsImage => Info.Type is "iso9660" or "udf" or "cramfs" or "erofs" or "squashfs";
}

/// <summary>Where the CPU time went between two samples, in percent. User includes nice; system includes
/// interrupts; wait is time spent idle with disk requests outstanding; steal is time the hypervisor gave away.</summary>
public sealed record CpuBreakdown(double User, double System, double Wait, double Steal);
public sealed record InterfaceReading(string Name, double? ReceivePerSecond, double? SendPerSecond);

public sealed record MonitorReading(
    MonitorSample Sample, double? CpuTotal, IReadOnlyList<(string Core, double? Percent)> Cores, MemoryReading? Memory,
    double? ReceivePerSecond, double? SendPerSecond, IReadOnlyList<MountReading> Mounts)
{
    public CpuBreakdown? Breakdown { get; init; }
    /// <summary>All mounted devices together, each counted once.</summary>
    public double? ReadPerSecond { get; init; }
    public double? WritePerSecond { get; init; }
    public IReadOnlyList<InterfaceReading> Interfaces { get; init; } = Array.Empty<InterfaceReading>();
}

/// <summary>Studio's monitor probe: one fixed, read-only shell script on its own exec channel
/// (never the interactive terminal). Rates come from two real samples; the first sample and any
/// counter reset show "unknown" instead of a guessed value.</summary>
public static class MonitorProbe
{
    public const int MaxOutputBytes = 2 * 1024 * 1024;

    public const string Command = "LC_ALL=C; export LC_ALL; " +
        "printf 'FTS1\\nOS\\n'; if [ -s /etc/os-release ]; then head -n 40 /etc/os-release 2>/dev/null; else for r in /etc/kylin-release /etc/system-release /etc/redhat-release; do [ -s \"$r\" ] && { head -n 1 \"$r\" 2>/dev/null; break; }; done; fi; " +
        "printf '\\nSYS\\n'; printf 'ARCH=%s\\nKERNEL=%s\\nHOST=%s\\n' \"$(uname -m 2>/dev/null)\" \"$(uname -r 2>/dev/null)\" \"$(uname -n 2>/dev/null)\"; " +
        "[ -f /.dockerenv ] && printf 'CONTAINER=Docker\\n'; [ -f /run/.containerenv ] && printf 'CONTAINER=Container\\n'; " +
        "lscpu 2>/dev/null | head -n 48; " +
        "printf '\\nCPUINFO\\n'; head -n 48 /proc/cpuinfo 2>/dev/null; " +
        "printf '\\nTZ\\n'; date '+%Z %z' 2>/dev/null; " +
        "printf 'UPTIME\\n'; cat /proc/uptime 2>/dev/null; " +
        "printf 'LOAD\\n'; cat /proc/loadavg 2>/dev/null; " +
        "printf 'CPU\\n'; grep '^cpu' /proc/stat 2>/dev/null | head -n 1025; " +
        "printf 'MEM\\n'; cat /proc/meminfo 2>/dev/null; " +
        // df exits with 1 when a single file system cannot be read, after it has printed the others.
        "printf 'DF\\n'; o=$(df -kPT 2>/dev/null); [ -n \"$o\" ] || o=$(df -kP 2>/dev/null); printf '%s\\n' \"$o\" | head -n 64; " +
        "printf 'DISKSTATS\\n'; head -n 512 /proc/diskstats 2>/dev/null; " +
        "printf 'DM\\n'; for d in /sys/block/dm-*; do [ -r \"$d/dm/name\" ] && printf '%s %s\\n' \"${d##*/}\" \"$(cat \"$d/dm/name\")\"; done 2>/dev/null; " +
        "printf 'NET\\n'; cat /proc/net/dev 2>/dev/null; " +
        "printf 'PS\\n'; ps -eo pid=,user=,stat=,pcpu=,rss=,lstart=,args= --sort=-pcpu 2>/dev/null | head -n 500";

    static readonly HashSet<string> PseudoFilesystems = new(StringComparer.Ordinal)
    { "tmpfs", "devtmpfs", "squashfs", "overlay", "proc", "sysfs", "devpts", "cgroup", "cgroup2", "efivarfs", "autofs", "mqueue", "debugfs", "tracefs", "securityfs", "pstore", "bpf", "fusectl", "configfs", "hugetlbfs", "ramfs", "nsfs", "binfmt_misc" };

    static string[] Words(string s) => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    static bool U(string s, out ulong n) => ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n);
    static double? D(string s, double most = 1e9) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0 && v <= most ? v : null;
    /// <summary>An exbibyte. More is not a size but somebody's idea of one; it would overflow in sums.</summary>
    const ulong MostKilobytes = 1UL << 50;
    static string Clean(string s, int max) { s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim(); return s.Length > max ? s[..max] : s; }

    public static MonitorSample Parse(string output)
    {
        if (output.Length > MaxOutputBytes) throw new IOException("监控输出超出边界");
        var lines = output.Replace("\r", "").Split('\n');
        if (lines.Length == 0 || lines[0] != "FTS1") throw new IOException("监控响应格式不受支持（需要 Linux /proc）");
        string section = "";
        var os = new Dictionary<string, string>(StringComparer.Ordinal);
        string unameArch = "", lscpuArch = "", kernel = "", hostname = "", container = "", hypervisor = "";
        string lscpuModel = "", lscpuBiosModel = "", lscpuVendor = "";
        string procModelName = "", procCpuModel = "", procHardware = "", procFallback = "", procVendor = "";
        int? sockets = null, coresPerSocket = null, threadsPerCore = null, implementer = null, part = null;
        double? cpuMaxMhz = null, cpuCurMhz = null, procMhz = null;
        int sysLines = 0, cpuInfoLines = 0;
        string tz = "";
        double? uptime = null; double[]? load = null;
        var cpu = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
        var mem = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var mounts = new List<MountInfo>();
        var disks = new Dictionary<string, DiskCounters>(StringComparer.Ordinal);
        var dm = new Dictionary<string, string>(StringComparer.Ordinal);
        var net = new Dictionary<string, (ulong, ulong)>(StringComparer.Ordinal);
        List<ProcessInfo>? processes = null;
        bool dfHasType = false, dfSeen = false, dfAgain = false;
        foreach (var raw in lines.Skip(1))
        {
            if (raw is "OS" or "SYS" or "CPUINFO" or "TZ" or "UPTIME" or "LOAD" or "CPU" or "MEM" or "DF" or "DISKSTATS" or "DM" or "NET" or "PS")
            {
                section = raw;
                if (raw == "PS") processes = new();
                continue;
            }
            var w = Words(raw);
            if (w.Length == 0) continue;
            switch (section)
            {
                case "OS":
                    if (raw.AsSpan().TrimStart().StartsWith("#", StringComparison.Ordinal)) break;
                    int eq = raw.IndexOf('=');
                    if (eq > 0 && os.Count < 64) os[raw[..eq].Trim()] = Clean(raw[(eq + 1)..].Trim().Trim('"', '\''), 80);
                    else if (eq < 0 && os.Count == 0 && !raw.StartsWith("==>", StringComparison.Ordinal))
                    {
                        string fallbackLine = Clean(raw.Trim().Trim('"', '\''), 80);
                        if (fallbackLine.Length > 0)
                        {
                            os["PRETTY_NAME"] = fallbackLine;
                            int rel = fallbackLine.IndexOf(" release ", StringComparison.OrdinalIgnoreCase);
                            if (rel > 0) { os["NAME"] = Clean(fallbackLine[..rel], 80); os["VERSION"] = Clean(fallbackLine[(rel + 9)..], 80); }
                            else os["NAME"] = fallbackLine;
                        }
                    }
                    break;
                case "SYS":
                    if (sysLines >= 64) break;
                    sysLines++;
                    if (raw.StartsWith("ARCH=", StringComparison.Ordinal)) { unameArch = Clean(raw[5..], 32); break; }
                    if (raw.StartsWith("KERNEL=", StringComparison.Ordinal)) { kernel = Clean(raw[7..], 80); break; }
                    if (raw.StartsWith("HOST=", StringComparison.Ordinal)) { hostname = Clean(raw[5..], 64); break; }
                    if (raw.StartsWith("CONTAINER=", StringComparison.Ordinal)) { if (container.Length == 0) container = Clean(raw[10..], 32); break; }
                    int sc = raw.IndexOf(':');
                    if (sc <= 0) break;
                    string sk = raw[..sc].Trim(), sv = Clean(raw[(sc + 1)..], 128);
                    if (sv.Length == 0) break;
                    if (sk.Equals("Architecture", StringComparison.OrdinalIgnoreCase)) lscpuArch = Clean(sv, 32);
                    else if (sk.Equals("Vendor ID", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseHexCode(sv, out int vHex)) implementer ??= vHex;
                        if (IsMeaningfulCpuText(sv) && !IsHexCode(sv)) lscpuVendor = Clean(sv, 48);
                    }
                    else if (sk.Equals("Model name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsMeaningfulCpuModel(sv)) lscpuModel = Clean(sv, 96);
                        else if (TryParseHexCode(sv, out int mHex)) part ??= mHex;
                    }
                    else if (sk.Equals("BIOS Model name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (IsMeaningfulCpuModel(sv)) lscpuBiosModel = Clean(sv, 96);
                    }
                    else if (sk.Equals("Socket(s)", StringComparison.OrdinalIgnoreCase)) sockets = BoundedInt(sv, 1, 4096);
                    else if (sk.Equals("Core(s) per socket", StringComparison.OrdinalIgnoreCase)) coresPerSocket = BoundedInt(sv, 1, 4096);
                    else if (sk.Equals("Thread(s) per core", StringComparison.OrdinalIgnoreCase)) threadsPerCore = BoundedInt(sv, 1, 4096);
                    else if (sk.Equals("CPU max MHz", StringComparison.OrdinalIgnoreCase)) cpuMaxMhz = BoundedDouble(sv, 1, 100000);
                    else if (sk.Equals("CPU MHz", StringComparison.OrdinalIgnoreCase)) cpuCurMhz = BoundedDouble(sv, 1, 100000);
                    else if (sk.Equals("Hypervisor vendor", StringComparison.OrdinalIgnoreCase) && IsMeaningfulCpuText(sv)) hypervisor = Clean(sv, 32);
                    break;
                case "CPUINFO":
                    if (cpuInfoLines >= 64) break;
                    cpuInfoLines++;
                    int cc = raw.IndexOf(':');
                    if (cc <= 0) break;
                    string ck = raw[..cc].Trim(), cv = Clean(raw[(cc + 1)..], 128);
                    if (cv.Length == 0) break;
                    if (ck.Equals("model name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (procModelName.Length == 0 && IsMeaningfulCpuModel(cv)) procModelName = Clean(cv, 96);
                    }
                    else if (ck.Equals("cpu model", StringComparison.OrdinalIgnoreCase))
                    {
                        if (procCpuModel.Length == 0 && IsMeaningfulCpuModel(cv)) procCpuModel = Clean(cv, 96);
                    }
                    else if (ck.Equals("Model", StringComparison.OrdinalIgnoreCase) || ck.Equals("Hardware", StringComparison.OrdinalIgnoreCase))
                    {
                        if (procHardware.Length == 0 && IsMeaningfulCpuModel(cv)) procHardware = Clean(cv, 96);
                    }
                    else if (ck == "Processor" || ck.Equals("uarch", StringComparison.OrdinalIgnoreCase) || ck.Equals("cpu", StringComparison.OrdinalIgnoreCase))
                    {
                        if (procFallback.Length == 0 && IsMeaningfulCpuModel(cv)) procFallback = Clean(cv, 96);
                    }
                    else if (ck.Equals("vendor_id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (procVendor.Length == 0 && IsMeaningfulCpuText(cv) && !IsHexCode(cv)) procVendor = Clean(cv, 48);
                    }
                    else if (ck.Equals("cpu MHz", StringComparison.OrdinalIgnoreCase))
                    {
                        procMhz ??= BoundedDouble(cv, 1, 100000);
                    }
                    else if (ck.Equals("CPU implementer", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseHexCode(cv, out int imp)) implementer ??= imp;
                    }
                    else if (ck.Equals("CPU part", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryParseHexCode(cv, out int p)) part ??= p;
                    }
                    break;
                case "TZ":
                    tz = w.Length >= 2 ? $"{Clean(w[0], 10)} GMT{Clean(w[1], 6)}" : Clean(w[0], 16);
                    break;
                case "UPTIME": uptime = D(w[0], 1e10); break;
                case "LOAD": if (w.Length >= 3 && D(w[0], 1e6) is { } a && D(w[1], 1e6) is { } b && D(w[2], 1e6) is { } c) load = [a, b, c]; break;
                case "CPU":
                    if (cpu.Count >= 1025 || w.Length < 5 || !(w[0] == "cpu" || w[0].StartsWith("cpu", StringComparison.Ordinal) && int.TryParse(w[0].AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int core) && core is >= 0 and < 1024)) break;
                    var ticks = new ulong[8]; bool ok = true;
                    for (int i = 0; i < Math.Min(8, w.Length - 1); i++) if (!U(w[i + 1], out ticks[i])) { ok = false; break; }
                    if (ok) cpu[w[0]] = ticks;
                    break;
                case "MEM":
                    if (w.Length >= 2 && w[0].EndsWith(':') && U(w[1], out ulong kb) && kb <= MostKilobytes && mem.Count < 128) mem[w[0][..^1]] = kb;
                    break;
                case "DF":
                    if (w[0] == "Filesystem") { dfAgain = dfSeen; dfSeen = true; if (!dfAgain) dfHasType = w.Length > 1 && w[1] == "Type"; break; }
                    if (dfAgain || mounts.Count >= 32) break; // a second listing says the same with fewer columns
                    int offset = dfHasType ? 1 : 0;
                    if (w.Length < 6 + offset) break;
                    string type = dfHasType ? w[1] : "";
                    if (PseudoFilesystems.Contains(type)) break;
                    if (!U(w[1 + offset], out ulong size) || !U(w[2 + offset], out ulong used) || !U(w[3 + offset], out ulong avail) || size == 0 || size > MostKilobytes || used > MostKilobytes || avail > MostKilobytes) break;
                    string mountPoint = string.Join(' ', w.Skip(5 + offset));
                    if (!mountPoint.StartsWith('/') || mountPoint.StartsWith("/snap/", StringComparison.Ordinal) || mountPoint.StartsWith("/boot/efi", StringComparison.Ordinal) && size < 2UL * 1024 * 1024) break;
                    mounts.Add(new MountInfo(Clean(w[0], 128), Clean(type, 24), size * 1024, used * 1024, avail * 1024, Clean(mountPoint, 256)));
                    break;
                case "DISKSTATS":
                    if (w.Length >= 10 && disks.Count < 512 && U(w[5], out ulong sr) && U(w[9], out ulong sw)) disks[w[2]] = new DiskCounters(sr, sw);
                    break;
                case "DM":
                    if (w.Length >= 2 && dm.Count < 256) dm[w[1]] = w[0];
                    break;
                case "NET":
                    int colon = raw.IndexOf(':');
                    if (colon < 1 || net.Count >= 4096) break;
                    string name = Clean(raw[..colon], 128);
                    var f = Words(raw[(colon + 1)..]);
                    if (name.Length is > 0 and <= 128 && f.Length >= 16 && U(f[0], out ulong rx) && U(f[8], out ulong tx)) net[name] = (rx, tx);
                    break;
                case "PS":
                    if (processes!.Count >= 500 || w.Length < 11) break;
                    if (!int.TryParse(w[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || D(w[3], 1e6) is not { } pcpu || !U(w[4], out ulong rss) || rss > MostKilobytes) break;
                    string started = FormatStart(w[5..10]);
                    // Keep the command line's own spacing: find where the 11th field starts.
                    int index = 0;
                    for (int field = 0; field < 10; field++)
                    {
                        while (index < raw.Length && char.IsWhiteSpace(raw[index])) index++;
                        while (index < raw.Length && !char.IsWhiteSpace(raw[index])) index++;
                    }
                    processes.Add(new ProcessInfo(pid, Clean(w[1], 32), Clean(w[2], 8), pcpu, rss * 1024, started, Clean(raw[index..], 2048), string.Join(' ', w[5..10])));
                    break;
            }
        }
        OsInfo? info = os.Count == 0 ? null : new OsInfo(
            FirstNonEmpty(os.GetValueOrDefault("NAME", ""), os.GetValueOrDefault("ID", ""), "Linux"),
            FirstNonEmpty(os.GetValueOrDefault("VERSION", ""), os.GetValueOrDefault("VERSION_ID", "")),
            os.GetValueOrDefault("PRETTY_NAME", ""));
        string arch = unameArch.Length > 0 ? unameArch : lscpuArch;
        string vendor = lscpuVendor.Length > 0 ? lscpuVendor : procVendor;
        implementer ??= VendorImplementer(vendor);
        string midrModel = MapArmMidr(implementer, part);
        string cpuModel = FirstNonEmpty(lscpuModel, lscpuBiosModel, procModelName, procCpuModel, procHardware, midrModel, procFallback);
        string virt = hypervisor.Length > 0 ? hypervisor : container;
        double? maxMhz = cpuMaxMhz ?? cpuCurMhz ?? procMhz;
        var system = (arch.Length == 0 && kernel.Length == 0 && hostname.Length == 0 && cpuModel.Length == 0 && vendor.Length == 0
            && sockets == null && coresPerSocket == null && threadsPerCore == null && maxMhz == null && virt.Length == 0)
            ? HostSystemInfo.Empty
            : new HostSystemInfo(arch, kernel, hostname, cpuModel, vendor, sockets, coresPerSocket, threadsPerCore, maxMhz, virt);
        return new MonitorSample(info, tz, uptime, load, cpu, mem, mounts, disks, dm, net, processes) { System = system };
    }

    static string FirstNonEmpty(params string[] values)
    {
        foreach (string v in values) if (v.Length > 0) return v;
        return "";
    }

    static int? BoundedInt(string s, int min, int max) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v >= min && v <= max ? v : null;

    static double? BoundedDouble(string s, double min, double max) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= min && v <= max ? v : null;

    static bool IsHexCode(string s) => TryParseHexCode(s, out _);

    static bool TryParseHexCode(string s, out int value)
    {
        value = 0;
        return s.Length is >= 3 and <= 10
            && (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            && int.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    static bool IsMeaningfulCpuText(string s) =>
        s.Length > 0
        && !s.Equals("-", StringComparison.Ordinal)
        && !s.Equals("unknown", StringComparison.OrdinalIgnoreCase)
        && !s.Equals("n/a", StringComparison.OrdinalIgnoreCase)
        && !s.Equals("none", StringComparison.OrdinalIgnoreCase)
        && !s.Equals("null", StringComparison.OrdinalIgnoreCase)
        && !s.Equals("not specified", StringComparison.OrdinalIgnoreCase)
        && !s.Equals("default string", StringComparison.OrdinalIgnoreCase)
        && !s.Equals("to be filled by o.e.m.", StringComparison.OrdinalIgnoreCase);

    static bool IsMeaningfulCpuModel(string s) =>
        IsMeaningfulCpuText(s)
        && !IsHexCode(s)
        && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    static int? VendorImplementer(string vendor) => vendor.ToLowerInvariant() switch
    {
        "arm" => 0x41,
        "hisilicon" => 0x48,
        "phytium" => 0x70,
        "ampere" => 0xc0,
        "apple" => 0x61,
        _ => null,
    };

    static string MapArmMidr(int? implementer, int? part) => (implementer, part) switch
    {
        (0x48, 0xd01) => "Kunpeng 920",
        (0x48, 0xd02) => "Kunpeng 930",
        (0x48, not null) => "HiSilicon Kunpeng ARM64",
        (0x70, 0x660 or 0x661 or 0x662 or 0x663 or 0x303 or 0x862) => "Phytium ARM64",
        (0x70, not null) => "Phytium ARM64",
        (0x41, 0xd0c) => "ARM Neoverse-N1",
        (0x41, 0xd40) => "ARM Neoverse-V1",
        (0x41, 0xd49) => "ARM Neoverse-N2",
        (0x41, 0xd4f) => "ARM Neoverse-V2",
        (0x41, 0xd03) => "ARM Cortex-A53",
        (0x41, 0xd05) => "ARM Cortex-A55",
        (0x41, 0xd07) => "ARM Cortex-A57",
        (0x41, 0xd08) => "ARM Cortex-A72",
        (0x41, 0xd09) => "ARM Cortex-A73",
        (0x41, 0xd0a) => "ARM Cortex-A75",
        (0x41, 0xd0b) => "ARM Cortex-A76",
        (0xc0, 0xac3 or 0xac4) => "Ampere Altra",
        (0x61, _) => "Apple Silicon",
        _ => "",
    };

    static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    /// <summary>"Sat Nov 22 15:39:59 2026" → "11-22 15:39:59".</summary>
    static string FormatStart(string[] w)
    {
        int month = Array.IndexOf(Months, w[1]) + 1;
        return month > 0 && int.TryParse(w[2], out int day) ? $"{month:00}-{day:00} {w[3]}" : string.Join(' ', w);
    }

    public static MonitorReading Compare(MonitorSample now, MonitorSample? previous)
    {
        bool restarted = now.Uptime is { } u && previous?.Uptime is { } p && u <= p;
        double? Percent(string name)
        {
            if (restarted || previous == null || !now.Cpu.TryGetValue(name, out var t) || !previous.Cpu.TryGetValue(name, out var o)) return null;
            double sum = 0, idle = 0;
            for (int j = 0; j < 8; j++) { if (t[j] < o[j]) return null; double d = t[j] - o[j]; sum += d; if (j is 3 or 4) idle += d; }
            return sum > 0 ? Math.Clamp(100d * (sum - idle) / sum, 0, 100) : null;
        }
        CpuBreakdown? Breakdown()
        {
            if (Percent("cpu") == null) return null;
            ulong[] t = now.Cpu["cpu"], o = previous!.Cpu["cpu"];
            double D(int i) => t[i] - o[i];
            double sum = Enumerable.Range(0, 8).Sum(D);
            return new CpuBreakdown(100 * (D(0) + D(1)) / sum, 100 * (D(2) + D(5) + D(6)) / sum, 100 * D(4) / sum, 100 * D(7) / sum);
        }
        var cores = now.Cpu.Keys.Where(k => k != "cpu")
            .OrderBy(k => int.Parse(k.AsSpan(3), CultureInfo.InvariantCulture))
            .Select(k => (k[3..], Percent(k))).ToList();

        MemoryReading? memory = null;
        if (now.MemoryKb.TryGetValue("MemTotal", out ulong total) && total > 0)
        {
            ulong Get(string key) => now.MemoryKb.GetValueOrDefault(key);
            ulong free = Get("MemFree"), cache = Get("Buffers") + Get("Cached") + Get("SReclaimable");
            ulong used = total > free + cache ? total - free - cache : 0;
            ulong available = now.MemoryKb.TryGetValue("MemAvailable", out ulong a) ? a : free + cache;
            ulong swapTotal = Get("SwapTotal"), swapUsed = swapTotal > Get("SwapFree") ? swapTotal - Get("SwapFree") : 0;
            memory = new MemoryReading(total * 1024, used * 1024, cache * 1024, free * 1024, available * 1024, swapTotal * 1024, swapUsed * 1024);
        }

        double? seconds = !restarted && now.Uptime is { } t1 && previous?.Uptime is { } t0 && t1 - t0 >= 0.01 ? t1 - t0 : null;
        double? rx = null, tx = null;
        var interfaces = new List<InterfaceReading>();
        foreach (var (name, n) in now.Network.Where(n => n.Key != "lo").OrderByDescending(n => (decimal)n.Value.Rx + n.Value.Tx).Take(32))
        {
            bool known = seconds != null && previous!.Network.TryGetValue(name, out var o) && n.Rx >= o.Rx && n.Tx >= o.Tx;
            var old = known ? previous!.Network[name] : default;
            interfaces.Add(new InterfaceReading(name, known ? (n.Rx - old.Rx) / seconds : null, known ? (n.Tx - old.Tx) / seconds : null));
        }
        if (seconds is { } dt && previous != null)
        {
            ulong sr = 0, st = 0; bool valid = true;
            foreach (var (name, n) in now.Network)
            {
                if (name == "lo") continue;
                if (!previous.Network.TryGetValue(name, out var o) || n.Rx < o.Rx || n.Tx < o.Tx) { valid = false; break; }
                sr += n.Rx - o.Rx; st += n.Tx - o.Tx;
            }
            if (valid) { rx = sr / dt; tx = st / dt; }
        }

        var mounts = now.Mounts.Select(m =>
        {
            double? read = null, write = null;
            if (seconds is { } dt && previous != null && Device(m.Source, now.DeviceMapper) is { } dev
                && now.Disks.TryGetValue(dev, out var c) && previous.Disks.TryGetValue(dev, out var o) && c.SectorsRead >= o.SectorsRead && c.SectorsWritten >= o.SectorsWritten)
            {
                read = (c.SectorsRead - o.SectorsRead) * 512d / dt;
                write = (c.SectorsWritten - o.SectorsWritten) * 512d / dt;
            }
            return new MountReading(m, read, write);
        }).ToList();
        // A device mounted in several places is one device.
        var devices = mounts.Where(m => m.ReadPerSecond != null).DistinctBy(m => m.Info.Source).ToList();
        return new MonitorReading(now, Percent("cpu"), cores, memory, rx, tx, mounts)
        {
            Breakdown = Breakdown(),
            ReadPerSecond = devices.Count > 0 ? devices.Sum(m => m.ReadPerSecond) : null,
            WritePerSecond = devices.Count > 0 ? devices.Sum(m => m.WritePerSecond) : null,
            Interfaces = interfaces,
        };
    }

    /// <summary>/dev/sda1 → sda1; /dev/mapper/vg-root → dm-N (via /sys/block/dm-*/dm/name).</summary>
    static string? Device(string source, IReadOnlyDictionary<string, string> mapper)
    {
        if (!source.StartsWith("/dev/", StringComparison.Ordinal)) return null;
        if (source.StartsWith("/dev/mapper/", StringComparison.Ordinal)) return mapper.GetValueOrDefault(source["/dev/mapper/".Length..]);
        return source[5..];
    }

    public static string Bytes(double? value, string suffix = "")
    {
        if (value is not { } v) return "—";
        string text = v switch
        {
            >= 1L << 40 => $"{v / (1L << 40):0.0} T",
            >= 1L << 30 => $"{v / (1L << 30):0.0} G",
            >= 1L << 20 => $"{v / (1L << 20):0.0} M",
            >= 1L << 10 => $"{v / 1024:0.0} K",
            _ => $"{v:0} B",
        };
        return text + suffix;
    }
}
