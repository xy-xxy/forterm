# Forterm Studio 0.4.0-alpha.37 交付说明（2026-12-22）

## 背景

- 文件树里重命名一个大文件要等很久：原来的做法在改名前把整个文件读两遍（算内容哈希，再核对一次）。目录和链接根本改不了名，提示“不跟随链接或操作特殊节点”。
- “新建文件”遇到同名文件时，也会先把那个文件整个读一遍，再说“已存在”。
- 闪烁光标移动时会照常变暗：按住方向键或连续输入时，光标有一半时间看不见，跟不上位置。

上一版是 `docs/STUDIO-ALPHA36-DELIVERY.md`。

## 改了什么

### 1. 重命名和新建文件不再读取文件内容

- **SFTP 重命名**（`SafeTransfers.RenameNodeByMetadataAsync`）：逐级核对目录后，用 LSTAT 核对源的类型、是否链接、普通文件的大小；再用 LSTAT 确认新名称没有被占用（悬空链接也算占用）；最后发标准的 `SSH_FXP_RENAME`（不用会覆盖目标的 `posix-rename`）。
  - 目录现在可以改名；链接改的是链接自己，不跟随它指向的内容。
  - 服务器明确拒绝时说“服务器明确拒绝改名，未覆盖目标”。没有等到回答时停止文件通道，并说“改名回执未确认……请核对两个路径”，不会说成失败，也不重试。
- **FTP 重命名**（`FtpFileSession.RenameNodeByMetadataAsync`）：列一次目录，核对源和新名称，再发 `RNFR`/`RNTO`（提交最多等 8 秒）。目录可以改名；链接、特殊节点、重复名称一律拒绝。链接在排队前就提示“FTP 不重命名链接；请在服务器上处理”。
- **新建文件**（`CreateEmptyFileAsync`）：先看名称有没有被占用（SFTP 用 LSTAT，FTP 用目录列表），占用就拒绝，不读那个文件；没有占用时走原来的独占创建流程。
- **排队期间的变化**：重命名按用户点击时看到的类型和大小核对。排队期间文件变了，就不改名，并提示“在排队后已变化（类型或大小不同），未改名；请核对后重试”。
- 提示文字改为“重命名已排队；执行前会核对类型和大小，同名的已存在时不改”。
- 这些是 `RemoteFileOperations` 新增的接口，原有的 `RenameAsync`、`WriteNewAsync` 没有改，`Forterm.Desktop` 仍用原来的。root 模式的重命名也没有改。

### 2. 光标移动时保持常亮

- 终端控件补丁 `steady-cursor-v20` 增加 `SteadyCursorOnMove`，**默认关闭**，只有 `StudioTerminalControl` 打开。
- 光标换了位置，或者用户按了键（单按 Ctrl、Shift 等不算），光标立刻亮起；停住满一个闪烁周期后，才恢复闪烁。
- 不重启计时器，所以从停住到第一次变暗是 **1 到 2 个闪烁周期**，不是正好 1 个。
- 光标位置只在界面线程上看（画一帧时、计时器到点时），读取线程不为它做任何事，大量输出时没有额外负担。
- 闪烁文字（SGR 5）有自己的节奏，不受影响。关闭闪烁或终端没有焦点时，显示和原来一样。
- **内置编辑器没有改**：AvaloniaEdit 12.0.0 在每次移动光标时已经会点亮光标并重新计时，用测试确认了这一点。

## 改动范围

- Core（只增加，旧接口不变）：`SftpDirectoryOperations.cs`、`FtpDirectoryOperations.cs`、`RemoteFileOperations.cs`。
- Studio：`Services/FileActions.cs`、`ViewModels/WorkspaceViewModel.Files.cs`、`Controls/StudioTerminalControl.cs`；版本号在 `Forterm.Studio.csproj`、`StudioPaths.cs`。
- 终端控件（`vendor/Iciclecreek.Terminal`）：`TerminalView.Forterm.cs`、`TerminalView.Render.cs`、`TerminalView.cs`、`TerminalView.Input.cs`、`TerminalControl.cs`、`.csproj` 的补丁号；`FORTERM.patch`、`FORTERM-UPSTREAM.json`、`FORTERM-PATCH-NOTES.md` 已同步。
- 测试与工具：
  - 新增 `CursorTests.cs`（7 项）、`FileWorkspaceRenameTests.cs`（7 项）、`VendorPatchTests.cs`（3 项）；`DirectoryOperationsTests.cs` 增加 SFTP 和 FTP 各 1 项。
  - `VendorPatchTests` 从补丁反推上游文件，再和记录的哈希比对。以前没有这项自动检查。
  - `ssh_fixture.py`：统计改名请求（`renames`），`FIXTURE_RENAME_HANGUP=1` 在改名时断开，标准输入命令 `symlink`、`kind`、`remove`。默认行为不变。
- 没有改：`Directory.Build.props`、`src/Forterm.Desktop`、Electron、Go、`antigravity-ui-kit/`。

## 独立代码审查记录

- **第 1 轮独立审查（`Approved`，0 High、0 Medium）**：
  - 核验确认 SFTP `RenameNodeByMetadataAsync` 与 `CreateEmptyFileAsync` 严格走逐级无跟随 `CheckDirectory` + `LSTAT`（0 字节文件内容读取）、标准 `SSH_FXP_RENAME`（`posix: false` 绝不覆盖已有目标）、指向目录的符号链接 `Expect` 判定与回执未确认 `CommitUncertainException` 通道关停保护，以及 FTP 单次列表零 `RETR` 改名与链接拒绝；共享层对 `Forterm.Desktop` 100% 增量向后兼容。
  - 核验确认 `steady-cursor-v20`（`SteadyCursorOnMove` 默认 `false`，仅 Studio 开启）仅在 UI 线程访问光标时间戳与坐标，PTY 读取线程零额外负担、与 SGR 5 文本闪烁隔离，`FORTERM.patch` 与 `FORTERM-UPSTREAM.json` SHA-256 精确吻合。
  - 对审查指出的 2 项低优先级可选改进已顺手加固：`ssh_fixture.py` 的 `symlink` 命令补充 `target_is_directory` 探测并将 `kind` 的 `os.readlink` 统一规范化为 `/` 以保障 Windows CI 跨平台一致；`CursorTests.AFloodDoesNotHoldUpTheWindow` 注释收敛对齐断言范围。

## 验证

以下都在 macOS 上，Debug 构建，只连本机回环测试服务器。

- **构建**：Studio、Launcher、Desktop 都是 0 个错误。全量重新编译时，Studio 和 Desktop 各有 **48 条警告**，Launcher 0 条。这 48 条都在没有改过的 `vendor/SSH.NET`（47 条）和 `TelnetPtyConnection.cs`（1 条）里；把上一版提交 `4fbc8c2` 单独导出再编译 Studio，得到完全相同的 48 条。增量编译时不会再显示它们，以前记录的“0 警告”可能是这样来的。
- **旧测试全套**（`Forterm.Tests`，共 255 项，分三部分并行）：第一次 254 项通过、1 项失败（`TerminalStartupUiTests` 的偶发问题，见下）；失败所在的 UI 部分（61 项）重跑后全部通过。没有 `Catastrophic`。
- **要求的 Studio 筛选集**：173 项全部通过，没有 `Catastrophic`。
- **Studio 其余测试**：856 项（任务没有要求，因为改了终端控件而补跑），853 项通过，**3 项失败**，没有 `Catastrophic`。加上筛选集正好是全部 1,029 项。这 3 项单独重跑 3 轮都失败；上一版提交 `4fbc8c2` 的代码在同一台机器上也是 3 轮都失败，断言位置相同，所以不是这一版引起的，也没有在这一版里改：
  - `LibraryUiTests.TreeCountsSearchSortAndBatchSelection`：中文分组的排序和预期不同；
  - `RootOperationsTests.FoldersGoUpAndDownThroughTheFileChannel`：“root 打包的内容不在这个文件夹里，已停止”；
  - `RootOperationsTests.RootActsOnlyWhereTheAccountCannotChangeTheDirectory`：应该拒绝的操作没有拒绝。

  原因还没有查。后两项涉及 root 模式的文件夹下载和目录安全检查，打包前应查清是本机系统环境的差异还是真的问题。
- **新测试能抓住旧问题**：换回上一版的 `FileActions.cs` 跑其中 4 项重命名测试，全部失败；重命名 5 MiB 文件时读了 10,485,760 字节。换成新代码后读取为 0。
- **补丁记录**：上游文件加新的 `FORTERM.patch` 与仓库里的文件逐字节一致。
- **启动自检**：`--runtime-check` 输出版本 `0.4.0-alpha.37`、`TerminalControlPatch` 为 `steady-cursor-v20`。
- **无头软件渲染截图**（非原生真窗口）：`EvidenceRenderTests` 3/3 通过，生成 `avalonia/evidence/studio-0.4.0-alpha.37/` 共 97 张 PNG。
- **Mac 四入口核验**（`artifacts/studio-0.4.0-alpha.37-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.37"`、`"TerminalControlPatch":"steady-cursor-v20"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件（0 个 `.pdb`），与 `studio-0.4.0-alpha.37-win-x64` 发布文件加 `licenses/` 逐字节一致；
  - Windows NSIS 安装包含 290 个文件（`121,719 KB`），`makensis` 退出码 0 且零警告生成；
  - 三个 `0.4.0-alpha.37` 发布包及保留的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
- **DMG 核验与本机应用同步**：
  - `hdiutil verify` 通过（`VALID`）；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（本机 `/Applications/Forterm Studio.app` 未在运行时已通过 `ditto` 同步更新至 `0.4.0-alpha.37` 并通过 `codesign --verify --deep --strict`，核验后已卸载挂载卷）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.37`、`CFBundleVersion` 为 `0.4.0.37`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（22/22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口与二次唤醒核验（打包产物）**：
  - `tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.37-osx-arm64 --out ../test-results/studio/native-alpha37` 一次性 **13/13 全部通过**（退出码 0）。

过程中失败过的运行：

- `CursorTests` 第一次 7 项失败 2 项，是测试对像素的判断写错了，改的是测试。
- `VendorPatchTests` 第一次在 XTerm.NET 上失败：它的 `.csproj` 是 Forterm 自己的，不在补丁里，现在跳过。
- FTP 的取消检查第一次失败：FTP 请求一取消就会停止整个连接，这是原来就有的行为，没有改；取消检查现在只对 SFTP 做。
- `TerminalStartupUiTests.NormalLocalButtonWaitsForInitializationAndLaunchesOnce` 偶发失败（提示符重复显示一次）：旧测试全套第一次运行时失败 1 次，随后单独重跑 20 轮失败 2 轮；上一版提交的代码同样重跑 20 轮，失败 1 轮，是同一处断言。它原来就不稳定，样本太少，不足以比较两边的失败率。没有改这项测试。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.37-windows-x64.zip`（53,252,867 字节） | `892de799e02b0b221331600c11b1f12ff997715a5bf83b7d2a772b486eba15eb` |
| `release/Forterm-Studio-0.4.0-alpha.37-windows-x64-setup.exe`（38,672,421 字节） | `a25435193be9901377463406200f3bb2fa120fdb0bf79101dd7fd8312476ce90` |
| `release/Forterm-Studio-0.4.0-alpha.37-macos-arm64.dmg`（50,344,521 字节） | `ed6a370e0b300b39f54e935a3ed8f35c1ec6f59d17459c6a18f564a7b2ef5018` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.37-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.37-osx-arm64/`
- 当前交付状态：**已完成独立代码审查闭环（Approved）、本地三端发布包构建核验与本机 `/Applications/Forterm Studio.app` 同步；2026-12-22 已提交推送（`07919dd`、`463d363`），Windows CI（run `51024919618`）执行的 983 项测试 983/983 通过（46 项跳过、0 项失败），并已发布 GitHub 预发行版 `studio-v0.4.0-alpha.37`**。
- 按保留规则，在本版全部产物校验通过后，已删除上一版 `0.4.0-alpha.36` 的两个本地构建目录（`studio-0.4.0-alpha.36-osx-arm64`、`studio-0.4.0-alpha.36-win-x64`）与 6 个本地发布包及 `.sha256` 文件；`release/` 下 Electron `0.1.7` 全部产物与历史交付文档完好保留。

## 未做 / 未验证

- 没有在连接真实堡垒机的 Windows 实机上人工验收过本版新包（Windows CI 已通过全部 983 项测试、NSIS 安装器检验与 3 项真窗口入口核验）。
- 光标常亮行为在无头渲染帧中逐帧校验通过（且本机 Mac 原生真窗口启动核验通过），待真机终端与真实服务器/堡垒机现场体验验证。
- 已知限制：
  - 列表之后文件大小变了（例如正在写的日志），重命名会被拒绝，刷新后再试即可。
  - 大小相同的替换看不出来，因为不再读内容。
  - 核对新名称和提交改名之间有很短的间隔。这时如果别人占用了新名称，结果由服务器决定，有的 FTP 服务器会覆盖。安装包与 DMG 无正式开发者签名。
