using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Forterm.Core;
using Forterm.Studio.Library;
using Forterm.Studio.Services;
using Forterm.Studio.ViewModels;
using Forterm.Studio.Views;
using Xunit;

namespace Forterm.Studio.Tests;

public sealed class MonitorTests
{
    static string Sample(int n) =>
        "FTS1\nOS\nNAME=\"Kylin Linux Advanced Server\"\nVERSION=\"V10 (Lance)\"\nPRETTY_NAME=\"Kylin V10\"\n" +
        "TZ\nCST +0800\nUPTIME\n" + (100 + n * 3) + ".00 5.0\nLOAD\n0.50 0.40 0.30 2/300 999\n" +
        "CPU\ncpu " + (1000 + n * 30) + " 0 0 " + (9000 + n * 70) + " 0 0 0 0 0 0\ncpu0 " + (500 + n * 30) + " 0 0 " + (4500 + n * 0) + " 0 0 0 0\ncpu1 500 0 0 " + (4500 + n * 70) + " 0 0 0 0\n" +
        "MEM\nMemTotal: 1000000 kB\nMemFree: 200000 kB\nMemAvailable: 600000 kB\nBuffers: 100000 kB\nCached: 250000 kB\nSReclaimable: 50000 kB\n" +
        "DF\nFilesystem Type 1024-blocks Used Available Capacity Mounted on\n/dev/mapper/vg-root xfs 1000 250 750 25% /\ntmpfs tmpfs 100 1 99 1% /run\n/dev/sdb1 ext4 2000 100 1900 5% /data dir\n" +
        "DISKSTATS\n 253 0 dm-0 1 0 " + (100 + n * 20) + " 0 1 0 " + (200 + n * 40) + " 0 0 0 0\n 8 17 sdb1 1 0 10 0 1 0 10 0 0 0 0\n" +
        "DM\ndm-0 vg-root\n" +
        "NET\nInter-| x\n face | y\n lo: 5 0 0 0 0 0 0 0 5 0 0 0 0 0 0 0\n eth0: " + (1000 + n * 3000) + " 0 0 0 0 0 0 0 " + (500 + n * 1500) + " 0 0 0 0 0 0 0\n" +
        "PS\n  321 app      Sl   45.5 204800 Sat Nov 22 15:39:59 2026 /opt/app/bin/server  --port 8080   --name \"a b\"\n    1 root     Ss    0.0  1000 Mon Nov 10 09:21:44 2026 /sbin/init\n";

    [Fact]
    public void ParsesEverySectionAndComputesRatesFromTwoSamples()
    {
        var first = MonitorProbe.Parse(Sample(0));
        var second = MonitorProbe.Parse(Sample(1));
        Assert.Equal("Kylin Linux Advanced Server", first.Os!.Name);
        Assert.Equal("V10 (Lance)", first.Os.Version);
        Assert.Equal("CST GMT+0800", first.TimeZone);
        Assert.Equal(2, first.Mounts.Count); // tmpfs filtered
        Assert.Equal("/data dir", first.Mounts[1].Mount);
        var server = first.Processes![0];
        Assert.Equal(321, server.Pid);
        Assert.Equal("11-22 15:39:59", server.Started);
        Assert.Equal("/opt/app/bin/server  --port 8080   --name \"a b\"", server.Command);
        Assert.Equal(200L * 1024 * 1024, (long)server.RssBytes);

        var none = MonitorProbe.Compare(first, null);
        Assert.Null(none.CpuTotal);
        Assert.Null(none.ReceivePerSecond);
        Assert.All(none.Mounts, m => Assert.Null(m.ReadPerSecond));

        var r = MonitorProbe.Compare(second, first);
        Assert.Equal(30, r.CpuTotal!.Value, 3);             // 30 busy of 100 ticks
        Assert.Equal(100, r.Cores[0].Percent!.Value, 3);     // core 0 only busy
        Assert.Equal(0, r.Cores[1].Percent!.Value, 3);
        Assert.Equal(1000, r.ReceivePerSecond!.Value, 3);    // 3000 B over 3 s, lo excluded
        Assert.Equal(500, r.SendPerSecond!.Value, 3);
        var root = r.Mounts[0];
        Assert.Equal(20 * 512 / 3d, root.ReadPerSecond!.Value, 3);   // /dev/mapper/vg-root → dm-0
        Assert.Equal(40 * 512 / 3d, root.WritePerSecond!.Value, 3);
        Assert.Equal(25, root.UsedPercent, 3);
        var m = r.Memory!;
        Assert.Equal(1000000L * 1024, (long)m.Total);
        Assert.Equal(400000L * 1024, (long)m.Cache);       // buffers + cached + sreclaimable
        Assert.Equal(400000L * 1024, (long)m.Used);        // total - free - cache
    }

    [Fact]
    public void RebootOrNonLinuxNeverInventsNumbers()
    {
        var later = MonitorProbe.Parse(Sample(5));
        var rebooted = MonitorProbe.Parse(Sample(1));
        var r = MonitorProbe.Compare(rebooted, later);
        Assert.Null(r.CpuTotal);
        Assert.Null(r.ReceivePerSecond);
        Assert.Throws<IOException>(() => MonitorProbe.Parse("Darwin\n"));
        var noType = MonitorProbe.Parse("FTS1\nDF\nFilesystem 1024-blocks Used Available Capacity Mounted on\n/dev/sda1 100 10 90 10% /\n");
        Assert.Equal("", Assert.Single(noType.Mounts).Type);
    }

    static async Task Pump(Func<bool> until, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (!until() && DateTime.UtcNow < end) { Dispatcher.UIThread.RunJobs(); await Task.Delay(40); }
        Dispatcher.UIThread.RunJobs();
    }

    static int MonitorExecs(LoopbackFixture f) => f.Stats().GetProperty("commands").EnumerateArray().Count(c => c.GetString()!.Contains("FTS1"));

    [AvaloniaFact]
    public async Task SavedConnectionMonitorsAutomaticallyLaunchWaitsForTheUser()
    {
        using var fixture = LoopbackFixture.Ssh();
        using var h = new StudioHarness();
        var p = h.Ssh(fixture.Port, "监控");
        var w = await h.Model.OpenProfileAsync(p);
        Assert.True(w.Monitor!.AutoRefresh);
        await Pump(() => w.Monitor.HasData && w.Monitor.CpuTrend.Any(v => v.Value != null), TimeSpan.FromSeconds(12));
        Assert.True(w.Monitor.HasData, w.Monitor.Message);
        Assert.Equal("Ubuntu", w.Monitor.OsName);
        Assert.Equal("Ubuntu 24.04.5 LTS (Noble Numbat)", w.Monitor.OsDisplay);
        Assert.Equal("x86_64", w.Monitor.Architecture);
        Assert.True(w.Monitor.HasArchitecture);
        Assert.Equal("Intel Xeon Gold 6248R @ 3.00GHz · 2 核 · KVM", w.Monitor.HardwareLine);
        Assert.Contains("内核 5.15.0-125-generic", w.Monitor.RuntimeLine);
        Assert.Contains("studio-node-01", w.Monitor.RuntimeLine);
        Assert.Contains("架构：x86_64（AMD64 / 64 位）", w.Monitor.SystemTooltip);
        Assert.Contains(w.Monitor.CpuTrend, v => v.Value != null);
        Assert.Null(w.Monitor.CpuTrend[0].Value); // the first reading has nothing to compare with
        Assert.Equal(2, w.Monitor.Cores.Count);
        Assert.Equal(2, w.Monitor.Mounts.Count);
        Assert.Equal("/usr/bin/java -jar app.jar --spring.profiles.active=prod", w.Monitor.TopProcesses[0].Row!.Command);
        Assert.NotEqual("—", w.Monitor.DownloadSpeed);
        // Hiding the column stops the loop.
        w.ShowMonitor = false;
        int before = MonitorExecs(fixture);
        await Pump(() => false, TimeSpan.FromSeconds(4));
        Assert.Equal(before, MonitorExecs(fixture));

        using var launchFixture = LoopbackFixture.Ssh();
        var launch = await h.Model.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{launchFixture.Port}"]));
        Assert.False(launch!.Monitor!.AutoRefresh);
        await Pump(() => false, TimeSpan.FromSeconds(1));
        Assert.Equal(0, MonitorExecs(launchFixture));
        await launch.Monitor.RefreshAsync();
        Assert.True(launch.Monitor.HasData, launch.Monitor.Message);
        Assert.Equal(1, MonitorExecs(launchFixture));
    }

    [AvaloniaFact]
    public async Task ProcessManagerSignalsOnlyConfirmedValidPids()
    {
        using var fixture = LoopbackFixture.Ssh();
        using var h = new StudioHarness();
        var launch = await h.Model.AcceptLaunchAsync(LaunchPlan.Parse(["--entry=xshell", "-url", $"ssh://synthetic:synthetic-only@127.0.0.1:{fixture.Port}"]));
        var monitor = launch!.Monitor!;
        await monitor.RefreshAsync();
        monitor.ShowProcessesCommand!.Execute(null);
        var list = h.Interaction.Processes!;
        Assert.Equal(3, list.Rows.Count);
        list.Search = "java";
        var java = Assert.Single(list.Rows);
        Assert.Equal(4242, java.Pid);

        h.Interaction.ConfirmAnswer = false;
        await list.SignalAsync(java, force: false);
        Assert.False(fixture.Stats().TryGetProperty("kills", out _));

        h.Interaction.ConfirmAnswer = true;
        await list.SignalAsync(java, force: false);
        Assert.Contains("SIGTERM", list.Notice);
        list.Search = "bash";
        await list.SignalAsync(list.Rows.Single(), force: true);
        Assert.Contains("失败", list.Notice);
        Assert.Contains("Operation not permitted", list.Notice);
        var kills = fixture.Stats().GetProperty("kills").EnumerateArray().Select(k => k.GetString()).ToList();
        Assert.Equal(["kill -TERM 4242", "kill -KILL 4300"], kills);

        // A PID reused since the list was read (different start time) is never signalled.
        list.Search = "java";
        var stale = list.Rows.Single() with { Info = list.Rows.Single().Info with { StartRaw = "Sat Nov 22 15:41:00 2026" } };
        await list.SignalAsync(stale, force: true);
        Assert.Contains("复用", list.Notice);
        Assert.Equal(2, fixture.Stats().GetProperty("kills").GetArrayLength());
        Assert.Contains(fixture.Stats().GetProperty("commands").EnumerateArray(), c => c.GetString()!.StartsWith("LC_ALL=C; export LC_ALL; set -- $(ps -o lstart= -p 4242"));

        list.Search = "init";
        var init = Assert.Single(list.Rows);
        Assert.False(init.CanSignal);
        await list.SignalAsync(init, force: true);
        Assert.Contains("PID 1", list.Notice);
        Assert.Equal(2, fixture.Stats().GetProperty("kills").GetArrayLength());
        list.Dispose();
    }

    [AvaloniaFact]
    public async Task MonitorColumnRenders()
    {
        using var fixture = LoopbackFixture.Ssh();
        using var h = new StudioHarness();
        var window = new MainWindow { Width = 1440, Height = 900, DataContext = h.Model };
        window.Show();
        try
        {
            var w = await h.Model.OpenProfileAsync(h.Ssh(fixture.Port, "监控截图"));
            await Pump(() => w.Monitor!.History.Count >= 3, TimeSpan.FromSeconds(12));
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            window.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "workspace-monitor.png"));
            var processes = new ProcessWindow { DataContext = new ProcessListViewModel(w.Monitor!, () => w.Session, h.Interaction) };
            processes.Show();
            processes.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            processes.CaptureRenderedFrame()!.Save(Path.Combine(Paths.Evidence, "process-manager.png"));
            processes.Close();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ParsesKylinArm64KunpengBiosAndMidrFallbacksAndCompactsKernelSuffix()
    {
        string cpuBlock = string.Join('\n',
            ["CPU", "cpu 1000 0 100 9000 0 0 0 0", .. Enumerable.Range(0, 8).Select(i => $"cpu{i} 125 0 10 1125 0 0 0 0")]);

        // 1. Standard lscpu Model name on Kylin V10 (Halberd) aarch64.
        var kylinLscpu = MonitorProbe.Parse(
            "FTS1\nOS\nNAME=\"Kylin Linux Advanced Server\"\nVERSION=\"V10 (Halberd)\"\nPRETTY_NAME=\"Kylin Linux Advanced Server V10 (Halberd)\"\n" +
            "SYS\nARCH=aarch64\nKERNEL=4.19.90-52.22.v2207.ky10.aarch64\nHOST=kylin-arm-01\n" +
            "Architecture:        aarch64\nVendor ID:           HiSilicon\nModel name:          Kunpeng-920\n" +
            "Socket(s):           1\nCore(s) per socket:  8\nThread(s) per core:  1\nCPU max MHz:         2600.0000\n" +
            "TZ\nCST +0800\nUPTIME\n1036800.0 0.0\n" + cpuBlock + "\nPS\n");
        Assert.Equal("aarch64", kylinLscpu.System.Architecture);
        Assert.Equal("4.19.90-52.22.v2207.ky10.aarch64", kylinLscpu.System.Kernel);
        Assert.Equal("kylin-arm-01", kylinLscpu.System.Hostname);
        Assert.Equal("Kunpeng-920", kylinLscpu.System.CpuModel);
        Assert.Equal(2600d, kylinLscpu.System.CpuMaxMhz);

        using var vm = new MonitorViewModel("192.0.2.10", () => null, autoRefresh: false);
        vm.Apply(MonitorProbe.Compare(kylinLscpu, null), new DateTime(2026, 12, 8, 17, 7, 10));
        Assert.Equal("Kylin Linux Advanced Server V10 (Halberd)", vm.OsDisplay);
        Assert.Equal("aarch64", vm.Architecture);
        Assert.True(vm.HasArchitecture);
        Assert.Equal("Kunpeng-920 · 8 核", vm.HardwareLine);
        Assert.Equal("内核 4.19.90-52.22.v2207.ky10 · 已运行 12 天 · kylin-arm-01 · CST GMT+0800", vm.RuntimeLine);
        Assert.Contains("架构：aarch64（ARM64 / 64 位）", vm.SystemTooltip);
        Assert.Contains("处理器：Kunpeng-920（8 核，2.6 GHz）", vm.SystemTooltip);
        Assert.Contains("内核：Linux 4.19.90-52.22.v2207.ky10.aarch64", vm.SystemTooltip);
        Assert.Contains("主机名：kylin-arm-01", vm.SystemTooltip);

        // 2. BIOS Model name fallback when lscpu Model name is "-" (common on ARM64 SMBIOS), plus OEM placeholder removal.
        var kylinBios = MonitorProbe.Parse(
            "FTS1\nOS\nKylin Linux Advanced Server release V10 (Halberd)\n" +
            "SYS\nARCH=\nKERNEL=4.19.90-52.22.v2207.ky10.aarch64\nHOST=localhost\n" +
            "Architecture:        aarch64\nModel name:          -\nBIOS Model name:     HUAWEI Kunpeng 920 5250 To Be Filled By O.E.M.\nPS\n");
        Assert.Equal("Kylin Linux Advanced Server", kylinBios.Os!.Name);
        Assert.Equal("V10 (Halberd)", kylinBios.Os.Version);
        Assert.Equal("aarch64", kylinBios.System.Architecture);
        Assert.Equal("HUAWEI Kunpeng 920 5250 To Be Filled By O.E.M.", kylinBios.System.CpuModel);
        Assert.Equal("HUAWEI Kunpeng 920 5250", MonitorViewModel.CompactCpuModel(kylinBios.System.CpuModel));

        // 3. ARM64 MIDR (CPU implementer + CPU part) fallback when neither lscpu nor /proc/cpuinfo has a text model name.
        var armMidr = MonitorProbe.Parse(
            "FTS1\nSYS\nARCH=aarch64\nCPUINFO\nprocessor\t: 0\nBogoMIPS\t: 200.00\nCPU implementer\t: 0x48\nCPU architecture: 8\nCPU part\t: 0xd01\nPS\n");
        Assert.Equal("Kunpeng 920", armMidr.System.CpuModel);

        var phytiumMidr = MonitorProbe.Parse(
            "FTS1\nSYS\nARCH=aarch64\nCPUINFO\nprocessor\t: 0\nCPU implementer\t: 0x70\nCPU part\t: 0x663\nPS\n");
        Assert.Equal("Phytium ARM64", phytiumMidr.System.CpuModel);

        var neoverseMidr = MonitorProbe.Parse(
            "FTS1\nSYS\nARCH=aarch64\nCPUINFO\nprocessor\t: 0\nCPU implementer\t: 0x41\nCPU part\t: 0xd0c\nPS\n");
        Assert.Equal("ARM Neoverse-N1", neoverseMidr.System.CpuModel);
    }

    [AvaloniaFact]
    public void ParsesX86SmtKvmLoongArchBusyBoxAndSanitizesUntrustedBoundaries()
    {
        // 1. x86_64 dual-socket SMT + KVM + trademark noise compaction.
        string sixteenThreads = string.Join('\n',
            ["CPU", "cpu 1600 0 0 14400 0 0 0 0", .. Enumerable.Range(0, 16).Select(i => $"cpu{i} 100 0 0 900 0 0 0 0")]);
        var xeonSample = MonitorProbe.Parse(
            "FTS1\nOS\nNAME=\"Rocky Linux\"\nVERSION=\"9.4 (Blue Onyx)\"\n" +
            "SYS\nARCH=x86_64\nKERNEL=5.14.0-427.el9.x86_64\nHOST=prod-db-02\n" +
            "Vendor ID:           GenuineIntel\nModel name:          Intel(R) Xeon(R) Gold 6248R CPU @ 3.00GHz\n" +
            "Socket(s):           2\nCore(s) per socket:  4\nThread(s) per core:  2\nHypervisor vendor:   KVM\n" +
            sixteenThreads + "\nPS\n");
        using var vm = new MonitorViewModel("192.0.2.11", () => null, autoRefresh: false);
        vm.Apply(MonitorProbe.Compare(xeonSample, null), new DateTime(2026, 12, 8, 17, 10, 0));
        Assert.Equal("Intel Xeon Gold 6248R @ 3.00GHz · 8 核 16 线程 · KVM", vm.HardwareLine);
        Assert.Equal("内核 5.14.0-427.el9 · prod-db-02", vm.RuntimeLine);
        Assert.Contains("处理器：Intel(R) Xeon(R) Gold 6248R CPU @ 3.00GHz（2 路 × 4 核，共 8 核 16 线程）", vm.SystemTooltip);
        Assert.Contains("虚拟化：KVM", vm.SystemTooltip);
        Assert.Equal("Hygon C86 7285 32-core", MonitorViewModel.CompactCpuModel("Hygon C86 7285 32-core Processor"));

        // 2. LoongArch64 / BusyBox Docker container without lscpu; lowercase "processor : 0" and numeric "model : 85" are never mistaken for a CPU model.
        var loongsonDocker = MonitorProbe.Parse(
            "FTS1\nOS\nPRETTY_NAME=\"Loongnix Server 8.4\"\n" +
            "SYS\nARCH=loongarch64\nKERNEL=4.19.190-loongson-server\nHOST=loong-01\nCONTAINER=Docker\n" +
            "CPUINFO\nprocessor\t\t: 0\nModel Name\t\t: Loongson-3A5000\nCPU MHz\t\t\t: 2500.00\nPS\n");
        Assert.Equal("loongarch64", loongsonDocker.System.Architecture);
        Assert.Equal("Loongson-3A5000", loongsonDocker.System.CpuModel);
        Assert.Equal("Docker", loongsonDocker.System.Virtualization);
        Assert.Equal("loongarch64（LoongArch64 / 64 位）", MonitorViewModel.DescribeArchitecture("loongarch64"));
        Assert.Equal("sw_64（申威 64 位）", MonitorViewModel.DescribeArchitecture("sw_64"));
        Assert.Equal("riscv64（RISC-V 64 位）", MonitorViewModel.DescribeArchitecture("riscv64"));

        var numericOnlyProc = MonitorProbe.Parse(
            "FTS1\nSYS\nARCH=x86_64\nCPUINFO\nprocessor\t: 0\ncpu family\t: 6\nmodel\t\t: 85\nBogoMIPS\t: 4200.00\nPS\n");
        Assert.Equal("", numericOnlyProc.System.CpuModel);

        // 3. Legacy payload without SYS/CPUINFO stays backward-compatible, and hostile control chars / out-of-range numbers / > 64 lines are sanitized.
        var legacy = MonitorProbe.Parse(Sample(0));
        Assert.Equal(HostSystemInfo.Empty, legacy.System);
        vm.Apply(MonitorProbe.Compare(legacy, null), new DateTime(2026, 12, 8, 17, 12, 0));
        Assert.False(vm.HasArchitecture);
        Assert.Equal("2 核", vm.HardwareLine);

        string floodLines = string.Join('\n', Enumerable.Range(0, 80).Select(i => $"Ignored-{i}: value"));
        var hostile = MonitorProbe.Parse(
            "FTS1\nSYS\nARCH=\u001b[31mx86_64_" + new string('A', 60) + "\n" +
            "KERNEL=6.1.0\0" + new string('K', 120) + "\n" +
            "Socket(s): 999999\nCore(s) per socket: -4\nThread(s) per core: 0\nCPU max MHz: 9999999\n" +
            floodLines + "\nModel name: ShouldNotBeReachedPastLine64\nPS\n");
        Assert.Equal(32, hostile.System.Architecture.Length);
        Assert.DoesNotContain('\u001b', hostile.System.Architecture);
        Assert.Equal(80, hostile.System.Kernel.Length);
        Assert.DoesNotContain('\0', hostile.System.Kernel);
        Assert.Null(hostile.System.Sockets);
        Assert.Null(hostile.System.CoresPerSocket);
        Assert.Null(hostile.System.ThreadsPerCore);
        Assert.Null(hostile.System.CpuMaxMhz);
        Assert.Equal("", hostile.System.CpuModel);

        // 4. Leading '#' comments and empty keys (NAME="" / VERSION="") in /etc/os-release fall back to ID / VERSION_ID / "Linux".
        var alpineCommented = MonitorProbe.Parse(
            "FTS1\nOS\n  # Generated by container image builder\nNAME=\"\"\nID=alpine\nVERSION=\"\"\nVERSION_ID=3.20.3\nPRETTY_NAME=\"Alpine Linux v3.20\"\nSYS\nARCH=aarch64\nPS\n");
        Assert.Equal("alpine", alpineCommented.Os!.Name);
        Assert.Equal("3.20.3", alpineCommented.Os.Version);
        vm.Apply(MonitorProbe.Compare(alpineCommented, null), new DateTime(2026, 12, 8, 17, 13, 0));
        Assert.Equal("alpine", vm.OsName);
        Assert.Equal("alpine 3.20.3", vm.OsDisplay);

        var blankOsSample = new MonitorSample(new OsInfo("", "", ""), "", null, null,
            new Dictionary<string, ulong[]>(), new Dictionary<string, ulong>(), [], new Dictionary<string, DiskCounters>(),
            new Dictionary<string, string>(), new Dictionary<string, (ulong, ulong)>(), []);
        vm.Apply(MonitorProbe.Compare(blankOsSample, null), new DateTime(2026, 12, 8, 17, 14, 0));
        Assert.Equal("Linux", vm.OsName);
        Assert.Equal("Linux", vm.OsDisplay);

        // 5. Probe command protects section headers with a leading '\n' after external file/tool reads that may omit a trailing newline.
        Assert.Contains("printf '\\nSYS\\n'", MonitorProbe.Command);
        Assert.Contains("printf '\\nCPUINFO\\n'", MonitorProbe.Command);
        Assert.Contains("printf '\\nTZ\\n'", MonitorProbe.Command);

        // 6. Container LXCFS / offline core quota where logicalCores < Sockets * CoresPerSocket never emits contradictory "2 路 × 16 核，共 8 核".
        string eightContainerCores = string.Join('\n',
            ["CPU", "cpu 800 0 0 7200 0 0 0 0", .. Enumerable.Range(0, 8).Select(i => $"cpu{i} 100 0 0 900 0 0 0 0")]);
        var quotaContainer = MonitorProbe.Parse(
            "FTS1\nSYS\nARCH=x86_64\nCONTAINER=Docker\nModel name: Intel(R) Xeon(R) Platinum 8358P CPU @ 2.60GHz\n" +
            "Socket(s): 2\nCore(s) per socket: 16\nThread(s) per core: 2\n" + eightContainerCores + "\nPS\n");
        vm.Apply(MonitorProbe.Compare(quotaContainer, null), new DateTime(2026, 12, 8, 17, 15, 0));
        Assert.Equal("Intel Xeon Platinum 8358P @ 2.60GHz · 8 核 · Docker", vm.HardwareLine);
        Assert.Contains("处理器：Intel(R) Xeon(R) Platinum 8358P CPU @ 2.60GHz（8 核）", vm.SystemTooltip);
        Assert.DoesNotContain("2 路 × 16 核", vm.SystemTooltip);
    }

    [AvaloniaFact]
    public void Narrow280PxMonitorColumnKeepsCpuArchitectureBadgeCompletelyVisibleNextToLongKylinName()
    {
        Appearance.Apply(new StudioPreferences());
        var sample = MonitorProbe.Parse(
            "FTS1\nOS\nNAME=\"Kylin Linux Advanced Server\"\nVERSION=\"V10 (Halberd)\"\n" +
            "SYS\nARCH=aarch64\nKERNEL=4.19.90-52.22.v2207.ky10.aarch64\nHOST=kylin-prod-01\n" +
            "Model name: Kunpeng-920\nSocket(s): 1\nCore(s) per socket: 8\nThread(s) per core: 1\nHypervisor vendor: KVM\n" +
            "TZ\nCST +0800\nUPTIME\n864000.0 0.0\n" +
            string.Join('\n', ["CPU", "cpu 1000 0 0 9000 0 0 0 0", .. Enumerable.Range(0, 8).Select(i => $"cpu{i} 100 0 0 900 0 0 0 0")]) +
            "\nMEM\nMemTotal: 16000000 kB\nMemFree: 8000000 kB\nMemAvailable: 12000000 kB\nPS\n");

        using var vm = new MonitorViewModel("192.0.2.10", () => null, autoRefresh: false);
        vm.Apply(MonitorProbe.Compare(sample, null), new DateTime(2026, 12, 8, 17, 7, 10));

        var view = new MonitorView { DataContext = vm, Width = 280 };
        var host = new Window { Width = 280, Height = 760, Content = view };
        host.Show();
        try
        {
            host.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            host.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var summary = view.FindControl<Controls.RowsPanel>("SystemSummary")!;
            var badge = view.FindControl<Border>("ArchBadge")!;
            var badgeText = view.FindControl<TextBlock>("ArchBadgeText")!;
            var osText = view.FindControl<TextBlock>("OsDisplayText")!;
            var hwText = view.FindControl<TextBlock>("HardwareLineText")!;
            var rtText = view.FindControl<TextBlock>("RuntimeLineText")!;

            double rightInView = badge.TranslatePoint(new Point(badge.Bounds.Width, 0), view)!.Value.X;
            Assert.True(summary.IsVisible);
            Assert.True(badge.IsVisible);
            Assert.Equal("aarch64", badgeText.Text);
            Assert.True(badge.Bounds.Width >= 40, $"badge too narrow: {badge.Bounds.Width}");
            Assert.True(badgeText.Bounds.Width >= 30, $"badge text clipped: {badgeText.Bounds.Width}");
            Assert.True(rightInView > 200 && rightInView <= 280.5, $"badge out of 280px column: right={rightInView}");
            Assert.True(osText.Bounds.Width >= 150, $"OS display left too little room: {osText.Bounds.Width}");
            Assert.True(hwText.IsVisible && hwText.Bounds.Width > 100);
            Assert.True(rtText.IsVisible && rtText.Bounds.Width > 80);
        }
        finally
        {
            host.Close();
        }
    }
}
