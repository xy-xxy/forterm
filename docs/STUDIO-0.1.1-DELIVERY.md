# Forterm Studio 0.1.1 交付说明（2026-12-29）

正式版功能更新，面向 Windows 10/11（x64）和 Apple 芯片的 Mac。更新内容分为：文件工作区路径栏、内置编辑器、文件打开方式。

上一版是 `docs/STUDIO-0.1.0-DELIVERY.md`。

## 改了什么

### 1. 文件工作区路径栏

- **复制绝对路径**：路径栏右侧新增复制按钮，点一下就把当前目录的绝对路径放进剪贴板。右键菜单里原有的“复制路径”不变，复制的仍是选中的那一项。
- **输入路径跳转**：点路径栏的空白处或铅笔按钮，路径栏变成输入框，可以输入或粘贴绝对路径，按回车跳转，按 Esc 取消。
  - 路径是目录时展开并选中它；是文件或链接时，在所在目录里选中它。路上遇到隐藏文件或目录会显示出来。
  - 只接受以 `/` 开头的完整路径，不接受 `.` 和 `..`，也不跟随符号链接。
  - 路径不存在、没有权限或服务器没有回应时会说明原因，输入框保留原文，方便改正，文件树的选中位置不变。
- 长按回车只算一次，不会在跳转后又把目标目录收起或打开文件。

### 2. 内置编辑器

- **行号栏与当前行**：行号单独成栏，用一条竖线与正文隔开；光标所在行或选中各行的行号更醒目，光标所在行的行号带底色。颜色取自终端配色。
- **缩进参考线**：代码块的每一级缩进画一条细线，光标所在的代码块更醒目。
- **关键字颜色**：
  - 识别更多运维文件：`csh`、`tcsh`、`fish`、`ash`、`bats` 脚本，以及 Kickstart、Vim、tmux、screen、Apache `.htaccess`、HAProxy、Keepalived、chrony、sysctl 等配置。
  - 文件名看不出类型时，按开头几行的内容判断是脚本还是配置。
  - 日志里的时间和调试级别改用更容易区分的颜色。
- **中键拖动列选**：按住鼠标中键拖动，选出矩形块（与 IntelliJ IDEA 相同），输入、删除会同时作用于每一行。只点一下中键则只移动光标，不粘贴。一次最多选 2,000 行，到上限时状态栏会注明。
- **括号配对**：光标在 `()`、`[]`、`{}` 旁边时，标出与它配对的另一个。只在前后 8,000 个字符内查找，找不到就不标；不区分字符串和注释里的括号。
- 状态栏新增“行号”“缩进线”开关，与“系统配置 → 编辑器”里的是同一项设置。

### 3. 文件打开方式

- **默认打开文件方式**：在“系统配置 → 编辑器”里选择双击文件或按回车时用什么打开，默认仍是内置编辑器。
  - 自动查找本机的 VS Code、IntelliJ IDEA、Notepad++（Windows）、Sublime Text、Cursor，以及系统自带的记事本或文本编辑。
  - 也可以点“选择程序…”指定其他程序。Windows 上只接受 `.exe`，不接受 `.bat` 和 `.cmd`，因为批处理会把文件名当成命令解释。
- **右键“打开方式”**：列出内置编辑器、找到的编辑器和自定义程序，可以临时换一种打开，不改默认设置。
- **保存后自动回传**：
  - 文件先下载到数据目录下的 `external-edits`，每个文件一个单独的文件夹。macOS 上文件夹权限为 `0700`、文件为 `0600`；Windows 上沿用用户数据目录的权限。
  - 在外部编辑器里保存后，Studio 先核对服务器上的版本，再通过这个会话的传输队列回传，在“传输管理”里可以看到。直接写入和“先写临时文件再替换”两种保存方式都支持。
  - 服务器上的内容在编辑期间被别人改过时，不覆盖，提示“版本冲突”，并说明本地修改保存在哪里。只是权限或时间变了，不算冲突。
  - 断线、取消或失败时，本地修改保留。关闭会话前，如果还有没回传的修改，会先询问。
  - root 模式下打开的文件由 root 读取和写回；root 模式关闭时不回传，并提示重新开启后再保存一次。
- **启动程序不经过命令行解释器**：程序和文件是分开的参数，服务器上的文件名只会被当作文件名。
- **备份恢复**：恢复来源不明的备份时，保留本机现有的打开方式和自定义程序。只有勾选“这是我自己做的备份”，才会一起恢复。
- **限制**：
  - 单个文件最大 32 MiB，root 模式下最大 16 MiB；每个会话最多用外部编辑器打开 100 个文件。
  - FTP 会话和不支持安全原子替换的 SFTP 服务器不能用外部编辑器打开，会提示改用内置编辑器或下载编辑。
- **清理**：已经回传的临时文件在会话关闭时删除。异常退出留下的，已回传的 1 天后清理，没回传的保留 30 天。

打包前按代码审查的意见改了两处边界情况：

- 重新下载已经打开过的文件时，如果下载失败，原来那份的来源（普通账号或 root）、大小上限和版本记录都保持不变。以前来源和上限会先被改掉，之后保存就可能走错回传方式。
- 核对远程版本时，如果服务器上的文件已经超过大小上限，直接按版本冲突处理，不再读取内容。以前在没有版本记录时，会先把整个文件读一遍。

## 升级

可以直接覆盖安装，不需要先卸载，连接、设置和系统凭据都会保留。

- **没有变化的部分**：数据目录 `Forterm/Studio`、系统凭据名称、Windows 安装目录、注册表卸载键 `FortermStudio` 和产品键 `Software\Forterm\Studio`。
- **四段数值版本号**：Windows 文件属性和 macOS 的 `CFBundleVersion` 都是 `0.1.1.0`。

| 从哪一版升级 | 旧的四段版本号 | 说明 |
|---|---|---|
| `0.1.0` | `0.1.0.0` | 新版本号更大，按正常顺序升级 |
| `0.4.0-alpha.N` | `0.4.0.N` | 新版本号在数字上更小，但安装程序不比较大小，总是用新文件覆盖 |

- **Windows**：升级前先退出 Forterm Studio，安装程序不会结束正在运行的程序。
- **Mac**：把新的 `Forterm Studio.app` 拖到“应用程序”里替换旧的。不要与 `0.4.0-alpha.N` 测试版同时保留，否则系统可能打开旧的那份。
- **升级后的默认行为**：双击文件仍用内置编辑器打开；缩进参考线默认显示，可以关闭。

## 改动范围

- **路径栏**：`ViewModels/WorkspaceViewModel.Files.cs`、`ViewModels/WorkspaceViewModel.cs`、`Views/WorkspaceView.axaml`、`Views/WorkspaceView.axaml.cs`。
- **内置编辑器**：新增 `Controls/EditorGutter.cs`、`IndentGuides.cs`、`ColumnSelecting.cs`、`BracketPair.cs`；修改 `Views/EditorView.axaml`、`Views/EditorView.axaml.cs`、`Services/EditorSyntax.cs`、`Syntax/INI.xshd`、`Log.xshd`、`Shell.xshd`。
- **文件打开方式**：新增 `Services/ExternalEditors.cs`、`Services/ExternalEdits.cs`、`ViewModels/WorkspaceViewModel.External.cs`；修改 `App.axaml.cs`、`Services/RootFileActions.cs`、`Services/RootRelay.cs`、`Services/IStudioInteraction.cs`、`Services/DialogInteraction.cs`、`ViewModels/TransferListViewModel.cs`、`Library/StudioBackup.cs`。
- **设置**：`Services/Appearance.cs`、`ViewModels/SettingsViewModel.cs`、`Views/SettingsWindow.axaml`。
- **版本号**：`Forterm.Studio.csproj`、`StudioPaths.cs`、`Forterm.Studio.Tests.csproj`。
- **测试**：新增 `PathBarTests.cs`、`EditorPolishTests.cs`、`ExternalEditorTests.cs`；`TestSupport.cs` 增加选择程序的替身；`Alpha7Tests.cs` 里日志时间的预期颜色随新配色修改。
- **文档**：本文件、`docs/STUDIO-REBUILD-PLAN.md`、`docs/STUDIO-0.1.0-DELIVERY.md`（回填上一版发布状态）、`CLAUDE.md`。
- **没有改**：`Forterm.Core`、`vendor/`、打包脚本、`Directory.Build.props`、`src/Forterm.Desktop`、Electron、Go、`antigravity-ui-kit/`。

## 验证

### 打包前

以下都在 macOS 上，Debug 构建，只连本机回环测试服务器。外部编辑器用替身程序测试，没有启动本机真实的编辑器。

- **依赖还原**：Studio、Launcher、Diagnose 和 Studio 测试工程用 `--locked-mode` 还原都通过，锁定文件没有变化。
- **构建**（全量重新编译）：四个工程都是 0 个错误。Studio 和 Diagnose 各有 48 条警告，与上一版相同，都在没有改过的 `vendor/SSH.NET`（47 条）和 `Forterm.Core`（1 条）里；Launcher 没有警告。测试工程另有 41 条，都在原有的测试文件里，新增的测试文件没有警告。
- **指定测试**：`ExternalEditorTests` 19 项、`EntryChainTests` 5 项、`LaunchRoutingTests` 6 项、`IconTests` 5 项，全部通过。
- **Studio 测试全套**（共 1,185 项，分多个部分运行，各部分数量相加等于总数，含上面的指定测试）：1,183 项通过，**2 项失败**，没有跳过，没有 `Catastrophic`。这 2 项单独重跑仍然失败，报错与 `0.4.0-alpha.37`、`0.4.0-alpha.38` 说明里记录的相同，这一版没有改，原因仍然没有查：
  - `RootOperationsTests.FoldersGoUpAndDownThroughTheFileChannel`：“root 打包的内容不在这个文件夹里，已停止”；
  - `RootOperationsTests.RootActsOnlyWhereTheAccountCannotChangeTheDirectory`：应该拒绝的操作没有拒绝。
- **以前记录的第 3 项失败已查明**：`LibraryUiTests.TreeCountsSearchSortAndBatchSelection` 只在终端语言环境为 `C` 时失败，因为中文分组的排序受语言环境影响；设为 `en_US.UTF-8` 后通过。
- **两处边界修改**：在仓库外的副本里用临时测试对照改动前后的代码，没有加进仓库。
  - 重新下载失败后，改动前来源变成普通账号、上限变成 32 MiB；改动后仍是 root 和 16 MiB。
  - 服务器上换成 5 MiB 的超限文件后，改动前读取了 5,242,880 字节，改动后读取 0 字节，两者都没有覆盖文件。
- **启动自检**：`--runtime-check` 输出 `"Version":"0.1.1"`，退出码 0；`--diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`。
- **四段版本号**：从两个打包脚本里取出实际的表达式计算，`0.1.1` 得到 `0.1.1.0`，`0.4.0-alpha.1` 仍得到 `0.4.0.1`。

`Forterm.Tests`（旧测试）没有运行，因为没有改 `Forterm.Core` 和 `Forterm.Desktop`。

### 打包后

- **无头软件渲染截图**（非原生真窗口）：`EvidenceRenderTests` 3/3 通过，输出至 `avalonia/evidence/studio-0.1.1/`（共 112 张 PNG）。
- **Mac 四入口无窗诊断**（`artifacts/studio-0.1.1-osx-arm64` 目录版与只读挂载 DMG 内的 `Contents/MacOS` 双处均通过）：`Forterm --runtime-check` 退出码 0（报 `"Version":"0.1.1"`、`"TerminalControlPatch":"steady-cursor-v20"`）；`xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；`forterm-diagnose` 退出码 0（含 `"networkRequested":false`）；全部输出 0 处泄露 `secret-pw`。
- **Windows ZIP 与安装包**：ZIP 共 290 个文件（0 个 `.pdb`，顶层前缀 `Forterm-Studio-0.1.1/`，解压总大小 `125,013,583` 字节），与 `studio-0.1.1-win-x64` 发布目录加 `licenses/` 逐字节 100% 一致；NSIS 安装包（290 个文件，安装大小 `122,083 KB`）经 `makensis` 0 警告生成，文件属性版本为 `0.1.1.0`；三个 `0.1.1` 发布包及冻结的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
- **DMG**：`hdiutil verify` 通过；只读挂载后 `codesign --verify --deep --strict` 通过；`Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.1.1`、`CFBundleVersion` 为 `0.1.1.0`、`CFBundleIconFile` 为 `Forterm.icns`、`LSMinimumSystemVersion` 为 `12.0`（`Contents/MacOS` 共 243 个文件、22 个 Mach-O 均已 ad-hoc 签名）；`Contents/Resources/Forterm.icns`（635,344 字节，SHA256 `f85007f94bb2c55a47258476aec01af12d979449f90a09f7033a693dd4c1e7db`）与 B24-2 R1 图标一致。
- **本机应用同步**：本机 `/Applications/Forterm Studio.app` 未在运行，已完整替换同步为 `0.1.1`（`0.1.1.0`）并通过 `codesign --verify --deep --strict` 复核。
- **原生 Mac 窗口与二次唤醒**（`native-check.py`）：`tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.1.1-osx-arm64 --out ../test-results/studio/native-0.1.1` **13/13 全部通过**（退出码 0）。
- **Windows CI**（`studio-windows.yml`，含从模拟旧版 `0.4.0-alpha.1` 安装包原地覆盖升级至 `0.1.1`）：2026-12-29 提交推送（`deccc8e`）后，run `52478975409` 第一次运行即全部通过：执行的 1,133 项测试全部通过、52 项跳过、0 项失败，安装、覆盖升级、卸载和真窗口检查也都通过。已发布为 GitHub 正式版 `studio-v0.1.1`（Latest Release）。

## 产物

| 文件 | 大小 | SHA256 |
|---|---|---|
| `release/Forterm-Studio-0.1.1-windows-x64.zip` | 53,609,460 字节 | `8d69081d4729062224acb8e4d5295820de1618b498df55d367c78731f7ef2ff7` |
| `release/Forterm-Studio-0.1.1-windows-x64-setup.exe` | 38,845,967 字节 | `60a4c90f8c53e1cb4af4f40eab90d269ead097c43b97db405d7b44d45ea406b0` |
| `release/Forterm-Studio-0.1.1-macos-arm64.dmg` | 51,104,478 字节 | `08abdbff447aeef7cac0fdf453e3eaad79c7c83edad8ee28f7e657bd5e1c9eba` |

- Windows 目录版：`avalonia/artifacts/studio-0.1.1-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.1.1-osx-arm64/`
- 按保留规则，在本版全部产物校验通过后，已清理上一版 `0.1.0` 本地构建目录与本地发布包；`release/` 下冻结的 Electron `0.1.7` 全部产物经 `shasum -a 256 -c` 复核完好保留。

## 未做 / 未验证

- 没有用真实的 VS Code、IntelliJ IDEA、Notepad++ 等编辑器走过“打开、保存、自动回传”的完整流程。自动测试模拟了它们的两种保存方式，查找安装位置用的是模拟目录。
- 没有在 Windows 实机上人工验收，也没有在真实控制器和真实堡垒机上验收这一版。
- 没有在装有旧版的真实 Windows 电脑上试过覆盖升级。
- 安装包没有数字签名，DMG 只有临时签名、没有公证，第一次打开时系统会提示。
- 其他已知的功能限制没有变化，见 `docs/STUDIO-REBUILD-PLAN.md` 末尾的“仍未做”。
