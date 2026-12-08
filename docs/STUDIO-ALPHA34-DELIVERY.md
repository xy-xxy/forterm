# Forterm Studio 0.4.0-alpha.34 交付说明（2026-12-07 / 12-08）

## 背景

在 Windows 10/11（含 RDP 远程桌面会话）使用场景中，当已有主实例在后台运行并持有单实例互斥锁与命名管道（`\\.\pipe\ft-<16hex>`）时，用户再次双击 `Forterm.exe` 或由堡垒机控制器调用 `xshell.exe` / `xftp.exe` 唤醒，存在“没有窗口弹出来”的现象。排查确认共有四处根因：

1. **最小化窗口未还原**：`App.axaml.cs` 在 `Program.LaunchInbox` 路由循环中仅调用了 `target.Activate()`；Windows 下最小化窗口的 `IsVisible` 仍为 `true`，而 Avalonia `Activate()` 仅执行 `SetForegroundWindow`，不会还原最小化（`WindowState.Minimized` / Win32 `IsIconic`）窗口，也不会保留最小化前的最大化（`Maximized`）状态。
2. **缺少跨进程 Windows 前台激活权限转交（`AllowSetForegroundWindow`）**：
   - `Forterm.Launcher`（`xshell.exe` / `xftp.exe`）拉起子进程 `Forterm.exe` 后未将前台激活权转交给子进程；
   - 次级 `Forterm.exe` 连接命名管道向主实例写入唤醒帧前，未通过 `GetNamedPipeServerProcessId` 向主实例转交前台激活权，导致主实例被 Windows 前台焦点锁拦截。
3. **RDP 分辨率变化或副屏拔除导致窗口落入屏幕外、附属窗口未一并还原，以及已关闭初始 `main` 引用问题**：
   - 主窗口仅在首次构造时 `FitTo`，若 RDP 重连缩小分辨率或外接显示器断开后窗口标题栏完全落出所有屏幕 `WorkingArea`，唤醒后仍留在屏幕外不可见；
   - 主窗口若挂有可见附属窗口（`OwnedWindows`，如模态对话框、「堡垒机账户」、「系统配置」），唤醒时需一并还原并抬升最上层可见附属窗口；
   - `App.axaml.cs` 唤醒异常分支写死了初始 `main.ViewModel.Notice`，若初始 `main` 已关闭而 `-newwin` 开了第二个主窗口，会写入已关闭窗口。
4. **Windows 下直接双击 `Forterm.exe` 遇到现有实例未响应（退出码 4）时静默退出**：
   - `Forterm.Studio` 为无控制台 `WinExe`；经 `xshell.exe` / `xftp.exe` 启动时由 `Forterm.Launcher` 弹窗说明退出码 4，但用户直接双击 `Forterm.exe` 时 `Console.Error.WriteLine` 不可见，进程直接静默退出。
5. **监控栏顶部系统信息简略且在 `280px` 默认窄栏下截断、未显示 CPU 架构**：
   - 用户在连接 `Kylin Linux Advanced Server V10 (Halberd)` 时反馈监控栏顶部系统信息过于简略且缺少 CPU 架构；原 `MonitorProbe` 未采集架构、内核、处理器型号、核/线程拓扑与虚拟化信息，且原 `MonitorView.axaml` 将整串 `SystemLine` 与 `UpdatedText` 挤在同一行，第 33 个字符即被截断。
6. **SFTP 文件上传慢、“校验内容”步骤极耗时及堡垒机偶发直接卡死**：
   - **上传单包串行停等（`1-in-flight`）**：`SftpFileStream.WriteAsync` 每写满 `~32 KB` 即同步等待服务端 `SSH_FXP_STATUS` 返回才发下一包，在 `20~40 ms` RTT 的堡垒机链路上吞吐上限仅 `0.8 ~ 1.6 MB/s`；
   - **入队前阻塞与“校验内容”全量回读下载**：上传/下载入队前及 `"校验内容"` 阶段通过 `CaptureLocalAsync` / `CaptureRemoteAsync` / `HashRemote` 多次重读本地大文件并通过 SFTP 将远端旧目标及刚上传完的临时大文件重新完整下载回客户端计算 SHA-256（覆盖上传单文件产生最高 `5x` 网络/磁盘读写流量，Studio 下载单文件竟读取远端文件 `4` 遍，`RootFileActions` 上传重复哈希本地文件达 `5` 次）；
   - **四处无界等待与堡垒机代理队列打爆风险**：1）`SftpFileStream.DisposeAsync()` 硬编码 `CancellationToken.None` 发送 `SSH_FXP_CLOSE`，堡垒机挂死时无视取消与超时永久卡死；2）`NO_FSTAT` 堡垒机下 `SftpFileReader` 因 `_fileSize == null` 一路涨至 `100` 并发并在 EOF 后狂发 `99` 个越界 `SSH_FXP_READ`，配合无 `IdleTimeout` 的 `HashRemote` 直接挂死；3）SSH 通道 `RemoteWindowSize == 0` 时同步阻塞调用线程无法被 `IdleTimeout` 唤醒；4）`byPath` 分支使用同步 `ChangePermissions`。

上一版是 `docs/STUDIO-ALPHA33-DELIVERY.md`（无租户深信服 `/fort/` 门户实机兼容加固与预设账号需输密模式融入）。**本版完整保留 alpha.32 与 alpha.33 的全部未提交改动，推进至 `0.4.0-alpha.34`**。

## 改了什么

### 1. 跨进程前台激活权限转交（`Forterm.Core`、`Forterm.Launcher`、`Forterm.Studio`）

- **`InstanceBroker.StartAsync`（`avalonia/src/Forterm.Core/InstanceBroker.cs`）**：
  - 在末尾新增向后兼容可选参数 `bool allowForeground = false`（默认值 `false`，冻结的 `Forterm.Desktop` 调用签名与运行行为零变化）；
  - 当 `allowForeground && OperatingSystem.IsWindows()` 时，次级实例在 `client.ConnectAsync` 成功后、发送唤醒帧**之前**，通过 `GetNamedPipeServerProcessId` 查询管道服务端（当前用户主实例）PID，仅对有效服务端 PID 调用 `AllowSetForegroundWindow(serverPid)`（遵循最小权限原则，绝不使用 `ASFW_ANY`；异常忽略，不影响管道转交）。
- **`Forterm.Launcher`（`avalonia/src/Forterm.Launcher/Program.cs`）**：
  - `xshell.exe` / `xftp.exe` 启动子进程 `Forterm.exe` 后、等待其退出前，在 Windows 上调用 `AllowSetForegroundWindow((uint)process.Id)`（异常忽略），将浏览器/控制器或资源管理器赋予入口进程的前台激活权转交给 `Forterm.exe`。
- **`Forterm.Studio`（`avalonia/src/Forterm.Studio/Program.cs`）**：
  - `StartBroker` 调用 `InstanceBroker.StartAsync(..., allowForeground: true)`。

### 2. 窗口唤醒还原、屏幕外救援、附属窗口抬升与存活窗口路由（`App.axaml.cs`、`MainWindow.axaml.cs`）

- **`App.RouteLaunch` 与 `App.ReportWakeFailure`**：
  - 抽取 `FindLiveWindow`、`RouteLaunch` 与 `ReportWakeFailure`：非 `-newwin` 时优先选择 `IsVisible && !IsClosing` 的最近 `MainWindow`，其次回退 `!IsClosing` 的存活 `MainWindow`；若为 `-newwin` 或无存活窗口则新建窗口；复用已有窗口时（除主实例首次正常打开外，或窗口处于最小化/隐藏状态时）调用 `target.Wake()`；
  - `MainWindow.Closed` 确保置 `IsClosing = true`；唤醒异常通知自动清除临时连接密码并路由至当前存活的 `MainWindow`，避免初始 `main` 关闭后访问旧引用。
- **`MainWindow.Wake()` 与 `MainWindow.EnsureOnScreen(...)`**：
  - **保留最小化前的最大化/普通状态**：`OnPropertyChanged` 跟踪最近一次 `WindowState.Normal` 或 `WindowState.Maximized`（`stateBeforeMinimize`）；唤醒时在 Windows 上若 `IsIconic(hwnd)` 先调用 `ShowWindow(hwnd, SW_RESTORE)`，并在跨平台/无头或最大化回退时精确恢复为 `Maximized` 或 `Normal`。
  - **屏幕外救援（`EnsureOnScreen`）**：当窗口处于 `WindowState.Normal` 时，检查窗口顶部标题栏拖拽带（高 `Math.Min(48, pixelHeight)`）与所有有效屏幕 `WorkingArea`（`>= 200×200`）的交集；只要任一显示器上有至少 `80×24` 物理像素（小窗口按窗口尺寸夹紧）可见，**绝不改动用户摆放的位置与尺寸**（完整兼容多显示器与靠边停放）；仅当完全落出所有屏幕工作区（如 RDP 分辨率缩小、外接副屏拔除、`-32000` 屏幕外坐标）时，调用 `FitTo` 裁剪超出的宽高并居中拉回主屏 `WorkingArea`。
  - **安全置前抬升与附属窗口联动**：调用 `Activate()`，在 Windows 上配合 `BringWindowToTop` + `SetForegroundWindow`；若仍未成为前台窗口（且前台窗口也不属于本窗口 `OwnedWindows`）且 `!Topmost`，执行一次 `HWND_TOPMOST` → `HWND_NOTOPMOST` 非永久置顶抬升（不使用 `AttachThreadInput`，不残留 `Topmost = true`）；同时递归还原所有最小化的可见 `OwnedWindows` 并激活抬升最上层可见附属窗口，避免模态对话框被主窗口遮挡。
  - **严守进程内键盘焦点与锁屏不变量**：`Wake()` 不触发 `MainWindowViewModel.FocusRequested`，也不调用 `KeyboardFocus` 抢夺弹窗或输入框焦点；`AppLock.IsLocked` 锁屏状态下唤醒仅还原窗口本身，`LockLayer` 遮罩与隐藏的 `ContentLayer` 保持严密锁定。

### 3. Windows 直接启动无响应弹窗提示与超限参数原始标志保护（`Forterm.Studio/Program.cs`）

- 新增 `ScanRawFlags` 与 `ParseInitialPlan`：在 `Array.Clear(args)` 前扫描原始参数（兼容成对首尾引号与忽略大小写）中的 `--diagnose` / `--entry=diagnose` 与 `--entry=xshell` / `--entry=xftp`；即便参数超过 `128` 项或单项超过 `32,768` 字符触发 `LaunchPlan.Parse` 早退，带诊断标志时仍会立即输出诊断 JSON 并以退出码 `2` 退出而绝不进入 `StartBroker`，经 `xshell.exe` / `xftp.exe` 转发时也准确保留入口标识。
- 当 `StartBroker` 因现有实例未确认转交返回退出码 `4` 时：保留 `Console.Error.WriteLine(...)`，先清空 `args` 内存；新增 `ShouldShowWakeFailureBox`（综合 `fromLauncher` 与 `isDiagnose` 双重拦截），仅在 Windows 交互式桌面、直接启动 `Forterm.exe`（`initial.Entry == "forterm"` 且非 Launcher 转发、非 `--diagnose`）且未设置 `CI` / `FORTERM_NO_ERROR_BOX` 时，先调用 `TakeHiddenStart()` 消除隐藏启动标记，再以 60 秒上限的后台线程弹出 `MessageBoxW` 提示用户关闭无响应的旧进程（`--entry=xshell` / `xftp` 即使携带超限/畸形参数也绝不由 `Forterm.exe` 重复弹窗）。

### 4. 监控侧边栏顶部系统信息丰富化与 CPU 架构醒目徽标（`MonitorProbe.cs`、`MonitorViewModel.cs`、`MonitorView.axaml`）

- **单通道只读探针扩展（`MonitorProbe.cs`）**：
  - 保持单次独立只读 `exec` 命令不变量，在 `OS` 段增加 `/etc/kylin-release` / `/etc/system-release` / `/etc/redhat-release` 单行兜底（跳过 `os-release(5)` `#` 注释行，对 `NAME=""` / `VERSION=""` 空值键自动回退 `ID` / `VERSION_ID` / `"Linux"`，并在外部文件读取后的段头前置 `\n` 防无尾换行吞段），追加轻量 `SYS`（`uname -m/-r/-n`、容器环境标记、`lscpu` 前 48 行）与 `CPUINFO`（`/proc/cpuinfo` 前 48 行）段；
  - 新增不可变记录 `HostSystemInfo` 并以向后兼容属性挂载至 `MonitorSample.System`（保留原 11 参数位置构造函数签名与无 `SYS`/`CPUINFO` 旧样本 100% 兼容）；
  - 多架构 CPU 型号优先级提取（兼容 Intel / AMD / 海光 Hygon / 兆芯 Zhaoxin、麒麟 ARM64 鲲鹏 Kunpeng / 飞腾 Phytium `BIOS Model name` 与 `MIDR` `implementer + part` 兜底、龙芯 `LoongArch64`、申威 `sw_64`、RISC-V 及无 `lscpu` 的 BusyBox/Alpine 容器，严防将小写 `processor : 0` 或数字 `model : 85` 误识为型号），并对控制字符、超长字段、核数/频率边界及段行数上限（64 行）执行严格清洗。
- **结构化视图模型与 `280px` 窄栏三行自适应布局（`MonitorViewModel.cs`、`MonitorView.axaml`）**：
  - 新增 `OsDisplay`、`Architecture` / `HasArchitecture`、`DescribeArchitecture`、`HardwareLine` / `HasHardwareLine`（`CompactCpuModel` 商标去噪 + 物理核/超线程拓扑 + 虚拟化标识）、`RuntimeLine`（`CompactKernel` 去除与架构徽标重复的末尾 `.aarch64`/`.x86_64` 后缀 + 已运行时长 + 主机名 + 时区）与多行无截断悬停详情 `SystemTooltip`（当容器 LXCFS 配额或离线核使可见核数小于宿主机物理核总数时仅展示当前可见核数，避免多路乘积矛盾）；保留 `OsName` 与 `SystemLine` 兼容；
  - `MonitorView.axaml` 顶部升级为紧凑 `c:RowsPanel` 三行布局：第 1 行左列显示操作系统、右列 `Auto` 醒目展示 **CPU 架构徽标**（确保在 `280px` 默认窄栏与超长系统名下架构徽标 100% 完整可见绝不截断），第 2 行显示处理器型号与核/线程/虚拟化，第 3 行左列显示内核与运行时长、右列显示更新时间，整块区域悬停展示 `SystemTooltip`。

### 5. SFTP 滑动窗口并发流水线上传、`O(1)` 毫秒级元数据校验与全路径防卡死加固（`SftpFileStream.Forterm.cs`、`SafeTransfers.cs`、`FileActions.cs`、`RootFileActions.cs`）

- **`SftpFileStream` 增量扩展（`avalonia/vendor/SSH.NET/Sftp/SftpFileStream.Forterm.cs`、`avalonia/vendor/patches/sshnet-shared-transport.patch`）**：
  - **`CloseAsync(CancellationToken ct)` 与 `AbandonLocal()`**：通过锁维护单次幂等 `_closeTask`，首次进入即置 `_disposed = true; InvalidateReads()`（防止外层 `await using` / `DisposeAsync()` 落入 `CancellationToken.None` 的无界 `SSH_FXP_CLOSE`），并以 `CancellationToken.None` 发出 `SSH_FXP_CLOSE` 使后续用户取消后的 `grace` 二次等待共享同一在途关闭任务（零远端句柄泄漏）；通道已切断时由 `AbandonLocal()` 纯本地秒级释放；
  - **`GetOptimalWriteLength` 与 `WriteChunkAtAsync`**：按协商 `Channel.RemotePacketSize` 计算单包最佳写入长度（32 KiB 服务端自动得 `~32,739` 字节、64 KiB 服务端自动得 `~65,507` 字节，前置防止极端小包 `uint` 下溢并保留合法小包），`WriteChunkAtAsync` 先失效读缓存并刷出残余写缓冲，再在后台线程配 `.WaitAsync(ct)` 发送指定偏移 `SSH_FXP_WRITE`，防止 `RemoteWindowSize == 0` 同步阻塞打断超时与取消；
  - **`PrimeKnownReadLength(long knownLength, int maxPendingReads = 32)`**：在流起始位置（`_position == 0`）即使堡垒机禁用 `FSTAT`（`OpenAsync` 中 `attributes == null`），也为下载与远程校验精确注入已知文件长度与 `32` 并发上限，彻底杜绝向 EOF 之后狂发 `100` 个越界 `SSH_FXP_READ`。
- **`SafeTransfers` 滑窗流水线与向后兼容策略（`avalonia/src/Forterm.Core/SafeTransfers.cs`）**：
  - `TransferPolicy.Default` 保持 `WritePipelineDepth = 1`、`MetadataOnlyVerification = false`（冻结代 `Forterm.Desktop` 与 `Forterm.Tests` 行为 100% 不变）；新增 `TransferPolicy.StudioDefault`（`15s` 元数据、`30s` 空闲、`2h` 总超时、`WritePipelineDepth = 32`、`MetadataOnlyVerification = true`）；
  - **`CopyPipelinedAsync` 与 `UploadWithHashAsync`**：`32` 并发在途写块（`1~2 MiB` 飞行窗口，`ArrayPool<byte>.Shared` 零 GC 缓冲复用），单遍顺序读取本地源文件并同步流式计算 `IncrementalHash(SHA256)`，按服务端 `SSH_FX_OK` 单调汇报真实传输进度，内置服务端 ACK 空闲看门狗（连续超过 `IdleTimeout` 无进展立即切断挂死的 `SftpLease` 并抛 `TimeoutException`，不影响同连接上的 SSH 终端）；
  - **`O(1)` 毫秒级校验与快照**：新增 `CaptureLocalMetadata`（`< 1 ms`）与 `CaptureRemoteMetadataAsync`（仅 `LSTAT`，弹窗/入队前绝不下载远端已有大文件）；`MetadataOnlyVerification == true` 下 `"校验内容"` 阶段不再回读下载临时大文件（常规服务器通过句柄 `FSTAT` 核对落盘长度、属主/权限及路径一致性，`NO_FSTAT` / `HIDE_OPEN` 堡垒机在有界关闭后通过 `LSTAT` + 异步可取消 `SetPermissionsRawAsync` 核对长度、属主/权限与本地/远端快照未变，最后原子 `RenameRawAsync` 提交）；`DownloadAsync` 同样单遍流式下载并做 `O(1)` 本地 `LocalStamp` 与远端快照复核；
  - **全路径有界关流、改权限与异常保真**：新增 `CloseStreamBoundedAsync`、`CloseStreamOnCleanupAsync` 与 `RunBoundedMutationAsync`（正常服务端上用户取消给予短暂 `grace` 收束在途关闭/改权限请求以保持 `SftpLease` 存活并干净删除临时文件，仅服务端真挂死时切断通道；`CopyPipelinedAsync` 的 `finally` 统一取消并汇合全部 `inFlight` 写任务；`UploadContentAsync` / `DownloadAsync` 跟踪主异常，杜绝 `finally` 清理异常覆盖 `TimeoutException` / `OperationCanceledException`），`HashRemote` 注入 `PrimeKnownReadLength` 与单次读取 `IdleTimeout`。
- **Studio 文件服务与 Root 中转切换（`FileActions.cs`、`RootFileActions.cs`）**：
  - `FileActions` 与 `RootFileActions` 均切换为 `new SafeTransfers(TransferPolicy.StudioDefault)`；SFTP 上传/覆盖/文件夹打包上传与文件/文件夹下载全面改用 `CaptureLocalMetadata` + `CaptureRemoteMetadataAsync`（FTP 分支保持 `CaptureLocalAsync` 哈希校验不变，内置文本编辑器 `OpenTextAsync` / `SaveTextAsync` 保持 `<= 1 MiB` 双读精确内容哈希不变）；
  - `RootFileActions.UploadFilesAsync` / `UploadFolderAsync` 直接复用 `UploadWithHashAsync` 返回的单遍流式 SHA-256 交由 root 服务端 `sha256sum` 校验，消除多余的本地重复全文件哈希与 SFTP 回读。

### 6. 测试与实窗检查脚本扩展（`WakeUpTests.cs`、`MonitorTests.cs`、`FastUploadTests.cs`、`ssh_fixture.py`、`native-check.py`）

- 扩展 `avalonia/tests/Forterm.Studio.Tests/WakeUpTests.cs`（完整保留既有 7 项控制器唤醒端到端测试，新增 17 项 `0.4.0-alpha.34` 回归测试，共 24 项）：覆盖 `Normal → Minimized → Wake`、`Maximized → Minimized → Wake`、`-newwin` / `IsClosing` 窗口分流与初始主窗口关闭后的存活窗口通知、`EnsureOnScreen` 多显示器（含左侧负 X 与上方负 Y 副屏）保留、高 DPI（`1.5x`）与屏幕外/RDP 缩小救援、`OwnedWindows` 联动还原、`AppLock` 锁屏最小化唤醒保持锁定、`InstanceBroker` `allowForeground: true/false` 转发兼容、`ShouldShowWakeFailureBox` 门控条件，以及超长（`> 32,768` 字符）/ 超多（`> 128` 项）参数下 `--entry=xshell`/`xftp` 防双重弹窗与真进程 `--diagnose` 退出码 `2` 早退（兼容 Windows `CreateProcessW` 32,767 字符上限与 `testhost.exe` `DOTNET_ROOT` 探测）。
- 扩展 `avalonia/tooling/native-check.py`：
  - 子进程环境默认注入 `FORTERM_NO_ERROR_BOX=1`，避免本地交互式 Windows 桌面排障时被错误提示框阻塞；
  - 跨平台（macOS + Windows）：在主实例运行期间无参数启动二次 `Forterm(.exe)`，验证其以退出码 `0` 结束且全局仍只有 1 个 `Forterm` 主进程；
  - Windows 真窗口分支：验证 `SW_MINIMIZE` 最小化（`IsIconic == True`）后无参数启动 `Forterm.exe` 自动还原为非最小化（`!IsIconic`），再验证最大化后最小化再无参数启动 `Forterm.exe` 自动还原回最大化（`!IsIconic && IsZoomed`），随后恢复普通窗口尺寸继续鼠标与菜单检查。
- 扩展 `avalonia/tooling/ssh_fixture.py` 与 `avalonia/tests/Forterm.Studio.Tests/MonitorTests.cs`（新增 3 项综合测试）：合成探针补充 `SYS` 架构/内核/主机名与 `lscpu` 拓扑数据；单测与无头布局测试覆盖麒麟 ARM64（`lscpu` / `BIOS Model name` / `MIDR` 兜底与 `.aarch64` 内核后缀精简）、x86_64 双路超线程 + KVM、龙芯 `loongarch64` / BusyBox Docker 容器、旧样本兼容与恶意超界清洗，以及 `280px` 默认窄栏下 `ArchBadge` 完整可见无溢出断言，刷新 `workspace-monitor.png`。
- 扩展 `avalonia/tooling/ssh_fixture.py`（新增 `sftpReads` / `sftpReadBytes` / `sftpReadOpens` / `sftpWrites` / `sftpFileCloses` / `openWriters` / `maxInFlightWrites` 统计、`seed-bytes`、`FIXTURE_WRITE_DELAY_MS` 并发乱序延迟模拟及 `FIXTURE_HANG_ON=write|close|read` 堡垒机挂死故障注入）并新增 `avalonia/tests/Forterm.Studio.Tests/FastUploadTests.cs`（共 16 项测试）：覆盖常规服务器及 `NO_FSTAT=1` / `NO_FSTAT=written` / `HIDE_OPEN=1` 堡垒机覆盖既有大文件上传 **`sftpReads == 0` 零回读铁证断言**、`3.5 MiB + 17 B` 非对齐并发延迟块拼接 SHA-256 一致性与单调进度及传输途中本地篡改拦截、`write` / `close` / `read` 挂死 `< 3s` 超时退出且不卡死 `DisposeAsync` 并保持同 `SharedSshSession` 交互式终端存活、`NO_FSTAT` 下载预读边界约束、Studio 下载单文件仅读取远端 `1` 遍验证、上传途中及 `"校验内容"` 阶段用户主动取消保持 `SftpLease` 存活且零句柄/临时文件残留并立即复用成功，以及 `0` 字节空文件新建上传/覆盖上传/下载验证。

## 改动范围

- Vendor（`avalonia/vendor/SSH.NET`、`avalonia/vendor/patches`）：
  - `Sftp/SftpFileStream.Forterm.cs`：增量新增幂等 `CloseAsync(CancellationToken)`、`AbandonLocal`、`GetOptimalWriteLength`、`WriteChunkAtAsync`、`PrimeKnownReadLength`（未改动 `SSH.NET` 原有核心源码文件），同步重新生成并逐字节核对 `patches/sshnet-shared-transport.patch` 对应段。
- Core（`avalonia/src/Forterm.Core`）：
  - `InstanceBroker.cs`：`StartAsync` 末尾新增可选 `bool allowForeground = false` 及 Windows 命名管道服务端 PID 前台授权；
  - `SafeTransfers.cs`：`TransferPolicy` 新增 `WritePipelineDepth`、`MetadataOnlyVerification` 与 `StudioDefault`，实现 `CopyPipelinedAsync`、`UploadWithHashAsync`、`CaptureLocalMetadata`、`CaptureRemoteMetadataAsync`、`CloseStreamBoundedAsync`、`CloseStreamOnCleanupAsync` 及 `HashRemote` 防卡死加固。
- Launcher（`avalonia/src/Forterm.Launcher`）：
  - `Program.cs`：Windows 下启动 `Forterm.exe` 后调用 `AllowSetForegroundWindow`。
- Studio（`avalonia/src/Forterm.Studio`）：
  - `Forterm.Studio.csproj`、`StudioPaths.cs`：版本号升至 `0.4.0-alpha.34`；
  - `Program.cs`：`StartBroker` 启用 `allowForeground: true`，新增 `ScanRawFlags` / `ParseInitialPlan` 识别超限原始参数下的诊断与入口标志，新增退出码 4 交互式直接启动弹窗提示与 `ShouldShowWakeFailureBox`；
  - `App.axaml.cs`：抽取 `FindLiveWindow`、`RouteLaunch`、`ReportWakeFailure`；
  - `Views/MainWindow.axaml.cs`：跟踪 `stateBeforeMinimize`，实现 `Wake()`、`EnsureOnScreen(...)`、附属窗口还原与 Win32 非永久置顶抬升，`Closed` 同步置 `IsClosing = true`；
  - `Services/MonitorProbe.cs`、`ViewModels/MonitorViewModel.cs`、`Views/MonitorView.axaml`：采集并解析 CPU 架构、内核、主机名、多架构处理器型号、核/线程拓扑与虚拟化信息，升级监控栏顶部三行系统信息与 CPU 架构徽标展示；
  - `Services/FileActions.cs`、`Services/RootFileActions.cs`：切换至 `TransferPolicy.StudioDefault`，SFTP 上传与下载全面采用 `O(1)` 元数据快照与单遍流式哈希上传。
- 测试与工具（`avalonia/tests/Forterm.Studio.Tests`、`avalonia/tooling`）：
  - `Forterm.Studio.Tests.csproj`：版本号升至 `0.4.0-alpha.34`；
  - `WakeUpTests.cs`：保留既有 7 项端到端测试，新增 17 项单实例与窗口唤醒回归测试（共 24 项）；
  - `MonitorTests.cs`、`FastUploadTests.cs`、`tooling/ssh_fixture.py`：补充合成 `SYS` 监控数据与 3 项多架构解析/布局测试（`MonitorTests` 共 8 项），补充 SFTP 读写/句柄关闭计数与延迟/挂死注入及 16 项流水线极速上传、零回读校验、取消存活、空文件与防卡死测试（`FastUploadTests` 共 16 项）；
  - `tooling/native-check.py`：注入 `FORTERM_NO_ERROR_BOX=1`，新增无参数二次启动检查及 Windows 最小化/最大化最小化唤醒真窗口检查。
- `Forterm.Desktop`、Electron、Go `native/` 均未改动。

## 验证

- **三工程零警告构建**：
  - `Forterm.Studio` 构建：**0 警告、0 错误**；
  - `Forterm.Launcher` 构建：**0 警告、0 错误**；
  - `Forterm.Desktop` 构建：**0 警告、0 错误**。
- **单元与无头测试（macOS，Debug）**：
  - Studio 测试总数增至 **928 项**（较 alpha.33 的 892 项新增 36 项：单实例唤醒 17 项 + 监控系统信息与架构徽标 3 项 + SFTP 并发流水线上传/零回读校验/取消存活/空文件/防卡死 16 项）；
  - `Alpha16Tests | Alpha17Tests | TransferSpeedTests | FileWorkspaceTests | EditorAndAdvancedFileTests | RootRelayTests | FastUploadTests` 全部通过（失败 0，跳过 0）；
  - `MonitorTests | Alpha7Tests | Alpha7ReviewTests | ParityTests` 全部通过（失败 0，跳过 0）；
  - `WakeUpTests | EntryChainTests | Alpha9Tests | EvidenceRenderTests` 共 **41 项全部通过**（其中 `WakeUpTests | EntryChainTests | Alpha9Tests` **38 项全部通过**，失败 0，跳过 0）；
  - `Forterm.Tests` 的 `SafeTransferTests | RemoteTextTests | FtpTests | TransportTests` 及 `LaunchTests | CoordinatorTests` 全部通过（失败 0，跳过 0），确认 `Forterm.Core` 与 `SftpFileStream.Forterm.cs` 增量扩展对 `Forterm.Desktop` 零回归。
- **截图**（无头软件渲染，不是真窗口）：刷新生成 `avalonia/evidence/studio-0.4.0-alpha.34/`（共 93 张 PNG）。
- **Mac 入口核验**（`artifacts/studio-0.4.0-alpha.34-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.34"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件，与 `studio-0.4.0-alpha.34-win-x64` 的 247 个发布文件加 43 个许可证文件逐字节一致；
  - Windows NSIS 安装包含 290 个文件，`makensis` 零警告生成；
  - 三个 `0.4.0-alpha.34` 发布包及保留的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
- **DMG 核验**：
  - `hdiutil verify` 通过；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（本机 `/Applications/Forterm Studio.app` 未在运行时已通过 `ditto` 保留扩展属性签名同步更新至 `0.4.0-alpha.34` 并通过 `codesign --verify --deep --strict`，核验后已卸载挂载卷）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.34`、`CFBundleVersion` 为 `0.4.0.34`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口与二次唤醒核验（打包产物）**：
  - `tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.34-osx-arm64 --out ../test-results/studio/native-alpha34` **13 项全部通过**（含新增的无参数二次启动 `Forterm` 转交唤醒退出码 `0` 且全局仅保留 `1` 个主进程检查）。
- **敏感信息扫描**：新增与修改源码、测试及交付文档均不含任何真实内网/公网 IP、主机名、账号、密码、令牌或私钥。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.34-windows-x64.zip`（53,212,182 字节） | `aa1a84c7aafbb7e9504abcea173c9c8d3d5cf70e41d8a2fbd3cf902e55a3fdb1` |
| `release/Forterm-Studio-0.4.0-alpha.34-windows-x64-setup.exe`（38,642,560 字节） | `18af3bd4437d395d596a453cd18d3636da259460de569f4f4e57216798a652d0` |
| `release/Forterm-Studio-0.4.0-alpha.34-macos-arm64.dmg`（49,992,114 字节） | `fe093090c78eaeeda9f59a75d4d80e83a0dc6cd58cb27deb7dca77c2c7948cd6` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.34-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.34-osx-arm64/`
- 当前交付状态：**单实例窗口唤醒、监控栏系统信息/CPU 架构徽标与 SFTP 滑窗并发上传/`O(1)` 毫秒级校验/堡垒机防卡死三项功能均已经独立代码审查闭环（Approved），本地三端发布包已重新编译刷新并完成全套校验，本机 `/Applications/Forterm Studio.app` 已同步更新；尚未提交、推送、运行 Windows CI 或发布 GitHub Release（待用户确认授权）**。
- 按保留规则，在本版全部产物校验通过后，已清理由本地未发行版本 `0.4.0-alpha.33` 产生的旧构建目录、旧无头截图、旧原生测试输出及 `release/Forterm-Studio-0.4.0-alpha.33-*` 文件；`release/` 下 Electron `0.1.7` 全部产物与 `docs/STUDIO-ALPHA32-DELIVERY.md`、`docs/STUDIO-ALPHA33-DELIVERY.md` 完好保留。

## 未做 / 未验证

- **尚未提交推送、尚未运行本版的 Windows CI（含 Windows 真窗口 `SW_MINIMIZE` / `SW_MAXIMIZE → SW_MINIMIZE` 唤醒自动化检查），尚未发布 GitHub Release**。
- **尚未在用户 Windows 实机（含 RDP 远程桌面会话）与真实门户上复测**：本版 Windows `AllowSetForegroundWindow` / `GetNamedPipeServerProcessId` / `ShowWindow(SW_RESTORE)` / `RaiseWin32Window` 及退出码 4 `MessageBoxW` 路径已完成交叉编译、跨平台路由/几何无头单测与代码审查验证，待 Windows CI 与 Windows 实机验证。
- alpha.32、alpha.33 及更早版本列出的其余未做与未验证事项仍在：云安宝 `HTTP 400` 修复与深信服无租户 `is_no_pass` 预设账号目标凭据联动均待连接真实门户验证；安装包与 DMG 无正式开发者签名。
