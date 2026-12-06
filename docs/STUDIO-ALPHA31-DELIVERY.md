# Forterm Studio 0.4.0-alpha.31 交付说明（2026-12-06）

## 背景

- 12-06 用户对「堡垒机账户」窗口的表单交互与提示文案提出三项改进：
  1. 将「堡垒机类型」改为按厂商选择 `深信服（Sangfor）`｜`云安宝（云匣子）`，并在选中 `深信服（Sangfor）` 时于下拉框右侧显示 `租户` 复选框（勾选后才展开「租户」输入框）；
  2. 删去「堡垒机类型」下方关于“是否勾选/不用填租户”的三处冗余提示，只保留对应能力说明；
  3. 在「堡垒机账户」窗口点击「取消」时，若当前无已保存账户或从添加入口进入，直接关闭「堡垒机账户」窗口。

上一版是 `docs/STUDIO-ALPHA30-DELIVERY.md`（已提交推送 `7907b8e`，Windows CI 通过，已发行为 GitHub 预发行版 `studio-v0.4.0-alpha.30`）。12-06 用户要求“更新版本号、提交、推送、发行版”：本版提交推送（`ab16c6f`），Windows CI（run 47622231123）第一次运行即全部通过，发行为 GitHub 预发行版 `studio-v0.4.0-alpha.31`（https://github.com/xy-xxy/forterm/releases/tag/studio-v0.4.0-alpha.31），附 Windows 安装包、ZIP、Mac 的 DMG 和 `SHA256SUMS.txt`；四个发行资产已从 GitHub 重新下载回来逐个核对过 SHA256。

## 改了什么

### 1. 按厂商收敛的 `BastionKind` 模型与 `EffectiveTenant` 单一事实源

- **两家厂商枚举与零迁移磁盘兼容**：
  - `BastionKind` 由原先的三项（深信服有租户、深信服无租户、云堡垒机）收敛为按厂商划分的两项：`BastionKind.Sangfor`（`SupportsTenant = true`，显示名称 `深信服（Sangfor）`，`Vendor = ""` 即原有的 fort 门户）与 `BastionKind.Yab`（`SupportsTenant = false`，显示名称 `云安宝（云匣子）`，`Vendor = "yab"`）。
  - `accounts.json` 与备份存储结构保持不变：此前保存的深信服有租户与无租户账户均自动归为 `BastionKind.Sangfor`，按是否存有租户决定是否勾选 `租户`。
- **`BastionKind.EffectiveTenant` 跨界面与登录统一收口**：
  - 新增 `BastionKind.EffectiveTenant(BastionAccount)`：仅在厂商 `SupportsTenant == true` 时返回 `account.TenantName.Trim()`，否则一律返回 `""`。
  - 「堡垒机账户」详情卡片（`SelectedTenant` / `SelectedHasTenant`）、编辑回填（`BeginEdit`）、「堡垒机」标签页左侧账户副标题（`BastionAccountItem.Detail`）、登录前信息卡片（`Tenant` / `NeedsTenant`）以及门户登录调用（`BastionAssetsViewModel` 传入 `portal.LoginAsync` 的租户参数）全部统一读取 `EffectiveTenant`。即便外部手工修改 `accounts.json` 给无租户厂商写入脏 `tenantName`，界面也不会展示、编辑切回深信服时不会串出、登录时不会外发，再次保存时还会自动清空落盘为 `""`。

### 2. `AccountsWindow` 并排「租户」复选框与提示文案精简

- **下拉框右侧并排「租户」复选框**：
  - `AccountsWindow.axaml` 将「堡垒机类型」下拉框与右侧「租户」复选框（`EditUseTenant`，可见性绑定 `EditSupportsTenant`）置于同一行 `Grid ColumnDefinitions="*,Auto"`。
  - 新建账户选择 `深信服（Sangfor）` 时右侧出现「租户」复选框，默认不勾选，可直接保存无租户账户；勾选「租户」后展开下方「租户」输入框并校验非空（首尾自动去空白）。取消勾选或切换至 `云安宝（云匣子）` 时自动复位 `EditUseTenant = false`、隐藏「租户」输入框，并在保存时丢弃此前输入的租户名称。
- **删去三处冗余租户提示**：
  - 精简类型下方的辅助说明（`EditKindHint` / `BastionKind.HintFor(bool useTenant)`），去掉原先三处关于“需要勾选租户 / 不用填租户”的提示语：
    - 未选择厂商：`选择堡垒机厂商`
    - `深信服（Sangfor）` 未勾选租户：`能打开 SSH、SFTP，Windows 机器的远程桌面和其他机器的 VNC。`
    - `深信服（Sangfor）` 勾选租户：`能打开 SSH 和 SFTP。`
    - `云安宝（云匣子）`：`支持列出和搜索资产，远程桌面（RDP）交给单点登录工具（ssotool，Windows；请先在网页「Web运维配置」将 RDP 设为 MSTSC）。`

### 3. 同厂商切换有效租户时自动后台登出旧会话并重建

- 深信服 fort 门户在有无租户及不同租户名下使用不同的登录分支或租户上下文。`BastionHubViewModel` 在账户更新时同时比对 `Vendor` 与 `BastionKind.EffectiveTenant`：
  - 当已登录的深信服账户在“无租户 ↔ 有租户”或“租户 A ↔ 租户 B”之间切换保存时，旧门户会话立即移交后台 `Leave` 发起退出登录（纳入 `HasLeaving` 与主窗口关闭等待 `NeedsCloseWork` / `LeaveAllAsync`），并为当前选中账户重建未登录的新会话；
  - 仅修改账户显示名称或租户首尾空白而有效租户不变时，已登录会话保持不断开。

### 4. 点击「取消」在空账户库或添加入口下直接关窗

- `AccountsViewModel` 新增 `CloseRequested` 事件、`StartAdd()` 方法与 `closeOnCancel` 状态；`MainWindowViewModel` 中「堡垒机」标签页的 `+ 账户`（`Bastions.AddCommand`）改为通过 `accounts.StartAdd()` 进入新建态；`AccountsWindow.axaml.cs` 随 `DataContext` 变化自动绑定/解绑 `CloseRequested -> Close`，并在窗口 `OnClosed` 时释放订阅。
- 点击「取消」（`CancelEditCommand`）时统一清空表单秘密与错误提示：
  - 若当前没有任何已保存账户（`Accounts.Count == 0`）或本次是从添加入口（`StartAdd()`）直接进入的，立即触发 `CloseRequested` 关闭「堡垒机账户」窗口；
  - 若从添加入口进入后用户在左侧列表切换选中了已有账户，或先保存了新账户随后点「编辑 → 取消」，或从常规管理入口打开窗口后点「编辑 / + 添加 → 取消」，均留在窗口内并返回当前选中账户的详情页。

## 独立代码审查记录

本版共执行 2 轮独立代码审查，检出问题均已修复闭环：

1. **第 1 轮独立审查**（针对按厂商收敛模型与并排「租户」复选框）：
   - **同厂商切换有效租户未登出重建会话**：初版 `BastionHubViewModel` 仍只检查 `Vendor` 是否变化；将深信服有/无租户合并为同一厂商后，同一账户切换租户配置不会后台登出旧门户会话。已改为同时核对 `BastionKind.EffectiveTenant`，补齐无租户 ↔ 有租户、租户 A ↔ 租户 B 及慢登出 `HasLeaving` 测试，并确认仅改名不误登出。
   - **异常脏 `tenantName` 跨界面与登录入参一致性**：初版详情页、`BastionAccountItem.Detail` 与 `BastionAssetsViewModel` 登录入参直接读取 `account.TenantName`；已统一收口至 `BastionKind.EffectiveTenant(account)`，确保不支持租户的厂商在任何界面与登录请求中均不暴露残留租户字段，且再次保存自动清理。
   - **补齐 5 项测试覆盖缺口**：新增 `AccountsWindow` 详情卡片与三类存量账户点击「编辑」的真实控件断言、同厂商有效租户切换登出重建测试、脏 `tenantName` 全链路隔离与落盘清理测试、深信服默认不勾选租户直接保存测试及复选框二次重勾控件测试。
2. **第 2 轮独立审查**（第 1 轮修复复审 + 取消关窗与提示精简独立审查）：
   - 复核确认 `EffectiveTenant` 单一事实源、同厂商租户切换会话重建、三处提示文案精简、`StartAdd()` / `CancelEditCommand` 状态机各分支以及 `AccountsWindow` 事件订阅/解绑生命周期均准确无误，无新增阻断或中高危问题，审查通过。

## 改动范围

- Studio（`avalonia/src/Forterm.Studio`）：
  - `Forterm.Studio.csproj`、`StudioPaths.cs`：版本号更新为 `0.4.0-alpha.31`（数据目录不变）。
  - `Library/AccountStore.cs`：`BastionKind` 收敛为 `Sangfor` 与 `Yab` 两家厂商，新增 `SupportsTenant`、`TenantHint`、`EffectiveTenant`、`HintFor` 并精简提示文案。
  - `Services/Bastion/IBastionPortal.cs`：`BastionVendor.Kinds` 与 `FindKind` 适配两厂商模型。
  - `ViewModels/AccountsViewModel.cs`：`EditSupportsTenant`、`EditUseTenant`、`EditKindHint`、`SelectedTenant`、`SelectedHasTenant`、`StartAdd()`、`CloseRequested` 及 `CancelEditCommand` 按入口关窗逻辑。
  - `ViewModels/BastionHubViewModel.cs`、`ViewModels/BastionAssetsViewModel.cs`、`ViewModels/MainWindowViewModel.cs`：统一使用 `BastionKind.EffectiveTenant`，有效租户变化时后台登出旧门户并重建会话，`Bastions.AddCommand` 改调 `StartAdd()`。
  - `Views/AccountsWindow.axaml`、`Views/AccountsWindow.axaml.cs`：「堡垒机类型」右侧并排「租户」复选框、详情行绑定有效租户、窗口订阅与解绑 `CloseRequested`。
- Studio 测试（`avalonia/tests/Forterm.Studio.Tests`）：
  - `Forterm.Studio.Tests.csproj`：版本号更新为 `0.4.0-alpha.31`；
  - `Alpha28Tests.cs`（更新既有测试并新增详情/编辑控件渲染与取消关窗测试，共 6 项）、`BastionVendorSeamTests.cs`（更新既有测试并新增同厂商有效租户切换登出与脏租户隔离清理测试，共 11 项）、`YabPortalTests.cs`、`EvidenceRenderTests.cs`、`ParityTests.cs`。
- `Forterm.Core`、`Forterm.Desktop`、Electron、Go 代码、`vendor/` 与未跟踪目录均未改动。

## 验证

- **测试计数与本机运行（macOS，Debug）**：
  - `Forterm.Studio` 构建 **0 警告、0 错误**。
  - Studio 测试总数为 **846 项**（alpha.30 的 842 项 + `Alpha28Tests` 新增 2 项 + `BastionVendorSeamTests` 新增 2 项）。
  - 堡垒机、多厂商接缝、对等核验与无头截图筛选集（`Alpha28Tests`、`BastionVendorSeamTests`、`YabPortalTests`、`BastionAssetsTests`、`RemoteDesktopTests`、`VncTests`、`MacDesktopTrialTests`、`EvidenceRenderTests`、`ParityTests`）共 **121 项全部通过**（失败 0，跳过 0）。
  - 全量运行 846 项时，**843 项通过**、0 项跳过；其余 3 项为旧版测试在当前受限沙盒 shell 环境下的已知环境差异（与本版改动无关，按规则如实保留记录）：`RootOperationsTests.FoldersGoUpAndDownThroughTheFileChannel` 因沙盒自动附加 `com.apple.provenance` 扩展属性使 `bsdtar` 生成 `._*` 成员（设置 `COPYFILE_DISABLE=1` 单独复跑即通过），`RootOperationsTests.RootActsOnlyWhereTheAccountCannotChangeTheDirectory` 因沙盒内 `/bin/chmod +a` ACL 表现差异，`LibraryUiTests.TreeCountsSearchSortAndBatchSelection` 因沙盒内 `CurrentCulture` 为英文区域而非中文拼音排序。
- **截图**（无头软件渲染，不是真窗口）：刷新生成 `avalonia/evidence/studio-0.4.0-alpha.31/`（筛选集 19 张、全量运行共 93 张 PNG，包含 `account-kind-none.png`、`account-kind-sangfor.png`、`account-kind-tenant.png`、`account-kind-yab.png`、`bastion-accounts.png`、`bastion-tab-kind.png` 等画面）。
- **Mac 入口核验**（`artifacts/studio-0.4.0-alpha.31-osx-arm64` 目录版与只读挂载 DMG 内的 `Forterm Studio.app/Contents/MacOS` 结果一致）：
  - `Forterm --runtime-check` 退出码 0，报 `"Version":"0.4.0-alpha.31"`；
  - `xshell --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22'` 退出码 0，输出不含 `secret-pw`；
  - `xftp --diagnose -url 'ssh://t:secret-pw@127.0.0.1:22' -bogus` 退出码 2，输出不含 `secret-pw`；
  - `forterm-diagnose -url 'sftp://t:secret-pw@127.0.0.1:22'` 退出码 0，含 `"networkRequested":false`，输出不含 `secret-pw`。
- **打包产物与校验和**：
  - Windows ZIP 共 290 个文件，与 `studio-0.4.0-alpha.31-win-x64` 的 247 个发布文件加 43 个许可证文件逐字节一致；
  - Windows NSIS 安装包含 290 个文件，`makensis` 零警告生成；
  - 三个发布包的 `.sha256` 均通过 `shasum -a 256 -c` 核验。
- **DMG 核验**：
  - `hdiutil verify` 通过；
  - 只读挂载后对 `Forterm Studio.app` 执行 `codesign --verify --deep --strict` 通过（核验后已卸载挂载卷）；
  - `Contents/Info.plist` 中 `CFBundleShortVersionString` 为 `0.4.0-alpha.31`、`CFBundleVersion` 为 `0.4.0.31`、`LSMinimumSystemVersion` 为 `12.0`；
  - `Contents/MacOS` 共 243 个文件（221 个非代码文件与目录版逐字节一致，22 个 Mach-O 已完成 ad-hoc 签名）。
- **原生 Mac 窗口（打包产物）**：
  - `tooling/fixture-venv/bin/python tooling/native-check.py --app artifacts/studio-0.4.0-alpha.31-osx-arm64 --out ../test-results/studio/native-alpha31` **12 项全部通过**（使用独立临时数据目录，不影响用户已打开的 `/Applications/Forterm Studio.app`）。
- **敏感信息扫描**：新增与修改源码、测试及交付文档均不含任何真实内网/公网 IP、主机名、账号、密码、令牌或私钥。
- **Windows CI**（run 47622231123，提交 `ab16c6f`）：
  - 第一次运行即全部通过（耗时 16m24s）：Studio 测试 801 项通过、45 项跳过、0 项失败（共 846 项；跳过的 45 项均为需要 `/bin/sh`、bash、OpenSSH `sftp-server`、macOS `hdiutil` 或 macOS LaunchServices 的平台测试），源码构建零新增警告，四入口无窗核验、隐藏启动诊断、NSIS 安装/升级/卸载检查以及三种真实窗口检查（`--idle`、`--looks`、`--clear`）全部通过。
- **GitHub 预发行版校验**：`studio-v0.4.0-alpha.31` 发布后，从 GitHub 重新下载 Windows 安装包、ZIP、Mac DMG 与 `SHA256SUMS.txt` 到临时目录，`shasum -a 256 -c` 逐字节核对全部通过。

## 产物

| 文件 | SHA256 |
|---|---|
| `release/Forterm-Studio-0.4.0-alpha.31-windows-x64.zip`（53,187,947 字节） | `d97cea97d413bea0695364d4bd6d70941c25e1fe52bbe4848d5586c3e6de9ce8` |
| `release/Forterm-Studio-0.4.0-alpha.31-windows-x64-setup.exe`（38,630,791 字节） | `b21e4192da67e8c6f0bdc49e178a019410e70a7b1d39817339286cddaf49cd45` |
| `release/Forterm-Studio-0.4.0-alpha.31-macos-arm64.dmg`（50,223,632 字节） | `a02af788b9ba62887d246d5c3c02d8232dcdc20e1ff6a10fb017a751811140ac` |

- Windows 目录版：`avalonia/artifacts/studio-0.4.0-alpha.31-win-x64/`
- Mac 目录版：`avalonia/artifacts/studio-0.4.0-alpha.31-osx-arm64/`
- 按保留规则，在本版全部产物校验通过后，已删除 `0.4.0-alpha.30` 的两个构建目录（`studio-0.4.0-alpha.30-osx-arm64`、`studio-0.4.0-alpha.30-win-x64`）与 6 个发布包及 `.sha256` 文件；`release/` 下 Electron `0.1.7` 的全部产物以及 `docs/STUDIO-ALPHA30-DELIVERY.md` 完好保留。

## 未做 / 未验证

- **仅在 Windows CI 虚拟机上验证过，没有在 Windows 10/11 实机上运行过**。
- alpha.30 及更早版本列出的未做与未验证事项仍在：第一份全 `0x00` 空字节录制文件待重录；云安宝（云匣子）当前录制账号下仅有 RDP 资产，暂只开放远程桌面（RDP）且尚未连接真实云堡垒机与真 Windows `ssotool` 实机验证；深信服无租户门户在 Mac 上的 Windows App 远程桌面试验尚未在真堡垒机上试过；仅在 Windows CI 虚拟机上验证过而没有在 Windows 10/11 实机上运行过；root 模式未在真实服务器上用过；Core 目录缓存并发刷新旧问题未改；安装包与 DMG 无正式开发者签名。
