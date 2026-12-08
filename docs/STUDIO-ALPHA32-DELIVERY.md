# Forterm Studio 0.4.0-alpha.32 交付说明（2026-12-06）

## 背景

- 12-06 用户在 Windows 上使用 alpha.31 连接真实云安宝（云匣子）堡垒机门户，点击登录并确认信任服务器证书后，界面提示 `堡垒机网页返回 HTTP 400`。
- 对照此前通过本机脱敏工具摘要的 HAR 录制与门户前端静态脚本排查发现：alpha.30/31 的 `YabPortal` 使用裸 `HttpClient` 发送请求，缺少浏览器同源头（`Origin`、`Referer`）及标准请求头（`User-Agent`、`Accept`、`Accept-Language`），`StringContent` 默认发送带空格小写的 `application/json; charset=utf-8`（而前端静态脚本固定为无空格 `application/json;charset=UTF-8`），缺少客户端语言 Cookie `YAB_LANGUAGE=1`，未针对含空属性段 `; ;` 或删除属性的 `Set-Cookie` 做安全去重，未处理前置网关对首次 `/3.0/authService/config` 也要求 `timestamp` + `nonce` 的场景，且非 200 状态码统一只报状态号而未标明故障步骤。

上一版是 `docs/STUDIO-ALPHA31-DELIVERY.md`（已提交推送 `ab16c6f`，Windows CI 通过，已发行为 GitHub 预发行版 `studio-v0.4.0-alpha.31`）。12-06 用户指示先在本地打包供拷贝到 Windows 实机测试验证，**本版当前已完成本地三端打包与本机全项核验，尚未提交、推送或发布 GitHub Release（待实机验证确认）**。

## 改了什么

### 1. 同源请求头、标准浏览器头与无空格 `Content-Type` 对齐

- **同源 `Origin` / `Referer` 与标准浏览器头**：
  - `YabPortal` 构造时通过 `new UriBuilder(portal.Scheme, portal.IdnHost, portal.Port, "/").Uri` 规范化 `baseUri`，以 `baseUri.GetLeftPart(UriPartial.Authority)` 生成同源 `Origin`（默认 `:443` 不附加多余端口、自定义端口原样保留、IPv6 保留方括号、国际化域名统一转为 Punycode 纯 ASCII），以 `baseUri.AbsoluteUri` 生成 `Referer`；
  - 在 `HttpClient.DefaultRequestHeaders` 上附带 `Origin`、`Referer`、`Accept: application/json, text/plain, */*`、`Accept-Language: zh-CN,zh;q=0.9` 与桌面浏览器 `User-Agent`，满足门户网关的同源/CSRF 与客户端头校验。
- **精确无空格 `Content-Type`**：
  - `PostAsync` 改用 `ByteArrayContent` 配合 `TryAddWithoutValidation("Content-Type", "application/json;charset=UTF-8")`，与门户前端脚本严格一致。

### 2. `YAB_LANGUAGE=1` 与含 `; ;` 及删除型 `Set-Cookie` 安全去重

- **客户端语言 Cookie 与登出判定隔离**：
  - 每次请求前通过 `EnsureLanguageCookie()` 确保 `CookieContainer` 持有 `YAB_LANGUAGE=1`（`Path=/`）；
  - `IsSessionCookie()`、`HasCookies()` 与 `ExpireCookies()` 明确将本地 `YAB_LANGUAGE` 排除在服务端会话 Cookie 之外，确保登录在服务端未下发会话 Cookie 即被拒绝（如要求图形验证码）时不会误发 `/3.0/profileService/logout`。
- **`Set-Cookie` 空段容错、删除识别与同名去重**：
  - 针对真实门户 `Set-Cookie` 中出现的非标准空属性段（如 `YAB_AUTH_TOKEN=...; Path=/; secure; ; Secure; HttpOnly` 或 `; ;` 位于 `Path=/` 之前），新增 `CaptureAuthCookie()` 从响应原始 `Set-Cookie` 解析 `YAB_AUTH_TOKEN`；
  - 遇到空值、`""`、`Max-Age<=0` 或 `Expires<=当前时间` 的删除型 `Set-Cookie` 时，立即将容器内已有 `YAB_AUTH_TOKEN` 标记为 `Expired = true`，绝不把删除占位值复活为有效会话 Cookie；
  - 写入有效新值前，若容器内不存在唯一且路径覆盖 `/3.0/` 的同名活动 Cookie，则先将旧同名 Cookie 全部置为过期再写入规范属性（`Path=/, Secure=true, HttpOnly=true`），彻底避免因默认路径差异或同实例重复登录在 `Cookie` 请求头发送双份 `YAB_AUTH_TOKEN`。

### 3. 首次 `/3.0/authService/config` 返回 `HTTP 400` 基于响应 `Date` 单次补签重试

- 若门户或前置网关对首次未带签名头的 `/3.0/authService/config` 返回 `HTTP 400`：
  - `PostAsync` 在尚未建立服务端时间基线（`!hasTimestamp`）时记录响应头的 `Date`（`lastResponseDate`）；
  - `LoginAsync` 捕获首次 `config` 的 `HTTP 400` 后，优先取服务端响应 `Date`（无 `Date` 头时退回本地时钟）计算单次 `provisionalTimestampMs`，补齐 `timestamp` 与 `nonce = SHA256(random16 + timestamp)` **仅重试 1 次** `/3.0/authService/config`；
  - 临时时间戳仅作用于该次重试请求，不提前置位 `hasTimestamp`（仅当响应 JSON 含有效 `heartCount.timestamp` 时才建立正式服务端时间基线），若重试仍返回 `400` 或成功响应缺少 `heartCount.timestamp`，均立即按实报错。

### 4. 非 200 状态码步骤定位与 `CleanHttpHint` 多协议 / IPv6 / IPv4 / 短凭据脱敏

- **按步骤定位非 200 错误**：
  - `PostAsync` 为全部请求标注中文步骤名（`读取登录配置`、`提交登录`、`复核登录配置`、`读取资产列表`、`读取运维配置`、`申请远程桌面会话`、`退出登录`）；
  - 非 `200` 响应（排除已登录态 `401/30x` 过期分支）有界读取前 `8 KiB`（5 秒超时），兼容 UTF-8 BOM 提取 JSON 的 `msg`/`message`/`errorMsg`/`error` 或 HTML `<title>`，经 `CleanHttpHint` 脱敏后报 `堡垒机网页返回 HTTP <状态码>（<步骤>：<原因>）`（无可用文本时报 `堡垒机网页返回 HTTP <状态码>（<步骤>）`）。
- **`CleanHttpHint` 纵深脱敏与线性时间边界**：
  - 输入先截断至最多 `4096` 字符（保护 UTF-16 代理对不产生孤立代理项），先 `WebUtility.HtmlDecode` 再剥离 `<...>` 标签，剔除控制字符、格式字符与私用区字符并折叠空白；
  - 正则管线设置 `250 ms` 超时预算并优先采用 `RegexOptions.NonBacktracking`：依次将任意协议 URI（含 `https://`、`wss://`、`ssodb://`、`isomp://` 等）、带括号与裸 IPv6（含压缩形式、链路本地 `%zone` 与 IPv4 映射地址，保留普通时间文本如 `12:34:56`）、IPv4（含紧邻中文无空格与 `:port`）、键值短凭据（`pwd`、`pass`、`password`、`secret`、`token`、`ticket`、`sid`、`cookie`、`auth`、`authorization`、`session`、`sessionid`、`key`、`code`、`vcode`、`nonce`）、`Bearer` 令牌及 `≥16` 位长串替换为 `…`，最终在不拆断 UTF-16 代理对的前提下截断至最多 `80` 字符。

## 独立代码审查记录

本版共执行 2 轮独立代码审查，检出问题均已修复闭环：

1. **第 1 轮独立审查**：
   - **默认端口与 IPv6 下 `Origin` 拼接规范性**：初版手工拼接主机与端口在显式 `:443` 或 IPv6 地址下可能偏离浏览器标准 `Origin` 格式；已改为 `baseUri.GetLeftPart(UriPartial.Authority)` 统一生成。
   - **首次 `config` 400 补签重试污染 `hasTimestamp`**：初版在重试前提前设置 `hasTimestamp = true`，导致重试返回 `200` 但缺失 `heartCount.timestamp` 时漏检，或重试仍失败时残留脏标志；已改为单次参数 `provisionalTimestampMs`，仅由真实 `heartCount.timestamp` 置位 `hasTimestamp`。
   - **不同 `Path` 下 `YAB_AUTH_TOKEN` 重复发送与删除型 `Set-Cookie` 误复活**：初版 `CaptureAuthCookie` 在 `; ;` 出现在 `Path=/` 之前或服务端下发 `Max-Age=0` / `Expires=1970` 删除头时存在重复 Cookie 或误判会话风险；已改为先识别删除头主动过期，并在写入前清理同名旧 Cookie 确保唯一。
   - **`CleanHttpHint` 脱敏覆盖面与回溯防护**：补齐任意 URI scheme、带括号与裸 IPv6、短键值凭据、`WebUtility.HtmlDecode` 后再剥标签、`NonBacktracking` 线性时间扫描以及 UTF-16 代理对截断保护。
2. **第 2 轮独立审查（复审）**：
   - **国际化域名（IDN）请求头 ASCII 合规性**：检出 `UriBuilder` 直接传 `portal.Host` 在国际化域名下会使 `Origin` / `Referer` 含非 ASCII 字符；已改为 `portal.IdnHost` 输出标准 Punycode 纯 ASCII 头，并新增对应单元测试。其余修复项复核全部通过，无剩余高/中危问题。

## 改动范围

- Studio（`avalonia/src/Forterm.Studio`）：
  - `Forterm.Studio.csproj`、`StudioPaths.cs`：版本号更新为 `0.4.0-alpha.32`（数据目录不变）。
  - `Services/Bastion/YabPortal.cs`：同源 `Origin`/`Referer`（`IdnHost`）与标准浏览器请求头、无空格 `Content-Type`、`YAB_LANGUAGE=1` 与 `CaptureAuthCookie` 去重/删除识别、首次 `config` `HTTP 400` 基于 `Date` 单次补签重试、非 200 步骤定位与 `CleanHttpHint` 脱敏。
- Studio 测试与本地测试门户（`avalonia/tests/Forterm.Studio.Tests`、`avalonia/tooling`）：
  - `Forterm.Studio.Tests.csproj`：版本号更新为 `0.4.0-alpha.32`；
  - `YabPortalTests.cs`：新增 3 项测试（共 20 项），覆盖时钟偏移 `-30 分钟` 下首次 `config` 400 `Date` 补签重试、`YAB_LANGUAGE=1` 拒绝不误登出、含 `; ;` 与删除型 `Set-Cookie` 去重、`:443`/`:8443`/IPv6/IDN `Origin` 与 `Referer`、BOM JSON 与 HTML `<title>` 400 诊断、`CleanHttpHint` 全维度脱敏/防回溯/代理对边界以及测试门户逐项缺头 400 强校验；
  - `tooling/yab_portal_fixture.py`：默认强校验浏览器同源请求头、`Content-Type`、`YAB_LANGUAGE=1` 与无重复同名 Cookie，支持 `YAB_REQUIRE_CONFIG_NONCE=1` 及各类 `400` / 删除 Cookie 故障注入。
- `Forterm.Core`、`Forterm.Desktop`、Electron、Go 代码、`vendor/` 与未跟踪目录均未改动。

## 验证

- **测试计数与本机运行（macOS，Debug）**：
  - `Forterm.Studio` 构建 **0 警告、0 错误**。
  - Studio 测试总数为 **849 项**（较 alpha.31 的 846 项在 `YabPortalTests` 新增 3 项）。
  - 堡垒机、多厂商接缝、对等核验与无头截图筛选集（`YabPortalTests`、`BastionVendorSeamTests`、`Alpha28Tests`、`BastionAssetsTests`、`EvidenceRenderTests`、`RemoteDesktopTests`、`VncTests`、`MacDesktopTrialTests`、`ParityTests`）共 **124 项全部通过**（失败 0，跳过 0；其中首批指定筛选集 `YabPortalTests|BastionVendorSeamTests|Alpha28Tests|BastionAssetsTests|EvidenceRenderTests` 56 项全部通过，其余 4 类 68 项全部通过）。
- **截图**（无头软件渲染，不是真窗口）：刷新生成 `avalonia/evidence/studio-0.4.0-alpha.32/`（19 张 PNG）。
- **Mac 入口核验**（`artifacts/studio-0.4.0-alpha.32-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.32"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件，与 `studio-0.4.0-alpha.32-win-x64` 的 247 个发布文件加 43 个许可证文件逐字节一致；
  - Windows NSIS 安装包含 290 个文件，`makensis` 零警告生成；
  - 三个发布包的 `.sha256` 均通过 `shasum -a 256 -c` 核验。
- **DMG 核验**：
  - `hdiutil verify` 通过；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（核验后已卸载挂载卷）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.32`、`CFBundleVersion` 为 `0.4.0.32`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（221 个非代码文件与目录版逐字节一致，22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口（打包产物）**：
  - `tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.32-osx-arm64 --out ../test-results/studio/native-alpha32` **12 项全部通过**（使用独立临时数据目录，不影响用户已打开的应用实例）。
- **敏感信息扫描**：新增与修改源码、测试及交付文档均不含任何真实内网/公网 IP、主机名、账号、密码、令牌或私钥。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.32-windows-x64.zip`（53,191,238 字节） | `dc1ff71adeefa4ab8ce09b89bc59eec82ee575a869b8a3e2ecc46a8e87b2a05f` |
| `release/Forterm-Studio-0.4.0-alpha.32-windows-x64-setup.exe`（38,628,130 字节） | `fc7a4759de4e2e528d18d28a3ec37cca15bac13aae9abc477d741e69f6d61069` |
| `release/Forterm-Studio-0.4.0-alpha.32-macos-arm64.dmg`（49,965,678 字节） | `2ca371c481b6d53bcae04b36e2978fb1270af3dc46f1bd7464893e055f8a8322` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.32-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.32-osx-arm64/`
- 当前交付状态：**已本地打包校验完成，尚未提交、推送、运行 Windows CI 或发布 GitHub Release（供拷贝至 Windows 实机测试验证）**。
- 按保留规则，在本版全部产物校验通过后，已删除 `0.4.0-alpha.31` 的两个构建目录（`studio-0.4.0-alpha.31-osx-arm64`、`studio-0.4.0-alpha.31-win-x64`）与 6 个本地发布包及 `.sha256` 文件；`release/` 下 Electron `0.1.7` 的全部产物以及 `docs/STUDIO-ALPHA31-DELIVERY.md` 完好保留。

## 未做 / 未验证

- **尚未提交推送、尚未运行本版的 Windows CI，尚未发布 GitHub Release**。
- **尚未在 Windows 10/11 实机上连接真实云安宝门户复测本次 `HTTP 400` 修复及 `ssotool` 调起**（本次打包即供用户实机验证）。
- alpha.31 及更早版本列出的其余未做与未验证事项仍在：第一份全 `0x00` 空字节录制文件待重录；云安宝（云匣子）当前录制账号下仅有 RDP 资产，暂只开放远程桌面（RDP）；深信服无租户门户在 Mac 上的 Windows App 远程桌面试验尚未在真堡垒机上试过；root 模式未在真实服务器上用过；Core 目录缓存并发刷新旧问题未改；安装包与 DMG 无正式开发者签名。
