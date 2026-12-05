# Forterm Studio 0.4.0-alpha.29 交付说明（2026-12-04）

## 背景

- 12-03 用户报告：“mac上面的windows远程桌面不好使 但是我安装了windowsapp啊”。
- 我先给了三个办法：
  1. 在 Windows 上看 IsompSSO 交给 mstsc 的参数；
  2. 先按猜测做一个试验版；
  3. 找厂商的 Mac 客户端。
- 用户说明，网页版堡垒机在 Mac 上本来就打不开 Windows 远程桌面，所以没有厂商的 Mac 客户端可以参考。12-04 用户选了“先做试验版”。

上一版是 `docs/STUDIO-ALPHA28-DELIVERY.md`（已提交推送，发行为 GitHub 预发行版 `studio-v0.4.0-alpha.28`）。本版未单独提交或发行，12-05 与 `0.4.0-alpha.30` 一起提交推送（`7907b8e`），Windows CI 通过后随 `studio-v0.4.0-alpha.30` 一并发行。

## 这是试验

在 Windows 上，Studio 把堡垒机给的一次性会话号交给厂商客户端 IsompSSO，再由它启动 mstsc。IsompSSO 加过壳，看不出它把会话号放在远程桌面连接的哪里。

本版在 Mac 上不再找 IsompSSO，改为让 Windows App 直接连接堡垒机的远程桌面端口，**用会话号当用户名**。这是照堡垒机 SSH 的做法猜的：SSH 那边，会话号就是用户名。所以不一定连得上，要在真堡垒机上试一次才知道。

## 怎么用（Mac）

1. 照常登录不填租户的那家堡垒机。Windows 机器的行上，“远程桌面”左边多了一个“试验”标记。
2. 点“远程桌面”或双击这一行，第一次会弹出说明。点“打开”才会向堡垒机要会话号；点“取消”什么都不发。每个账户的标签页在程序运行期间只问一次。
3. 之后照常向堡垒机要会话（账号、密码的询问和 Windows 上一样），然后打开 Windows App。
4. Windows App 里：
   - 提示证书无法验证时，看清是堡垒机的地址再继续；
   - 要输入账号时，用户名一栏应该已经填好一长串会话号；
   - 密码先留空，不行再试两个英文单引号 `''`；
   - 连不上时，请记下 Windows App 显示的提示。
5. 每打开一次都会向堡垒机要一个新的会话号，会话号用过就作废。

**请把试的结果告诉我**：
- 用户名一栏是不是填好了；
- 密码留空、填 `''` 各是什么结果；
- 有没有出现目标机器的桌面；
- 连不上时 Windows App 的原话。

## 改了什么

- **Mac 上的“远程桌面”交给 Windows App**：
  - 地址是 `rdp://full%20address=s%3A<堡垒机地址>%3A<远程桌面端口>&username=s%3A<会话号>`，用 `/usr/bin/open -b com.microsoft.rdc.macos` 打开，参数逐个传，不经过 shell。
  - 堡垒机地址和端口跟 Windows 上交给 IsompSSO 的一样：门户说 127.0.0.1 时用门户的主机名，否则用门户给的 IP。
  - 打开前，先通过 LaunchServices 按包标识查 Windows App 有没有装；没有就提示到 App Store 下载，什么都不发。
  - `open` 输出的内容不显示，因为可能带着地址，也就带着会话号；只显示退出码。
  - 堡垒机给的地址是 IPv6，或者有特殊字符时，试验版不交给 Windows App，会说明原因。
- **说明和标记**：第一次打开前弹出说明（见上）；行上有“试验”标记；按钮的提示写明“试验”；状态栏写明会话号是用户名、密码怎么试。
- **VNC 不在试验里**：Mac 上点 VNC，提示还不能打开（要交给 IsompSSO，只能在 Windows 上用），什么都不发。
- **门户这一侧完全没变**：要会话的请求、字段和顺序都和 alpha.28 一样。Windows 上照旧交给 IsompSSO。

## 本机验证了什么、没验证什么

- **地址格式**：在本机回环地址上开了一个临时端口，用假的会话号让 Windows App 11.4.4 去连。
  - 值里的冒号不转义时，`open` 直接拒绝：“Unable to interpret … as a path or URL”。
  - 写成 `%3A` 后，`open` 接受了，Windows App 连到了指定的地址和端口。它发来的第一个包是 X.224 连接请求，要求 TLS 或 NLA，里面没有带用户名的 `mstshash` cookie。
- **没验证**：
  - Windows App 有没有从地址里读到 `username`。用户名要到 TLS 或 NLA 之后才发出，那一步要人在 Windows App 里操作。也没能从它的数据目录看出来：
    - 第一次用的是全零的假会话号，这个值在 Windows App 以前的日志里本来就有；
    - 第二次换了独特的假号，但那次 Windows App 没有连进来（见下），它的数据目录里也没有这个号。
  - 堡垒机的远程桌面端口认不认“会话号当用户名”。
  - 这两点都要在真堡垒机上试。
- 第二次在本机试时，30 秒内没有连进来，可能是 Windows App 还停在第一次的错误提示上。没有再试，免得继续在用户屏幕上弹窗口。

## 改动范围

- Studio：
  - `Services/Bastion/FortPortal.cs`：`FortDesktop.WindowsAppAddress`、`IsWindowsAppAddress`。
  - `Services/MacApps.cs`（新）：用 LaunchServices 按包标识查应用，不启动它。
  - `Services/IStudioInteraction.cs`、`Services/DialogInteraction.cs`：
    - `DesktopClientMissing(vnc)`；
    - `DesktopByWindowsApp`；
    - `StartWindowsAppAsync`：先核对地址，再 `open -b`，最多等 20 秒。
  - `ViewModels/BastionAssetsViewModel.cs`：试验的说明（每个账户标签页问一次）、`DesktopTrial`、`DesktopTip`，交给 Windows App 的分支（锁屏检查照旧在交出之前）。
  - `Views/BastionHubView.axaml`：“试验”标记；按钮提示改为绑定。
- 测试：
  - 新增 `MacDesktopTrialTests`（7 项），覆盖：
    - 地址格式和核对；
    - 说明、拒绝后什么都不发、只问一次；
    - 交给 Windows App 而不是 IsompSSO；
    - 启动失败、没装 Windows App；
    - IPv6 地址不交出；
    - 锁屏后不交出；
    - VNC 不在试验里；
    - 真实的 Mac 交互：只在 macOS 上跑，不启动任何程序；
    - 截图。
  - `RemoteDesktopTests` 的几个辅助方法改为 internal，供新测试复用；它的画面测试多了一条：不是 Mac 时没有“试验”标记，提示写的是 IsompSSO。
  - `ScriptedInteraction`：`VncMissing`、`DesktopAsks`、`DesktopByWindowsApp`、`WindowsAppStarted`、`WindowsAppFails`。
- Core、vendor、门户的请求都没有改。版本 0.4.0-alpha.29；数据目录不变。

## 验证

- **本机（macOS，Debug）**：Studio 测试 816 项全部通过，没有跳过（alpha.28 是 809 项）。
- **截图**（无头软件渲染，不是真窗口）：`avalonia/evidence/studio-0.4.0-alpha.29/bastion-tab-desktop-trial.png`，Windows 机器的行上“远程桌面”左边有“试验”。
- **变异测试**：改坏 20 处，全部被测试发现。改坏的是：
  - VNC 也走试验；
  - 不弹说明；
  - 每次都弹说明；
  - 拒绝后照样往下走；
  - 交给 IsompSSO 而不是 Windows App；
  - 交给 Windows App 后又交给 IsompSSO；
  - VNC 也按远程桌面问能不能打开；
  - 去掉锁屏检查；
  - 冒号不转义；
  - 不查主机、不查会话号、不查端口、不做 IDN 转换；
  - 地址核对不锚定结尾、不限端口；
  - `open` 前不核对地址；
  - Mac 上允许 VNC；
  - “试验”标记总是显示；
  - 提示写死；
  - 没装 Windows App 也当作装了。

  每次都还原了源码，并检查过。脚本按退出码判断，没有记下失败的测试名；手动复核了“每次都弹说明”那一处，是 `OnAMacTheRemoteDesktopGoesToWindowsApp` 的断言失败（说明应该只问一次，实际问了三次）。
- **原生 Mac 窗口（打包产物）**：
  - `native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过；
  - 用 DMG 里的 app 跑默认模式，12 项全部通过；
  - 这项检查不打开“堡垒机”标签页，试验的说明框和“试验”标记只在无头截图里看过。
- **截图在还原后的源码上重画过**：变异测试也会写截图，所以跑完变异后又用还原的源码重跑了画面测试，截图与之前的字节数相同。
- **Mac 入口**（目录版和 DMG 里的 app 结果相同）：
  - `--runtime-check` 报版本 0.4.0-alpha.29；
  - `xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；
  - `forterm-diagnose` 退出码 0，且 `networkRequested:false`；
  - 输出里没有密码。
- **打包产物**：
  - ZIP 共 290 个文件，与发布目录的 247 个文件和 43 个许可证文件逐字节一致；
  - 安装包含 290 个文件；
  - 三个包的 `.sha256` 都核对通过。
- **DMG**：
  - `codesign --verify --deep --strict` 通过；
  - Info.plist 版本 0.4.0-alpha.29（构建号 0.4.0.29），最低系统 12.0；
  - `Contents/MacOS` 共 243 个文件：221 个和目录版逐字节一致；另外 22 个都是 Mach-O，去掉两边的签名后，只差 `__LINKEDIT` 段的 `vmsize`；
  - `hdiutil verify` 通过。
- **新改动扫描**：没有真实地址、令牌或私钥（测试里的 IPv6 是文档专用的 2001:db8::/32）。
- **Windows CI**（run 47512916563，提交 `7907b8e`，与 alpha.30 一起）：第一次运行全部通过——Studio 测试 797 项通过、45 项跳过、0 项失败（共 842 项；跳过项均为需要 `/bin/sh`、bash、OpenSSH `sftp-server`、macOS `hdiutil` 或 macOS LaunchServices 的平台测试），入口链、隐藏启动、NSIS 安装/升级/卸载与三种真实窗口检查全部通过。没有在 Windows 10/11 实机上运行过。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.29-windows-x64.zip`（53,168,847 字节） | `c30a24ab922859e134f5e1ed134e933fb9043b416829ea1994fe7a87622a98de` |
| `release/Forterm-Studio-0.4.0-alpha.29-windows-x64-setup.exe`（38,607,188 字节） | `1259600133432d8e8e95e457aab8b7d31d709b5d97f405e7f048c48c3a3f7386` |
| `release/Forterm-Studio-0.4.0-alpha.29-macos-arm64.dmg`（50,212,995 字节） | `57c54626afbc551d9470ad9865940e1f418f2c56dcd00d0c4f0731f825c14fc6` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.29-win-x64/`（已在 alpha.30 校验通过后按保留规则清理）
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.29-osx-arm64/`（已在 alpha.30 校验通过后按保留规则清理）
- 按保留规则，alpha.28 的包和目录版在本版验证后删除；本版的包和目录版在 `0.4.0-alpha.30` 打包校验通过后已删除（本版改动已全部包含在 `studio-v0.4.0-alpha.30` 预发行版中）。

## 未做 / 未验证

- **试验本身没有在真堡垒机上用过**，能不能连上完全不知道。见“本机验证了什么、没验证什么”。
- VNC 在 Mac 上仍然打不开。如果远程桌面的试验成功，VNC 大概可以照样做（Windows 上它也是交给远程桌面程序）。
- 试验的说明框只在无头测试里走过，没有在真窗口里看过。
- alpha.28 里记下的刷新问题这一版没有修：同一目录还有一次读取没回来时，“刷新”用那次的结果。
- alpha.25 到 alpha.28 里列出的其他未做和未验证事项都还在。
