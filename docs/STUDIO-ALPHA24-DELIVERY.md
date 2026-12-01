# Forterm Studio 0.4.0-alpha.24 交付说明（2026-12-01）

用户 12-01 看过 alpha.23 的“命令提示”后要求：候选列表“改成按下键来选择”，不再用左键点击。

上一版是 `docs/STUDIO-ALPHA23-DELIVERY.md`（命令提示）。12-01 用户说“提交 推送 发行版”：alpha.23 和本版一起提交推送（`331852d`），Windows CI 通过后发行为 GitHub 预发行版 `studio-v0.4.0-alpha.24`（https://github.com/xy-xxy/forterm/releases/tag/studio-v0.4.0-alpha.24），附安装包、ZIP 和 `SHA256SUMS.txt`；下载回来逐个核对过 SHA256。

## 改了什么

- **↓ 进入列表**：下方有候选列表时，按 **↓** 进入列表并往下选，再按 ↓ 继续往下；到最后一条就停住。
- **↑ 往回**：按 **↑** 往上，回到最上面时，又回到最合适的那条（灰色提示）。
- **灰色文字跟着选择变**：光标后的灰色文字始终是当前选中的那条，选中的一行在列表里高亮。
- **Tab 填入选中的那条**：只填你已经输入之后的部分，不删、不改已经输入的内容，也不会自动执行。
- **↑↓ 照常交给 shell 的情况**：
  - 没有选中列表里的任何一条时，↑ 照常交给 shell（翻历史）；
  - 没有列表（只有一条提示，或没有提示）时，↓ 也照常交给 shell。
  - ↓/↑ 只在列表正为屏幕上这一行显示时才拿来选择。
- **鼠标不再操作列表**：列表只做显示，点击、拖动都落到下面的终端上（可以照常选中文字），不会误填。
- **列表底部有一行小字**：“↓ ↑ 选择 · Tab 填入”。
- **其余不变**：提示的来源、等屏幕跟上的规则、记住的命令和不记的命令、设置，都和 alpha.23 一样。

## 改动范围

- `Controls/StudioTerminalControl.Hints.cs`：
  - ↓/↑ 选择；
  - 灰色文字和 Tab 跟着选择走；
  - 列表不接收鼠标，加了底部小字；
  - 去掉点击填入。
- `tests/Forterm.Studio.Tests/CommandHintsTests.cs`：点击填入的测试换成 `TheArrowsChooseFromTheList`。
- 版本 0.4.0-alpha.24（Studio 项目、`StudioPaths`、测试项目、安装包脚本）；CLAUDE.md 的“命令提示”一段同步更新。
- vendor、Core 没有改动；数据目录不变。

## 验证

- **本机（macOS，Debug）**：Studio 测试 763 项全部通过（`CommandHintsTests` 70 项，点击的测试换成了方向键的测试，总数不变）。新测试覆盖：
  - ↓ 进入列表、往下、到底停住，↑ 往回，灰色文字和高亮跟着变；
  - 方向键没有发给 shell；
  - 鼠标点击列表什么都不填；
  - Tab 填入选中的那条，之后列表收起；
  - 回到最合适的那条后再按 ↑，交给 shell；
  - 没有列表时 ↓ 交给 shell。
- **变异测试**：把新代码逐处改坏 4 处，测试全部发现：
  - 没有列表时也拿走方向键；
  - 在最合适的那条上也拿走 ↑；
  - Tab 不管选择、总填最合适的；
  - 方向键选择之后仍发给 shell。
- **截图**：`avalonia/evidence/studio-0.4.0-alpha.24/hints-list.png`、`hints-list-chosen.png`（无头软件渲染，不是真窗口）。
- **原生 Mac 窗口（打包产物）**：`native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过。
- **Mac 入口**：
  - `--runtime-check` 报版本 0.4.0-alpha.24，终端补丁 `ghost-text-v19`；
  - `xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；
  - `forterm-diagnose` 退出码 0，且 `networkRequested:false`；
  - 输出里没有密码。
- **打包产物**：ZIP 共 290 个文件，与发布目录的 247 个文件和 43 个许可证文件逐字节一致；安装包含 290 个文件。
- **新改动扫描**：没有真实地址、令牌或私钥。
- **Windows CI**：Windows CI（run 46626860323，提交 `331852d`，alpha.23 与 alpha.24 一起）全部通过：Studio 测试 741 项通过、22 项跳过（共 763 项；跳过的是 Windows 上没有 sh / OpenSSH sftp-server 的测试），入口链、隐藏启动、安装/升级/卸载、三种真实窗口检查都通过。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.24-windows-x64.zip`（53,141,457 字节） | `642edc5aae3bb39436bcb23b50260a74dea481aed0e8593d7163acf78444aa54` |
| `release/Forterm-Studio-0.4.0-alpha.24-windows-x64-setup.exe`（38,588,358 字节） | `e18976db4c859978f22d0e2d5374f1b338b1adeee958d52531ae53f1f3ee707a` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.24-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.24-osx-arm64/`
- 按保留规则，alpha.23 的包和目录版在本版验证后已删除。

## 未做 / 未验证

- **没有在真实服务器、堡垒机上用过。** 尤其是：
  - 回显很慢时，提示出现得快不快、手感怎么样；
  - 有列表时 ↓ 被拿来选择，你是否习惯。
- **列表显示时，↓ 不再交给 shell。** 平时在 shell 里很少用 ↓，但如果你在翻历史的途中正好出现了列表，↓ 会先进入列表。
- **alpha.23 里的其他未验证项照旧**：
  - 输入法组字时的表现；
  - Windows 实机上的表现（只有 CI 虚拟机）；
  - 少数提示符认不出来。
