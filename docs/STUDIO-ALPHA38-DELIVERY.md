# Forterm Studio 0.4.0-alpha.38 交付说明（2026-12-23）

## 背景

- 原来的程序图标是一个极简的提示符草图（深色底板上的 `>` 和 `_`），没有品牌特征，在 macOS Dock、Windows 任务栏、开始菜单和安装包里不容易认出来，缩到 16px 时也不够清楚。
- 这一版换成全新设计的品牌图标 **B24-2 R1**，程序功能没有变化。

上一版是 `docs/STUDIO-ALPHA37-DELIVERY.md`。

## 改了什么

### 1. 新版品牌图标 B24-2 R1

- **底板**：暗曜深青的大圆角超椭圆，上方有一层青色微光，带几乎看不见的网格和细边。
- **字母 `F`**：纯白，向前倾 7°，顶横的末端按 45° 斜切。
- **提示符 `>`**：由 `F` 的中横梁连着折下来，是一条有正反两面的翡翠绿丝带：上半段亮，下半段背光。
- **光标 `_`**：亮天青色的斜切横条，带同色的光晕。

`F`、`>`、`_` 合起来就是“Forterm + 命令行提示符”。

### 2. 生成脚本 `avalonia/tooling/make-icon.py`

脚本重写，仍然只用 Python 3 标准库，同一台机器上每次生成的字节都相同：

- **绘制**：在 512 × 512 的主画布上画一次。多边形按扫描线计算覆盖率，每个像素 4 条扫描线，横向是精确覆盖率。
- **阴影**：可分离的高斯模糊（先横后竖）。
- **合成**：全程用预乘 alpha 的 `source-over`，半透明边缘不会出现黑边。
- **缩小**：按面积精确平均（盒式滤波），直接从主画布缩到每一档尺寸。
- **输出**：一个 ICO 文件，共 9 档尺寸。`16/20/24/32/40/48/64` 是 32 位 BMP（旧的图标读取程序也能读），`128/256` 是 RGBA PNG。
- **用法**：`make-icon.py [FILE]`。不带参数时写入 `src/Forterm.Studio/Assets/forterm.ico`，带参数时写到指定文件，测试用它来核对，不会碰仓库里的图标。

### 3. 重新生成 `Assets/forterm.ico`

- 80,448 字节，SHA256 `bc685e9b3a8defc496bcad04294ca4bb0fd5240f9b4730f5e364b4ed13ef2465`。
- 与设计原稿的平均绝对误差（MAE）为 `0.403/255`（图标制作阶段的对比结果）。

### 4. 用到图标的地方

下面这些原来就都取自 `Assets/forterm.ico`，所以换掉这一个文件就全部更新，没有另改代码：

- 主窗口和系统配置窗口（`MainWindow.axaml`、`SettingsWindow.axaml`），以及 `Forterm.exe` 本身；
- `Forterm.Launcher`，即 `xshell` 和 `xftp` 两个入口；
- Windows NSIS 安装包和卸载程序（`MUI_ICON`、`MUI_UNICON`）；
- macOS 的 `Forterm.icns`（`package-studio-mac.py` 用其中最大的 PNG 生成）。

## 改动范围

- Studio：`Assets/forterm.ico`；版本号在 `Forterm.Studio.csproj`、`StudioPaths.cs`。
- 工具：`avalonia/tooling/make-icon.py`。
- 测试：新增 `IconTests.cs`（5 项）；`Forterm.Studio.Tests.csproj` 的版本号。
  - 文件结构：9 档尺寸齐全，每张图的位置和长度都和目录一致，没有多余字节；
  - 图形和配色：在 256px 图上逐点核对底板、`F`、`>`、`_` 和阴影；
  - 可读性：每一档尺寸都能分清 `F`、`>`、`_` 和底板，边缘没有黑边；
  - 主窗口和系统配置窗口都有图标；
  - 脚本连续生成两次字节相同，画面和仓库里的图标一致。
- 文档：本文件、`docs/STUDIO-REBUILD-PLAN.md`、`docs/STUDIO-ALPHA37-DELIVERY.md`（回填上一版发布状态）。
- 没有改：`Forterm.Core`、`Directory.Build.props`、`src/Forterm.Desktop`、Electron、Go、`antigravity-ui-kit/`。

## 独立代码审查记录

- **独立审查（`Approved`，0 High、0 Medium）**：范围是图标生成脚本、生成的图标文件和 `IconTests`。
- 审查提出的 1 项可选跨平台加固已经落位：`IconTests` 启动 Python 时，标准输出和标准错误都明确按 UTF-8 读取（与 `TestSupport.cs` 的 `LoopbackFixture` 一致）。否则在 Windows 上，临时目录含有非 ASCII 字符时，报错信息会是乱码。

## 验证

以下都在 macOS 上，Debug 构建，只连本机回环测试服务器。

- **构建**：Studio、Launcher 都是 0 个错误（增量编译，0 条警告；全量重新编译时 `vendor/` 等处原有的警告见上一版说明）。
- **图标和版本相关测试**：`IconTests` 5 项、`Alpha9Tests` 9 项，共 14 项全部通过；入口、启动和唤醒相关的 `EntryChainTests`、`LaunchRoutingTests`、`WakeUpTests` 共 35 项全部通过。
- **Studio 测试全套**（共 1,034 项，分四部分并行，各部分数量相加等于总数）：1,031 项通过，**3 项失败**，没有 `Catastrophic`。这 3 项和上一版说明里记录的相同，报错也一样，与图标无关，这一版没有改，原因仍然没有查：
  - `LibraryUiTests.TreeCountsSearchSortAndBatchSelection`：中文分组的排序和预期不同；
  - `RootOperationsTests.FoldersGoUpAndDownThroughTheFileChannel`：“root 打包的内容不在这个文件夹里，已停止”；
  - `RootOperationsTests.RootActsOnlyWhereTheAccountCannotChangeTheDirectory`：应该拒绝的操作没有拒绝。
- **图标可重复生成**：用脚本另外生成一份，与仓库里的 `forterm.ico` 逐字节相同，SHA256 与上面一致。
- **启动自检**：`--runtime-check` 输出版本 `0.4.0-alpha.38`，退出码 0；`--diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`。
- **无头软件渲染截图**（非原生真窗口）：生成 `avalonia/evidence/studio-0.4.0-alpha.38/`，共 97 张 PNG。
- **打包后的核验**：
  - **Mac 四入口无窗诊断**（`artifacts/studio-0.4.0-alpha.38-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 双处均通过）：`Forterm --runtime-check` 退出码 0（报 `"Version":"0.4.0-alpha.38"`、`"TerminalControlPatch":"steady-cursor-v20"`）；`xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；`forterm-diagnose` 退出码 0（含 `"networkRequested":false`）；全部输出 0 处泄露 `secret-pw`。
  - **Windows ZIP 与 NSIS 核验**：ZIP 共 290 个文件（0 个 `.pdb`），与 `studio-0.4.0-alpha.38-win-x64` 发布目录加 `licenses/` 逐字节一致；NSIS 安装包（290 个文件，安装大小 `121,941 KB`）经 `makensis` 零警告生成；三个 `0.4.0-alpha.38` 发布包及冻结的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
  - **DMG 验签与包内新图标核验**：`hdiutil verify` 通过；挂载包 `codesign --verify --deep --strict` 通过；`Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.38`、`CFBundleVersion` 为 `0.4.0.38`、`CFBundleIconFile` 为 `Forterm.icns`、`LSMinimumSystemVersion` 为 `12.0`（`Contents/MacOS` 共 243 个文件、22 个 Mach-O 已 ad-hoc 签名）；`Contents/Resources/Forterm.icns`（635,344 字节，SHA256 `f85007f94bb2c55a47258476aec01af12d979449f90a09f7033a693dd4c1e7db`）经 `iconutil --convert iconset` 还原出完整 10 张 PNG 并核验确为新版 B24-2 R1 图标。因检测到本机 `/Applications/Forterm Studio.app` 正在运行（PID `90326`），未强杀用户进程，待退出后覆盖同步。
  - **原生 Mac 窗口与二次唤醒核验**：`tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.38-osx-arm64 --out ../test-results/studio/native-alpha38` **13/13 全部通过**（退出码 0）。
- **Windows CI**：2026-12-23 已提交推送（`fd9b823`，测试隔离修正 `95fd16d`：`CursorTests.AFloodDoesNotHoldUpTheWindow` 开始时先恢复默认外观设置，不受先运行的测试影响）。Windows CI（run `51243601938`）执行的 988 项测试全部通过（46 项跳过、0 项失败），并已发布 GitHub 预发行版 `studio-v0.4.0-alpha.38`。

`Forterm.Tests`（旧测试）没有运行：这一版没有改 `Forterm.Core` 和 `Forterm.Desktop`。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.38-windows-x64.zip`（53,561,720 字节） | `f77d2f08b6cdde5d1110e4e9ef8bc613fe574f127eba576c50b84e11a2ea6cc5` |
| `release/Forterm-Studio-0.4.0-alpha.38-windows-x64-setup.exe`（38,790,541 字节） | `0a213c15f7c12b0d1816ec19da1395ef602ce1e8ba6350f3de8460bb63c87834` |
| `release/Forterm-Studio-0.4.0-alpha.38-macos-arm64.dmg`（50,711,480 字节） | `4773cd6e331a80bfc7de92915255581422e9d887a2b915c4192fe9d3984557db` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.38-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.38-osx-arm64/`
- 按保留规则，在本版全部产物校验通过后，已清理上一版 `0.4.0-alpha.37` 本地构建目录与本地发布包；`release/` 下冻结的 Electron `0.1.7` 全部产物完好保留。

## 未做 / 未验证

- 本机 `/Applications/Forterm Studio.app` 因正在运行未自动覆盖，退出后从 DMG 拖入“应用程序”即可生效新图标；Windows 任务栏、开始菜单、桌面快捷方式与安装向导界面的实机显示效果待 Windows 实机查看（Windows CI 已验证打包入口链与安装器）。
- 从旧版升级后，Windows 和 macOS 可能因为系统的图标缓存，暂时仍显示旧图标。
- `forterm-diagnose` 入口原来就没有设置图标，这一版也没有加。
- macOS 的 `Forterm.icns` 仍由 256px 的 PNG 生成，512px 和 1024px 是放大得到的，在很大的显示尺寸下会偏软。
- 安装包与 DMG 无正式开发者签名。
