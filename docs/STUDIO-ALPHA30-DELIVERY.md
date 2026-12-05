# Forterm Studio 0.4.0-alpha.30 交付说明（2026-12-05）

## 背景

- 12-03 至 12-05 用户要求新增其他堡垒机厂商的网页免浏览器登录与拉起远程工具能力，并提供了浏览器录制文件（HAR）。
- 文稿中的**第一份录制文件**经本机检查全部字节均为 `0x00`（空字节），没有有效 JSON 内容或网页脚本，目前无法读取请求结构，待后续重新录制后再适配。
- 另一家云堡垒机（`/3.0/` 接口，客户端为单点登录工具 `ssotool`）经两份**第二份云堡垒机录制文件**完成对照：
  1. 首次录制时，网页处于默认 H5 运维模式，没有拉起本地客户端；
  2. 用户在网页「主机运维 → Web运维配置」将 RDP 切换为 `MSTSC` 客户端模式后重新录制，录到了完整的登录、资产分页列表、`Web运维配置` 查询、`loginResource` 会话申请及客户端参数返回。
- 所有录制均只通过本机脱敏工具 `avalonia/tooling/har-summary.py` 生成结构摘要，并向仓库外临时目录提取状态码 200 的前端静态 `.js` 脚本对照加解密与跳转协议（`ssodb://`），全程未直接读取原始 HAR 中的地址、账号、密码、Cookie 或会话令牌。

上一版是 `docs/STUDIO-ALPHA29-DELIVERY.md`（Mac 上无租户 fort 门户远程桌面的 Windows App 试验版，未单独提交推送；此前最新已发行版为 GitHub 预发行版 `studio-v0.4.0-alpha.28`）。本版包含 alpha.29 与 alpha.30 的全部内容。12-05 用户授权“打包并更新版本号，提交、推送、发布”：两版一起提交推送（`7907b8e`），Windows CI（run 47512916563）第一次运行即全部通过，发行为 GitHub 预发行版 `studio-v0.4.0-alpha.30`（https://github.com/xy-xxy/forterm/releases/tag/studio-v0.4.0-alpha.30），附 Windows 安装包、ZIP、Mac 的 DMG 和 `SHA256SUMS.txt`；四个发行资产已从 GitHub 重新下载回来逐个核对过 SHA256。

## 改了什么

### 1. 多厂商堡垒机账户模型与门户接缝

- **向后兼容的厂商字段**：
  - `BastionAccount.Vendor` 默认值为 `""`（代表原有的 fort 门户），以前保存的 `accounts.json` 和备份无需迁移，照原样读取和使用；未知或含控制字符、超长的 `Vendor` 在读取与保存时直接拒绝。
  - 编辑账户切换 `Vendor` 时，自动清空旧机器记住的账号选择 `Choices`；同一门户地址下保留已确认的 TLS 证书指纹 `CertificatePin` 与已保存的“目标主机凭据” `Logins`（更换门户地址时照旧清空证书指纹）。
  - “堡垒机”标签页（`BastionHubViewModel`）在账户修改 `Vendor` 时，会先对已打开的旧门户会话发起后台退出登录，将其纳入 `HasLeaving` 与主窗口关闭前的等待（`NeedsCloseWork` / `LeaveAllAsync`），再为当前选中账户重建新厂商的未登录会话。
- **统一门户接口与资产能力标记**：
  - 抽出 `IBastionPortal` 与 `BastionPortals.Connect`，原有的 `FortPortal` 协议行为保持不变。
  - 资产行按门户返回的能力标记（`CanSsh`、`CanSftp`、`CanDesktop`、`CanVnc`）显示对应操作按钮并决定双击动作（无可用能力时双击不执行任何操作）；机器账号按 `FortAccount.AsksForCredentials` 决定是否展开“目标主机凭据”与“每次输入”。
- **本地远程桌面客户端按厂商白名单分派**：
  - `BastionVendor.DesktopClient` 按厂商维护本地客户端规格：原有的 fort 门户对应 `IsompSSO`（`isomp://`、`HKCR\isomp\shell\open\command`），新增的云堡垒机对应 `ssotool`（`ssodb://`、`HKCR\ssodb\shell\open\command`）。
  - 打开前先核对系统（Windows）与对应注册表项，交给系统启动前再用厂商专属正则和长度上限校验地址，拒绝任何控制字符或异常格式，失败提示永不回显地址或票据。
  - 资产行的按钮提示与未安装客户端的说明文字随账户厂商动态切换客户端名称；Mac 上的 Windows App 试验标记与分支仅对原有的无租户 fort 门户生效。
- **控制器启动地址安全编码**：
  - `MainWindowViewModel.BastionLaunchUrl` 对票据 `Sid` 与 `Password`（`FortTicket.Password` 默认 `"''"`）分别做单次百分号编码，并对 `Host` 与 `Port` 做严格白名单检查（仅接受合法 IPv4、方括号 IPv6 或主机名，拒绝 `@`、`/`、`\`、`?`、`#`、`%`、空白与控制字符），防止恶意或异常主机字段注入 URL 权限段（authority）。

### 2. 新增第 3 种堡垒机类型：云堡垒机（单点登录工具 ssotool，无租户）

- **账户类型选择**：
  - 添加和编辑堡垒机账户时，“堡垒机类型”下拉框新增第 3 项：“云堡垒机（单点登录工具 ssotool，无租户）”（`BastionVendor.Yab = "yab"`，`BastionKind.Yab`），不显示也不保存租户名称。
- **请求加解密与签名头（`YabCrypto`）**：
  - 对照门户前端脚本实现 AES-128-CBC（PKCS7）：16 位可见非空白 ASCII 随机初始向量拆为前后各 8 位，夹在密文 Base64 前 8 个字符两侧（`iv[0..8] + ct[0..8] + iv[8..16] + ct[8..]`）；请求头 `nonce` 为 `SHA256(random16 + timestampMs)` 的小写十六进制；解密时严格核对分组长度、初始向量字符集与 UTF-8 有效性。
- **三步登录、会话加密与退出清理（`YabPortal`）**：
  - 仅允许 `https://` 地址，TLS 证书由用户首次确认后按 SHA-256 指纹固定。
  - 登录按录制顺序依次执行：
    1. `POST /3.0/authService/config`（明文 `{"c":{},"b":{}}`），读取服务端 `heartCount.timestamp` 建立毫秒时钟偏移，并检查是否开启了图形验证码（开启时明确提示去浏览器登录）；
    2. `POST /3.0/authService/login`（外层明文 JSON，`pwd` 用默认密钥 `DefaultKey` 加密），识别需修改密码（`324`）、需绑定动态口令（`345`/`346`）、要求图形验证码（`304`）、要求域客户端或统一网关（`40`/`6011`）等状态码并给出中文说明；仅提示建议绑定动态口令（`347`/`348`）时照网页放行；
    3. `POST /3.0/authService/config` 复核会话可用。
  - 登录成功后保存 `YAB_AUTH_TOKEN` Cookie，后续请求自动附带 `timestamp` 与 `nonce` 请求头，并用 `token[8..24]` 作为会话密钥加密整个请求体（序列化使用 `UnsafeRelaxedJsonEscaping`，保持内嵌 Base64 的 `+` 不被转义为 `\u002B`）。
  - 任何半登录失败（包括门户仅种下 Cookie 但未给有效 `token`，或因改密/绑令牌中止、第三步配置读取失败）以及用户退出、删账户、切换厂商、关闭窗口时，必定请求 `/3.0/profileService/logout` 并立即清空本地 Cookie 与会话密钥。
  - 运行期遇到 HTTP `401`、重定向或顶层业务码 `1000`/`-3`/`-302`/`-303`/`-304` 时，自动清理会话并退回未登录界面，提示“堡垒机登录已过期，请重新登录”。
- **资产列表搜索与远程桌面拉起**：
  - `POST /3.0/hostOpsService/hostOpsList` 支持分页（每页 20 条）与按名称/地址关键字搜索（`sKey: ""`、`sValue`）。
  - 账号名为空或 `[Empty]` 时标记 `AsksForCredentials = true`，自动接入现有的“目标主机凭据”下拉项与“每次输入”。
  - 当前录制账号下仅有 RDP（`protocol == 2`）资产，仅开放“远程桌面”按钮（`CanDesktop = true`）。点击后：
    1. 先检查本机是否为 Windows 且已注册 `ssodb` 协议（`ssotool`），否则不向门户发任何请求；
    2. 请求 `/3.0/hostOpsService/hostWebOpsConfigLoadDetail`，核对 `data.rdp.opsMethod == 2`（若仍是 H5 模式，提示“请先在堡垒机网页「主机运维 → Web运维配置」中将 RDP 运维方式改为 MSTSC”）；
    3. 请求 `/3.0/hostOpsService/loginResource`：自动登录账号直接返回客户端参数；若返回 `code == 912`（需手工凭据），则读取所选的“目标主机凭据”或弹窗询问目标账号和密码（密码保留首尾空格原样加密，附 `isReleaseResLogin = 1`）再次提交；若返回 `code == 911` 则提示需在浏览器完成双人授权审批；
    4. 校验返回的 `rdpClient` 密文后，按网页脚本拼装 `{yxzIp, webPort, action: "rdp", rdp}` 并用默认密钥加密为 `ssodb://...` 地址，复核未锁屏后交给 Windows 上的 `ssotool` 启动。

### 3. HAR 脱敏工具增强与回环测试门户

- **`avalonia/tooling/har-summary.py`**：
  - 新增可选参数 `--scripts <目录>`：仅允许写入仓库外的目录（规范化真实路径与大小写后校验），只提取响应状态码 200 的静态 `.js` 文件，附脱敏清单 `manifest.txt`，拒绝路径穿越与仓库内输出；
  - 对空文件、全 `0x00` 空字节文件、截断或损坏的 HAR 输出明确的中文重录指引；
  - 将 `ssodb://` 与 `isomp://` 地址整串替换为 `scheme://‹票据›`，避免密文或 Base64 中的 `/` 被拆作路径；
  - 识别响应 JSON 顶层信封的业务状态码 `code`（请求参数与请求体里的验证码 `code` 仍严格脱敏），并将 `opsMethod`、`loginType` 纳入无敏感信息的枚举白名单。
- **`avalonia/tooling/yab_portal_fixture.py`**：
  - 新增仅监听 `127.0.0.1` 的自签名 HTTPS 云堡垒机测试门户，严格核对三步登录顺序、`timestamp`/`nonce` 头、会话密钥加解密、分页与搜索参数、`opsMethod` 检查、自动登录与 `912` 二次凭据提交、各类拒绝分支及半登录登出计数。

## 独立代码审查记录

本版分“多厂商接缝”与“云堡垒机门户落地”两个阶段推进，共执行 4 轮独立代码审查，检出并修复了以下关键问题：

1. **启动地址主机字段的 `@` 权限段注入防护**：初版 `BastionLaunchUrl` 未拦截主机名中的 `@` 等分隔符，若异常门户返回带 `@` 的主机串可能改变 `ssh://` / `sftp://` 的权限段解析目标；已改为严格主机名/IPv4/IPv6 白名单并显式拒绝 `@`、`/`、`\`、`?`、`#`、`%`、空白与控制字符。
2. **macOS 大小写不敏感与 APFS firmlink 路径校验**：`har-summary.py` 检查 `--scripts` 输出目录是否在仓库外时，初版未统一处理 macOS 大小写折合与软链接/firmlink 别名；已改为基于 `realpath` 与规范化路径严格比对，并在创建任何目录前先行拒绝仓库内路径。
3. **JSON 序列化保留 Base64 `+` 号**：`System.Text.Json` 默认编码器会把字符串中的 `+` 转义为 `\u002B`，导致加密请求体或 `ssodb://` 内层 `rdpClient` 密文在门户或 `ssotool` 侧出现格式偏差；已统一改用 `UnsafeRelaxedJsonEscaping`（`WireJson`）并在测试中对原始解密串断言不含 `\u002`。
4. **`har-summary.py` 验证码与客户端协议串脱敏收紧**：区分请求侧的 `code`（验证码，必须脱敏）与响应顶层信封里的业务状态码 `code`；同时将 `ssodb://` / `isomp://` 在分拆路径前整串脱敏为 `‹票据›`。
5. **目标主机密码保留首尾空格**：修复 `YabPortal` 在 `code == 912` 二次提交目标凭据时可能误裁切密码首尾空格的问题，仅对手工输入的目标用户名做 `Trim()`，密码原样加密提交。
6. **仅下发 Cookie 的半登录清理**：当 `authService/login` 返回需改密（`324`）等错误码、未给出有效 `token` 但响应头已种下会话 Cookie 时，`YabPortal` 仍会调用 `/3.0/profileService/logout` 并使本地全部 Cookie 过期。
7. **会话过期端到端测试实化**：将 HTTP `401` 与业务码 `1000` 的过期测试改为直接驱动 `BastionAssetsViewModel` 刷新资产，实测验证自动退回未登录态、清空资产行并显示中文过期提示。

## 改动范围

- Studio（`avalonia/src/Forterm.Studio`）：
  - `Forterm.Studio.csproj`、`StudioPaths.cs`：版本号更新为 `0.4.0-alpha.30`（数据目录不变）。
  - `Library/AccountStore.cs`：`BastionAccount.Vendor`（默认 `""`）与校验、`BastionKind.Yab` 及厂商类型查找。
  - `Services/Bastion/IBastionPortal.cs`（新）：`BastionVendor`（厂商注册表与桌面客户端白名单校验）、`IBastionPortal`、`BastionPortals.Connect`。
  - `Services/Bastion/YabCrypto.cs`（新）、`Services/Bastion/YabPortal.cs`（新）：云堡垒机加解密、签名头、三步登录、资产分页搜索、远程桌面 `ssodb://` 会话申请与退出清理。
  - `Services/Bastion/FortPortal.cs`：实现 `IBastionPortal`，补充资产能力标记、`FortAccount.AsksForCredentials`/`LoginType`、`FortTicket.Password`、`FortDesktop.Address`（原有请求与逻辑不变）。
  - `Services/IStudioInteraction.cs`、`Services/DialogInteraction.cs`：按 `vendor` 检查 Windows 客户端注册表与白名单启动 `isomp://` / `ssodb://`。
  - `ViewModels/AccountsViewModel.cs`、`ViewModels/BastionHubViewModel.cs`、`ViewModels/BastionAssetsViewModel.cs`、`ViewModels/MainWindowViewModel.cs`、`Views/BastionHubView.axaml`、`Views/BastionHubView.axaml.cs`：第三种类型选择、切换厂商登出与关窗等待、能力按钮与双击绑定、动态客户端提示、票据 URL 白名单编码。
- 工具与测试门户（`avalonia/tooling`）：
  - `har-summary.py`、`test_har_summary.py`（新，6 项测试）；
  - `yab_portal_fixture.py`（新，回环 HTTPS 云堡垒机测试门户）；
  - `package-studio-windows.py`、`package-studio-mac.py`（注释示例微调）。
- Studio 测试（`avalonia/tests/Forterm.Studio.Tests`）：
  - `Forterm.Studio.Tests.csproj`：版本号更新为 `0.4.0-alpha.30`；
  - `BastionVendorSeamTests.cs`（新，9 项）、`YabPortalTests.cs`（新，17 项）；
  - `Alpha28Tests.cs`、`RemoteDesktopTests.cs`、`TestSupport.cs`：适配 3 种堡垒机类型与按厂商记录客户端启动。
- `Forterm.Core`、`Forterm.Desktop`、Electron、Go 代码与 `vendor/` 均未改动。

## 验证

- **测试计数与本机运行（macOS，Debug）**：
  - Studio 测试总数为 **842 项**（alpha.29 的 816 项 + `BastionVendorSeamTests` 9 项 + `YabPortalTests` 17 项）。
  - 堡垒机、多厂商接缝与无头截图相关测试筛选集（`YabPortalTests`、`BastionVendorSeamTests`、`Alpha28Tests`、`BastionAssetsTests`、`RemoteDesktopTests`、`VncTests`、`MacDesktopTrialTests`、`EvidenceRenderTests`）共 **112 项全部通过**（失败 0，跳过 0）。
  - 全量运行 842 项时，**839 项通过**、0 项跳过；其余 3 项为旧版测试在当前受限沙盒 shell 环境下的环境差异（与本版改动无关，按规则如实保留记录）：`RootOperationsTests.FoldersGoUpAndDownThroughTheFileChannel` 因沙盒自动附加 `com.apple.provenance` 扩展属性使 `bsdtar` 生成 `._*` 成员（设置 `COPYFILE_DISABLE=1` 单独复跑即通过），`RootOperationsTests.RootActsOnlyWhereTheAccountCannotChangeTheDirectory` 因沙盒内 `/bin/chmod +a` ACL 表现差异，`LibraryUiTests.TreeCountsSearchSortAndBatchSelection` 因沙盒内 `CurrentCulture` 为英文区域而非中文拼音排序。
  - `python3 tooling/test_har_summary.py`：**6 项全部通过**。
- **截图**（无头软件渲染，不是真窗口）：生成 `avalonia/evidence/studio-0.4.0-alpha.30/` 共 16 张 PNG，包含账户类型选择与堡垒机标签页各状态画面。
- **Mac 入口核验**（`artifacts/studio-0.4.0-alpha.30-osx-arm64` 目录版与挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.30"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件，与 `studio-0.4.0-alpha.30-win-x64` 的 247 个发布文件加 43 个许可证文件逐字节一致；
  - Windows NSIS 安装包含 290 个文件，`makensis` 零警告生成；
  - 三个发布包的 `.sha256` 均通过 `shasum -a 256 -c` 核验。
- **DMG 核验**：
  - `hdiutil verify` 通过；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（挂载已卸载）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.30`、`CFBundleVersion` 为 `0.4.0.30`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（221 个非代码文件与目录版逐字节一致，22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口（打包产物）**：
  - `tooling/native-check.py --app artifacts/studio-0.4.0-alpha.30-osx-arm64 --out ../test-results/studio/native-alpha30` **12 项全部通过**（这项检查验证真实窗口启动、IPC 转交、去重、五并发唤醒与空闲不注入，不打开“堡垒机”标签页）。
- **敏感信息扫描**：新增源码、测试与交付文档均不含任何真实内网/公网 IP、账号、密码、令牌或私钥。
- **Windows CI**（run 47512916563，提交 `7907b8e`，alpha.29 与 alpha.30 一起）：
  - 第一次运行即全部通过（耗时 18m15s）：Studio 测试 797 项通过、45 项跳过、0 项失败（共 842 项；跳过的 45 项均为需要 `/bin/sh`、bash、OpenSSH `sftp-server`、macOS `hdiutil` 或 macOS LaunchServices 的平台测试），源码构建零新增警告，四入口无窗核验、隐藏启动诊断、NSIS 安装/升级/卸载检查以及三种真实窗口检查（`--idle`、`--looks`、`--clear`）全部通过。
- **GitHub 预发行版校验**：`studio-v0.4.0-alpha.30` 发布后，从 GitHub 重新下载 Windows 安装包、ZIP、Mac DMG 与 `SHA256SUMS.txt` 到临时目录，`shasum -a 256 -c` 逐字节核对全部通过。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.30-windows-x64.zip`（53,187,084 字节） | `a476f0d84ba05c74589edaffd2ebbafb9bbbb94ce1de3ec3d70799c6919c91a0` |
| `release/Forterm-Studio-0.4.0-alpha.30-windows-x64-setup.exe`（38,621,062 字节） | `48957acf85f36992cabc082dfc8c30564eed152892b16c62e9ea054df2d66e7f` |
| `release/Forterm-Studio-0.4.0-alpha.30-macos-arm64.dmg`（50,268,986 字节） | `7a2745d580e3bea1a80fbb74b270d312946612344e3bb7ba8eefb13d04ab603c` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.30-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.30-osx-arm64/`
- 按保留规则，在本版全部产物校验通过后，已删除 `0.4.0-alpha.29` 的两个构建目录（`studio-0.4.0-alpha.29-osx-arm64`、`studio-0.4.0-alpha.29-win-x64`）与 6 个发布包及 `.sha256` 文件；`release/` 下 Electron `0.1.7` 的全部产物以及 `docs/STUDIO-ALPHA29-DELIVERY.md` 完好保留。

## 未做 / 未验证

- **第一份录制文件全为 `0x00` 空字节**，无法读取任何接口信息，对应堡垒机暂未适配，需重新录制并确认文件开头为 `{` 后再做。
- **云堡垒机目前只适配了远程桌面（RDP）**：当前录制账号下没有 SSH、SFTP、VNC、Telnet、FTP 资产的真实打开录制，按“没有录到的报文不靠猜测启用”的约定，其他协议暂不开放按钮，调用时明确说明目前只录制并适配了远程桌面（RDP）。
- **未连接真实云堡垒机，也未在真 Windows 上调起 `ssotool`**：本版所有登录、分页搜索、`Web运维配置` 检查与 `ssodb://` 票据生成均只在 `127.0.0.1` 回环测试门户（`yab_portal_fixture.py`）上验证；`ssotool` 在真实 Windows 机器上接收 `ssodb://` 并拉起 `mstsc` 的端到端流程待实机验证。
- **Mac 上不支持打开这家云堡垒机的远程桌面**：`ssodb://` 内层是传给厂商 Windows 单点登录工具 `ssotool` 的加密专有结构，不在 alpha.29 的 Mac Windows App 试验范围内（Mac 上点击会提示需要 Windows 与 `ssotool`）。
- **仅在 Windows CI 虚拟机上验证过，没有在 Windows 10/11 实机上运行过**。
- alpha.25 至 alpha.29 里列出的其他未做和未验证事项仍在（fort 门户 Mac 远程桌面的 Windows App 试验尚未在真堡垒机验证、root 模式未在真实服务器上用过、Core 目录缓存并发刷新旧问题未改、安装包和 DMG 无正式开发者签名）。
