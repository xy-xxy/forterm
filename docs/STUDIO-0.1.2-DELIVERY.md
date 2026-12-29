# Forterm Studio 0.1.2 交付说明（2026-12-29）

正式版功能更新，面向 Windows 10/11（x64）和 Apple 芯片的 Mac。更新内容：终端清屏与会话回滚历史。

上一版是 `docs/STUDIO-0.1.1-DELIVERY.md`。

## 改了什么

### 终端清屏保留会话历史

清屏现在只清空当前页面，本次会话之前的内容都留在上方，可以向上滚动查看、选中复制，也能用终端查找搜到。以前清屏会丢掉当前这一屏，多数情况下还会连回滚历史一起删掉。

- **“清空显示”**：右键菜单和命令面板里的“清空显示（含回滚）”改名为“清空显示”。它只清空本机显示的页面，不向服务器发送任何内容；清空后滚动条立即更新。
- **终端里的清屏命令**：`clear`、`Ctrl+L`、`cls`、`reset` 清屏时，先把屏幕上已有的内容移入回滚历史，再清空页面。程序要求删除回滚历史的指令（`CSI 3 J`）不再执行。
- **不留空白页**：只移入有内容的行。连续清屏多次，历史里不会多出空白页。
- **正在往上翻看时**：
  - 程序清屏不会打断翻看，眼前的内容不动。
  - 点“清空显示”会回到最下方的空白页面。

### 边界处理

- **zsh 重画提示符**：zsh 在第一行更新提示符（例如带时钟的提示符、调整窗口大小）时，发出的指令与清屏相似。现在能区分两者，历史里不会堆积重复的提示符。
- **清屏后调整窗口大小**：放大窗口不会把刚清掉的内容拉回页面；回滚历史已满时缩小窗口，也不会把提示符挤出页面。
- **全屏程序**：`vim`、`htop`、`less`、`tmux` 等使用备用屏幕的程序，画面不会混进会话历史，退出后原来的内容照旧。全屏程序异常退出后执行 `reset`，会话历史仍然保留，滚动条恢复可用。
- **回滚行数上限不变**：仍按“系统配置”里的回滚行数保留，写满后最早的内容先被丢弃。

### 使用时要注意

- **清屏不再等于抹掉内容**：屏幕上显示过的敏感信息，清屏后仍可以向上翻到。需要彻底丢弃时，请关闭这个终端标签。
- **Windows 本地终端里的 `cls`**：本地终端经过系统的 ConPTY 转换。ConPTY 可能先逐行擦除页面，再要求删除回滚历史。遇到这种情况，更早的历史会完整保留，但清屏那一刻的最后一屏可能进不了历史。通过 SSH 登录的 Windows 服务器可能也是这样。这一点还没有在 Windows 上实测。用“清空显示”清屏时，最后一屏会进入历史。
- **反复整屏清除的程序**：有些程序不使用备用屏幕，而是在普通屏幕上不断清屏刷新。它们的每一帧都会进入历史，可能较快占满回滚行数。

## 升级

可以直接覆盖安装，不需要先卸载，连接、设置和系统凭据都会保留。

- **没有变化的部分**：数据目录 `Forterm/Studio`、系统凭据名称、Windows 安装目录、注册表卸载键 `FortermStudio` 和产品键 `Software\Forterm\Studio`。
- **四段数值版本号**：Windows 文件属性和 macOS 的 `CFBundleVersion` 都是 `0.1.2.0`。

| 从哪一版升级 | 旧的四段版本号 | 说明 |
|---|---|---|
| `0.1.1` | `0.1.1.0` | 新版本号更大，按正常顺序升级 |
| `0.1.0` | `0.1.0.0` | 新版本号更大，按正常顺序升级 |
| `0.4.0-alpha.N` | `0.4.0.N` | 新版本号在数字上更小，但安装程序不比较大小，总是用新文件覆盖 |

- **Windows**：升级前先退出 Forterm Studio，安装程序不会结束正在运行的程序。
- **Mac**：把新的 `Forterm Studio.app` 拖到“应用程序”里替换旧的。不要与 `0.4.0-alpha.N` 测试版同时保留，否则系统可能打开旧的那份。
- **升级后的默认行为**：清屏保留历史直接生效，没有单独的开关。

## 改动范围

- **终端引擎** `vendor/XTerm.NET`（补丁号 `keep-scrollback-v17`）：新增默认关闭的 `KeepScrollbackOnClear`；修改 `Buffer/BufferLine.cs`、`Buffer/TerminalBuffer.cs`、`InputHandler.cs`、`InputHandler.Csi.cs`、`InputHandler.Protection.cs`、`Options/TerminalOptions.cs`、`Terminal.cs`。
- **终端控件** `vendor/Iciclecreek.Terminal`（补丁号 `keep-scrollback-v21`）：转发这个开关，“清空显示”改为只清页面；修改 `TerminalControl.cs`、`TerminalView.cs`、`TerminalView.Forterm.cs`。
- **补丁记录**：两个库的 `FORTERM.patch`、`FORTERM-UPSTREAM.json`、`FORTERM-PATCH-NOTES.md` 和工程文件里的补丁号同步更新。
- **Studio**：`Controls/StudioTerminalControl.cs` 打开开关；`Views/WorkspaceView.axaml`、`ViewModels/MainWindowViewModel.cs` 改菜单文字。
- **版本号**：`Forterm.Studio.csproj`、`StudioPaths.cs`、`Forterm.Studio.Tests.csproj`。
- **测试**：新增 `TerminalClearTests.cs`；`Forterm.Tests/VendorPatchTests.cs` 增加“默认关闭时行为不变”的断言。
- **文档**：本文件、`docs/STUDIO-REBUILD-PLAN.md`、`docs/STUDIO-0.1.1-DELIVERY.md`（回填上一版发布状态）、`CLAUDE.md`。
- **`Forterm.Desktop` 行为不变**：它与 Studio 共用这两个终端库，但没有打开开关，清屏仍与以前相同。
- **没有改**：`Forterm.Core`、`vendor/SSH.NET`、打包脚本、`Directory.Build.props`、`src/Forterm.Desktop`、Electron、Go、`antigravity-ui-kit/`。

## 验证

### 打包前

以下都在 macOS 上，Debug 构建，只连本机回环测试服务器。

- **依赖还原**：Studio、Launcher、Diagnose、Studio 测试工程、`Forterm.Desktop` 和 `Forterm.Tests` 用 `--locked-mode` 还原都通过，锁定文件没有变化。
- **构建**（全量重新编译）：以上六个工程都是 0 个错误。警告都在没有改过的文件里，与上一版相同：`vendor/SSH.NET` 47 条、`Forterm.Core` 1 条，Studio 测试工程原有的测试文件 41 条。这次改过的终端库和新增的测试没有警告。
- **指定测试**：`VendorPatchTests` 3 项、`TerminalClearTests` 13 项、`EntryChainTests` 5 项、`LaunchRoutingTests` 6 项，全部通过。`VendorPatchTests` 会核对两个终端库的补丁文件、哈希和补丁号。
- **Studio 测试全套**（共 1,198 项，分四个部分并行运行，各部分数量相加等于总数，含上面的指定测试）：1,196 项通过，**2 项失败**，没有跳过，没有 `Catastrophic`。这 2 项单独重跑仍然失败，与 `0.1.1` 及更早版本说明里记录的相同，原因仍然没有查：
  - `RootOperationsTests.FoldersGoUpAndDownThroughTheFileChannel`；
  - `RootOperationsTests.RootActsOnlyWhereTheAccountCannotChangeTheDirectory`。
- **旧测试 `Forterm.Tests` 全套**（共 255 项）：全部通过。这次改了 `Forterm.Desktop` 也在用的终端库，所以一并运行。
- **启动自检**：`--runtime-check` 输出 `"Version":"0.1.2"`、`"TerminalEnginePatch":"keep-scrollback-v17"`、`"TerminalControlPatch":"keep-scrollback-v21"`，退出码 0；`--diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`。
- **四段版本号**：从两个打包脚本里取出实际的表达式计算，`0.1.2` 得到 `0.1.2.0`，`0.4.0-alpha.1` 仍得到 `0.4.0.1`。

以下两项是升版本号之前、开发这项功能时做的，升版后没有重复：

- **开关关闭时的对照**：用 6,000 组随机指令序列与改动前的终端引擎比较，最终状态完全一致。
- **真实 shell 的输出**：用本机 zsh 和 bash 执行 `clear`、`Ctrl+L`、`reset`、`less` 时的真实输出核对，结果符合预期。

### 打包后

- **无头软件渲染截图**（非原生真窗口）：`EvidenceRenderTests` 3/3 通过，输出至 `avalonia/evidence/studio-0.1.2/`（共 114 张 PNG）。
- **Mac 四入口无窗诊断**（`artifacts/studio-0.1.2-osx-arm64` 目录版与只读挂载 DMG 内的 `Contents/MacOS` 双处均通过）：`Forterm --runtime-check` 退出码 0（报 `"Version":"0.1.2"`、`"TerminalEnginePatch":"keep-scrollback-v17"`、`"TerminalControlPatch":"keep-scrollback-v21"`）；`xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；`forterm-diagnose` 退出码 0（含 `"networkRequested":false`）；全部输出 0 处泄露 `secret-pw`。
- **Windows ZIP 与安装包**：ZIP 共 290 个文件（0 个 `.pdb`，顶层前缀 `Forterm-Studio-0.1.2/`，解压总大小 `125,016,655` 字节），与 `studio-0.1.2-win-x64` 发布目录加 `licenses/` 逐字节 100% 一致；NSIS 安装包（290 个文件，安装大小 `122,086 KB`）经 `makensis` 0 警告生成，文件属性版本为 `0.1.2.0`；三个 `0.1.2` 发布包及冻结的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
- **DMG**：`hdiutil verify` 通过；只读挂载后 `codesign --verify --deep --strict` 通过；`Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.1.2`、`CFBundleVersion` 为 `0.1.2.0`、`CFBundleIconFile` 为 `Forterm.icns`、`LSMinimumSystemVersion` 为 `12.0`（`Contents/MacOS` 共 243 个文件、22 个 Mach-O 均已 ad-hoc 签名）；`Contents/Resources/Forterm.icns`（635,344 字节，SHA256 `f85007f94bb2c55a47258476aec01af12d979449f90a09f7033a693dd4c1e7db`）与 B24-2 R1 图标一致。
- **本机应用同步**：本机 `/Applications/Forterm Studio.app` 未在运行，已完整替换同步为 `0.1.2`（`0.1.2.0`）并通过 `codesign --verify --deep --strict` 复核。
- **原生 Mac 窗口与二次唤醒**（`native-check.py`）：`tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.1.2-osx-arm64 --out ../test-results/studio/native-0.1.2` **13/13 全部通过**（退出码 0）。
- **Windows CI**（`studio-windows.yml`，含从模拟旧版 `0.4.0-alpha.1` 安装包原地覆盖升级至 `0.1.2`）：待本次提交推送至 `origin/main` 后运行验证，通过后发布 GitHub 正式版 `studio-v0.1.2`（Latest Release）。

## 产物

| 文件 | 大小 | SHA256 |
|---|---|---|
| `release/Forterm-Studio-0.1.2-windows-x64.zip` | 53,610,612 字节 | `6b38635fb5daeef0c13480cc29607df1e19331c225e8ebc665f1b7fec7611fc4` |
| `release/Forterm-Studio-0.1.2-windows-x64-setup.exe` | 38,836,299 字节 | `680220d859e6497183c0decd89d2d66fb87cec00bfcc5d378499370a3c13e8ab` |
| `release/Forterm-Studio-0.1.2-macos-arm64.dmg` | 51,119,482 字节 | `137bf186f4492424ffd401cf991937b3822d9afb777b409b26699d5fa867620f` |

- Windows 目录版：`avalonia/artifacts/studio-0.1.2-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.1.2-osx-arm64/`
- 按保留规则，在本版全部产物校验通过后，已清理上一版 `0.1.1` 本地构建目录与本地发布包；`release/` 下冻结的 Electron `0.1.7` 全部产物经 `shasum -a 256 -c` 复核完好保留。

## 未做 / 未验证

- 没有在 Windows 上实测 `cls`，见上面的“使用时要注意”。
- 没有在 Windows 实机上人工验收，也没有在真实控制器和真实堡垒机上验收这一版。
- 没有在装有旧版的真实 Windows 电脑上试过覆盖升级。
- 安装包没有数字签名，DMG 只有临时签名、没有公证，第一次打开时系统会提示。
- 其他已知的功能限制没有变化，见 `docs/STUDIO-REBUILD-PLAN.md` 末尾的“仍未做”。
