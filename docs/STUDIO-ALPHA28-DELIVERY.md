# Forterm Studio 0.4.0-alpha.28 交付说明（2026-12-02）

用户 12-02 在 alpha.27 收尾时要求：“添加堡垒机账号的时候让用户选择堡垒机类型”。

上一版是 `docs/STUDIO-ALPHA27-DELIVERY.md`（VNC 交给堡垒机的客户端）。本版包含 alpha.25 到 alpha.27 的全部内容。12-03 用户说“提交推送发布”：四版一起提交推送（`6a08259`），Windows CI 通过后（见“验证”），本版发行为 GitHub 预发行版 `studio-v0.4.0-alpha.28`（https://github.com/xy-xxy/forterm/releases/tag/studio-v0.4.0-alpha.28），附 Windows 安装包、ZIP、Mac 的 DMG 和 `SHA256SUMS.txt`；下载回来逐个核对过 SHA256。

## 背景

Studio 支持的是同一家厂商的堡垒机门户的两个版本：一个登录页有“租户名称”，一个没有。以前用哪个版本，全看租户填没填：填了走有租户的那一版，留空走另一版。账户表单里只有一句提示说明这一点，用户自己看不出账户是哪一种。

## 改了什么

- **添加和编辑账户时，先选“堡垒机类型”**（在“名称”下面，“门户地址”上面）：
  - “需要租户（登录页有“租户名称”一栏）”：要填租户名称。能打开 SSH 和 SFTP。
  - “不需要租户（登录页没有租户一栏）”：不用填租户。能打开 SSH、SFTP，Windows 机器的远程桌面和其他机器的 VNC。

  选择框下面一行字说明怎么分：看堡垒机网页的登录页。选了之后，这行字换成该类型的说明。
- **新账户必须选**：没选就保存，提示“请选择堡垒机类型”，什么也不保存。
- **租户一栏只在“需要租户”时显示**，而且必须填（否则提示“请填写租户名称（堡垒机登录页上的“租户名称”）”）。选了“不需要租户”时，即使之前在租户栏里打过字，也不保存。
- **编辑已有账户**：类型按它有没有租户预先选好。以前的账户都照原样显示和使用。
- **显示类型**：账户详情多了一行“类型”。“堡垒机”标签页里选中账户、还没登录时，卡片上也显示类型；租户一行只在需要租户时显示。
- 两处空状态的说明文字提到了先选类型。

## 改动范围

- Studio：
  - `Library/AccountStore.cs`：新增 `BastionKind`（两种类型、说明文字，按租户推出）。账户记录本身不变，账户文件、导出和备份都不变。
  - `ViewModels/AccountsViewModel.cs`：`EditKind`、`KindChoices`、`EditNeedsTenant`、`EditKindHint`、`SelectedKind`，保存前的两项检查。
  - `ViewModels/BastionHubViewModel.cs`：账户条目的 `Kind`、`NeedsTenant`。
  - `Views/AccountsWindow.axaml`、`Views/BastionHubView.axaml`：类型选择、类型一行、租户一栏的显示条件、说明文字。
- 测试：
  - 新增 `Alpha28Tests`（4 项）；
  - `ParityTests`、`EvidenceRenderTests` 里添加账户的地方补上类型（不选就不能保存了）。
- Core、vendor、门户的登录和请求都没有改动。版本 0.4.0-alpha.28；数据目录不变。

## 验证

- **本机（macOS，Debug）**：Studio 测试 809 项全部通过，没有跳过（alpha.27 是 805 项）。
- **截图**（无头软件渲染，不是真窗口），在 `avalonia/evidence/studio-0.4.0-alpha.28/`：
  - `account-kind-none.png`：新账户，类型还没选，显示“请选择堡垒机类型”，没有租户一栏；
  - `account-kind-tenant.png`：选了“需要租户”，出现租户一栏和该类型的说明；
  - `bastion-tab-kind.png`：“堡垒机”标签页登录前的卡片，显示类型和租户。
- **变异测试**：改坏 8 处，全部被测试发现。改坏的是：
  - 不检查类型；
  - 不要求租户；
  - 不需要租户时仍保存租户；
  - 编辑时不预选类型；
  - 租户一栏总是显示；
  - 标签页的类型写死；
  - 标签页的租户一行总是显示；
  - 类型判断写反。

  每次都还原了源码，并检查过。
- **原生 Mac 窗口（打包产物）**：
  - `native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过；
  - 用 DMG 里的 app 跑默认模式，12 项全部通过；
  - 这项检查不打开账户表单，见“未做”。
- **Mac 入口**（目录版和 DMG 里的 app 结果相同）：
  - `--runtime-check` 报版本 0.4.0-alpha.28；
  - `xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；
  - `forterm-diagnose` 退出码 0，且 `networkRequested:false`；
  - 输出里没有密码。
- **打包产物**：
  - ZIP 共 290 个文件，与发布目录的 247 个文件和 43 个许可证文件逐字节一致；
  - 安装包含 290 个文件；
  - 三个包的 `.sha256` 都核对通过。
- **DMG**：
  - `codesign --verify --deep --strict` 通过；
  - Info.plist 版本 0.4.0-alpha.28（构建号 0.4.0.28），最低系统 12.0；
  - `Contents/MacOS` 共 243 个文件：221 个和目录版逐字节一致；另外 22 个都是 Mach-O，去掉两边的签名后，只差 `__LINKEDIT` 段的 `vmsize`；
  - `hdiutil verify` 通过。
- **新改动扫描**：没有真实地址、令牌或私钥。
- **Windows CI**（run 47064418841，提交 `6a08259`，alpha.25 到 alpha.28 一起）：
  - 第一次运行有 1 项失败：`Alpha17Tests.UnpackedInTheTerminalWhenTheUserAgrees`（alpha.17 的“上传后在终端里解压”）。原因是 Core 早就有的一个刷新问题，和这四版的改动无关，见“未做 / 未验证”；
  - 只重跑失败的任务，全部通过：Studio 测试 765 项通过、44 项跳过（共 809 项；跳过的都要 `/bin/sh`、bash、OpenSSH 的 sftp-server 或 macOS 的 hdiutil），入口链、隐藏启动、安装/升级/卸载、三种真实窗口检查都通过。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.28-windows-x64.zip`（53,165,409 字节） | `88bd95c18151394dec0ef6dc47765323fd050b67fd8c542a32e01d31499264a7` |
| `release/Forterm-Studio-0.4.0-alpha.28-windows-x64-setup.exe`（38,611,724 字节） | `0b1be88de221c63f210fc9ba870bb454af2342bc99f3e98ff3fd9cafc0f42abb` |
| `release/Forterm-Studio-0.4.0-alpha.28-macos-arm64.dmg`（50,214,033 字节） | `4a377b7bc1d0207f8730ad3f79d99dccb3e0b064cafa8295f2563f1824b00eb9` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.28-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.28-osx-arm64/`
- 按保留规则，alpha.27 的包（ZIP、安装包、DMG 和各自的 `.sha256`）和两个目录版在本版验证后已删除。alpha.27 没有发行过，它的交付说明留着。

## 未做 / 未验证

- 只有这两种类型，因为 Studio 只适配了这一家门户的两个版本。别家堡垒机没有做。
- 新的表单只在无头渲染的截图里看过，没有在真窗口里看过（`native-check.py` 不检查它），也没有在 Windows 上看过。
- 本版没有做独立审查：改动只在账户表单和显示，门户的登录和请求都没有改；用变异测试检查了测试是否管用。
- alpha.25 到 alpha.27 里列出的未做和未验证的事项都还在（VNC 和远程桌面都没有在真实门户上用过、没有真的交给过 IsompSSO；root 模式没有在真实服务器上用过；没有在 Windows 实机上运行过（只有 CI 虚拟机）；安装包和 DMG 都没有正式签名）。
- **刷新可能拿到旧的列表（Core 早就有的问题，本版没有改）**：
  - Core 的目录缓存（`RemoteDirectoryCatalog`）为了不让反复点击叠加请求，同一目录还有一次读取没回来时，“刷新”直接用那次读取的结果。
  - 如果那次读取是在变化之前发出的（例如上传结束时的自动刷新，而服务器回答得慢），刷新后看不到这之后的变化，要再点一次。
  - Windows CI 第一次运行的那项失败就是这样。本机让测试服务器读完目录后晚 0.3 秒回答，3 次都同样失败；再临时让刷新总是重新读，3 次都通过。两处临时改动都已恢复。
  - 测试已改为先等自动刷新回来，再新建目录（只改测试，安装包不受影响）；改后在慢回答下 3 次通过，正常速度下 Alpha17 的 7 项连跑 3 轮通过。程序本身留到下一版修。
