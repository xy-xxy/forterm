# Forterm Studio 0.4.0-alpha.19 交付说明（2026-11-30）

用户 11-30 给了三份录制（登录、登录后的列表与 SSH/SFTP、退出），说这是一种新的堡垒机模式，要和现有的堡垒机同时适配，现有的不删。

上一版是 `docs/STUDIO-ALPHA18-DELIVERY.md`。用户要求先打包、不推送；12-01 用户说“提交推送”后，本版和 alpha.17 到 alpha.22 一起提交推送。

## 录制看出来的

录制只用本机脱敏工具 `har-summary.py` 读，原始 HAR 没有进入对话、没有进仓库。门户自己的静态脚本（`login.js`、`sso-list.js`、`myajax.js`、`snmpEncode.js`、`mapUtil.js`）是给所有访问者的厂商代码，从录制里取出放在临时目录对照。

- 这家和现在适配的那家是**同一厂商 fort 门户的另一个版本**，不是另一家厂商：路径都在 `/fort/` 下，签名算法、SM3、encode64 都一样。
- 不同的地方：
  - 登录页没有租户；先用 `login/getUserCode` 查这个用户怎么登录（录制里是“用户名+密码”，代码 `2-`）；
  - `do_login` 只发 `loginRandom、username、pwd（SM3）、flag=2、codeInclude=`，前面再发一次 `login/abc`；
  - `rd1`/`rd2` 签名放在**请求头**里，不在地址里；`login/abc` 不带任何头，`haref` 用厂商的 encode64（录制里长度 47，正好对上）；
  - 登录被拒（`errorList`）后网页会调 `login/setSeesionPwd`；
  - 登录成功后若回答里有 `codeInclude1=2`，网页在本地按密码策略检查密码，不合格就要求改密码；其中“密码过于简单”查的是门户自己 `mapUtil.js` 里的弱密码表；
  - 打开会话前先调 `equipment/get_super_ip` 拿 `vip`（录制里是 `127.0.0.1`，表示就用门户的地址）；
  - 目标账号和密码一样先 encode64 再两次 URL 编码；预设账号名里的第一个 “/” 换成 “\”；
  - 登记会话（`set_double_approval_sid`）不带 `action_token`；
  - 资产列表的地址末尾多一个 `page_size`。
- 为看清签名放在哪，`har-summary.py` 现在会列出浏览器自己不加的**所有**请求头的名字（只有名字，没有值）。

**注意**：这份登录录制里的那次登录是**被拒的**（回答里有一条错误，随后网页调了 `setSeesionPwd`），登录成功时门户的回答没有录到。成功之后怎么走，是按门户自己的 `login.js` 写的。

## 内容

- **账户不填租户 = 这一版门户**；填了租户的账户和以前完全一样。两种账户可以同时存在、同时登录。
- 账户窗口、堡垒机标签：租户不再必填；不填时显示“无（登录页没有租户一栏）”。
- 这一版门户登录时不问动态口令（录制里这个用户只用用户名和密码）。
- 不支持、会明确说明并不去尝试的：
  - 认证方式不是“用户名+密码”的账号（例如短信、LDAP 等），说明认证代码；
  - 要 USB Key 证书的账号；
  - 输完密码后门户还要第二步（短信验证码、扫码、证书、指纹、二步验证码）：说明是哪一种，并把这半个登录退出；
  - 门户是集群部署、登录页会转到另一个地址的情况；
  - 认证服务器初始化失败（门户自己这样说时）。
- 网页会停下的地方本程序也停下，门户已经放行的登录一律退出：
  - 密码要修改（首次登录、过期、初始化用户、不合密码策略、过于简单）；
  - 门户不允许从这个地址登录；
  - 账号有其他登录会话要处理（“用户会话信息”）。
- `vip` 不是 `127.0.0.1` 时，按网页的做法到那个地址打开会话；不是 IP 地址就不打开。

## 改动范围

- Studio：
  - `Services/Bastion/FortPortal.cs`：新的登录流程（`SignInWithoutTenantAsync`）、网页的密码检查（`PasswordPolicyStop`）、弱密码表（`WeakList`/`IsWeak`）；请求签名按版本放在地址或请求头；打开会话的 `vip`、账号编码、字段顺序。
  - `ViewModels/BastionAssetsViewModel.cs`、`BastionHubViewModel.cs`、`AccountsViewModel.cs`、`Views/BastionHubView.axaml`、`Views/AccountsWindow.axaml`：租户可以不填。
- 测试门户 `tooling/fort_portal_fixture.py`：`FORT_TENANTLESS=1` 是这一版门户，严格检查签名位置、字段和顺序、`abc` 的时机、`vip`、编码后的账号、不带 action token；另有 `FORT_AUTH_CODE`、`FORT_MODE2`、`FORT_CODE_INCLUDE`、`FORT_CODE_INCLUDE1`、`FORT_POLICY`、`FORT_VIP`、`FORT_NO_WEAK_LIST` 和几种 `FORT_FAIL`。
- `tooling/har-summary.py`：列出全部非浏览器请求头的名字。
- `Services/Bastion/FortCrypto.cs`：`Encode64` 改成和门户脚本的 utf8Encode 一样按 UTF-16 逐个编码（只影响基本平面以外的字符，例如表情符号；两版门户都受益）。
- `ViewModels/MainWindowViewModel.cs`：IPv6 门户地址只加一层方括号（以前会变成两层，审查发现的旧问题）。
- Core、vendor 没有改动。版本 0.4.0-alpha.19；数据目录不变。

## 审查

改完后另开一个审查（只给代码、门户脚本和录制摘要，不给结论），它对照门户脚本逐项核对，指出的问题都已处理：

- 门户的集群检查（`cluster_start_and_mode`）失败时，网页不处理、照常往下走；原来本程序会停下。已改成和网页一样。
- 登录回答里有 `success` 却没有 `errorList` 时，网页会停在脚本错误上，而门户可能已经放行；原来本程序没有退出这次登录。现在会退出。
- `vip` 校验：`IPAddress.TryParse` 会接受带任意文字“作用域”的 IPv6 地址。现在只接受数字、点和冒号。
- `getUserCode` 返回跳转（不只是 404）时，也提示“请在账户里填写租户”。
- JavaScript 细节，和网页对齐：
  - `Number()` 对 `0x10`、`Infinity` 的处理；
  - 禁用字符字段是非空字符串时，网页会停下；
  - `codeInclude` 是对象时也算第二步验证；
  - 弱密码表用的是普通对象，`toString` 之类也算“过于简单”；
  - encode64 对基本平面以外字符的编码。
- 测试门户原来把错误的 `login/abc` 只写在回答里，而网页本来就不看这个回答，所以测不出来。现在会记进统计，测试会检查。
- 门户回答不是对象（例如 `[]`）时，原来会报英文的程序错误，现在说明“没有返回资产列表”等。
- 登录页里找隐藏字段 `r` 的正则加了长度上限。

## 验证

- **本机（macOS，Debug）**：Studio 测试 625 项全部通过，比 alpha.18 多 62 项。
  - 新增 `TenantlessPortalTests`：
    - 完整流程：登录、列表、打开 SSH 和 SFTP、退出。检查请求顺序和门户脚本一致，签名都在请求头里，没有多余的令牌。
    - 预设账号的 “/” 换成 “\”；
    - `vip` 的 6 种情况；
    - 登录被拒的 10 种情况；
    - 不支持的登录方式 4 种；
    - 密码策略：经过门户走 4 种；按网页规则逐项检查 31 种；
    - 弱密码表的读取和匹配；
    - 空的 `errorMessage`、含 false 的用户名、网页会略过的失败。
  - `BastionAssetsTests`：
    - 新增“不填租户的账户在界面上登录并打开 SSH、SFTP”，会话真的连到本地 SSH 测试服务器；
    - 原来“不填租户就提示没适配”的测试改成：只有缺 https 地址或用户名才不能登录。
  - `FortCryptoTests`：新增 4 组 encode64 向量，由门户自己的 `snmpEncode.js` 算出。
- **变异测试**：把改动逐处改坏，共 44 处，全部被测试发现。
  - 第一轮 33 处里有 1 处没被发现：`login/abc` 带上令牌。原因见“审查”里测试门户那一条，补上后第二轮发现了。
  - 第二轮 12 处，含审查后修改的部分。
- **原生 Mac 窗口（打包产物）**：`native-check.py` 默认、`--idle`、`--looks`、`--clear` 各 12 项全部通过。
- **Mac 入口**：
  - `--runtime-check` 报版本 0.4.0-alpha.19；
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
| `release/Forterm-Studio-0.4.0-alpha.19-windows-x64.zip`（53,086,624 字节） | `2c937c320ce77f1c17403c981e7664798212093fdffb4563d9b352c9cd4880f5` |
| `release/Forterm-Studio-0.4.0-alpha.19-windows-x64-setup.exe`（38,552,816 字节） | `bea874bea5e37969b3437ae27a942a83459dedfaf6382f02cae294f6e4c5c656` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.19-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.19-osx-arm64/`
- 按保留规则，alpha.18 的包和目录版在本版验证后已删除（alpha.18 交付说明里的包已不在 `release/`）。

## 未做 / 未验证

- **这一版门户没有在真实环境里用过**，只对本地测试门户验证过。特别是登录成功之后的回答：录制里只有一次被拒的登录。真实使用时如果登录后报错，把报错原文告诉我；必要时再录一次**成功的**登录（录法同上次）。
- 这一版门户用 `ssh://<sid>:''@门户地址:端口` 打开会话，和现在那家一样，是按同一厂商的做法推断的；录制里看不到客户端怎么被拉起。
- 二步验证、USB Key、短信等登录方式没有适配（录制里没有）。
- 没有在 Windows 上运行过；安装包没有数字签名。
