# Forterm Studio 0.4.0-alpha.21 交付说明（2026-12-01）

用户 12-01 问：堡垒机里的 Windows 机器能不能拉起来。随后给了一份录制（文稿里的 `download.devtools`，其实是 HAR），内容是在不填租户的那家门户上打开一台 Windows 机器的远程桌面。录制照例只用本机的 `har-summary.py` 读：只看请求的顺序、字段名和长度，不看地址、账号、密码和会话号。

上一版是 `docs/STUDIO-ALPHA20-DELIVERY.md`。12-01 用户说“提交推送”后，本版和 alpha.17 到 alpha.22 一起提交推送。

## 做法

Studio 自己登录门户、要远程桌面会话，再像门户网页一样，把会话交给电脑上已装的堡垒机客户端（IsompSSO），由它启动远程桌面。Studio 自己不显示远程桌面。

这样做是因为：客户端 `sso.exe` 加过壳，看不出它把会话号怎么交给远程桌面程序（`mstsc`），所以不自己猜，交给厂商的客户端处理。

## 录制里的过程（和网页脚本逐项对过）

点一台 Windows 机器的“rdp”客户端后，网页依次：

1. `sso/get_operator_client_by_resource`：这台机器的客户端是 `rdp`，协议是 FTP 和 RDP；
2. `resource/select_resource`：读这台机器的远程桌面设置（`fortRdpCode`）；
3. `resource/get_saved_rdp`：读这些设置允许的项目；
4. `sso/is_no_pass`：这个账号门户是否没有保存密码；录制里是“没有”，于是网页弹框让用户填目标机器的密码；
5. `equipment/get_super_ip`：会话地址（vip）；
6. `sso/get_sso_graphic`：要远程桌面会话；录制里的 11 个字段及其顺序，和脚本里 `getSsoVncData` 一字不差；
7. `process/set_double_approval_sid`：登记会话号；
8. 然后网页打开 `isomp://` 加上“门户地址 远程桌面端口 mstsc 会话号 rdp 目标地址”的 Base64（`getSsoClient`），交给本机的客户端。

另外，网页打开时还会先问 `sso/get_rdp_version` 和 `sso/get_sshd_port`（远程桌面端口 `rdp_port`），这两个在 11-30 的录制里有。

网页的一个怪处，Studio 照着做了：点“rdp”客户端时，网页把客户端编号 1000000000007 同时当作协议编号传下去。这个编号恰好是 VNC 的协议编号，所以填完密码后，网页走的是 `getSsoVncData`，而不是专门给远程桌面写的 `getSsoGraphicData`。

## 内容

- **资产列表**：在不填租户的门户上，Windows 机器（门户的资产类型 1000000000024）的“打开”一栏显示“远程桌面”，不再显示 SSH 和 SFTP。双击这一行也是打开远程桌面。其他机器，以及填了租户的那家，都不变。
- **打开远程桌面**（`FortPortal.OpenDesktopAsync`）：顺序和字段都按网页来。账号分三种：
  - `$user`、`$user(local)`、`$anonymous`：问目标机器的账号和密码（`$user` 也可以用“目标主机凭据”里保存的）；
  - 其他账号：先问门户 `is_no_pass`。门户没有保存密码的，问密码。账号名按网页的方式填：先把第一个 `\` 换成 `/`，再把第一个 `/` 换成 `\`；
  - 门户保存了密码的，什么都不问，按脚本里的 `getSsoGraphicData` 发送（录制里没有这种情况）；
  - `$aduser`：网页要求先用 AD 域认证登录。Studio 只用用户名和密码登录，所以照网页的原话拒绝。
- **交给客户端**：
  - 先检查这台电脑能不能交：必须是 Windows，并且注册表里有 IsompSSO 注册的 `isomp` 协议。不能交就直接说明，**什么也不向门户发送**。
  - 拿到会话后，按网页的格式拼出 `isomp://` 地址，交给系统打开，由 IsompSSO 接手。状态栏显示“已交给堡垒机客户端打开 … 的远程桌面”。系统打不开时，显示系统的错误说明和错误码，不显示地址（地址里有会话号）。
  - 等门户回答的时候程序锁了屏的，不交给客户端。
- **拒绝的情况**（都说明原因）：
  - 门户用的是更早的远程桌面方式（`fortRDPVersion` 为 0，要先在网页上选访问控制）；
  - 这台机器没有开放 RDP，或者门户没有给它配置远程桌面客户端；
  - 门户给的会话不是 RDP；
  - 目标地址里有空格等字符，客户端会把它拆错；
  - 远程桌面端口不是一个端口；
  - 填了租户的那一版门户（没有录制，见“未做”）。
- **屏幕大小**：录制里的那条请求带着浏览器的屏幕大小（`window.screen`）。Studio 发的是自己窗口所在屏幕的大小，按缩放前的逻辑像素算，和浏览器一样。

## 改动范围

- Studio：
  - `Services/Bastion/FortPortal.cs`：`FortDesktop`、`OpenDesktopAsync`、`PageFill`、远程桌面端口；会话地址（vip）的处理提成了 `VipAsync`，SSH 和远程桌面共用，SSH 的行为不变；
  - `ViewModels/BastionAssetsViewModel.cs`：“远程桌面”命令；问目标账号的代码提成方法，SSH 和远程桌面共用；
  - `Services/IStudioInteraction.cs`、`DialogInteraction.cs`：新增三项：客户端在不在、交给客户端、屏幕大小；
  - `Views/BastionHubView.axaml(.cs)`：按钮和双击。
- 测试门户 `tooling/fort_portal_fixture.py`：`FORT_WINDOWS=1` 加三台 Windows 机器。它照网页的方式回答远程桌面的各个请求，并严格检查：从读取客户端起每一步的顺序，两种请求的字段和顺序，代填的账号和密码。
- 测试：新增 `RemoteDesktopTests`。
- Core、vendor 没有改动。版本 0.4.0-alpha.21；数据目录不变。

## 审查

另派了一个独立审查。只给它代码、网页脚本和录制摘要，不给我的结论。它逐项对照了两种请求的字段、顺序、编码，以及网页的 JavaScript 怪处，没有发现和网页不一致的地方。

它找到的问题，都已修改：

1. **会话号会出现在状态栏。** 客户端启动失败时，.NET 的异常文字里带着它要启动的“文件名”，也就是含会话号的整个地址，原来会原样显示出来。现在只显示系统的错误说明和错误码。这条路径只在 Windows 上会走到，本机跑不了，是按 .NET 的行为判断的。
2. **锁屏后仍会启动客户端。** 门户回答期间程序锁了屏的，拿到的会话不再交给客户端，状态栏说明需要重新打开。
3. **填了租户的那家的 Windows 机器也被改了。** 原来只看资产类型，那家的 Windows 机器也只剩一个总是拒绝的“远程桌面”，SSH 和 SFTP 没了。现在只有不填租户的门户才这样显示，填了租户的那家和 alpha.20 完全一样。
4. **问密码时显示的账号名和实际发送的不一致。** 现在显示的和网页、和实际发送的一样（例如 `corp\admin`）。
5. **地址检查会放过结尾的换行。** 现在不接受了。
6. **测试门户不够严：**
   - 远程桌面代码原来是按 Studio 发来的值算期望结果，现在按机器自己的 `fortRdpCode` 算；
   - `is_no_pass` 原来只回答布尔值，现在可以设成 `"true"`、`"1"`、`1` 等，验证网页的 `1 ==`；
   - 加了 AD 登录方式，验证 `$aduser` 的放行规则；
   - 加了 `$anonymous` 账号。

审查指出、但有意没改的：

- 网页的 `codes` 用 `+=` 累加，同一页面第二次点击会把代码再接一遍。Studio 每次都重新计算，相当于刚打开的网页。
- `rdp_port` 是数字 0 或 `false` 时，网页仍用 12025，Studio 拒绝打开。
- 只有类型编号是 1000000000024 的才算 Windows 机器。网页是展开每一行时按协议决定的，Studio 不为每一行多发一次请求。

## 验证

- **本机（macOS，Debug）**：Studio 测试 675 项全部通过，比 alpha.20 多 40 项。其中 `RemoteDesktopTests` 40 项（新增），包括：
  - 录制的过程，逐个请求对顺序；
  - 各种账号的走法；
  - `is_no_pass` 的 7 种回答；
  - AD 登录方式 7 种；
  - 远程桌面代码的读法；
  - 8 种拒绝或放行；
  - 填了租户的那家；
  - 网页填账号名的方式；
  - 界面：按钮、双击、客户端不在时什么都不发、启动失败的说明、锁屏、渲染。
- **变异测试**：把改动逐处改坏，共 26 处，最终全部被测试发现。
  - 第一轮 20 处，发现 19 处。漏掉的一处是把 `1 == isNoPass` 换成 JavaScript 的“真值”判断；第二轮前补了 `is_no_pass` 各种回答的测试。
  - 第二轮 7 处（含漏掉的那处，以及审查后的几处修改）全部发现。
- **原生 Mac 窗口（打包产物）**：`native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过。
- **Mac 入口**：
  - `--runtime-check` 报版本 0.4.0-alpha.21；
  - `xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；
  - `forterm-diagnose` 退出码 0，且 `networkRequested:false`；
  - 输出里没有密码。
- **打包产物**：ZIP 共 290 个文件，与发布目录的 247 个文件和 43 个许可证文件逐字节一致；安装包含 290 个文件。
- **新改动扫描**：没有真实地址、令牌或私钥。12025 是网页脚本自带的默认端口。
- **Windows CI**（12-01 用户说“提交推送”后，alpha.17 到 alpha.22 一起推送）：
  - 第一次（`443c3ee`）：Studio 测试 693 项中 8 项失败，都是 alpha.16/17 的测试（`Alpha16Tests.FilesWorkWhenTheServerCannotSayWhatAnOpenFileIs` 5 项，`Alpha17Tests` 3 项）。原因在测试：Windows 上测试和 Python 测试服务器之间用控制台代码页传命令，命令里的中文文件名（如“工程”）让测试服务器无法解码而退出。
  - 修复（`017c3fa`）：测试和测试服务器之间的标准输入输出两边都改用 UTF-8。
  - 第二次（`017c3fa`）：全部通过，<https://github.com/xy-xxy/forterm/actions/runs/46610001234>。
    - Studio 测试 671 项通过、22 项跳过（root 模式的测试需要 `/bin/sh`，等等）、0 项失败；
    - 打包、入口链、隐藏启动、安装包的安装、升级和卸载、真实窗口检查（三种外观）也都通过。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.21-windows-x64.zip`（53,093,061 字节） | `a95d94842fbca6fd367401a975e2cd71ad1e67c805de7fdbac9eead967399e10` |
| `release/Forterm-Studio-0.4.0-alpha.21-windows-x64-setup.exe`（38,568,030 字节） | `863f256e1d41a9376ca0d7bcf075d03e71dc27fe9d55a932adee87a1401a5fb6` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.21-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.21-osx-arm64/`
- 按保留规则，alpha.20 的包和目录版在本版验证后已删除。

## 未做 / 未验证

- **没有在真实门户和真实客户端上试过。** 需要在 Windows 上，用不填租户的那家账号点一次“远程桌面”。
- **IsompSSO 认不认这个地址：** 地址的格式和这一版网页拼的一样（Base64）。但你电脑上的 IsompSSO 是不是认这种格式，取决于它的版本。如果网页上打开远程桌面是好的，Studio 交过去也应当一样。
- **只按网页脚本写、录制里没有的分支：**
  - 门户保存了密码的账号（走 `getSsoGraphicData`）；
  - `$user`、`$user(local)`、`$anonymous`；
  - `$aduser`；
  - 门户用更早的远程桌面方式时的拒绝。
  
  录制里只有“门户没有保存密码、弹框填密码”这一种。
- **只在 Windows 上起作用的三项没有测试：** 检查客户端是否安装（读注册表）、交给客户端（系统打开地址）、读屏幕大小。测试里用的是脚本化的替身。
- **填了租户的那家：** 远程桌面没有做（没有录制）。那家的网页脚本和这家不一样：地址不用 Base64，端口写死 12025。要做的话，请在那家也录一份打开 Windows 远程桌面的 HAR。
- 没有做远程桌面的分辨率和“Console”选项：网页上这两个只在门户保存了密码时才用到，Studio 发的是它们的默认值（浏览器自适应、不勾 Console）。
- 没有在 Windows 上运行过；安装包没有数字签名。
