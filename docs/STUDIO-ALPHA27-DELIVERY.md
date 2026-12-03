# Forterm Studio 0.4.0-alpha.27 交付说明（2026-12-02）

用户 12-02 问：“能不能把 VNC 远程的功能加里”。用户选了“堡垒机里的机器”和“Studio 内置查看器”。我当时说明：要先看到打开 VNC 的录制，才知道堡垒机那一端是不是标准 VNC；是就做内置查看器，不是就像远程桌面那样交给厂商客户端。随后用户给了录制，即文稿里以门户地址命名的那份 `.har`，内容是在不填租户的那家门户上打开一台 Linux 机器的 VNC。录制照例只用本机的 `har-summary.py` 读：只看请求顺序、字段名和长度，不看地址、账号、密码和会话号。

上一版是 `docs/STUDIO-ALPHA26-DELIVERY.md`。本版包含 alpha.25 和 alpha.26 的全部内容。12-03 与 alpha.25、alpha.26、alpha.28 一起提交推送（`6a08259`），没有单独发行（发行的是 alpha.28）。

## 结论：做成交给客户端，没有做内置查看器

这份录制里没有网页脚本。下面对照的脚本，是 11-30 那几份录制里这家门户的 `sso-list.js`。当时已经读过，这次从当时的会话记录里找回来对照（那几份录制已经不在文稿里了）。

- 点一台机器的“vnc”客户端（编号 1000000000023）后，网页要 VNC 会话（`getSsoVncData`）。录制里的 11 个字段和顺序，和脚本一字不差。
- 拿到会话后，网页的 `getSsoClient` 对 VNC 协议（1000000000007）和远程桌面协议（1000000000008）走同一个分支，交给厂商客户端的地址是 `门户地址 远程桌面端口 mstsc 会话号 vnc 目标地址`。
- 地址里写的是 Windows 的远程桌面程序（mstsc）和堡垒机的远程桌面端口。所以客户端很可能是用远程桌面打开 VNC 机器，堡垒机在客户端这一侧大概不说 VNC 协议。这是从地址推断的：客户端加过壳，看不到它对第 5 项 `vnc` 怎么处理。

所以没有做“Studio 内置的 VNC 查看器”，按此前说好的退路，做成和远程桌面（alpha.21）一样交给 IsompSSO。Studio 要自己显示，得知道堡垒机在这个端口上说的是什么协议、客户端怎样把会话号交过去。这些都在加过壳的 `sso.exe` 里，现在看不到。

## 录制里的过程（和网页脚本逐项对过）

1. `sso/get_operator_client_by_resource`：这台机器的客户端是 Xshell、vnc、Xftp，协议是 SSH2、TELNET、FTP、SFTP、VNC；
2. （约 22 秒，用户在网页弹框里填目标机器的账号和密码）
3. `equipment/get_super_ip`：会话地址（vip）；
4. `sso/get_sso_graphic`：要 VNC 会话，客户端编号 1000000000023，带账号、密码（编码后）、屏幕大小；回答里的协议是 VNC（1000000000007）；
5. `process/set_double_approval_sid`：登记会话号；
6. 然后网页打开 `isomp://` 地址（录制里看不到，按脚本）。

脚本里，VNC 这一支和远程桌面有几处不同，Studio 都照着做：

- 只有 `$user`、`$user(local)` 弹框问账号和密码；其他账号（包括 `$anonymous`）不问，也不查 `is_no_pass`，账号和密码都发 `undefined`；
- 弹框只要求密码不能为空，账号可以不填（不填就发空）；
- 不读机器的远程桌面设置（`select_resource`、`get_saved_rdp`）。

## 内容

- **资产列表**：在不填租户的门户上，不是 Windows 的机器在 SSH、SFTP 旁边多一个“VNC”按钮。资产列表不说明哪台机器有 VNC（网页是在展开一行时再问的），所以点了再问门户。门户的回答里必须列着 VNC 协议和 vnc 客户端才往下走；没有列（包括门户一个客户端都没给）就说“这台资产没有开放 VNC”，不要会话。双击一行仍然打开 SSH。Windows 机器照旧只有“远程桌面”。
- **打开 VNC**（`FortPortal.OpenVncAsync`）的顺序和字段都按网页来，账号的处理见上一节。
- **交给客户端**：和远程桌面完全相同。
  - 先检查这台电脑能不能交（必须是 Windows，且有 IsompSSO 注册的 `isomp` 协议），不能交就直接说明，**什么也不向门户发送**；
  - 等门户回答时程序锁了屏的，不交出；
  - 系统打不开时不显示地址（地址里有会话号）。
  - 状态栏显示“已交给堡垒机客户端打开 … 的 VNC”。
  - 不是 Windows、没装客户端时的说明改成了“远程桌面和 VNC 都要交给……”（原来只说远程桌面）。
  - 这台机器在“账号”里选了保存的“目标主机凭据”时，VNC 也用它，不再问（和远程桌面一样）。VNC 的密码和登录密码不同时，要在“账号”里改选“每次填写”。
- **拒绝的情况**（都说明原因）：
  - 这台机器没有开放 VNC，或者门户没有给它配置 vnc 客户端；
  - 门户用的是更早的图形会话方式（`fortRDPVersion` 为 0）；
  - 门户给的会话不是 VNC，或者目标地址里有空格等字符；
  - 远程桌面端口不是一个端口；
  - 填了租户的那一版门户（没有录制）。

## 改动范围

- Studio：
  - `Services/Bastion/FortPortal.cs`：
    - 新增 `OpenVncAsync`；
    - 远程桌面和 VNC 共用“读机器的客户端”和“要会话、登记”两段（`ClientOfferedAsync`、`GraphicSessionAsync`），远程桌面的行为和说明文字不变（VNC 要求客户端列表里列着它，远程桌面照旧在门户不给列表时放过）；
    - `FortDesktop` 多一个协议名，默认 `rdp`。
  - `ViewModels/BastionAssetsViewModel.cs`：
    - 行上的 `OffersVnc`、`VncCommand`；
    - VNC 走远程桌面同一条交给客户端的流程；
    - 问 VNC 账号时账号可以不填。
  - `Views/BastionHubView.axaml`：“VNC”按钮，“打开”一栏从 170 加宽到 200。
  - `Services/DialogInteraction.cs`：客户端不在时的两句说明。
- 测试门户 `tooling/fort_portal_fixture.py`：
  - `FORT_VNC=1` 时，Linux 机器按录制给出客户端和协议，并加上 `$user(local)`、`$anonymous` 两个账号；
  - `get_sso_graphic` 严格检查 VNC 请求：调用顺序（读客户端之后只有 vip，没有 `is_no_pass`）、11 个字段及其顺序、哪些账号带了账号密码、其他账号的 `undefined`；
  - 新的失败开关：`vnc-client`、`no-clients`、`vnc-protocol`、`vnc-target`；
  - 远程桌面和 VNC 填写的账号、密码必须恰好 URL 编码两次（`twice`；原来解码两次就算对，编码一次也能通过）。
- 测试：新增 `VncTests`（16 项）。
- Core、vendor 没有改动。版本 0.4.0-alpha.27；数据目录不变。

## 验证

- **本机（macOS，Debug）**：Studio 测试 805 项全部通过，没有跳过（alpha.26 是 789 项）。第一次全量是 804 项全部通过，审查后的修改加了 1 项，又全量跑了一次。
- **截图**：`avalonia/evidence/studio-0.4.0-alpha.27/bastion-tab-vnc.png`（无头软件渲染，不是真窗口）。Linux 机器一行是 SSH、SFTP、VNC，Windows 机器只有“远程桌面”。测试检查三个按钮都在自己那一行里、没有超出窗口。
- **变异测试**：
  - 第一轮改坏 18 处，全部被测试发现：哪些账号要问、版本 0、不问客户端、客户端编号、空账号、协议名、协议检查、地址格式、租户、空密码、空账号被拒、按钮出现在 Windows 行和有租户的门户、VNC 标志丢失、锁屏、问题文字。
  - 审查后的修改又改坏 3 处（客户端列表不列也放过、VNC 和远程桌面的账号只编码一次），全部被发现。其中远程桌面那一处，第一次因为文件里有两处相同的代码没有执行，用唯一的上下文重跑后被发现。
  - 每次都还原了源码，并检查过。
- **独立审查**（只读）：没有找到阻断问题，远程桌面的行为逐行对过没有变。据此改了：
  - 门户不给客户端列表时 VNC 不再往下走；
  - 客户端不在时的说明带上 VNC；
  - 测试门户检查两次编码、本次打开前问过版本；
  - “什么也不发送”的测试改为数全部请求；
  - “堡垒机按远程桌面交给客户端”改写成推断。

  审查提出的两处依据不在摘录里，我在网页脚本里查过：`IsWeb` 只认客户端 1000000000029，所以 vnc 客户端走 `isomp://`；`webvip` 来自 `getVip`，与 `VipAsync` 一致。
- **原生 Mac 窗口（打包产物）**：
  - `native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过；
  - 用 DMG 里的 app 跑默认模式，12 项全部通过。
- **Mac 入口**（目录版和 DMG 里的 app 结果相同）：
  - `--runtime-check` 报版本 0.4.0-alpha.27；
  - `xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；
  - `forterm-diagnose` 退出码 0，且 `networkRequested:false`；
  - 输出里没有密码。
- **打包产物**：
  - ZIP 共 290 个文件，与发布目录的 247 个文件和 43 个许可证文件逐字节一致；
  - 安装包含 290 个文件；
  - 三个包的 `.sha256` 都核对通过。
- **DMG**：
  - `codesign --verify --deep --strict` 通过；
  - Info.plist 版本 0.4.0-alpha.27（构建号 0.4.0.27），最低系统 12.0；
  - `Contents/MacOS` 共 243 个文件：221 个和目录版逐字节一致；另外 22 个都是 Mach-O，去掉两边的签名后，只差 `__LINKEDIT` 段的 `vmsize`（签名占的空间）；
  - `hdiutil verify` 通过。
- **新改动扫描**：没有真实地址、令牌或私钥。录制的文件名就是门户地址，最初写进了计划和本说明，已改掉。
- **Windows CI**：12-03 与 alpha.28 一起推送后才运行（run 47064418841，提交 `6a08259`）。第一次有 1 项与本版无关的失败，只重跑失败的任务后全部通过，详见 `docs/STUDIO-ALPHA28-DELIVERY.md`。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.27-windows-x64.zip`（53,164,142 字节） | `1b048b9f76e5f305459352cb60627117567fed80afe4f4fda9fd5e450b6abc92` |
| `release/Forterm-Studio-0.4.0-alpha.27-windows-x64-setup.exe`（38,609,755 字节） | `7b420f744ed119d7e2512c57de6e04541909efc30192e5782a24c5ef575bbd49` |
| `release/Forterm-Studio-0.4.0-alpha.27-macos-arm64.dmg`（50,174,379 字节） | `996f9d3ee73174d48ca18ea58da25ada2f2f7a730cabca1a4e556680551bbf88` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.27-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.27-osx-arm64/`
- 按保留规则，alpha.26 的包（ZIP、安装包、DMG 和各自的 `.sha256`）和两个目录版在本版验证后已删除。alpha.26 没有发行过，它的交付说明留着。

## 未做 / 未验证

- **没有在真实门户上用过**，也没有真的交给过 IsompSSO：只对本地测试门户验证过，测试里不启动客户端。录制里看不到网页打开的 `isomp://` 地址，它的格式来自网页脚本。
- **没有做 Studio 内置的 VNC 查看器**，原因见“结论”。
- 填了租户的那家门户没有 VNC 的录制，没做，那家的行不变。
- 门户的 `fortRDPVersion` 为 0 时，网页的 VNC 会照另一种方式发账号密码。没有录制，Studio 直接拒绝。
- 录制里登记会话之后，网页还有一次 `get_operator_client_by_resource`，看起来是刷新这一行。Studio 没有发。
- 窗口很窄（接近最小宽度 960）又打开了“目标主机凭据”面板时，名称和地址两栏会挤得很窄。这个问题以前就有，“打开”一栏加宽 30 后更明显，没有改。
- alpha.25、alpha.26 里列出的未做和未验证的事项都还在（root 模式没有在真实服务器上用过；没有在 Windows 实机上运行过（只有 CI 虚拟机）；安装包和 DMG 都没有正式签名）。
