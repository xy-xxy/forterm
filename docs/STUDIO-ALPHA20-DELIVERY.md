# Forterm Studio 0.4.0-alpha.20 交付说明（2026-12-01）

用户 12-01 用 alpha.19 登录不填租户的那家堡垒机后报告“终端不好使”，并给了截图：
- 登录成功，资产列表也出来了；
- 每台机器的“账号”下拉框是空的；
- 点 SSH 后提示“堡垒机没有给出会话（协议代理异常）”。

上一版是 `docs/STUDIO-ALPHA19-DELIVERY.md`。12-01 用户说“提交推送”后，本版和 alpha.17 到 alpha.22 一起提交推送。

## 原因

这一版门户在资产列表（`sso/list_sso`）里给每台机器的账号串换了格式：

| 门户版本 | 格式 | 门户脚本 `sso-list.js` 的拆法 |
|---|---|---|
| 有租户（11-27 录制） | `id:名字\|id:名字` | 先按 `\|`，再按 `:` |
| 无租户（11-30 录制） | `id\|:\|名字\|;\|id\|:\|名字` | 先按 `\|;\|`，再按 `\|:\|` |

alpha.19 对两版都按老格式拆。新格式拆出来的账号编号和名字都是空的，所以下拉框为空。用空编号去要会话，门户回答里没有会话；网页这时说“协议代理异常！”，Studio 也照这样说了。

录制的摘要能对上新格式：一台机器的账号串是 66 字，正好是两个 24 位编号、`root` 和 `$user`，再加三个分隔符。之前写的时候只对照了录制里的字段名和长度，没有对照这一版脚本里的拆法。测试门户在两种模式下都发老格式，所以测试也没发现。

## 内容

- `FortPortal.Accounts`：按门户版本拆账号串。
  - 不填租户：先按 `|;|`，再按 `|:|`。名字里可以有 `:` 和 `|`，和网页一致。
  - 填了租户：和以前完全一样。
- 没有编号的账号不列出。万一传到打开会话这一步，直接说明，不向门户发送。
- 测试门户 `fort_portal_fixture.py`：
  - 无租户模式改发新格式；
  - 两种模式下，要会话的账号如果不属于这台机器，都按真实门户的做法不给会话（回答里没有 `fortSsoVoQuery`），并记在 `strangers` 里。

另外核对了打开会话前的其他步骤（`$user`、`is_no_pass`、`fortIp`、客户端和协议串），和这一版脚本一致，没有别的差异。

已记住的账号选择不用迁移：对不上的选择会退回到这台机器的第一个账号。

## 改动范围

- Studio：`Services/Bastion/FortPortal.cs`（`Accounts`，打开会话前检查账号编号）。
- 测试门户：`tooling/fort_portal_fixture.py`。
- 测试：`TenantlessPortalTests`
  - 完整流程里检查账号的编号和名字；
  - 没有编号的账号不发送任何请求；
  - 新增 `TheAccountsAreReadAsEachPageReadsThem`，两种格式共 10 种情况。
- Core、vendor 没有改动。版本 0.4.0-alpha.20；数据目录不变。

## 审查

改动很小（一个拆分函数和一处检查），由我自己对照门户两版的 `createContentSelect` 逐行审查，没有另外派独立审查。

## 验证

- **本机（macOS，Debug）**：Studio 测试 635 项全部通过，比 alpha.19 多 10 项。
- **变异测试**：把改动逐处改坏，共 5 处，全部被测试发现：
  - 无租户按老格式拆：15 项测试失败，包括界面上的完整流程；
  - 有租户按新格式拆：17 项测试失败；
  - 保留没有编号的账号；
  - 名字只取 `:` 之前的部分；
  - 不检查账号编号就发送。
- **原生 Mac 窗口（打包产物）**：`native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过。
- **Mac 入口**：
  - `--runtime-check` 报版本 0.4.0-alpha.20；
  - `xshell --diagnose` 退出码 0；`xftp --diagnose … -bogus` 退出码 2；
  - `forterm-diagnose` 退出码 0，且 `networkRequested:false`；
  - 输出里没有密码。
- **打包产物**：ZIP 共 290 个文件，与发布目录的 247 个文件和 43 个许可证文件逐字节一致；安装包含 290 个文件。
- **Windows CI**（12-01 用户说“提交推送”后，alpha.17 到 alpha.22 一起推送）：
  - 第一次（`443c3ee`）：Studio 测试 693 项中 8 项失败，都是 alpha.16/17 的测试（`Alpha16Tests.FilesWorkWhenTheServerCannotSayWhatAnOpenFileIs` 5 项，`Alpha17Tests` 3 项）。原因在测试：Windows 上测试和 Python 测试服务器之间用控制台代码页传命令，命令里的中文文件名（如“工程”）让测试服务器无法解码而退出。
  - 修复（`017c3fa`）：测试和测试服务器之间的标准输入输出两边都改用 UTF-8。
  - 第二次（`017c3fa`）：全部通过，<https://github.com/xy-xxy/forterm/actions/runs/46610001234>。
    - Studio 测试 671 项通过、22 项跳过（root 模式的测试需要 `/bin/sh`，等等）、0 项失败；
    - 打包、入口链、隐藏启动、安装包的安装、升级和卸载、真实窗口检查（三种外观）也都通过。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.20-windows-x64.zip`（53,086,750 字节） | `ce7f6e009caa7319af802ea1519959a72b36b894a92c6ee0dafd291f996b70ee` |
| `release/Forterm-Studio-0.4.0-alpha.20-windows-x64-setup.exe`（38,552,807 字节） | `b04ae736905c00cdca81f7553aa0bd3156313dd16dae344ba41ef8bfa0573745` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.20-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.20-osx-arm64/`
- 按保留规则，alpha.19 的包和目录版在本版验证后已删除（alpha.19 交付说明里的包已不在 `release/`）。

## 未做 / 未验证

- **修好的账号列表还没有在真实门户上用过。** 账号出来以后，下一步真正打开终端：
  - 用 `ssh://<sid>:''@门户地址:端口` 打开会话，是按同一厂商的做法推断的，录制里看不到客户端怎么被拉起；
  - 如果终端还打不开，请在终端标签里点“复制连接诊断”发给我。
- 登录成功后的回答这次在真实门户上走通了（用户已登录并列出资产）。
- 二步验证、USB Key、短信等登录方式没有适配（录制里没有）。
- 没有在 Windows 上运行过；安装包没有数字签名。
