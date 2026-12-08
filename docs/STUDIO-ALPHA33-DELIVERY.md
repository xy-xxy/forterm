# Forterm Studio 0.4.0-alpha.33 交付说明（2026-12-06）

## 背景

- 12-06 用户提供了两份同一连续会话的浏览器录制文件（登录页阶段与登录后的框架页、资产列表及打开会话阶段），要求按现有模式把这一登录与使用方式融入 Forterm Studio。
- 全程仅通过本机脱敏工具 `avalonia/tooling/har-summary.py` 生成结构摘要，并向仓库外临时目录提取状态码 200 的前端静态 `.js` 脚本对照（核对完毕后已清理临时目录），原始 HAR 的地址、账号、密码、Cookie 与票据均未进入对话或仓库。
- 脱敏结构对照确认：
  1. 该门户属于**深信服（Sangfor）无租户版 `/fort/` 门户**（`systemCode = "sxf"`，客户端协议 `isomp://`），在「堡垒机账户」中选择 `深信服（Sangfor）` 且**不勾选 `租户`** 即可直接使用；
  2. 本次首次完整录到了无租户 `/fort/login` **登录成功**全链路（含首次输错触发 `login/setSeesionPwd`、二次成功提交 `flag=2` + SM3 后依次请求 `login/isWarn`、`login/setReload2`、`GET /fort/`；其中 `do_login` 下发无 `Path` 属性的 64 位登录 Cookie 作用域仅限 `/fort/login`，而初始 32 位 `FORTSESSIONID` 保持 `/fort` 全局会话，且 `login/abc` 返回 `200` 零字节无 `Content-Type` 响应，整站开启了严格的同源与安全响应头）；
  3. 资产列表包含国产操作系统 `银河麒麟`（`1000000000076`，`fortResourceTypeCode = "gch"`）、`Centos`（`1000000000045`，`"Unix"`）与 Windows（`"Windows"`），且门户资源类型目录（`resource/get_resource_type`）在 `Windows资源`（`1000000000005`）下共有 10 种细分 Windows 类型 ID；
  4. 目标主机打开方式采用了**预设账号无托管密码模式**（`sso/is_no_pass` 返回 `{"userLoginMethod": null, "isNoPass": true}`）：门户在资产上授权了固定预设账号（如 `root`）但未托管其密码，每次打开 SSH（`sso/get_sso_cmd`）与 SFTP（`sso/get_sso_ftp`）均需提交经 `encode64` + 二次 URL 编码的预设账号名与目标密码。

上一版是 `docs/STUDIO-ALPHA32-DELIVERY.md`（修复 `YabPortal` 实机 `HTTP 400`，本地打包未提交推送；当前远端最新已发行版为 `studio-v0.4.0-alpha.31`）。**本版包含 alpha.32 与 alpha.33 的全部内容，已完成本地三端打包与本机全项核验，尚未提交、推送或发布 GitHub Release（待用户确认授权）**。

## 改了什么

### 1. 无租户深信服 `/fort/` 门户实机兼容加固（`FortPortal`）

- **同源 `Origin` / 分阶段 `Referer` 与标准浏览器请求头**：
  - 新增 `FortPortal.HeaderEndpoints(Uri portal)`：通过 `new UriBuilder(portal.Scheme, portal.IdnHost, portal.Port, "/fort/").Uri` 生成纯 ASCII 规范端点——默认 `:443` 不带冗余端口，自定义端口原样保留，IPv6 自动保留方括号（如 `https://[::1]:8443`），国际化域名自动转为 Punycode 纯 ASCII（避免 `SocketsHttpHandler` 因非 ASCII 请求头抛异常），且绝不包含 `UserInfo`；
  - 保留 `User-Agent: Forterm-Studio/<version>`，补充 `Accept-Language: zh-CN,zh;q=0.9`、`POST` 的 `Accept: text/plain, */*; q=0.01` 与 `Origin`、`GET` 的 `Accept: text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8`；
  - 新增与 `signedIn` 解耦的 `refererPath` 状态机：登录阶段（含 `mapUtil.js`、`isWarn`、`setReload2`、中途异常触发的 `LeaveAsync` 登出及 `GET /fort/`）精确携带 `.../fort/login`；完成 `GET /fort/` 后切至 `.../fort/` 以加载 `operation/sso/sso?checkInit=1`；进入运维页后的全部 `sso/*` 请求与正常退出携带 `.../fort/operation/sso/sso`，退出后复位回 `login`。
- **`login/abc` 零字节响应、`PostAsync` 空白/BOM 与 `VipAsync` 容错**：
  - `AbcAsync` 对齐门户脚本 `setsctime()`（`dataType: "text"`），改为走 `PostForTextAsync`，兼容实机 `200` 零字节且无 `Content-Type` 的响应（若去 BOM 与空白后以 `{` 开头仍尝试解析并更新令牌）；
  - `PostAsync` 先剥离 UTF-8 BOM（`\uFEFF`）并将纯空白响应按 `"{}"` 处理；
  - `VipAsync` 对 `equipment/get_super_ip` 返回值执行 `.TrimStart('\uFEFF').Trim()` 后再校验 `<html`、`"127.0.0.1"` 与无作用域 IPv4/IPv6 地址。
- **可选 USB Key + 密码回退认证码支持**：
  - 实机登录页加载了证书脚本并在本机未插 USB Key 时支持走用户名 + 密码（`flag=2` + SM3）登录；
  - 抽取 `FortPortal.IsPasswordAuthentication(string how, string mode2Code)`：除 `"2-"` / `"2"` 外，当 `mode2Code != "4"` 且认证码精确为 `"128-2-"`、`"128-2"`、`"2-128-"` 或 `"2-128"`（可选 USB Key 与密码并列、无强制第三段）时允许按 `flag=2` + SM3 登录（若 `do_login` 后服务端仍要求第二步验证，照旧由 `AfterTenantlessLoginAsync` 的 `codeInclude` 分支拦截并调用 `LeaveAsync()` 安全退出）；当 `how.Split('-')` 含 `"128"` 且 `mode2Code == "4"` 时统一提示不支持 USB Key 证书登录。
- **全系 Windows 资源类型与国产操作系统分类识别**：
  - 新增 `FortPortal.IsWindowsResource(string typeId, string typeCode)`：识别 `fortResourceTypeCode == "Windows"`（忽略大小写）以及门户目录中 `Windows资源` 下的全部 10 个类型 ID（`1000000000005`、`1000000000024`–`1000000000028`、`1000000000048`–`1000000000050`、`1000000000075`），使 `Windows Server 2003/2008/2012/2016` 及域控服务器在无租户门户下均正确展示「远程桌面」，而 `银河麒麟`（`1000000000076` / `gch`）、`UOS`、`中标麒麟`、`Centos` 等非 Windows 资源正确展示 `SSH`、`SFTP` 与 `VNC`。

### 2. 预设账号无托管密码模式（`is_no_pass: true`）融入「目标主机凭据」

- **含 `$user` 的资产保持 100% 原行为**：
  - 若资产自身包含 `$user`（或云安宝 `[Empty]`，即 `AsksForCredentials == true`），账号下拉框保持 `account:<预设账号>`、`login:<已存凭据>`（走 `$user`）、`ask`（每次输入）不变。
- **纯预设账号资产（无 `$user`）支持直接选用匹配的「目标主机凭据」**：
  - 新增 `BastionAssetsViewModel.PresetMatches(FortAccount preset, string loginUser)`（支持原名相等或经 `FortPortal.PageFill` 规范化后相等，如 `corp/admin` 匹配 `corp\admin`）；
  - 当资产不含 `$user` 时，`ChoicesFor` 自动将用户名匹配该资产预设账号的「目标主机凭据」以 `login:<id>` 加入下拉框；`AskTargetAsync` 在 `fixedName == true` 且用户显式选中该凭据时直接从系统凭据库读取密码提交（对 SSH、SFTP 与远程桌面均生效），无需每次重复弹窗输入；
  - **严格保持安全不变量**：默认仍选中门户首个预设账号，保存的目标凭据仅在用户为某台机器显式选过时按机器 ID 记忆（绝不写入全局默认 `"*"`）；若凭据用户名事后被修改为与当前预设账号不一致，打开时绝不发送旧密码，而是提示不一致并回退弹窗输入；删除凭据时自动清理关联机器的选择记录。
- **界面文案同步**：`BastionHubView.axaml` 中「目标主机凭据」说明更新为 `"给 $user 或需输密的预设账号用：在机器的“账号”里选它，打开时不用再输入。密码只在系统凭据中；每台机器选过的会被记住。"`。

### 3. 门户裸地址自动补全 `https://` 与双层协议校验

- **`AccountsViewModel.NormalizePortalUrl`**：
  - 用户在「堡垒机账户」填写裸 IP、`主机:端口`、IPv6（如 `[::1]:8443`）或带路径/查询参数但省略了 `https://` 的门户地址时，保存自动补全为 `https://...`，且同源判定（保留已确认证书指纹与机器选择）统一基于规范化后的地址；
  - 对空地址（纯本地 TOTP 账户）保持为空；对显式非 `https` 协议（如 `ftp://...`、`http://...`）、`//...` 以及单斜杠/无双斜杠畸形协议（如 `file:/...`、`ftp:/...`、`https:/...`、`http:bastion.example`、`javascript:1`、`foo:`）一律不改写，交由校验层直接拒绝。
- **`AccountStore.Validate` 双层收紧**：
  - 非空 `PortalUrl` 必须显式以 `https://` 或 `http://` 开头、拥有非空 `Host` 且不含 `UserInfo`（对历史合法保存的 `accounts.json` 100% 向后兼容）。

## 独立代码审查记录

本版共执行 2 轮独立代码审查，检出问题均已闭环修复：

1. **第 1 轮独立审查**（检出 1 High / 2 Medium / 3 Low）：
   - **[High] IPv6 `Origin` 方括号丢失与 IDN 域名 `Referer` 非 ASCII 崩溃**：初版手工拼接 `portal.IdnHost` 导致 IPv6 丢失 `[]`，且 `Referer` 使用保留 Unicode 的 `context.AbsoluteUri` 会在中文 IDN 域名下触发 `SocketsHttpHandler` 请求头 ASCII 异常；已改为 `HeaderEndpoints` 经 `UriBuilder(..., portal.IdnHost, ...)` 统一派生标准 IPv6 带括号及 Punycode 纯 ASCII 的 `Origin` 与 `RefererBase`，并通过真实 TLS 回环测试验证。
   - **[Medium] 登录中途 `Referer` 与 `signedIn` 耦合过早切换**：初版在 `do_login` 后即随 `signedIn` 将 `Referer` 切至 `operation/sso/sso`，导致 `mapUtil.js`、`isWarn`、`setReload2`、半登录 `do_logout` 与 `GET /fort/` 携带了尚未访问的运维页地址；已解耦为独立 `refererPath` 状态机并逐项断言请求序列。
   - **[Medium] 单斜杠畸形协议绕过裸地址补全与参数含 `://` 漏补全**：初版仅判断 `!Contains("://")` 会把 `file:/etc/passwd`、`https:/...`、`javascript:1` 拼成 `https://file:/...` 绕过校验，且漏补查询串含 `://` 的裸地址；已重构 `NormalizePortalUrl` 并配合 `AccountStore.Validate` 双层收紧，补齐 10 组恶意/畸形地址测试。
   - **[Low] `VipAsync` 剥离 UTF-8 BOM、`IsPasswordAuthentication` 拒绝含空段的 `"128--2"` 及 `"2-128"` + `mode2 == "4"` USB Key 提示一致性、收紧 `origins`/`referers` 精确计数及无 `$user` Windows 远程桌面单测**：均已逐项修复补齐。
2. **第 2 轮独立审查（复审）**：
   - 逐项复核确认首轮全部 6 项问题均已彻底解决，历史 `accounts.json` 与备份兼容无回归，全量 diff 零真实敏感信息、冻结模块零改动，审查结论 **Approved**。

## 改动范围

- Studio（`avalonia/src/Forterm.Studio`）：
  - `Forterm.Studio.csproj`、`StudioPaths.cs`：版本号更新为 `0.4.0-alpha.33`（数据目录不变）。
  - `Services/Bastion/FortPortal.cs`：`HeaderEndpoints`（IPv6 方括号 + IDN Punycode `Origin`/`Referer`）、`refererPath` 阶段切换、标准 `Accept`/`Accept-Language`、`AbcAsync` 零字节响应与 `PostAsync`/`VipAsync` BOM 空白容错、`IsPasswordAuthentication` 可选 USB Key 回退、`IsWindowsResource` 全系 10 种 Windows 类型与 `fortResourceTypeCode` 识别。
  - `ViewModels/BastionAssetsViewModel.cs`、`Views/BastionHubView.axaml`：无 `$user` 资产通过 `PresetMatches` 接入匹配的「目标主机凭据」并在 `AskTargetAsync` 支持 `fixedName` 读取与改名失配保护，更新说明文案。
  - `ViewModels/AccountsViewModel.cs`、`Library/AccountStore.cs`：`NormalizePortalUrl` 裸地址补全 `https://` 与畸形协议拦截、`AccountStore.Validate` 双层收紧。
  - （含未单独提交的 alpha.32 `Services/Bastion/YabPortal.cs` 修复。）
- 测试门户与 Studio 测试（`avalonia/tooling`、`avalonia/tests/Forterm.Studio.Tests`）：
  - `Forterm.Studio.Tests.csproj`：版本号更新为 `0.4.0-alpha.33`；
  - `tooling/fort_portal_fixture.py`：新增 `origins`/`referers` 统计、`FORT_COOKIE_NO_PATH=1`（无 `Path=` 初始 32-hex + 登录 64-hex 双 Cookie 作用域校验）、`FORT_ABC_EMPTY=1`、`FORT_MIXED_OS=1`（`银河麒麟`、`Windows Server 2016`、纯预设账号 Linux/Windows 机器）、可选 USB Key 回退认证码与全系 Windows 类型放行；
  - `TenantlessPortalTests.cs`、`BastionAssetsTests.cs`、`Alpha28Tests.cs`：新增 43 项测试用例（含参数化展开）。
- `Forterm.Core`、`Forterm.Desktop`、Electron、Go 代码、`vendor/` 与未跟踪目录均未改动。

## 验证

- **测试计数与本机运行（macOS，Debug）**：
  - `Forterm.Studio` 构建 **0 警告、0 错误**。
  - Studio 测试总数为 **892 项**（较 alpha.32 的 849 项新增 43 项，较已提交的 alpha.31 的 846 项共新增 46 项）。
  - 堡垒机、加密、多厂商接缝、对等核验与无头截图筛选集（`FortPortalTests`、`TenantlessPortalTests`、`FortCryptoTests`、`BastionAssetsTests`、`RemoteDesktopTests`、`VncTests`、`MacDesktopTrialTests`、`BastionVendorSeamTests`、`YabPortalTests`、`Alpha28Tests`、`EvidenceRenderTests`、`ParityTests`）共 **270 项全部通过**（失败 0，跳过 0）；`python3 tooling/test_har_summary.py` **6 项全部通过**。
  - 全量运行 892 项时，**889 项通过**、0 项跳过；其余 3 项为旧版测试在当前受限沙盒 shell 环境下的已知环境差异（与本版改动无关，按规则如实保留记录）：`RootOperationsTests.FoldersGoUpAndDownThroughTheFileChannel`（沙盒 `com.apple.provenance` xattr 使 `bsdtar` 生成 `._*` 成员）、`RootOperationsTests.RootActsOnlyWhereTheAccountCannotChangeTheDirectory`（沙盒 `/bin/chmod +a` ACL 差异）、`LibraryUiTests.TreeCountsSearchSortAndBatchSelection`（沙盒 `CurrentCulture` 英文区域排序差异）。
- **截图**（无头软件渲染，不是真窗口）：刷新生成 `avalonia/evidence/studio-0.4.0-alpha.33/`（共 93 张 PNG）。
- **Mac 入口核验**（`artifacts/studio-0.4.0-alpha.33-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.33"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件，与 `studio-0.4.0-alpha.33-win-x64` 的 247 个发布文件加 43 个许可证文件逐字节一致；
  - Windows NSIS 安装包含 290 个文件，`makensis` 零警告生成；
  - 三个发布包及保留的 Electron `0.1.7` 发布包 `.sha256` 均通过 `shasum -a 256 -c` 核验。
- **DMG 核验**：
  - `hdiutil verify` 通过；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（本机 `/Applications/Forterm Studio.app` 未在运行时已同步更新至 `0.4.0-alpha.33`，核验后已卸载挂载卷）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.33`、`CFBundleVersion` 为 `0.4.0.33`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口（打包产物）**：
  - `tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.33-osx-arm64 --out ../test-results/studio/native-alpha33` **12 项全部通过**。
- **敏感信息扫描**：新增与修改源码、测试及交付文档均不含任何真实内网/公网 IP、主机名、账号、密码、令牌或私钥。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.33-windows-x64.zip`（53,193,300 字节） | `4509a930f92406a643dab592fee55a1de60fdb58fa7f613d8090031e3eeae79c` |
| `release/Forterm-Studio-0.4.0-alpha.33-windows-x64-setup.exe`（38,631,880 字节） | `07150c1b2e5f963b5f2dd5d9587d1081c2cdd5424c0115f324ed7d55756e9442` |
| `release/Forterm-Studio-0.4.0-alpha.33-macos-arm64.dmg`（50,271,585 字节） | `de448891287a30d359acc722216b84699c898656d9e1dd725c6cf9d31b58213d` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.33-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.33-osx-arm64/`
- 当前交付状态：**已本地打包校验完成，尚未提交、推送、运行 Windows CI 或发布 GitHub Release（待用户确认授权）**。
- 按保留规则，在本版全部产物校验通过后，已删除 `0.4.0-alpha.32` 的两个构建目录（`studio-0.4.0-alpha.32-osx-arm64`、`studio-0.4.0-alpha.32-win-x64`）与 6 个本地发布包及 `.sha256` 文件；`release/` 下 Electron `0.1.7` 的全部产物以及 `docs/STUDIO-ALPHA32-DELIVERY.md` 完好保留。

## 未做 / 未验证

- **尚未提交推送、尚未运行本版的 Windows CI，尚未发布 GitHub Release**。
- **尚未连接真实门户实机复测**：本版所有无租户深信服门户兼容加固、预设账号 `is_no_pass` 目标凭据联动及 alpha.32 的云安宝 `HTTP 400` 修复均在本地 `127.0.0.1` 回环测试门户上验证，待实机连接验证。
- alpha.32 及更早版本列出的其余未做与未验证事项仍在：最早那份全 `0x00` 空字节录制文件若对应其他厂商仍待重录；云安宝（云匣子）当前录制账号下仅有 RDP 资产，暂只开放远程桌面（RDP）；深信服无租户门户在 Mac 上的 Windows App 远程桌面试验尚未在真堡垒机上试过；root 模式未在真实服务器上用过；Core 目录缓存并发刷新旧问题未改；安装包与 DMG 无正式开发者签名。
