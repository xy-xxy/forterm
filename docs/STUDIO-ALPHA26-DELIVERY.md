# Forterm Studio 0.4.0-alpha.26 交付说明（2026-12-02）

用户 12-02 看过 alpha.25 后发来连接库顶部的截图（“堡垒机账户 / 导入 / 导出全部”），要求：“这个位置的堡垒机按钮删掉”。

上一版是 `docs/STUDIO-ALPHA25-DELIVERY.md`（root 模式补齐、Mac 的 DMG）。本版包含 alpha.25 的全部内容。12-03 与 alpha.25、alpha.27、alpha.28 一起提交推送（`6a08259`），没有单独发行（发行的是 alpha.28）。

## 改了什么

- 连接库顶部右侧去掉了“堡垒机账户”按钮，只剩“导入”和“导出全部”。
- 堡垒机账户照旧在“堡垒机”标签页里管理：
  - 左上角的钥匙按钮：编辑、删除、动态口令（打开的还是原来那个“堡垒机账户”窗口）；
  - “+ 账户”，以及没有账户时中间的“添加堡垒机账户”。
- 其余不变。

## 改动范围

- `Views/LibraryView.axaml`：删掉这个按钮。`LibraryViewModel.AccountsCommand` 保留，“堡垒机”标签页的钥匙按钮用的就是它。
- 新增 `tests/Forterm.Studio.Tests/Alpha26Tests.cs`（`BastionAccountsAreManagedInTheirTabOnly`）：
  - 连接库顶部有“导入”“导出全部”，没有“堡垒机账户”；
  - “堡垒机”标签页的钥匙按钮还在，命令和原来那个按钮相同；“添加”按钮也在。
- 版本 0.4.0-alpha.26（Studio 项目、`StudioPaths`、测试项目，两个打包脚本说明里的示例）。
- Core、vendor 没有改动；数据目录不变。

## 验证

- **本机（macOS，Debug）**：Studio 测试 789 项全部通过，没有跳过（alpha.25 是 788 项）。
- **新测试能发现问题**：把按钮临时加回去，`BastionAccountsAreManagedInTheirTabOnly` 失败（“堡垒机账户”又出现了）；删掉后通过。
- **截图**：`avalonia/evidence/studio-0.4.0-alpha.26/library-header.png`（无头软件渲染，不是真窗口）。连接库顶部只剩“导入”“导出全部”，“堡垒机”标签页里有钥匙按钮和“+ 账户”。
- **原生 Mac 窗口（打包产物）**：
  - `native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过；
  - 用 DMG 里的 app 跑默认模式，12 项全部通过。
- **Mac 入口**（目录版和 DMG 里的 app 结果相同）：
  - `--runtime-check` 报版本 0.4.0-alpha.26；
  - `xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；
  - `forterm-diagnose` 退出码 0，且 `networkRequested:false`；
  - 输出里没有密码。
- **打包产物**：
  - ZIP 共 290 个文件，与发布目录的 247 个文件和 43 个许可证文件逐字节一致；
  - 安装包含 290 个文件；
  - 三个包的 `.sha256` 都核对通过。
- **DMG**：
  - `codesign --verify --deep --strict` 通过；
  - Info.plist 版本 0.4.0-alpha.26（构建号 0.4.0.26），最低系统 12.0；
  - `Contents/MacOS` 共 243 个文件：221 个和目录版逐字节一致，22 个 Mach-O 只多了签名；
  - `hdiutil verify` 通过。
- **新改动扫描**：没有真实地址、令牌或私钥。
- **Windows CI**：12-03 与 alpha.28 一起推送后才运行（run 47064418841，提交 `6a08259`）。第一次有 1 项与本版无关的失败，只重跑失败的任务后全部通过，详见 `docs/STUDIO-ALPHA28-DELIVERY.md`。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.26-windows-x64.zip`（53,160,339 字节） | `c142814dc371bfbd1cd79ea1c44ebabfa6d55a9afbb3f26481e3dbaad3d8737a` |
| `release/Forterm-Studio-0.4.0-alpha.26-windows-x64-setup.exe`（38,603,543 字节） | `5c0473d3402d41848559426119e600cf64eafb584ac78038653a901200e0d0ae` |
| `release/Forterm-Studio-0.4.0-alpha.26-macos-arm64.dmg`（50,224,694 字节） | `b74de46dd6b06e628afaab5789c8753b3e39a959570385693346c40a47380024` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.26-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.26-osx-arm64/`
- 按保留规则，alpha.25 的包（ZIP、安装包、DMG 和各自的 `.sha256`）和两个目录版在本版验证后已删除。alpha.25 没有发行过，它的交付说明留着。

## 未做 / 未验证

- alpha.25 里列出的未做和未验证的事项都还在，尤其是：没有在真实服务器上用过 root 模式；没有在 Windows 实机上运行过（只有 Windows CI 虚拟机）；安装包和 DMG 都没有正式签名。
- 按钮删掉后的样子只在无头渲染的截图里看过。Mac 真窗口检查（`native-check.py`）跑过，但它不检查这个按钮；也没有在 Windows 上看过。
- **VNC（用户 12-02 问的）没有做**：用户选了“堡垒机里的机器”和“Studio 内置查看器”。还缺两样资料：
  - 一份在堡垒机网页上打开 VNC 机器的录制（HAR）；
  - 厂商客户端打开 VNC 时启动的程序和命令行格式。

  客户端 `sso.exe` 加过壳，堡垒机那一端是不是标准 VNC 协议，只能从这两样看出来。资料到之前不按猜测写。
