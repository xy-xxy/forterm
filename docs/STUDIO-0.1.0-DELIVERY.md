# Forterm Studio 0.1.0 交付说明（2026-12-28）

Forterm Studio 的首个正式版，面向 Windows 10/11（x64）和 Apple 芯片的 Mac。核心能力分为：连接管理、终端、文件管理与传输、远程编辑、服务器监控、堡垒机接入、控制器唤醒（`xshell` / `xftp` 兼容入口）。

上一版是 `docs/STUDIO-ALPHA38-DELIVERY.md`。

## 版本定位

- 功能与 `0.4.0-alpha.38` 相同，包括新版品牌图标 B24-2 R1。这一版只改版本号、打包脚本和文档，没有改功能代码。
- 从这一版起，版本号改用不带预发布后缀的 `X.Y.Z`。`0.1.0` 在数字上比 `0.4.0-alpha.38` 小，但发布时间更晚，以 `0.1.0` 为准。
- 仓库根目录的 Electron 版（`0.1.7`）是另一套程序，已冻结，与这个版本号无关。两者的安装包文件名也不同：`Forterm-Studio-0.1.0-*` 和 `Forterm-0.1.7-*`。

## 从测试版升级

可以直接覆盖安装，不需要先卸载，连接、设置和系统凭据都会保留：

- **数据目录不变**：仍是用户本地应用数据目录下的 `Forterm/Studio`（Windows 上是 `%LOCALAPPDATA%\Forterm\Studio`）。
- **系统凭据不变**：凭据的名称由数据目录和条目编号决定，不含版本号。
- **Windows 安装信息不变**：安装目录、注册表卸载键 `FortermStudio` 和产品键 `Software\Forterm\Studio` 都没有改，“已安装的应用”里仍是一项，版本显示为 `0.1.0`。
- **版本号变小不影响安装**：安装程序不比较版本大小，总是用新文件覆盖。升级前要先退出 Forterm Studio，安装程序不会结束正在运行的程序。
- **Mac**：把新的 `Forterm Studio.app` 拖到“应用程序”里替换旧的。不要同时保留两份：新版的内部版本号 `0.1.0.0` 小于旧版的 `0.4.0.38`，两份都在时，系统可能会打开旧的那份。

## 改了什么

### 1. 版本号改为 `0.1.0`

`Forterm.Studio.csproj`、`StudioPaths.cs` 和 `Forterm.Studio.Tests.csproj` 三处。“系统配置”里显示的版本、`--runtime-check` 和连接诊断报告都取自这里。

### 2. 打包脚本支持正式版版本号

Windows 文件属性和 macOS 的 `CFBundleVersion` 需要纯数字的版本号。`package-studio-windows.py` 和 `package-studio-mac.py` 原来总是把最后一个点后面的数字当作第四段，这只适合 `X.Y.Z-alpha.N`；用在正式版上，`0.1.1` 会变成 `0.1.1.1`。现在没有预发布后缀时，第四段固定为 `0`：

| 版本号 | 四段数值版本号 |
|---|---|
| `0.1.0` | `0.1.0.0` |
| `0.1.1` | `0.1.1.0` |
| `0.4.0-alpha.1`（Windows CI 用它模拟旧版安装包） | `0.4.0.1`（和原来一样） |

## 改动范围

- Studio：版本号在 `Forterm.Studio.csproj`、`StudioPaths.cs`。
- 工具：`avalonia/tooling/package-studio-windows.py`、`avalonia/tooling/package-studio-mac.py`，各改一行。
- 测试：`Forterm.Studio.Tests.csproj` 的版本号，没有新增或修改测试。
- 文档：本文件、`docs/STUDIO-REBUILD-PLAN.md`、`docs/STUDIO-ALPHA38-DELIVERY.md`（回填上一版发布状态）。
- 没有改：`Forterm.Core`、`Directory.Build.props`、`src/Forterm.Desktop`、Electron、Go、`antigravity-ui-kit/`。

## 验证

### 打包前

以下都在 macOS 上，Debug 构建，只连本机回环测试服务器。

- **依赖还原**：Studio、Launcher、Diagnose 和 Studio 测试工程用 `--locked-mode` 还原都通过，锁定文件没有变化。
- **构建**：Studio、Launcher 都是 0 个错误。Studio 有 48 条警告，Launcher 没有。
- **测试**：`IconTests` 5 项、`Alpha9Tests` 9 项、`EntryChainTests` 5 项、`LaunchRoutingTests` 6 项，共 25 项全部通过。
- **启动自检**：`--runtime-check` 输出 `"Version":"0.1.0"`，退出码 0；`--diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`。
- **四段版本号**：从两个脚本里取出实际的表达式计算，结果与上表一致。
- **安装包试编译**：用 `0.4.0-alpha.38` 的 Windows 目录作内容，以 `0.1.0` 和 `0.4.0-alpha.1` 两个版本号各编译一次安装包，输出在临时目录，核对后已删除。`makensis` 没有警告，文件属性里的版本分别是 `0.1.0.0` 和 `0.4.0.1`。这一步只核对版本号，不是发布包。

Studio 测试全套这次没有在本机重跑。`0.4.0-alpha.38` 的结果是：Windows CI 执行的测试全部通过；本机有 3 项失败，原因没有查，见 `docs/STUDIO-ALPHA38-DELIVERY.md`。`Forterm.Tests`（旧测试）也没有运行，因为没有改 `Forterm.Core` 和 `Forterm.Desktop`。

### 打包后

- **无头软件渲染截图**（非原生真窗口）：`EvidenceRenderTests` 3/3 通过，输出至 `avalonia/evidence/studio-0.1.0/`。
- **Mac 四入口无窗诊断**（`artifacts/studio-0.1.0-osx-arm64` 目录版与只读挂载 DMG 内的 `Contents/MacOS` 双处均通过）：`Forterm --runtime-check` 退出码 0（报 `"Version":"0.1.0"`、`"TerminalControlPatch":"steady-cursor-v20"`）；`xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；`forterm-diagnose` 退出码 0（含 `"networkRequested":false`）；全部输出 0 处泄露 `secret-pw`。
- **Windows ZIP 与安装包核验**：ZIP 共 290 个文件（0 个 `.pdb`，顶层前缀 `Forterm-Studio-0.1.0/`），与 `studio-0.1.0-win-x64` 发布目录加 `licenses/` 逐字节一致；NSIS 安装包（290 个文件，安装大小 `121,941 KB`）经 `makensis` 零警告生成，文件属性版本为 `0.1.0.0`；三个 `0.1.0` 发布包及冻结的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
- **DMG 核验与本机应用同步**：`hdiutil verify` 通过；只读挂载后 `codesign --verify --deep --strict` 通过；`Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.1.0`、`CFBundleVersion` 为 `0.1.0.0`、`CFBundleIconFile` 为 `Forterm.icns`、`LSMinimumSystemVersion` 为 `12.0`（`Contents/MacOS` 共 243 个文件、22 个 Mach-O 已 ad-hoc 签名）；`Contents/Resources/Forterm.icns`（635,344 字节，SHA256 `f85007f94bb2c55a47258476aec01af12d979449f90a09f7033a693dd4c1e7db`）与 B24-2 R1 图标一致；本机 `/Applications/Forterm Studio.app` 未在运行，已完整替换同步至 `0.1.0` 并通过 `codesign --verify --deep --strict` 复核。
- **原生 Mac 窗口与二次唤醒**（`native-check.py`）：`tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.1.0-osx-arm64 --out ../test-results/studio/native-0.1.0` **13/13 全部通过**（退出码 0）。
- **Windows CI**（`studio-windows.yml`，含从模拟旧版 `0.4.0-alpha.1` 安装包原地覆盖升级至 `0.1.0`）：2026-12-28 提交推送（`ee3e7b2`）后，run `52278952289` 第一次运行即全部通过：执行的 988 项测试全部通过、46 项跳过、0 项失败，安装、覆盖升级、卸载和真窗口检查也都通过。已发布为 GitHub 正式版 `studio-v0.1.0`（Latest Release）。

## 产物

| 文件 | 大小 | SHA256 |
|---|---|---|
| `release/Forterm-Studio-0.1.0-windows-x64.zip` | 53,556,081 字节 | `a08b893f9a9d77edf8f4dcc7768c3d6d9b9dee25b4eac742bdddf753f8753a8f` |
| `release/Forterm-Studio-0.1.0-windows-x64-setup.exe` | 38,797,861 字节 | `cf672def833b35c0549c76b3eecaf86250ffff902f3444cc220119696b044c50` |
| `release/Forterm-Studio-0.1.0-macos-arm64.dmg` | 50,711,573 字节 | `82dd59e3e2b99452eb0012b56e1a86e87979b3d5efb86c7c6256495cc65b60b4` |

- Windows 目录版：`avalonia/artifacts/studio-0.1.0-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.1.0-osx-arm64/`
- 按保留规则，在本版全部产物校验通过后，已清理上一版 `0.4.0-alpha.38` 本地构建目录与本地发布包；`release/` 下冻结的 Electron `0.1.7` 全部产物完好保留。

## 未做 / 未验证

- 没有在 Windows 实机上人工验收，也没有在真实控制器和真实堡垒机上验收这一版。
- 没有在装有测试版的真实电脑上试过覆盖升级。上面“从测试版升级”的说明来自代码核对；Windows CI 会用模拟的旧版安装包验证覆盖安装。
- 安装包没有数字签名，DMG 只有临时签名、没有公证，第一次打开时系统会提示。
- 升级后，系统的图标缓存可能让旧图标继续显示一段时间。
- 已知的功能限制没有变化，见 `docs/STUDIO-REBUILD-PLAN.md` 末尾的“仍未做”。
