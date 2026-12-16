# Forterm Studio 0.4.0-alpha.35 交付说明（2026-12-15 / 12-16）

## 背景

在 `0.4.0-alpha.34` 发布后，用户反馈两项实际使用问题：

1. **单大文件 SFTP 上传依然很慢**：
   - `SSH.NET` 异步连接 `ConnectorBase.SocketConnectAsync`（Studio 所有 SSH/SFTP 连接均经此建立）将 TCP 套接字的 `SendBufferSize` 与 `ReceiveBufferSize` 硬编码锁死为 `2 * 68536`（仅 `137,072` 字节，约 `134 KiB`），在高延迟或堡垒机链路上直接将内核 TCP 发送窗口上限卡在几 MB/s，且在 Windows 上显式设置小 `ReceiveBufferSize` 会关闭系统 TCP 接收窗口自动调优；
   - `alpha.34` 的 `CopyPipelinedAsync` 采用 32 路并发 `Task.Run(() => _session.RequestWriteAsync(...))` 争抢同步 `Channel.SendData`。一旦远端或堡垒机分配的 SSH 通道窗口（`RemoteWindowSize`）暂时耗尽，1 个线程池工作线程在持有 `_sendDataLock` 的状态下同步阻塞于 `WaitOnHandle`，其余多达 31 个工作线程同步阻塞在锁外，在 4~12 核客户端上引发严重的 `.NET ThreadPool` 饥饿（拖慢本地文件异步读取与 `SSH_FXP_STATUS` 确认回调），同时导致数千次乱序偏移的 `SSH_FXP_WRITE` 发往堡垒机与远端磁盘，且每块存在二次内存拷贝与 `1 MiB` 飞行窗口上限。
2. **文件树点击交互存在多处缺陷**（保持双击展开目录）：
   - 快速点击或双击左侧展开箭头（`>`）时，`WorkspaceView.axaml.cs` 的 `e.Source is not ToggleButton` 漏判了 `StudioChevron` 模板内部的图标/边框元素，在 `ToggleButton` 切换两次后触发第三次额外翻转，导致展开/收起状态错乱；
   - 文件行模板 `Grid` 缺少 `Background="Transparent"` 且 `PART_HeaderPresenter` 未横向拉伸，导致文件名右侧大片空白区域存在命中与悬停盲区；
   - 整行透明背景补齐后，默认贴指针下方弹出且 `IsHitTestVisible="True"` 的 `ToolTip` 会遮盖紧邻下一行并拦截鼠标点击，造成“悬停后点下一行第一次没反应、要点两次才选中”；
   - 左键点击文件树下方空白区域不会像右键那样取消选中回到根目录 `/`；
   - `"空目录"`、`"加载中…"` 等占位行被选中时呈现与实体文件相同的实心绿底高亮，右键点击占位行时若此前选中了其他文件未能切回该空目录，且切换会话再切回或重展开时残留的 `placeholder.IsSelected = true` 会把选中项抢回占位行。

上一版是 `docs/STUDIO-ALPHA34-DELIVERY.md`（已提交推送 `9a0133b`，Windows CI run `48048037216` 第一次运行即全部通过，已发行为 GitHub 预发行版 `studio-v0.4.0-alpha.34`）。

## 改了什么

### 1. SFTP 单发送者顺序异步通道管线、4 MiB 飞行窗口与套接字缓冲解限（`SSH.NET`、`Forterm.Core`）

- **解除 TCP 套接字 `134 KiB` 缓冲限制（`avalonia/vendor/SSH.NET/Connection/ConnectorBase.cs`、`avalonia/src/Forterm.Core/JumpProxy.cs`）**：
  - `ConnectorBase` 抽取 `RaiseSocketBuffers` 统一供 `SocketConnect` 与 `SocketConnectAsync` 调用：`SendBufferSize` 只升不降提至 `4 MiB`（系统受限时回退 `1 MiB`）；Windows 上保留系统默认 `ReceiveBufferSize` 以维持 Winsock TCP 接收窗口自动调优，非 Windows 平台只升不降提至 `4 MiB`（回退 `1 MiB`）；
  - `JumpProxy` 对跳板本地回环转发套接字启用 `NoDelay = true` 并将收发缓冲提升至至少 `1 MiB`。
- **SSH 通道异步非阻塞窗口等待与跨包半帧保护（`Channel.cs`、`IChannel.cs`、`SubsystemSession.cs`、`ISftpSession.cs`、`SftpSession.cs`、`SftpFileStream.Forterm.cs`）**：
  - `Channel` 以 `SemaphoreSlim _sendDataGate = new(1, 1)` 统一串行化同步 `SendData`、`SendAvailable` 与新增的异步 `SendDataAsync`，保证同一 SFTP 通道上的传输写块、目录浏览与保活报文绝不发生跨消息字节交错；
  - `SendDataAsync` 在 `RemoteWindowSize == 0` 时通过 `_serverWindowSizeLock` 保护的异步等待源挂起，**零线程池线程同步阻塞**；若跨包分片中途（`sent > 0`）遇到取消，给予 `1000 ms` 宽限发完当前报文尾片，仍未发完则调用 `EndAfterPartOfMessage` 主动关闭通道，严防半截 SFTP 帧残留在存活通道上；
  - `SftpSession.QueueWriteAsync` 与 `SftpFileStream.QueueWriteChunkAtAsync` 直接将调用方 `ReadOnlyMemory<byte>` 一次性写入池化 `SftpWriteRequestBuffer` 并发出，异常时清理 `_requests`，发出后立即归还缓冲并返回等待 `SSH_FXP_STATUS` 的 `Task`；`SubsystemSession` 共享 `WhenOver()` 避免高并发下等待句柄膨胀。
- **单发送者严格顺序流水线与 SFTP 保活/后台释放加固（`SafeTransfers.cs`、`SharedSshSession.cs`）**：
  - `TransferPolicy.StudioDefault.WritePipelineDepth` 提至 `128`（结合单包大小限制最大在途字节 `4 MiB`；`TransferPolicy.Default` 保持 `WritePipelineDepth = 1`、`MetadataOnlyVerification = false`，冻结代 `Forterm.Desktop` 零变化）；
  - `UploadWithHashAsync` 以 `256 KiB` 缓冲和 `FileOptions.Asynchronous | FileOptions.SequentialScan` 打开本地文件；`CopyPipelinedAsync` 改为单一发送任务复用单块 `readScratch`，严格按文件偏移 `0, chunkSize, 2*chunkSize...` 顺序发送（乱序写降为 `0`），新建文件元数据校验省去一次重复 `FSTAT`；
  - `SftpLease.Heartbeat` 在通道最近刚收到服务端传输应答时跳过冗余 `LSTAT` 探活，避免高带宽满载流水线因排队超过 `8s` 误杀健康文件通道；新增 `SftpLease.DisposeInBackground()`，在对端底层套接字假死遗留发送者（`leftBehind == true`）时于调用线程同步置位 `IsAvailable = false` 与 `Closed` 取消态，仅将可能阻塞的底层关闭移交后台线程。

### 2. 文件树点击、空白区取消选中、占位行状态与悬停提示防遮挡（`Forterm.Studio`）

- **展开箭头快速双击防三次翻转与整行命中一致（`WorkspaceView.axaml.cs`、`WorkspaceView.axaml`、`ControlThemes.axaml`）**：
  - `WorkspaceView.axaml.cs` 新增 `IsOnChevron` 沿视觉父链向上检查至 `TreeViewItem`，点击或快速双击展开箭头内部任意几何元素均不会再触发 `tree.DoubleTapped` 的第三次翻转；
  - `WorkspaceView.axaml` 文件树行 `<Grid>` 增加 `Background="Transparent"`，`ControlThemes.axaml` 的 `PART_HeaderPresenter` 增加 `Background="Transparent"` 与 `HorizontalAlignment="Stretch"`，使文件名右侧空白区与左侧缩进区的单击、双击、右键、拖放及悬停提示一致生效。
- **`ToolTip` 不拦截点击且在文件栏右侧居中弹出（`Controls.axaml`、`WorkspaceView.axaml`）**：
  - `Controls.axaml` 新增全局 `<Style Selector="ToolTip"><Setter Property="IsHitTestVisible" Value="False"/></Style>`；
  - `WorkspaceView.axaml` 文件行 `<Grid>` 设置 `ToolTip.Placement="Right" ToolTip.HorizontalOffset="14" ToolTip.VerticalOffset="0"`（符号链接图标设为右侧 `HorizontalOffset="8" VerticalOffset="0"`），越过行外边距与左分割条并与当前行垂直居中，避免悬停弹出提示后遮挡或吞掉紧邻下一行的点击。
- **左键点击空白区回根目录与占位行状态修复（`WorkspaceView.axaml.cs`、`WorkspaceViewModel.cs`、`FileNodeViewModel.cs`、`Controls.axaml`）**：
  - 左键（无修饰键）或右键点击 `FileTree` 下方空白区域（排除 `ScrollBar`）统一调用 `SelectNothing()` 回到根目录 `/`；
  - 右键点击 `"空目录"` 等占位行时统一将当前目录切至其所属空目录且 `HasSelection = false`（不再残留作用于此前选中的其他文件）；
  - `WorkspaceView.axaml` 为 `TreeViewItem` 绑定 `Classes.placeholder="{Binding IsPlaceholder}"`，`Controls.axaml` 将占位行焦点态覆盖为柔和 `St.Hover` 背景与 `St.TextDim` 文字（不再显示实心绿底）；`WorkspaceViewModel` 与 `FileNodeViewModel` 跟踪并及时清理 `restingPlaceholder.IsSelected`，彻底消除切换会话或收起重展开后占位行抢回选中的问题，同时完整保留上下方向键穿越空目录的键盘导航。

## 独立代码审查记录

本版共执行 2 轮独立代码审查，检出问题均已修复闭环（最终结论 **`Approved`**）：

1. **第 1 轮独立审查**：
   - **[Medium] 文件树整行透明背景下 `ToolTip` 遮挡相邻行并拦截点击**：整行可命中后悬停满 `700ms` 弹出的默认提示贴指针下方覆盖下一行且 `IsHitTestVisible="True"`，会吞掉随后的第一次点击；已通过全局 `ToolTip` `IsHitTestVisible="False"` + 文件行右侧居中弹出 + 真实命中测试闭环。
   - **[Medium] `CopyPipelinedAsync` 遗留发送者（`leftBehind == true`）时异步 `Task.Run(source.Dispose)` 可见性竞态**：返回瞬间 `source.IsAvailable` 仍短暂为 `true`，可能导致外层清理多等 `3s`；已新增 `SftpLease.DisposeInBackground()` 在当前线程同步置位关闭状态并补充确定性阻塞闸门单测闭环。
2. **第 2 轮独立审查（复审）**：
   - 逐项复核确认第 1 轮两项问题及新增测试均已彻底闭环，全量 26 个源码/补丁/测试文件无新缺陷，`sshnet-shared-transport.patch` 逐 hunk 零误差，冻结代零改动，审查结论 **`Approved`**。

## 改动范围

- Vendor（`avalonia/vendor/SSH.NET`、`avalonia/vendor/patches`）：
  - `Connection/ConnectorBase.cs`、`Channels/IChannel.cs`、`Channels/Channel.cs`、`SubsystemSession.cs`、`Sftp/ISftpSession.cs`、`Sftp/SftpSession.cs`、`Sftp/SftpFileStream.Forterm.cs`、`SftpClient.cs`，并同步更新 `patches/sshnet-shared-transport.patch`。
- Core（`avalonia/src/Forterm.Core`）：
  - `SafeTransfers.cs`、`SharedSshSession.cs`、`JumpProxy.cs`。
- Studio（`avalonia/src/Forterm.Studio`）：
  - `Forterm.Studio.csproj`、`StudioPaths.cs`（版本号升至 `0.4.0-alpha.35`）；
  - `Themes/ControlThemes.axaml`、`Themes/Controls.axaml`、`Views/WorkspaceView.axaml`、`Views/WorkspaceView.axaml.cs`、`ViewModels/WorkspaceViewModel.cs`、`ViewModels/FileNodeViewModel.cs`。
- 测试与工具（`avalonia/tests`、`avalonia/tooling`）：
  - `Forterm.Studio.Tests/Forterm.Studio.Tests.csproj`、`FastUploadTests.cs`、`FileTreeClickTests.cs`（新增）、`TestSupport.cs`；
  - `Forterm.Tests/SafeTransferTests.cs`；
  - `tooling/ssh_fixture.py`。
- `Forterm.Desktop`、Electron、Go `native/` 均未改动。

## 验证

- **三工程零警告构建**：
  - `Forterm.Studio`、`Forterm.Launcher`、`Forterm.Desktop` 增量构建均为 **0 警告、0 错误**。
- **单元与无头测试（macOS，Debug）**：
  - Studio 测试总数增至 **963 项**（`FastUploadTests` 29 项 + 新增 `FileTreeClickTests` 25 项共 **54/54 全部通过**；关联传输/文件树/界面筛选集 **167/167 全部通过**，无 `Catastrophic`）；
  - `Forterm.Tests` 全套 **249/249**（叠加新增 `DisposeInBackground` 闸门单测后共 **250 项**，核心传输与心跳回归 **24/24**）全部通过，确认共享层改动对 `Forterm.Desktop` 零回归。
- **回环延迟代理吞吐实测（192 MiB 单文件，Release）**：
  - `30 ms RTT / 2 MiB 窗口`：由 `alpha.34` 的 `~29.6 MiB/s` 提升至 **`~55.5 MiB/s`**；
  - `100 ms RTT / 2 MiB 窗口`：由 `~9.1 MiB/s` 提升至 **`~17.1 MiB/s`**；
  - `100 ms RTT / 16 MiB 窗口`：由 `~9.1 MiB/s` 提升至 **`~30.6 MiB/s`**；`SSH_FXP_WRITE` 乱序写次数从数千次降至 **`0`**。
- **截图**（无头软件渲染，不是真窗口）：`EvidenceRenderTests` 3/3 通过，刷新生成 `avalonia/evidence/studio-0.4.0-alpha.35/`（共 95 张 PNG）。
- **Mac 四入口核验**（`artifacts/studio-0.4.0-alpha.35-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.35"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件（0 个 `.pdb`），与 `studio-0.4.0-alpha.35-win-x64` 发布文件加 `licenses/` 逐字节一致；
  - Windows NSIS 安装包含 290 个文件，`makensis` 零警告生成；
  - 三个 `0.4.0-alpha.35` 发布包及保留的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
- **DMG 核验**：
  - `hdiutil verify` 通过；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（本机 `/Applications/Forterm Studio.app` 未在运行时已通过 `ditto` 同步更新至 `0.4.0-alpha.35` 并通过 `codesign --verify --deep --strict`，核验后已卸载挂载卷）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.35`、`CFBundleVersion` 为 `0.4.0.35`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口与二次唤醒核验（打包产物）**：
  - `tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.35-osx-arm64 --out ../test-results/studio/native-alpha35` **13/13 全部通过**。
- **敏感信息扫描**：新增与修改源码、补丁、测试及交付文档均不含任何真实内网/公网 IP、主机名、账号、密码、令牌或私钥。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.35-windows-x64.zip`（53,219,160 字节） | `8afad9d9d5ee8a35f36a82c1f46f94a18eadbfa9f20af1b0725bd64034caa64c` |
| `release/Forterm-Studio-0.4.0-alpha.35-windows-x64-setup.exe`（38,639,990 字节） | `45cd3eee276d498907e72a1e5fdbfef073abb349acbcd2d3d2f40faa6fd90ccf` |
| `release/Forterm-Studio-0.4.0-alpha.35-macos-arm64.dmg`（50,306,801 字节） | `2a8233d9da78f87014da848aa836148a1ecf5ff5ed7b984c77c4ac472d9f442c` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.35-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.35-osx-arm64/`
- 当前交付状态：**已完成两轮独立代码审查闭环（Approved）与本地三端发布包构建核验；未单独提交推送，全部代码与测试已并入 `0.4.0-alpha.36`（其本地构建包在 `0.4.0-alpha.36` 打包核验通过后已按保留规则清理）**。
- 按保留规则，在本版全部产物校验通过后，已删除上一版 `0.4.0-alpha.34` 的两个构建目录（`studio-0.4.0-alpha.34-osx-arm64`、`studio-0.4.0-alpha.34-win-x64`）与 6 个本地发布包及 `.sha256` 文件；`release/` 下 Electron `0.1.7` 全部产物与历史交付文档完好保留。

## 未做 / 未验证

- **尚未提交推送、尚未运行本版的 Windows CI，尚未发布 GitHub Release**。
- **尚未在 Windows 10/11 实机与真实堡垒机上复测**：实际上传峰值仍受具体堡垒机分配的 SSH 通道窗口上限约束；当文件栏占满窗口最右边缘贴紧屏幕右边界时，Windows 原生 `ToolTip` 独立弹窗回退行为待真机实测。
- 更早版本列出的其余未做与未验证事项仍在；安装包与 DMG 无正式开发者签名。
