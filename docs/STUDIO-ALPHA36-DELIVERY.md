# Forterm Studio 0.4.0-alpha.36 交付说明（2026-12-16）

## 背景

- 用户提供华为堡垒机门户（`/index.php/…`）的浏览器录制文件（HAR），要求在保留深信服（Sangfor）与云安宝（云匣子）两类已有堡垒机能力的基础上，按现有多厂商模式接入华为堡垒机免浏览器登录、资产列表搜索与协议拉起。
- 全程严守隐私红线：仅通过本机脱敏工具 `avalonia/tooling/har-summary.py` 生成结构摘要，并将状态码 200 的前端静态脚本提取至仓库外临时目录核对请求字段与编码逻辑（核对完毕后已立即清理临时目录），未在会话、代码、注释、测试夹具或文档中读取或留存任何真实 IP、域名、用户名、密码、资产名、Cookie、`ctoken` 或 `sso://` 票据。
- 华为堡垒机每次登录均强制校验图形验证码：按合规红线，Studio **不做任何自动识别（OCR）或绕过**，每次登录均弹出图形验证码对话框向用户展示图片（支持点击“换一张”刷新），由用户本人读取并手动输入。

上一版是 `docs/STUDIO-ALPHA35-DELIVERY.md`（SFTP 单发送者顺序流水线大文件上传提速与文件树点击交互修复，已在本机打包核验，代码与测试完整保留于当前工作区）。

## 改了什么

### 1. 新增第 3 家堡垒机厂商：华为堡垒机（`HuaweiCrypto`、`HuaweiPortal`）

- **账户类型与本地客户端规格（`AccountStore.cs`、`IBastionPortal.cs`、`DialogInteraction.cs`）**：
  - `BastionVendor` 新增 `Huawei = "huawei"`，`BastionKind` 新增 `Huawei`（“华为堡垒机”，无租户，老的 `accounts.json` 与备份零迁移兼容）；
  - 华为门户网页将 **SSH、SFTP、远程桌面（RDP）与 VNC** 全部生成一次性 `sso://` 地址交给本地 **华为单点登录客户端** 打开（客户端在 Windows 上再启动 Xshell / Xftp / mstsc 等工具；当 Forterm 接管 Xshell / Xftp 时，SSH 与 SFTP 会话回到 Studio 窗口内打开）。`BastionVendor.DesktopClientSpec` 新增 `OpensSessions: true`，注册华为客户端白名单（协议 `sso`，正则 `^sso://[A-Za-z0-9+/=_-]{24,8192}\z`，最大长度 `8192`，Windows 注册表键 `HKCR\sso\shell\open\command`）；
  - 点击任意协议按钮前，先通过 `SessionClientMissing` / `DesktopClientMissing` 检查当前系统是否为 Windows 且已注册 `sso` 协议（未安装或非 Windows 时按所点协议给出精确提示，不向门户发任何请求，且不进入深信服专属的 Mac Windows App 试验分支）。
- **登录密码加密与双重表单编码（`HuaweiCrypto.cs`）**：
  - 对照门户静态脚本 `AC.encodeFormPwd`：从门户脚本同款 48 字符表随机生成 16 位 ASCII 密钥 `key`，对 Latin-1 单字节密码执行 RC4 后编码为 `"$1." + key + Base64(RC4(key, password))`（超出 `U+00FF` 的字符网页本身无法按单字节发送，在发包前明确拒绝；密码字节缓冲在 `finally` 中调用 `CryptographicOperations.ZeroMemory` 清零）；
  - 对照门户 `AC.ajaxParamEncode` 与 jQuery 表单序列化：`HuaweiCrypto.EncodeComponent` 严格对齐 JavaScript `encodeURIComponent`（保留 `!'()*-._~`），`HuaweiCrypto.Form` 对所有业务字段值做**双重 URL 编码**（先经 `ajaxParamEncode` 编码一次，再随表单编码第二次，外层空格转为 `+`），而防伪令牌 `ctoken` 排在最末且**只做单次编码**。
- **证书固定、图形验证码登录重试与退出清理（`HuaweiPortal.cs`）**：
  - 仅允许 `https://` 地址；第一步 `GET /index.php/login` 即完成 TLS 证书 SHA-256 指纹核对（未信任或证书变更时在询问验证码前先弹出证书确认）；
  - 从登录页提取隐藏项 `<input id="ctoken">`（有界线性标签扫描 `TokenOf`）与 `div.capimg` 内的首张验证码图片地址（`PictureOf`），随后照网页请求 `GET /index.php/login/cas_conf?client_platform=web&ctoken=…&_=<ms>`（若门户启用了强制 CAS 统一身份认证则明确提示在浏览器登录）；
  - 同源读取验证码图片（`PictureAsync`，限制同源、最大 `256 KiB` 并校验图片魔数；登录页无图片地址时调用 `POST /index.php/login/get_captcha?<0.随机数>` 获取），通过 `IBastionQuestions.CaptchaAsync` 交由用户手动输入，支持随时点击“换一张”向 `/index.php/login/get_captcha` 刷新（旧验证码立即作废）；
  - 提交 `POST /index.php/login/auth3`（字段顺序严格为 `username, pwd, captcha, method=pwd, thirdinfo=undefined, ctoken`，一旦发出即以 `CancellationToken.None` 等完响应以便可靠清理半登录）：
    - `type == "0"`：登录通过，依次跟随 `GET /index.php/login/login_redirect`（最多 4 跳同源重定向，识别跳回登录页等异常并更新 `ctoken`）与 `GET /index.php/om`（打开“主机运维”页，更新 `ctoken`、`Referer` 及 `#cur-user` 当前登录名供 `[SELF]` 账号使用）；此阶段任何异常或中途取消均必定调用 `GET /index.php/login/logout` 注销；
    - `type == "1"`（验证码不正确）：每次提交都会消耗服务端当前验证码，`HuaweiPortal` 自动调用 `get_captcha` 拉取新图片并带上服务端错误提示重新询问用户，连续 `3` 次验证码错误即停止登录；
    - `errcode == "ga-2"`：提示先在浏览器登录一次完成手机动态口令绑定；其余账号密码错误立即终止，不重复尝试密码；
  - 运行期若遇到 HTTP `401`、脚本请求发生重定向、`errcode == "-2"` 或返回含 `captcha-status` 的登录页 HTML，自动清空本地 Cookie 与令牌、标记 `SignedOut = true`，使资产页清空列表并退回未登录态。
- **资产分页搜索与按协议聚合的机器账号（`HuaweiPortal.cs`、`FortPortal.cs`、`BastionAssetsViewModel.cs`）**：
  - `GET /index.php/om/get_authed_assets` 按网页顺序发送 `asset_search, asset_search_type, ruleid, vpcid, osid, encoding, astgroup_id, offset, limit, count, ctoken` 与 `_=<ms>` 时间戳（首次空搜索第 1 页 `asset_search_type` 与 `count` 为空；搜索或翻页时 `asset_search_type="1"`，同一列表翻页附带已知总数 `count`），解析 `[[资产数组], 总数]`；
  - 协议映射：`2` → `SSH`、`4` → `SFTP`、`5` → `RDP`（远程桌面）、`6` → `VNC`、`0`（`SYSDEF`）→ 任意协议（同时开放四类按钮，打开时填入所点协议的 `protid` 与 `protocol`）；门户返回的其他协议（如 `1` `TELNET`、`10` `Oracle`）保留显示协议标签、排在可打开账号之后，`Access` 标为 `None` 并在操作列显示“暂不支持这种协议”；
  - 华为门户按“一个协议一条账号记录”返回（如 `[SSH] root`、`[SFTP] root`）：`AccountsOf` 将同名且同属私有/共享属性的记录聚合为一个下拉项（如 `root [SSH/SFTP]`），同协议不同端口（`root（端口 2222） [SSH]`）与共享账号（`root（共享） [SSH]`）保持独立；无预置账号的主机按网页“按主机组授权”规则生成 `自填账号`（`[EMPTY]`，`protid="0"`，`authmode="20"`），`[SELF]` 显示为 `本人账号`；
  - `FortAccount` 新增虚属性 `Access`、`ChoiceLabel`、`ChoiceKey`、`TakesLogin`：资产行随当前选中的账号动态切换可见的协议按钮与双击目标（非 Windows 主机同时含终端与桌面能力时优先双击打开 SSH）；仅需手工凭据或非自动代填（`authmode != "10"`）的账号才接入“目标主机凭据”，当同一台机器上 `[EMPTY]` 与同名预设账号覆盖互补协议时，自动展开 `凭据 → 预设账号` 选项，删除凭据时一并清理 `login:<id>:*` 记忆项。
- **运维备注探测、`[SELF]` 域账号拼装与 `om/sso` 会话申请（`HuaweiPortal.cs`）**：
  - 打开会话先请求 `POST /index.php/om/get_description_stat`（17 个标准字段，主机存在账号记录时附 `account_type`）询问是否需要填写运维备注（`"1"` 为必填，`"0"` 为免填）；
  - 分支严格对齐门户 `om.login` 与 `manualLogin`：
    - **自动代填且免备注分支**（`authmode == "10"` 且 `protid != "0"` 且无需备注）：原样保留 `get_description_stat` 表单并将 `description_stat` 置为 `"0"`，追加 `url_host` 后直接提交 `POST /index.php/om/sso`，零弹窗；
    - **手工输入 / 备注弹窗分支**（需填备注、`authmode != "10"` 或 `protid == "0"`）：`[SELF]` 账号先请求 `POST /index.php/om/get_ad_domain` 拼装 `域\登录名`（无域时为登录名，免密码）；`authmode == "10"` 且 `protid == "0"` 的空账号仅询问登录名；`authmode != "10"` 读取所选“目标主机凭据”或询问目标账号与密码（VNC 允许空账号）；需要备注时询问“运维备注”（上限 256 字）；按 `manualLogin` 的 14 个字段（不含 `dport`、`description_stat`、`request_id`、`batch` 与 `account_type`）加 `ctoken` 提交 `POST /index.php/om/sso`；
  - 校验返回 JSON 的 `RetCode == "0"`（内置 `SSO_TIME_DENIED`、`SSO_REQUEST_CREATED`、`SSO_CONNECTIONS_DENIED` 等 10 种业务码的中文说明，未知错误经 `CleanHttpHint` 剥除地址与票据），通过 `BastionVendor.ValidateDesktopAddress` 校验 `sso://` 地址，复核未锁屏后交给系统启动客户端。

### 2. 合规图形验证码对话框与焦点安全（`CaptchaPicture`、`CaptchaDialog`、`KeyboardFocus`）

- **`CaptchaPicture.cs`**：先核对 JPEG / PNG / GIF / BMP 文件头魔数，再用 `SkiaSharp.SKCodec` 仅读头部校验宽高（单边 `<= 2000`、总像素 `<= 1,000,000`）后才解码为 `Bitmap`，防止异常服务端大图耗尽内存。
- **`CaptchaDialog.axaml` / `CaptchaDialog.axaml.cs`**：白底图片区配“换一张”按钮、红色错误提示行与验证码输入框，底部明确注明“验证码由你本人输入，程序不识别图片”。点击“换一张”期间立即清空旧图与已输文字、禁用“确定”与重复刷新；关闭对话框（取消按钮、右上角关闭、`Escape` 或外部取消令牌）会立即取消并等待在途图片请求结束后再返回；纳入 `AppLock.AskingAsync` 计数，使锁屏界面如实提示有连接问题等待回答。
- **`KeyboardFocus.FocusText`**：增加 `box.IsEffectivelyEnabled` 检查，避免把进程焦点移入已禁用的输入框。

### 3. HAR 脱敏工具增强与华为回环测试门户（`avalonia/tooling`）

- **`har-summary.py` & `test_har_summary.py`**：
  - 保留路径段中的服务端入口脚本名（如 `index.php`、`login.jsp`），同时继续彻底抹除真实域名与带长数字的脚本名；
  - `--scripts` 支持提取 `/js/` 目录下无 `.js` 后缀的 JavaScript 响应、`.jgz` / `.mjs` 脚本，以及经 `masked_script` 脱敏引号内长令牌、IP 和 URL 主机名后的 `*.js.php` 脚本，同时自动跳过 JSONP / 纯数据赋值响应并按后缀统计未提取项；
  - HTML 摘要新增隐藏表单防伪令牌连续编号（如 `ctoken=文本(40)#1` 用以判断令牌何时轮换而不泄露原值）与页面图片路径形态（如 `/captcha/{文件}.jpg`），JSON 摘要支持 `[[…], 总数]` 二元分页数组，启动地址脱敏新增 `sso://‹票据›` 及票据字符集统计。
- **`huawei_portal_fixture.py`**：
  - 新增仅监听 `127.0.0.1` 的自签名 ECDSA P-256 HTTPS 华为堡垒机测试门户，动态生成噪点 PNG 验证码（仅能通过 stdin `"captcha"` 命令由测试模拟人工读取），严格校验请求头（`X-Requested-With`、`Origin`、`Referer`、`Content-Type`）、会话 Cookie、字段顺序、双重 URL 编码、`ctoken` 单次编码位置、`$1.` + 16 位密钥 + RC4 密码密文、验证码单次消耗、`get_description_stat` 先行顺序以及自动/手工两套 `om/sso` 报文结构。

## 独立代码审查记录

- **第 1 轮独立审查**（无 High 级问题，检出 1 项 Medium 与 2 项 Low，已全部修复并补充回归单测）：
  1. **[Medium] 多协议异端口或同端口多规则账号聚合产生重复 `ChoiceKey`**：`HuaweiPortal.AccountsOf` 按端口与 `AccountId` 稳定排序后，当主分组（`Port == null`）已含某协议时优先合并至同 `(name, shared, portKey)` 且尚未含该协议的异端口分组（使 `SSH:2222` 与 `SFTP:2222` 聚合为单一 `root（端口 2222） [SSH/SFTP]`），同端口同协议多规则冲突项追加 `#<AccountId>`（及极端同 ID 序号兜底）唯一后缀，保证单台资产内所有 `HuaweiAccount.ChoiceKey` 严格唯一且切换/刷新记忆不串位（新增 `HuaweiPortalTests` 与 `HuaweiUiTests` 回归测试）。
  2. **[Low] `har-summary.py` 的 `SERVER_FILE` 未覆盖 `PATH_INFO` 尾随路径段**：将 `SERVER_FILE` 扩展为匹配 `(?:/|$)`（忽略大小写）并前置到 `.js` 后缀分支之前，拒绝一切带 `PATH_INFO` 尾随路径段或多段服务端脚本（如 `/js/user.php/info`、`/js/login.js.php/v1`、`/js/user.php/bundle.js`），仅允许精确以 `.js.<ext>` 结尾的 `/js/` 脚本经 `masked_script` 脱敏后提取（新增 `test_har_summary.py` 单测）。
  3. **[Low] `CaptchaDialogModel.lifetime` 释放与 3xx 畸形相对 `Location` 兜底**：`CaptchaDialogModel` 实现 `IDisposable`，在 `CaptchaDialog.AskAsync` 的 `finally` 等待 `await model.Pending;` 结束后释放 `CancellationTokenSource`；`HuaweiPortal.CallAsync` 解析 3xx 相对 `Location` 改用 `Uri.TryCreate`（并统一拦截 `file:` 协议），避免畸形相对跳转地址抛出未包装的 `UriFormatException`（新增 `bad-location` 回环单测）。
- **第 2 轮独立审查（复审）**：
  - 逐项复核确认第 1 轮 3 项问题（稳定排序与 `ChoiceKey` 唯一性及目标凭据联动、`SERVER_FILE` `PATH_INFO` 前置封堵、`CaptchaDialogModel.Dispose()` 幂等无竞态与 3xx 畸形相对 `Location` 登出清理）均已彻底闭环，全量改动文件无真实 IP/账号/票据残留，冻结代零改动，结论 **`Approved`**。

## 改动范围

- Studio（`avalonia/src/Forterm.Studio`）：
  - `Forterm.Studio.csproj`、`StudioPaths.cs`：版本号推进至 `0.4.0-alpha.36`（叠加保留工作区未提交的 `0.4.0-alpha.35` 全部修改）；
  - `Library/AccountStore.cs`：新增 `BastionKind.Huawei`；
  - `Services/Bastion/HuaweiCrypto.cs`（新增）、`Services/Bastion/HuaweiPortal.cs`（新增）：华为门户密码 RC4 编码、双重 URL 表单编码、证书固定、图形验证码登录、资产聚合、运维备注与 `sso://` 会话申请；
  - `Services/Bastion/IBastionPortal.cs`、`FortPortal.cs`、`YabPortal.cs`：`Huawei` 厂商与 `sso://` 客户端白名单、`BastionAccess`、`IBastionQuestions`、`OpenByClientAsync`、`FortAccount` 协议/凭据虚属性及 `YabPortal` 辅助方法 `internal` 复用；
  - `Services/CaptchaPicture.cs`（新增）、`Views/Dialogs/CaptchaDialog.axaml`（新增）、`Views/Dialogs/CaptchaDialog.axaml.cs`（新增）、`Services/IStudioInteraction.cs`、`Services/DialogInteraction.cs`、`Services/KeyboardFocus.cs`：合规图形验证码对话框、按协议检查本地会话客户端与焦点启用态保护；
  - `ViewModels/BastionAssetsViewModel.cs`、`ViewModels/BastionLoginsViewModel.cs`、`Views/BastionHubView.axaml`：按所选账号协议动态显示四类打开按钮与“暂不支持这种协议”提示、操作列宽度自适应（`268px`）、跨协议目标凭据展开与清理、客户端接管 `xshell`/`xftp` 提示文案。
- 工具与测试（`avalonia/tooling`、`avalonia/tests/Forterm.Studio.Tests`）：
  - `tooling/har-summary.py`、`tooling/test_har_summary.py`（增至 12 项测试）、`tooling/huawei_portal_fixture.py`（新增）；
  - `Forterm.Studio.Tests.csproj`（版本号 `0.4.0-alpha.36`）、`HuaweiCryptoTests.cs`（新增，5 项）、`HuaweiPortalTests.cs`（新增，32 项）、`HuaweiUiTests.cs`（新增，12 项）、`Alpha28Tests.cs`、`BastionVendorSeamTests.cs`、`TestSupport.cs`。
- 冻结代（`avalonia/Directory.Build.props`、`avalonia/src/Forterm.Desktop`、根目录 Electron `0.1.7`、Go `native/`）均零改动。

## 验证

- **HAR 脱敏工具单元测试**：
  - `python3 avalonia/tooling/test_har_summary.py`：**12 / 12 全部通过**。
- **三工程零警告构建（macOS，`.NET SDK 10.0.403`）**：
  - `Forterm.Studio`、`Forterm.Launcher`、`Forterm.Desktop` 构建均为 **0 警告、0 错误**。
- **单元与无头 UI 测试（macOS，Debug，`TMPDIR=$(getconf DARWIN_USER_TEMP_DIR)`）**：
  - Studio 测试总数增至 **1,015 项**（较 `alpha.35` 新增华为堡垒机专项测试 **49 项**：`HuaweiCryptoTests` 5 项、`HuaweiPortalTests` 32 项、`HuaweiUiTests` 12 项，**49 / 49 全部通过**）；
  - 堡垒机全厂商、账户管理与 `alpha.35` 文件树/大文件上传联合回归集（`.Huawei`、`.Bastion`、`.Yab`、`.Fort`、`.Tenantless`、`.RemoteDesktop`、`.Vnc`、`.MacDesktop`、`.Alpha28`、`.FileTreeClickTests`、`.FastUploadTests`）共 **366 / 366 全部通过**（无 `Catastrophic`）；
  - `Forterm.Tests` 共享核心传输回归（`TransportTests` + `SafeTransferTests`）：**21 / 21 全部通过**；
  - `Forterm.Studio.Tests` 全量运行：除自 `alpha.30` 起记录在案的 2 项旧版 `RootOperationsTests` 在受限沙盒 shell 下的 macOS 扩展属性 / `/bin/chmod +a` ACL 差异外全部通过（其中 `FoldersGoUpAndDownThroughTheFileChannel` 附 `COPYFILE_DISABLE=1` 单独运行 **1 / 1 通过**）。
- **无头软件渲染截图**（非原生真窗口）：`EvidenceRenderTests` 3/3 通过，生成 `avalonia/evidence/studio-0.4.0-alpha.36/` 共 97 张 PNG（含新增 `huawei-captcha.png`、`huawei-machines.png` 及更新后的 3 厂商 `account-kind-*.png`）。
- **Mac 四入口核验**（`artifacts/studio-0.4.0-alpha.36-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.36"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件（0 个 `.pdb`），与 `studio-0.4.0-alpha.36-win-x64` 发布文件加 `licenses/` 逐字节一致；
  - Windows NSIS 安装包含 290 个文件（`121,707 KB`），`makensis` 退出码 0 且零警告生成；
  - 三个 `0.4.0-alpha.36` 发布包及保留的 Electron `0.1.7` 发布包（`SHA256SUMS-0.1.7.txt`）均通过 `shasum -a 256 -c` 核验。
- **DMG 核验与本机应用同步**：
  - `hdiutil verify` 通过（`VALID`）；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（本机 `/Applications/Forterm Studio.app` 未在运行时已通过 `ditto` 同步更新至 `0.4.0-alpha.36` 并通过 `codesign --verify --deep --strict`，核验后已卸载挂载卷）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.36`、`CFBundleVersion` 为 `0.4.0.36`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（22/22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口与二次唤醒核验（打包产物）**：
  - `tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.36-osx-arm64 --out ../test-results/studio/native-alpha36` 一次性 **13/13 全部通过**（退出码 0）。
- **隐私、临时目录与边界扫描**：
  - `$(getconf DARWIN_USER_TEMP_DIR)` 与 `/tmp` 下无任何残留 `har-summary --scripts` 静态脚本提取临时目录；
  - 全部改动与新增源码、测试、Python 夹具和文档经扫描确认不含任何真实内网/公网 IP（仅含 `127.0.0.1` 与 RFC 5737 文档测试地址）、域名、账号、密码、资产名、Cookie、`ctoken` 或 `sso://` 票据。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.36-windows-x64.zip`（53,250,522 字节） | `c38ac2a6132e8a71210212460393344b0e1c960971edfc19939ef56c281e5d4b` |
| `release/Forterm-Studio-0.4.0-alpha.36-windows-x64-setup.exe`（38,663,531 字节） | `d3a0131c7c0b559b0dcbd35146fe164695bb495fa4b6b5b997c5096bb562440f` |
| `release/Forterm-Studio-0.4.0-alpha.36-macos-arm64.dmg`（49,951,598 字节） | `b7b9fce30d70f70cf5f1e70b8c41aa6abaa9bb8916cd93861fb0ec83a64d67ad` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.36-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.36-osx-arm64/`
- 包含 `0.4.0-alpha.35`（SFTP 大文件上传提速与文件树点击修复）的全部未提交内容。
- 当前交付状态：**12-16 已与 alpha.35 一并提交推送（`4fbc8c2`），Windows CI（run `49772596662`）第一次运行即全部通过（耗时 22m55s，Studio 测试 969 项通过、46 项跳过、0 项失败，四入口、隐藏启动、NSIS 安装/升级/卸载及三组 Windows 真实窗口检查全部通过），已发行为 GitHub 预发行版 `studio-v0.4.0-alpha.36`（https://github.com/xy-xxy/forterm/releases/tag/studio-v0.4.0-alpha.36）**。
- 按保留规则，在本版全部产物校验通过后，已删除上一版 `0.4.0-alpha.35` 的两个构建目录（`studio-0.4.0-alpha.35-osx-arm64`、`studio-0.4.0-alpha.35-win-x64`）与 6 个本地发布包及 `.sha256` 文件；`release/` 下 Electron `0.1.7` 全部产物与历史交付文档完好保留。

## 未做 / 未验证

- **已在 Windows CI（run `49772596662`）与用户 Windows 实机上验证并发布 GitHub Release `studio-v0.4.0-alpha.36`**。
- **尚未在 Windows 10/11 实机与真实华为堡垒机上验证**：所有登录、图形验证码交互、资产协议聚合、运维备注探测及 `sso://` 地址生成目前仅在本地 `127.0.0.1` 回环测试门户（`huawei_portal_fixture.py`）与无头 UI 中验证；真实 Windows 环境下调起华为单点登录客户端并由 Forterm 的 `xshell.exe` / `xftp.exe` 接管打开终端与文件会话的端到端链路，以及 `alpha.35` 的真实堡垒机上传峰值与文件栏最右边缘提示框回退行为待实机验证。
- **Mac 上不支持直接打开华为堡垒机会话**：华为门户对 SSH、SFTP、RDP、VNC 均返回专有 `sso://` 客户端票据，依赖 Windows 上的华为单点登录客户端解析拉起（Mac 上点击会明确提示需在 Windows 上使用华为单点登录客户端）。安装包与 DMG 无正式开发者签名。
