# Forterm Studio 重做计划（XTerminal 风格）

日期 2026-11-22。目标：在 `avalonia/` 内新建桌面工程，按 `资料/` 中 17 张 XTerminal 参考截图重做界面，功能与 alpha.36 对等；堡垒机通过 xshell/xftp 入口唤醒是首要保留能力。alpha.36 的 `Forterm.Desktop` 及更早版本冻结不动。

`资料/` 截图含真实内网/公网 IP 和主机名，仅作本地参考，不提交、不外传。

## 已确认的决定

| 事项 | 决定 |
|---|---|
| 技术栈 | C# + Avalonia；复用 `Forterm.Core`（协议层及测试），界面重做 |
| 首版范围 | 与 alpha.36 功能对等，分阶段交付 |
| 界面实现 | AXAML + MVVM（自带约 60 行的 `Mvvm/ObservableObject.cs`，不引入 CommunityToolkit 依赖），主题用资源字典，支持预设背景/主题色/界面缩放 |
| 素材 | 只复刻布局和交互；不用 XTerminal 名称、Logo、图标；图标用开源图标集 |
| 不做 | PRO 标记、广告、推广达人、AI 助手、云端仓库/账号/软件更新；RDP/VNC 暂缓 |
| 终端写入 | **按截图实现**：右键“执行 CD 命令到终端”、连接级“初始执行”“保活命令”、pwd 自动跳转（带“禁用 pwd 自动跳转”开关）。“初始执行”“保活命令”按连接配置，默认空。pwd 自动跳转对保存的 SSH 连接默认开启，与截图一致：截图里是“禁用”开关；可逐个连接禁用。唤醒的临时会话不自动写入任何内容（唯一例外是用户自己打开的“空闲保活”，见下）；在这类会话里手动“CD 到终端”或“新建终端到当前目录”前会先确认一次。含控制字符的路径一律不输入终端。 |
| 空闲保活 | 2026-11-24 用户要求：按“长时间没有键盘输入”自动发送一次输入，做成开关。默认关闭；打开后对所有 SSH / Telnet 会话生效，**包括控制器唤醒的会话**（这是唤醒会话“不自动写入任何内容”的唯一例外）；也可以只对某个会话开关 |
| 列表延迟/指标 | 延迟只测 TCP 握手耗时，不认证；CPU/内存/网速/磁盘只显示已打开会话的主机，不后台自动登录 |
| 打开方式 | 只用内置编辑器，不做外部编辑器（草稿不落本地磁盘的约定保持） |
| 入口等待 | 恢复 0.1.1 行为：xshell/xftp 入口等待主程序结束并转交退出码（C# Launcher 目前启动后立即返回 0，属退化） |

其余现有约定不变：不自动重连、不重放临时票据、3 秒 HMAC 去重、URL 只解码一次、参数不经 shell、秘密只进系统凭据库、安全保存（同目录临时文件+复核+改名）、FTP 无原子保证时拒绝覆盖。

## 截图对照

| 截图 | 界面 |
|---|---|
| 01、12–14 背景 | 连接库首页：协议页签、分组树（收藏/最近/常用/嵌套分组）、主机表（系统图标/延迟/名称/地址/信息/备注/操作）、多选批量操作 |
| 02、06–11、17 | 工作区：标题栏会话页签、左窄图标栏、文件/终端/监控三栏各自页签（弹出/最大化/关闭/+）、文件树与完整右键菜单、传输管理浮层 |
| 02、15–16 | 监控：系统信息、CPU 趋势+逐核分段条、内存环图、网络趋势+速率/流量、磁盘逐挂载读写+容量表、进程热点、进程管理浮窗（搜索/排序/自动刷新/结束/强制结束） |
| 03–05 | 连接编辑：基本信息/连接设置/跳板机/代理设置/其他设置/初始化六节锚点导航卡片表单 |
| 12–14 | 系统配置：搜索+分类导航、主题界面（背景预设/导航栏色/主题色/跟随系统/字体/缩放 50–150%）、本地终端基本配置 |

## 架构

- 新工程 `avalonia/src/Forterm.Studio`（主程序），版本线 0.4.0-alpha.N，独立数据目录。
- Desktop 中与界面无关的仓库/偏好/导入导出移到共享库，新旧界面都引用。
- Launcher/Diagnose/Portable 入口改为指向新主程序。
- 测试：沿用 Core 协议测试；新增 ViewModel 单测、Headless UI 测试与截图对照。

## 阶段

1. **骨架与唤醒**：新工程、主题系统、主窗口框架；xshell 唤醒直达终端工作区、xftp 直达文件区；入口等待；端到端唤醒测试（去重、二次实例转交、xftp 的 SFTP/FTP 分流、诊断不连接）。
2. **连接库**：分组树、主机表（排序/搜索/多选批量/TCP 延迟）、六节连接编辑表单（代理、算法、编码、TERM、初始执行、保活命令、环境变量）、测试连接。
3. **三栏工作区**：页签/弹出/最大化/拖宽、终端、文件树、完整右键菜单、传输管理浮层、CD 到终端、新建终端到当前目录。
4. **监控**：全部区块与进程浮窗（结束需确认）；新增 `/proc/diskstats` 读写速率。
5. **编辑与文件进阶**：内置编辑器（现有安全保存）、权限、压缩、下载到桌面、pwd 联动。
6. **对等补齐**：FTP、Telnet、跳板链、agent、TOTP 账户、sudo 权限、隧道（端口转发）、系统配置全部分类。

每阶段：软件渲染截图与参考图并排对比；Mac 原生窗口运行；Windows 实机仍待现场（建议加 Windows CI）。

## 进度

- **阶段 1（0.4.0-alpha.1，2026-11-22）已完成**，交付说明见 `docs/STUDIO-ALPHA1-DELIVERY.md`。
  - 遗留：文件树展开箭头样式未生效；Windows 实机、原生 Mac 窗口未运行；首页只是占位，第 2 阶段替换为连接库。
- **阶段 2（0.4.0-alpha.2，2026-11-22）已完成**，交付说明见 `docs/STUDIO-ALPHA2-DELIVERY.md`。修复了后台工作区终端接不上的问题。
  - 遗留：编辑器的环境变量/算法/X11/列表监控/pwd 开关未接；旧 alpha.36 配置导入未接；Windows 与真实凭据库未验。
- **阶段 3（2026-11-22，随 alpha.3 交付）已完成**：文件服务 `Services/FileActions.cs`（上传/下载文件与文件夹、新建、重命名、递归删除，有界计划+确认，串行队列）、传输管理浮层、终端多页签、CD 到终端、新建终端到当前目录、路径栏导航、REALPATH 被拒时输入绝对目录。连接库界面改版（空状态、紧凑树、对齐）。修复测试偶发卡住（非 UI 测试先触碰 Avalonia 调度器）。
- 用户 2026-11-22 指示：10 小时无人值守做到最后一步，多验证几遍代码。
- **阶段 4 已完成**：Core 新增 `SharedSshSession.ExecAsync`（独立 exec 通道、输出上限、超时）；`Services/MonitorProbe.cs` 固定只读脚本（os-release/时区/proc/df -T/diskstats/dm 映射/net/ps）；监控栏（系统、CPU 逐核分段条+趋势、内存环图、网络趋势+流量、磁盘逐挂载读写+容量表、热点进程）；进程管理窗口（搜索/排序/自动刷新/结束/强制结束，需确认，PID>1）。保存的连接默认自动 3 秒刷新，控制器唤醒默认手动（每次 exec 可能被堡垒机审计）。
- **阶段 5 已完成**：中央栏统一页签（终端+编辑器）；内置编辑器（AvaloniaEdit，≤1MiB UTF-8，BOM/换行保留，确认后入队保存，无原子替换时只允许另存为，来源关闭只读，12 份上限，关闭/关闭会话确认）；修改权限（rwx+八进制、递归+文件权限、保留特殊位）；压缩（exec tar，noclobber）；下载到桌面（不覆盖，自动编号）；pwd 联动（保存的 SSH 连接写入 OSC 7 提示符钩子，可在连接“其他设置”禁用；唤醒会话不写）。
- **阶段 6（0.4.0-alpha.3，2026-11-22）已完成**，交付说明见 `docs/STUDIO-ALPHA3-DELIVERY.md`（阶段 3–6 一起交付）。
  - 系统配置：主题预设、主题色、跟随系统、界面缩放、终端字号、本地 shell。
  - 信息列：只显示已打开会话。
  - 堡垒机账户与 TOTP：秘密只进系统凭据库，验证码复制后自动清除。
  - alpha.36 无秘密导出的导入：跳板链展开、分组合并，含秘密字段则拒绝。
  - 隧道：本地端口转发，经由保存的 SSH 连接；只监听 127.0.0.1；手动启停，不自动重连。
  - sudo 修改权限：复用 Core `SudoPermissionService`。
  - Windows CI 工作流。
  - 打包前做了三轮独立代码审查。重点修复：
    - 远程文件名不再被当作本机路径（防止写到所选目录之外）。
    - 含控制字符的路径不输入终端。
    - 删除改为按元数据核对、不读文件内容，链接只删除链接本身。
    - 递归删除执行时核对目录未被替换。
    - 关闭窗口前确认。
    - 唤醒互不阻塞。

    Studio 测试 88 项，旧测试 241 项，全部通过。
- **0.4.0-alpha.4（2026-11-23）**，交付说明见 `docs/STUDIO-ALPHA4-DELIVERY.md`：补齐连接表单截图剩余项——Cipher/密钥交换算法偏好（排到协商首位，不删除其他算法；主机密钥算法因指纹库每主机只存一个指纹而不做）、会话环境变量（SSH `env` 请求，不写入终端，导出不含、导入丢弃）、“禁止列表监控开启”；隧道新增动态转发（SOCKS，只监听 127.0.0.1）。修复非法终端类型导致保存抛出未处理异常。
- **0.4.0-alpha.5（2026-11-23）**，交付说明见 `docs/STUDIO-ALPHA5-DELIVERY.md`：系统配置补齐——搜索设置、导航栏颜色、系统字体、终端配色与终端字体、本地终端参数与终端类型。修复亮色终端文字发白看不清、设置保存失败导致程序退出、打开的设置窗口覆盖别处改动、默认程序输入框无法输入空格。Studio 测试 113 项，旧测试 241 项。
- **0.4.0-alpha.6（2026-11-24）**，交付说明见 `docs/STUDIO-ALPHA6-DELIVERY.md`：终端右键菜单、粘贴确认（alpha.3–5 的设置页声称有、实际没有）、自定义高亮、查找、快速命令、会话记录、光标与回滚设置。审查和首次原生运行发现并修复两个原有缺陷：输出太快会永久关闭终端（SSH 没有流控，alpha.36 起就有，Studio 终端现在有真正的流控）；macOS 上不同终端会话可能同时开出两个主程序。Studio 测试 159 项，旧测试 241 项。
- 用户 2026-11-24 指示：监控重新设计（不再照搬截图）；所有操作的动画做美观、操作更人性化；加关键字颜色，内置编辑器也加。
- **0.4.0-alpha.7（2026-11-24）**，交付说明见 `docs/STUDIO-ALPHA7-DELIVERY.md`：监控重新设计（先给结论，按时间加权判断，没有数据不说正常）、可关闭的界面动画、命令面板、快捷键、通知、拖放上传、终端关键字颜色、编辑器 29 种语言着色。审查发现并修复：服务器给的文件能让编辑器着色卡死窗口、命令面板作用到没显示的会话、自动移动焦点会把密码打进终端（后两项都是本版新写的代码，没有随任何版本发布过）。Studio 测试 248 项，旧测试 241 项。
- 用户 2026-11-24 指示：继续下一步；按“长时间没键盘输入”做心跳，做成开关（见上面“空闲保活”）。源码推送到公开仓库 `git@github.com:xy-xxy/forterm.git`（不含 `native/evidence`、`release/`、`资料/`）。
- **0.4.0-alpha.8（2026-11-24）**，交付说明见 `docs/STUDIO-ALPHA8-DELIVERY.md`：补齐系统配置剩余分类（编辑器、文件管理、上传下载、布局、按键、备份恢复、监控阈值），编辑器查找替换，空闲保活。审查发现并修复：SSH 库超时后会把整段输入重发（alpha.1 起就有，alpha.36 也有）、切换会话会丢掉文件选中项、第 10 个通道永远等待。Studio 测试 346 项，旧测试 241 项。
- 用户 2026-11-24/25 指示：源码推送后等 Windows CI 通过再做下一步；要一个 Windows 上运行的 ZIP（给了 4 个预览包）；左上角内容重叠；真实堡垒机登录后终端和文件都打不开（两张截图）；“文件通道不可用的时候让我可以去关联已经打开的xftp会话”；关闭监控时终端会话也被关掉；传输管理显示上传下载速度。
- **0.4.0-alpha.9（2026-11-25）**，交付说明见 `docs/STUDIO-ALPHA9-DELIVERY.md`：Windows 安装包（只为当前用户、升级不换文件夹、只动自己装的文件）、“控制器接入”设置页、同时到达的唤醒全部接收、入口失败时说明原因；Windows 上齿轮被全屏按钮盖住（alpha.1 起）、标题重叠、窗口比屏幕大、繁体字形；服务器登录后断开时说明断在哪一步和服务器的原话、复制不含地址账号票据的连接诊断、通道只请求一次；关联已打开的文件会话；关闭按钮的双击和移位保护；传输速度。打包前第二轮审查发现并修复：关联后在文件会话自己的页签里打开的编辑器和 cd 去了看不见的另一个会话、中键双击关掉两个会话、服务器中途断开时 15 秒后才说而且说错原因、诊断里可能留下服务器复述的名字和密码。Studio 测试 424 项，旧测试 241 项。真实堡垒机断开的原因仍待用户的诊断。
- 用户 2026-11-26 指示：alpha.9 之后列出的“还差什么”里，第 3 类（参考截图里还没做的设置项：锁屏、自定义背景图片、全局不透明度、本地终端的标签位置和标签渲染）和第 4 类（已知小缺口）都做。
- **0.4.0-alpha.10（2026-11-26）**，交付说明见 `docs/STUDIO-ALPHA10-DELIVERY.md`：锁屏（密码只以慢哈希存在系统凭据库，手动 / 空闲 / 启动时锁定，锁定时所有窗口隐藏、输入到不了会话，会话照常保持）；自定义背景图片和全局不透明度；终端栏页签在上或在下；“标签渲染”可选后台终端立即开始接收输出；粘贴可以停止；快速命令写入失败如实说明；空闲保活认得 `❯`、`➜`、Windows 和 fish 的 `>`、右侧提示；终端查找不再每次重扫；编辑器正则支持前后查看和反向引用；关闭保护按窗口计算；跳板机先断开时说明是跳板机；入口被隐藏启动时失败说明仍可见。打包前独立审查发现并修复：屏幕阅读器能读、能按锁屏下面的界面，有对话框开着时锁定后无法解锁，第二个主窗口时“标签渲染”会让程序异常退出，锁定后系统文件选择框的结果仍被使用，等。Studio 测试 476 项，旧测试 241 项；Windows CI 第一次就全部通过。“全局透明度（Beta）”没有做。
- 用户 2026-11-27 指示：alpha.10 之后列出的“还可以做的”一起做完（全局透明度、锁定期间的连接问题、停止粘贴不切断字符、关闭保护对每个窗口有效）；没用的构建包删掉，只保留浏览器内核（Electron）的最后一版 0.1.7（全部格式）和 Studio 的最新一版，以后每出新版删掉上一版；`checkpoints/` 一并删除。
- **0.4.0-alpha.11（2026-11-27）**，交付说明见 `docs/STUDIO-ALPHA11-DELIVERY.md`：全局透明度（Beta，可选毛玻璃）；半透明只用在主窗口（修正 alpha.10 设置窗口和对话框跟着半透明）；回答连接问题（主机指纹、登录问题）的时间不计入连接超时，锁屏说明有几个问题在等；粘贴按不超过 1 KiB 的整字符小段发出，停止不会切断字符；关闭保护按消失的东西所在的窗口计算。打包前独立审查发现并修复：锁定时被放弃的问题对话框关闭后一直不释放、停止最后一段粘贴时说法不实等（无高危）。Studio 测试 487 项，旧测试 247 项；Windows CI 第一次就全部通过。旧的构建包按用户要求清理，只留 Electron 0.1.7 和 Studio 最新一版。
- 用户 2026-11-27 报告（真实堡垒机）：创建文件夹失败；ssh 时点“读取监控”后终端掉线。并要求做“堡垒机账户”，不进浏览器登录堡垒机：先由用户在浏览器里录制登录和连接过程（HAR），本机工具脱敏后按录制实现。
- **0.4.0-alpha.12（2026-11-27）**，交付说明见 `docs/STUDIO-ALPHA12-DELIVERY.md`：新建目录的请求少发了权限值，OpenSSH 的 sftp-server 直接结束文件通道（alpha.1 起，Desktop alpha.36 也有），已修复，测试服务器改得和 OpenSSH 一样严格，并能改用 OpenSSH 自己的 sftp-server；文件通道停止后不再一直“加载中…”；堡垒机唤醒的会话打开命令通道（监控、压缩、sudo）前先说明可能断开整个连接，断开过的服务器会被记住，诊断写明“执行命令后被关闭”；HAR 脱敏工具。Studio 测试 493 项，旧测试 249 项；Windows CI 第一次就全部通过。
- 用户 2026-11-27 交来门户的录制（HAR，只经本机脱敏工具阅读）和厂商的单点登录客户端。
- **0.4.0-alpha.13（2026-11-27）**，交付说明见 `docs/STUDIO-ALPHA13-DELIVERY.md`：堡垒机账户不进浏览器登录（深信服风格的 fort 门户，“用户名+密码+手机APP动态口令”，门户证书由用户确认后按指纹固定，请求按门户脚本签名），列出资产，用门户给的一次性会话编号经控制器唤醒的同一路径打开 SSH / SFTP；`$user` 账号当场问目标主机的账号和密码，不保存。打包前独立审查发现并修复：打开失败时不说明、连续打开两台会用旧操作令牌、再次登录又要确认证书；对照录制和网页脚本补上网页会停下的情况、`is_no_pass`、口令在证书之后再问、关闭时注销。Studio 测试 531 项，旧测试 249 项。只对本地测试门户验证过，没有连过真实门户。
- 用户 2026-11-27 在真实门户上用过 alpha.13（登录、列资产、开终端成功）后要求：堡垒机单独做一个标签（左边堡垒机列表，右边像普通机器列表）；终端开了资产窗口很久才显示已打开；账号下拉可维护，用户名密码只维护一次、记住选择；“关联已打开的文件会话”点了没反应。
- **0.4.0-alpha.15（2026-11-27）**，交付说明见 `docs/STUDIO-ALPHA15-DELIVERY.md`（alpha.14 打包后未交付即被取代）：连接库的“堡垒机”标签；终端或文件一可用就说“已打开”；“目标主机凭据”（密码只在系统凭据，凭据按机器记住，其他选择也作为新机器的默认）；“关联文件会话”和“排序和显示”两个菜单在 Avalonia 12 里打开时是空的（打开时才加的选项不显示），Windows 上等于没反应，已修复，Windows CI 用真实鼠标和屏幕确认。打包前独立审查发现并修复：正常关闭不注销门户、删除的账户被写回、证书指纹存到改过的地址、凭据默认用到没选过的机器等。Studio 测试 538 项，旧测试 249 项。
- 用户 2026-11-28 用 alpha.15 后报告：堡垒机的 SFTP 连不上（附诊断，判断是目标密码不对）；传输管理弹出框超出窗口；上传到 100% 校验后提示 “failure”。
- 用户 2026-11-30：“租户和验证码不是必填的”。追问后：不填租户的是另一家堡垒机（登录页没有租户一栏，规则不同），两家都要适配；动态口令留空就只用用户名和密码登录。
- **0.4.0-alpha.18（2026-11-30）**，交付说明见 `docs/STUDIO-ALPHA18-DELIVERY.md`（12-01 一起提交推送，Windows CI 通过）：动态口令可以不填，留空且租户提供“用户名+密码”时用方式 2 登录（照门户脚本的 `makeQuery()` 和切换方式时的 `get_code`）；不填租户时说明另一家还没适配。另一家堡垒机等用户的录制。Studio 测试 563 项；变异 7 处全部发现。
- 用户 2026-11-30 给了不填租户那家的三份录制（登录、列表与 SSH/SFTP、退出），要求和现有的堡垒机同时适配，现有的不删。录制显示它是同一厂商 fort 门户的另一个版本。
- **0.4.0-alpha.19（2026-11-30）**，交付说明见 `docs/STUDIO-ALPHA19-DELIVERY.md`（12-01 一起提交推送，Windows CI 通过）：账户不填租户时走这一版门户（`getUserCode` 查认证方式，只做录到的“用户名+密码”；签名放请求头；`abc` 不带头、`haref` 用 encode64；被拒后 `setSeesionPwd`；`codeInclude1=2` 时照网页做密码策略和弱密码表检查；打开会话先取 `vip`，目标账号也编码，登记不带 action token）；填了租户的账户不变。录到的那次登录是被拒的，登录成功后的回答没录到，按门户脚本写。Studio 测试 625 项；变异 44 处全部发现。
- 用户 2026-12-01 用 alpha.19 登录不填租户的那家后报告“终端不好使”（截图：每台机器的账号下拉框是空的，点 SSH 提示“堡垒机没有给出会话（协议代理异常）”）。
- **0.4.0-alpha.20（2026-12-01）**，交付说明见 `docs/STUDIO-ALPHA20-DELIVERY.md`（12-01 一起提交推送，Windows CI 通过）：这一版门户的账号列表是 `id|:|名字|;|id|:|名字`（门户脚本先按 `|;|` 再按 `|:|` 拆），alpha.19 照老格式拆，账号的编号和名字都成了空，门户不给会话；改成按版本拆，没有编号的账号不发送。测试门户改发这一版的格式，并对不属于这台机器的账号不给会话。Studio 测试 635 项；变异 5 处全部发现。
- 用户 2026-12-01 问堡垒机里的 Windows 机器能不能拉起，随后给了在不填租户的那家打开一台 Windows 远程桌面的录制（文稿里的 `download.devtools`，其实是 HAR，只用 `har-summary.py` 读）。
- **0.4.0-alpha.21（2026-12-01）**，交付说明见 `docs/STUDIO-ALPHA21-DELIVERY.md`（12-01 一起提交推送，Windows CI 通过）：不填租户的门户上，Windows 机器显示“远程桌面”。Studio 按网页的顺序和字段要远程桌面会话（录制的 `getSsoVncData`；门户保存了密码时用脚本里的 `getSsoGraphicData`），再把网页的 `isomp://` 地址交给电脑上的堡垒机客户端 IsompSSO，由它打开远程桌面。客户端不在、不是 Windows 时什么都不发；锁屏期间拿到的会话不交出；启动失败时不显示地址。填了租户的那家没有录制，没做，那家的行不变。独立审查后改了 6 处。Studio 测试 675 项；变异 26 处全部发现。
- 用户 2026-12-01：终端登录的不是 root，上传、查看文件需要 root 权限，root 又不能直接登录，左侧文件栏怎么办；确认按“经终端中转”做，平时用 `su -` 切换。
- **0.4.0-alpha.22（2026-12-01）**，交付说明见 `docs/STUDIO-ALPHA22-DELIVERY.md`（12-01 一起提交推送，Windows CI 通过）：文件栏的“root 模式”。用户在终端里 `su -` 后，浏览、打开和保存、下载、上传（只上传新名字）、新建文件和文件夹，都由 Studio 在那个终端里输入一条命令，由 root 完成；结果和文件内容经过登录账号的暂存目录，用 SFTP 读写，不从屏幕上读。按“登录账号可能动手脚”来写每条命令：`cd -P` 核对属主和令牌、root 自建子目录按 inode 确认、先核对 uid 再执行、`command`、`set -C`、`chown -h`、有限读取并核对 SHA-256。删除、重命名、改权限、文件夹、压缩暂不支持。独立审查找到一个能借此拿到 root 的问题（暂存目录被换成链接）和几处状态问题，均已修改并有测试。Studio 测试 693 项；变异 22 处，21 处发现（剩下 1 处有另一层保护兜住，测试看不出，交付说明里写明）。
- 用户 2026-12-01：终端输入时给一些提示，Tab 应用提示内容；来源选了输入过的命令、快速命令、常用 Linux 命令，输入过的保存到本机按主机分开，最合适的用光标后的灰色文字、其次的用下方小列表。
- **0.4.0-alpha.23（2026-12-01）**，交付说明见 `docs/STUDIO-ALPHA23-DELIVERY.md`（12-01 与 alpha.24 一起提交推送，Windows CI 通过）：“命令提示”。在提示符后输入时，最合适的命令用灰色显示在光标后，Tab 填入；其余最多 5 条列在下方，左键点击填入。从屏幕读输入，等屏幕跟上（回显、输入的字、两次查看不变）才提示、填入或记录。输入过的命令按主机存在数据目录，所有窗口共用一份；带密码、令牌等的命令和常带密码的工具一律不记。设置里可开关、清空。vendor 新增 `GhostText`（补丁 `ghost-text-v19`）。独立审查找到回显慢时 Tab 填错等问题，均已修改并有测试。Studio 测试 763 项；变异 21 处，20 处发现。
- 用户 2026-12-01：候选列表“改成按下键来选择”。
- **0.4.0-alpha.24（2026-12-01）**，交付说明见 `docs/STUDIO-ALPHA24-DELIVERY.md`（12-01 提交推送，Windows CI 通过，发行为 GitHub 预发行版 `studio-v0.4.0-alpha.24`）：有候选列表时，↓ 进入列表并往下选，↑ 往回；灰色文字和高亮跟着选择变，Tab 填入选中的那条。没选中时 ↑、没有列表时 ↓ 照常交给 shell。列表只做显示，不再接收鼠标。Studio 测试 763 项；变异 4 处全部发现。
- 用户 2026-12-02：“继续”，选了“补齐 root 模式”（alpha.22 里暂不支持的删除、重命名、改权限、上传下载文件夹、压缩）；同日要求“做一个 dmg”（Mac 的安装文件）。
- **0.4.0-alpha.25（2026-12-02）**，交付说明见 `docs/STUDIO-ALPHA25-DELIVERY.md`：root 模式下也能删除、重命名、改权限、压缩、上传和下载文件夹；所有 root 操作（也包括 alpha.22 已有的）只在登录账号改动不了的目录里进行。Mac 的 DMG（`tooling/package-studio-mac.py`，只有 ad-hoc 签名）。独立审查找到 alpha.22 起就有的一个高危问题（登录账号能把 root 自己的命令目录换成它的，root 之后往里写的东西可能写进设备），已修复并有测试。Studio 测试 788 项全部通过；变异测试改坏 39 处，补测试后只剩 1 处没有专门测试（两层 2000 项检查互为备份）；12-03 与 alpha.28 一起提交推送，Windows CI 通过（第一次有 1 项与本版无关的失败，重跑通过）。
- 用户 2026-12-02：连接库顶部“这个位置的堡垒机按钮删掉”。
- **0.4.0-alpha.26（2026-12-02）**，交付说明见 `docs/STUDIO-ALPHA26-DELIVERY.md`：连接库顶部去掉“堡垒机账户”按钮，账户照旧在“堡垒机”标签页里管理（钥匙按钮、“+ 账户”）。包含 alpha.25 的全部内容（alpha.25 打包后没有提交推送）。Studio 测试 789 项全部通过；12-03 与 alpha.28 一起提交推送，Windows CI 通过（第一次有 1 项与本版无关的失败，重跑通过）。
- 用户 2026-12-02 问能不能加 VNC 远程，选了“堡垒机里的机器”“Studio 内置查看器”。还没有做：等一份打开 VNC 机器的 HAR，以及厂商客户端启动的程序和命令行格式（`sso.exe` 加过壳，看不出堡垒机那头是不是标准 VNC）。
- 用户 2026-12-02 给了录制（文稿里以门户地址命名的那份 `.har`：在不填租户的门户上打开一台 Linux 机器的 VNC）。录制和网页脚本显示：网页把 VNC 会话和远程桌面一样交给厂商客户端，地址里写的是 mstsc 和堡垒机的远程桌面端口，只是协议名写 `vnc`。所以客户端很可能是用远程桌面打开它（客户端加过壳，看不到它对 `vnc` 怎么处理），堡垒机在客户端这一侧大概不说 VNC 协议。按此前说好的退路，做成交给客户端，没有做 Studio 内置的 VNC 查看器。
- **0.4.0-alpha.27（2026-12-02）**，交付说明见 `docs/STUDIO-ALPHA27-DELIVERY.md`：不填租户的门户上，非 Windows 机器的行多了“VNC”按钮。Studio 按网页的顺序和字段要 VNC 会话，再把网页的 `isomp://` 地址（`… mstsc 会话号 vnc 目标地址`）交给 IsompSSO。客户端不在、不是 Windows 时什么都不发；锁屏期间拿到的会话不交出；门户的客户端列表里没列 VNC 时不往下走。填了租户的那家没有录制，没做。独立审查没有找到阻断问题，据此改了 5 处。Studio 测试 805 项全部通过；变异 21 处全部发现；12-03 与 alpha.28 一起提交推送，Windows CI 通过（第一次有 1 项与本版无关的失败，重跑通过）。
- 用户 2026-12-02：“添加堡垒机账号的时候让用户选择堡垒机类型”。
- **0.4.0-alpha.28（2026-12-02）**，交付说明见 `docs/STUDIO-ALPHA28-DELIVERY.md`：添加和编辑堡垒机账户时先选“堡垒机类型”：需要租户（登录页有“租户名称”一栏），或不需要租户（登录页没有）。新账户不选不能保存；租户一栏只在需要租户时显示并且必须填。类型由租户推出，账户文件和备份不变。账户详情和“堡垒机”标签页登录前都显示类型。包含 alpha.25 到 alpha.27 的全部内容。Studio 测试 809 项全部通过；变异 8 处全部发现；12-03 与 alpha.25 到 alpha.27 一起提交推送（`6a08259`）。Windows CI 第一次有 1 项失败：alpha.17 的测试撞上 Core 目录缓存早就有的刷新问题（同一目录还有读取没回来时，刷新用那次的结果），本机复现后改了测试，程序留到下一版；重跑全部通过。发行为 GitHub 预发行版 `studio-v0.4.0-alpha.28`（Windows 安装包、ZIP、Mac 的 DMG）。
- 用户 2026-12-03：“mac上面的windows远程桌面不好使 但是我安装了windowsapp啊”；随后说明网页版堡垒机在 Mac 上也打不开 Windows 远程桌面（没有厂商的 Mac 客户端可参考）。12-03 同时要求“提交推送发布”（alpha.25 到 alpha.28，发行 `studio-v0.4.0-alpha.28`）。
- 用户 2026-12-04：“先做试验版”（Mac 上按猜测让 Windows App 直接连堡垒机的远程桌面端口，会话号当用户名，在真堡垒机上试）。
- **0.4.0-alpha.29（2026-12-04）**，交付说明见 `docs/STUDIO-ALPHA29-DELIVERY.md`：Mac 上的“远程桌面”是试验：门户这一侧和 Windows 上一样要会话，然后用 `open -b com.microsoft.rdc.macos` 把 `rdp://full%20address=s%3A堡垒机%3A远程桌面端口&username=s%3A会话号` 交给 Windows App（没装时什么都不发）。第一次打开前说明这是猜测（拒绝则什么都不发），行上标“试验”。本机在回环地址上确认了地址写法（冒号不转义时 open 拒绝，转义后 Windows App 连到了指定地址和端口）；Windows App 是否读到用户名、堡垒机是否认会话号当用户名都没验证，要在真堡垒机上试。Mac 上的 VNC 不在试验里。Studio 测试 816 项全部通过；变异 20 处全部发现；12-05 与 alpha.30 一起提交推送（`7907b8e`），Windows CI 第一次即全部通过。
- 用户 2026-12-03/05：要求新增堡垒机厂商登录与拉起远程工具。文稿里的第一份录制文件全为 `0x00` 空字节，暂无法读取；第二份云堡垒机录制文件（`/3.0/` 接口，单点登录工具 `ssotool`）经两次录制（首次为网页 H5 模式，第二次在网页“Web运维配置”切换为 `MSTSC` 客户端模式后重录），只用本机 `har-summary.py` 脱敏摘要与仓库外提取的静态前端脚本对照落地。
- **0.4.0-alpha.30（2026-12-05）**，交付说明见 `docs/STUDIO-ALPHA30-DELIVERY.md`：多厂商堡垒机账户模型与门户接缝（`BastionAccount.Vendor` 默认 `""` 兼容旧账户，改 `Vendor` 清空 `Choices` 并保留同地址证书指纹与目标凭据，`BastionHubViewModel` 改 `Vendor` 先后台登出旧门户并纳入 `HasLeaving` 关窗等待再重建会话，`IBastionPortal`、资产能力标记、账号询问标记、本地客户端按厂商白名单分派与动态提示、票据 `Sid`/`Password` 转义与主机/端口白名单防 `@` 权限段注入）；新增第 3 种堡垒机类型“云堡垒机（单点登录工具 ssotool，无租户）”（`YabCrypto`、`YabPortal`：HTTPS 证书指纹固定、三步登录与会话密钥加密、`hostOpsList` 分页搜索、`[Empty]` 账号联动“目标主机凭据”、打开前检查 `Web运维配置` 的 `MSTSC`、自动登录与 `code=912` 二次凭据提交、生成 `ssodb://` 交给 Windows `ssotool`、半登录与 Cookie 必定登出清理）；`har-summary.py` 新增 `--scripts` 仓库外安全提取 `.js`、空字节/损坏 HAR 中文诊断、`ssodb://`/`isomp://` 整串脱敏与响应顶层信封 `code` 识别；新增 `yab_portal_fixture.py`。两阶段共 4 轮独立代码审查发现并修复主机 `@` 权限段注入、macOS 大小写不敏感与 APFS firmlink 路径校验、`WireJson` 避免 Base64 `+` 转义为 `\u002B`、`har-summary.py` 验证码与 `ssodb://` 脱敏、目标密码保留首尾空格、半登录仅 Cookie 清理、会话过期测试实化等。只对 `127.0.0.1` 测试门户验证过，未连真堡垒机也未在真 Windows 上调起 `ssotool`；第一份全零 HAR 待重录，云堡垒机当前账号仅录制了 RDP 暂未启用其他协议。Studio 测试共 842 项（alpha.29 的 816 项 + `BastionVendorSeamTests` 9 项 + `YabPortalTests` 17 项；堡垒机与截图筛选集 112 项全部通过，全量运行 839 项通过、3 项为旧版测试在受限沙盒环境下的 xattr/ACL/区域差异）；`test_har_summary.py` 6 项全部通过；12-05 与 alpha.29 一起提交推送（`7907b8e`），Windows CI（run 47512916563）第一次即全部通过（797 项通过、45 项跳过、0 项失败），发行为 GitHub 预发行版 `studio-v0.4.0-alpha.30`（Windows 安装包、ZIP、Mac 的 DMG）。
- 用户 2026-12-06：将「堡垒机类型」改为按厂商选择 `深信服（Sangfor）`｜`云安宝（云匣子）`，选深信服时在右侧显示 `租户` 复选框；删去类型下方关于勾选/不用填租户的三处冗余提示；在「堡垒机账户」窗口点「取消」时，若无已保存账户或从添加入口进入则直接关闭窗口。
- **0.4.0-alpha.31（2026-12-06）**，交付说明见 `docs/STUDIO-ALPHA31-DELIVERY.md`：`BastionKind` 按厂商收敛为 `深信服（Sangfor）` 与 `云安宝（云匣子）`（`accounts.json` 与备份零迁移兼容），抽入 `BastionKind.EffectiveTenant` 统一收口详情页、编辑回填、堡垒机标签页与门户登录的租户读取；`AccountsWindow` 在「堡垒机类型」右侧并排显示 `租户` 复选框（勾选后展开租户输入框并校验非空），精简删去三处关于勾选/不填租户的冗余提示；`BastionHubViewModel` 在同厂商切换有效租户时自动后台登出旧会话（纳入 `HasLeaving` 关窗等待）并重建未登录会话；`AccountsViewModel.StartAdd()` + `CancelEditCommand` + `AccountsWindow` 订阅 `CloseRequested` 实现空账户库或从 `+ 账户` 添加入口进入点「取消」直接关闭窗口，常规管理入口点「编辑 / + 添加 → 取消」仍返回详情页。两轮独立代码审查检出并修复同厂商切换有效租户未登出重建会话、异常脏 `tenantName` 跨界面与登录入参一致性及 5 项测试缺口，复审通过。Studio 测试共 846 项（筛选集 121 项全部通过，全量运行 843 项通过、3 项仍为受限沙盒环境下的旧测试差异）；Mac 四入口、ZIP/NSIS/DMG 与 `native-check.py` 12 项全部核验通过；提交推送（`ab16c6f`）后 Windows CI（run 47622231123）第一次即全部通过（801 项通过、45 项跳过、0 项失败），发行为 GitHub 预发行版 `studio-v0.4.0-alpha.31`（Windows 安装包、ZIP、Mac 的 DMG）。
- 用户 2026-12-06 在 Windows 上用 alpha.31 连接真实云安宝（云匣子）门户，信任证书后报 `堡垒机网页返回 HTTP 400`，要求修复并先打包供实机验证。
- **0.4.0-alpha.32（2026-12-06）**，交付说明见 `docs/STUDIO-ALPHA32-DELIVERY.md`：修复 `YabPortal` 连接真实云安宝门户 `HTTP 400` 与诊断可读性——按 `IdnHost` 附带同源 `Origin`/`Referer`、标准浏览器请求头及无空格 `Content-Type: application/json;charset=UTF-8`；附带 `YAB_LANGUAGE=1` 并与服务端会话 Cookie 登出判定隔离，新增 `CaptureAuthCookie` 兼容含 `; ;` 空段的 `Set-Cookie`、识别 `Max-Age<=0` / 过期 `Expires` 删除头且保证同名 `YAB_AUTH_TOKEN` 唯一；首次 `/3.0/authService/config` 返回 `HTTP 400` 时基于响应头 `Date` 单次补签 `timestamp` + `nonce` 重试且不提前污染 `hasTimestamp`；非 200 响应附带中文步骤名与经 `CleanHttpHint` 脱敏的原因摘要（覆盖多协议 URI、带括号/裸 IPv6、IPv4、短键值凭据、`HtmlDecode` 后剥标签、`NonBacktracking` 超时保护与 UTF-16 代理对边界）。经两轮独立代码审查闭环后本地打包，Studio 测试共 849 项（`YabPortalTests` 增至 20 项，堡垒机与对等筛选集 124 项全部通过），Mac 四入口、ZIP/NSIS/DMG 与 `native-check.py` 12 项全部核验通过；打包后未单独提交，并入 alpha.33。
- 用户 2026-12-06 晚（无人值守）：提供同一会话的两份新录制（登录页阶段与登录后的列表及打开 SSH/SFTP 阶段），要求按现有模式把新的登录方式融入进去。经 `har-summary.py` 脱敏对照确认，该门户为深信服无租户 `/fort/` 门户（`sxf`，`isomp://`），首次完整录到了无租户版成功登录全链路、无 `Path` 属性的双 `FORTSESSIONID` 作用域、零字节 `login/abc` 响应、`银河麒麟`（`gch`）与细分 Windows 资源类型目录，以及预设账号无托管密码（`sso/is_no_pass: true`）手工输密打开 SSH/SFTP 的使用模式。
- **0.4.0-alpha.33（2026-12-06）**，交付说明见 `docs/STUDIO-ALPHA33-DELIVERY.md`：无租户深信服 `/fort/` 门户实机兼容加固与预设账号需输密模式融入——`FortPortal` 新增 `HeaderEndpoints`（IPv6 方括号 + IDN Punycode 纯 ASCII `Origin`/`Referer`）与解耦 `signedIn` 的 `refererPath` 页面阶段状态机、`AbcAsync` 零字节无类型响应容错、`PostAsync`/`VipAsync` UTF-8 BOM 与空白剥离、`IsPasswordAuthentication` 可选 USB Key 回退支持、`IsWindowsResource` 覆盖门户全部 10 种细分 Windows 类型 ID 与 `fortResourceTypeCode == "Windows"`（`银河麒麟` 等 `gch` 归为终端/VNC）；`BastionAssetsViewModel` 对无 `$user` 的纯预设账号资产支持选用用户名匹配的「目标主机凭据」（`PresetMatches`，严守仅按显式选过的机器记忆、不污染 `"*"`、改名失配回退弹窗）；`AccountsViewModel.NormalizePortalUrl` 对裸地址自动补全 `https://` 并联合 `AccountStore.Validate` 双层拦截单斜杠等畸形协议。经两轮独立代码审查闭环（Approved），Studio 测试增至 892 项（较 alpha.32 新增 43 项，堡垒机与截图筛选集 270 项全部通过，全量运行 889 项通过、3 项仍为受限沙盒旧测试差异），Mac 四入口、ZIP/NSIS/DMG 与 `native-check.py` 12 项全部核验通过；当前已本地打包校验（尚未提交推送与发行 GitHub Release，待用户授权）。
- 用户 2026-12-07/08 报告（Windows 实机，含 RDP 远程桌面会话，以及连接麒麟 `Kylin Linux Advanced Server V10 (Halberd)` 监控栏截图与大文件传输反馈）：1）Forterm Studio 已在后台运行时，再次双击 `Forterm.exe` 或由控制器通过 `xshell.exe`/`xftp.exe` 唤醒没有窗口弹出来；2）希望监控侧边栏顶部的系统信息更丰富并显示出 CPU 架构；3）SFTP 上传文件慢、校验步骤很耗时且在堡垒机上有时直接卡死。
- **0.4.0-alpha.34（2026-12-07/08）**，交付说明见 `docs/STUDIO-ALPHA34-DELIVERY.md`：1）修复单实例二次启动与控制器唤醒窗口不弹出——`Forterm.Launcher` 启动子进程后与 `InstanceBroker.StartAsync(..., allowForeground: true)`（默认 `false` 保持 `Forterm.Desktop` 零变化）向命名管道发送唤醒帧前分别通过 `AllowSetForegroundWindow` / `GetNamedPipeServerProcessId` 逐级转交 Windows 前台激活权限；`App.RouteLaunch` 与 `MainWindow.Wake()` 还原最小化窗口（`ShowWindow(SW_RESTORE)` + `stateBeforeMinimize` 保留最小化前的 `Maximized` 或 `Normal` 状态）、通过 `EnsureOnScreen` 将因 RDP 分辨率缩小或副屏拔除而完全落出所有屏幕 `WorkingArea` 的普通窗口裁剪居中拉回主屏（屏幕内与多显示器正常位置绝不改动）、联动还原并抬升可见 `OwnedWindows`、执行非永久 `HWND_TOPMOST → HWND_NOTOPMOST` 置前抬升且绝不抢夺进程内键盘焦点或破坏 `AppLock` 锁屏遮罩，同时修复初始 `main` 关闭后的存活窗口路由与异常通知；Windows 下直接交互式启动 `Forterm.exe` 遇旧实例未响应（退出码 4）时经 `TakeHiddenStart` + 60 秒上限 `MessageBoxW` 提示用户（通过原始 `args` 预扫描保证 `--diagnose`/`--entry=diagnose` 即使携带超长或超多参数也立即以退出码 2 输出诊断 JSON 不进管道，且 `xshell`/`xftp` 在任何参数形态下均只由 Launcher 提示、绝不重复弹窗）；`native-check.py` 注入 `FORTERM_NO_ERROR_BOX=1` 并新增无参数二次启动与 Windows 最小化/最大化最小化唤醒真窗口检查。2）丰富监控侧边栏顶部系统信息并突出显示 CPU 架构——`MonitorProbe` 在单次只读探针内扩展 `SYS`（`uname -m/-r/-n`、容器标记、`lscpu`）与 `CPUINFO`（`/proc/cpuinfo`，兼容 x86_64、麒麟 ARM64 鲲鹏/飞腾 `BIOS Model name` 与 `MIDR` 兜底、龙芯 `loongarch64`、申威 `sw_64`、RISC-V 及无 `lscpu` 容器）以及发行版单行文件兜底，向后兼容挂载 `MonitorSample.System`；`MonitorViewModel` 与 `MonitorView.axaml` 升级为 `280px` 窄栏友好的三行系统摘要（第 1 行完整系统名 + 右侧 `Auto` 列醒目 CPU 架构徽标绝不截断，第 2 行去噪处理器型号 · 物理核/线程拓扑 · 虚拟化，第 3 行去重后缀内核 · 运行时长 · 主机名与更新时间，悬停显示完整多行 `SystemTooltip`）。3）彻底解决 SFTP 上传慢、校验耗时及堡垒机偶发卡死——`SftpFileStream.Forterm.cs` 增量暴露有界 `CloseAsync(CancellationToken)`（消灭 `DisposeAsync()` 硬编码 `CancellationToken.None` 永久卡死）、`GetOptimalWriteLength` / `WriteChunkAtAsync`（后台线程配 `WaitAsync(ct)` 避免 `RemoteWindowSize == 0` 同步卡死）及 `PrimeKnownReadLength`（杜绝 `NO_FSTAT` 堡垒机向 EOF 后狂发 100 个越界 `SSH_FXP_READ`）；`SafeTransfers` 新增 `TransferPolicy.StudioDefault`（`WritePipelineDepth = 32` 滑窗并发写入、单遍流式 `SHA256`、服务端 ACK 空闲看门狗、`MetadataOnlyVerification = true` 毫秒级 `O(1)` 句柄/路径元数据校验与 `CaptureLocalMetadata` / `CaptureRemoteMetadataAsync`，彻底消除入队前与 `"校验内容"` 阶段的全量回读下载，同时保持 `TransferPolicy.Default` 与 `Forterm.Desktop` 100% 零变化）；`FileActions` 与 `RootFileActions` 全面切换至 `StudioDefault` 与 `UploadWithHashAsync`。包含 alpha.32 与 alpha.33 全部未提交内容；三项功能均经独立代码审查闭环（Approved），`Forterm.Studio`、`Forterm.Launcher`、`Forterm.Desktop` 均 0 警告构建，Studio 测试增至 928 项（新增 `WakeUpTests` 17 项、`MonitorTests` 3 项、`FastUploadTests` 16 项），本地 Windows ZIP/NSIS、macOS DMG、`native-check.py` 13 项真窗口核验与本机 `/Applications/Forterm Studio.app` 均已重新打包并核验通过；12-08 提交推送（`9a0133b`）后 Windows CI（run `48048037216`）第一次即全部通过（883 项通过、45 项跳过、0 项失败），发行为 GitHub 预发行版 `studio-v0.4.0-alpha.34`。
- 用户 2026-12-15/16 反馈：在 alpha.34 上上传大文件依然偏慢，且文件树点击存在交互 bug；确认保持双击展开目录，一并修复所有文件树点击隐患并深度优化单大文件上传吞吐，随后要求打包构建 35 版本。
- **0.4.0-alpha.35（2026-12-15/16）**，交付说明见 `docs/STUDIO-ALPHA35-DELIVERY.md`：1）SFTP 单大文件上传深度提速——`ConnectorBase` 将异步与同步连接的 `SendBufferSize` 只升不降提至 `4 MiB`（回退 `1 MiB`，解除原 `SocketConnectAsync` 硬编码 `134 KiB` 瓶颈，Windows 上保留系统 `ReceiveBufferSize` 自动调优），`JumpProxy` 开启回环 `NoDelay` 与 `1 MiB` 缓冲；`Channel` 以 `_sendDataGate` 串行整包并新增异步非阻塞窗口等待 `SendDataAsync` 与跨包半帧保护，`SftpSession.QueueWriteAsync` / `SftpFileStream.QueueWriteChunkAtAsync` 配合 `SafeTransfers.CopyPipelinedAsync` 升级为单发送者严格按偏移顺序发送流水线（`WritePipelineDepth = 128`、最大 `4 MiB` 飞行窗口、单块池化读缓冲零二次拷贝、乱序写降为 `0`，保持 `TransferPolicy.Default` 与 `Forterm.Desktop` 零变化），`SftpLease` 新增活跃传输跳过冗余 `LSTAT` 保活与对端假死同步置位的 `DisposeInBackground()`；192 MiB 回环延迟实测 `100 ms RTT / 16 MiB 窗口` 由 `~9.1 MiB/s` 提至 `~30.6 MiB/s`、`30 ms RTT / 2 MiB 窗口` 由 `~29.6 MiB/s` 提至 `~55.5 MiB/s`。2）文件树点击交互修复——`IsOnChevron` 修复展开箭头快速双击三次翻转，行 `Grid` 与 `PART_HeaderPresenter` 补齐透明背景与横向拉伸使整行命中一致，全局 `ToolTip` 设 `IsHitTestVisible="False"` 且文件行提示改为右侧居中弹出（彻底消除悬停提示遮挡下一行并吃掉点击），支持左键点击下方空白区（排除滚动条与修饰键）回到 `/`，修复占位行浅色样式、右键归属及切换会话/重展开抢回选中。经两轮独立代码审查闭环（Approved），Studio 测试增至 963 项（`FastUploadTests` 29 项 + 新增 `FileTreeClickTests` 25 项全部通过），`Forterm.Tests` 250 项全部通过；本地三端包与 `native-check.py` 13 项真窗口核验通过，未单独提交，并入 `alpha.36`。
- 用户 2026-12-16：提供华为堡垒机门户（`/index.php/…`）的浏览器录制文件（HAR），要求按现有多厂商模式接入华为堡垒机登录、资产列表搜索与协议拉起（只经本机 `har-summary.py` 脱敏摘要与仓库外临时提取静态前端脚本核对，核对后立即删除临时脚本目录），随后要求打包。
- **0.4.0-alpha.36（2026-12-16）**，交付说明见 `docs/STUDIO-ALPHA36-DELIVERY.md`：新增第 3 家堡垒机厂商「华为堡垒机」（`BastionVendor.Huawei = "huawei"`，`BastionKind.Huawei`，无租户，`accounts.json` 零迁移兼容）——`HuaweiCrypto` 对照门户脚本实现 `$1.` + 16 位随机密钥 + RC4 Base64 登录密码编码（拒绝超出 `U+00FF` 字符并在 `finally` 清零字节缓冲）与 `ajaxParamEncode` 双重 URL 表单编码（`ctoken` 排末尾且单次编码）；`HuaweiPortal` 实现 HTTPS SHA-256 证书指纹固定（询问验证码前先核对证书）、`cas_conf` 探测、同源有界读取图形验证码与 `/index.php/login/get_captcha` 刷新、`auth3` 提交（`type=="1"` 验证码错误自动换图提示并最多重试 3 次、`ga-2` 动态口令首登绑定提示、半登录或跳转失败必定调用 `/index.php/login/logout` 注销）、`get_authed_assets` 分页与模糊搜索、按主机同名同属性账号聚合多协议记录（`SSH`/`SFTP`/`RDP`/`VNC`、`0:SYSDEF` 任意协议、共享账号与异端口分列、无账号主机生成 `自填账号`、`[SELF]` 经 `get_ad_domain` 拼装本人域账号、未支持协议标“暂不支持这种协议”），以及打开前经 `get_description_stat` 探测“运维备注”并分流自动代填免备注与 `manualLogin` 手工凭据/备注分支申请 `om/sso`，校验 `sso://` 白名单与未锁屏后交给 Windows 本地「华为单点登录客户端」（`HKCR\sso\shell\open\command`，`OpensSessions: true`；其启动的 `xshell`/`xftp` 由 Forterm 接管时在 Studio 内打开会话）；新增合规图形验证码对话框 `CaptchaDialog` 与 `CaptchaPicture`（严禁任何 OCR/绕过，仅经 `SKCodec` 校验尺寸后显示图片供用户手动输入并支持“换一张”）；`har-summary.py` 扩展入口 `.php` 保留、`/js/` 无后缀及 `.jgz`/`.mjs`/`.js.php` 脱敏提取（拦截带 `PATH_INFO` 尾随段的服务端脚本）、隐藏项 `ctoken` 编号与 `sso://` 脱敏（`test_har_summary.py` 12/12 通过），新增 `huawei_portal_fixture.py`。包含 `alpha.35` 全部未提交内容；经两轮独立代码审查闭环（Approved），三工程 0 警告构建，Studio 测试增至 1,015 项（新增华为专项 49 项全部通过，堡垒机全集与 `alpha.35` 联合筛选集 366/366 通过，`Forterm.Tests` 传输回归 21/21 通过）；12-16 提交推送（`4fbc8c2`）后 Windows CI（run `49772596662`）第一次运行即全部通过（969 项通过、46 项跳过、0 项失败），已发行为 GitHub 预发行版 `studio-v0.4.0-alpha.36`。
- 用户 2026-12-22 反馈：1）在文件栏重命名 `10.6 MB` 文件依然很慢、卡在“传输中”；2）终端移动光标时光标还在闪动，要求设置成移动光标不闪动，修复并打包。
- **0.4.0-alpha.37（2026-12-22）**，交付说明见 `docs/STUDIO-ALPHA37-DELIVERY.md`：1）重命名和新建空文件改为元数据级 0 字节内容读取——`Forterm.Core` 增量新增 `RenameNodeByMetadataAsync` 与 `CreateEmptyFileAsync`（保留旧接口使 `Forterm.Desktop` 零变化），SFTP 逐级无跟随核对父目录后仅用 `LSTAT` 核对源类型/大小与目标未占用（含悬空链接）并发送不覆盖目标的标准 `SSH_FXP_RENAME`（`posix: false`，支持重命名普通文件、目录及符号链接本身），FTP 单次列表核对后发送 `RNFR`/`RNTO`（拒绝链接）；排队期间源变化或新名称已被占用即拒绝，回执未确认时关停文件通道并报 `CommitUncertainException`（实测重命名 5 MiB 文件由读取 10 MiB 降为 0 字节）。2）终端闪烁光标移动时保持常亮（`steady-cursor-v20`）——`Iciclecreek.Terminal` 新增默认关闭的 `SteadyCursorOnMove`（仅 `StudioTerminalControl` 开启，同步更新 `FORTERM.patch` / `FORTERM-UPSTREAM.json` / `FORTERM-PATCH-NOTES.md`），按键输入或 `CaretPosition` 移动立即点亮光标，停住满 1~2 个闪烁周期后恢复闪烁，读取线程零额外负担且不影响 SGR 5 闪烁文本；内置编辑器经测试确认为原本即移动常亮。新增 `CursorTests`（7 项）、`FileWorkspaceRenameTests`（7 项）、`VendorPatchTests`（3 项）及 `DirectoryOperationsTests`（2 项），Studio 测试增至 1,029 项，`Forterm.Tests` 增至 255 项；独立代码审查一次通过（Approved），本地 Windows ZIP/NSIS、macOS DMG、四入口、`native-check.py` 13/13 原生真窗口核验与本机 `/Applications/Forterm Studio.app` 均已打包同步核验通过，并按保留规则清理 `alpha.36` 本地构建包；12-22 提交推送（`07919dd`，跨平台测试修正 `463d363`）后 Windows CI（run `51024919618`）全部通过（执行的 983 项 983/983 通过、46 项跳过、0 项失败），已发行为 GitHub 预发行版 `studio-v0.4.0-alpha.37`。
- **0.4.0-alpha.38（2026-12-23）**，交付说明见 `docs/STUDIO-ALPHA38-DELIVERY.md`：程序图标由极简提示符草图换成新版品牌图标 **B24-2 R1**（暗曜深青大圆角超椭圆底板、7° 前倾并以 45° 斜切收尾的纯白 `F`、由中横梁折下的双面翡翠绿丝带 `>`、亮天青色横光标 `_`）。`avalonia/tooling/make-icon.py` 重写为只用 Python 3 标准库的确定性生成脚本（512 主画布、每像素 4 条扫描线的多边形覆盖率、可分离高斯模糊阴影、预乘 alpha 合成、按面积平均缩小到 9 档尺寸，可选输出路径 `make-icon.py [FILE]`），重新生成 `Assets/forterm.ico`（80,448 字节）；主窗口、系统配置窗口、`xshell`/`xftp`、Windows 安装与卸载程序、macOS `Forterm.icns` 都取自这一个文件，不需要另改代码。新增 `IconTests`（5 项：文件结构与尺寸、图形与配色、各尺寸可读且无黑边、窗口图标、脚本可重复生成），Studio 测试增至 1,034 项；独立代码审查 `Approved`（0 High、0 Medium），审查建议的 `IconTests` UTF-8 输出编码加固已落位；本地 Windows ZIP/NSIS、macOS DMG（含 `Forterm.icns` 10 尺寸还原核验）、四入口与 `native-check.py` 13/13 原生真窗口核验全部通过，并已按保留规则清理 `alpha.37` 本地旧构建包；12-23 提交推送（`fd9b823`，测试隔离修正 `95fd16d`）后 Windows CI（run `51243601938`）全部通过（执行的 988 项 988/988 通过、46 项跳过、0 项失败），已发行为 GitHub 预发行版 `studio-v0.4.0-alpha.38`。
- **0.1.0（2026-12-28，首个正式版）**，交付说明见 `docs/STUDIO-0.1.0-DELIVERY.md`：用户决定把版本号设为 `0.1.0`，作为 Forterm Studio 的首个正式版发布。功能与 `0.4.0-alpha.38` 相同（含新版品牌图标 B24-2 R1），没有改功能代码；数据目录 `Forterm/Studio`、系统凭据名称和 Windows 注册表卸载键都不变，测试版可以直接覆盖升级。版本号从此改用不带预发布后缀的 `X.Y.Z`，数字上小于 `0.4.0-alpha.N`，先后以发布时间为准。`package-studio-windows.py` 和 `package-studio-mac.py` 的四段数值版本号兼容正式版（`X.Y.Z` → `X.Y.Z.0`，`0.4.0-alpha.1` 仍为 `0.4.0.1`）；本地 Windows ZIP/NSIS、macOS DMG、四入口、`native-check.py` 13/13 原生真窗口核验与本机 `/Applications/Forterm Studio.app` 均已打包同步核验通过，并已按保留规则清理 `alpha.38` 本地旧构建包。
- 用户 2026-11-28 用 alpha.16 后报告：只有文件的会话里传输管理应向左下弹出；上传文件夹默认压缩上传，并做成选择（压不压缩、传上去后怎么处理）；上传仍失败 “No such file”。
- **0.4.0-alpha.17（2026-11-28）**，交付说明见 `docs/STUDIO-ALPHA17-DELIVERY.md`（12-01 一起提交推送，Windows CI 通过）：服务器拒绝按打开的文件读属性时，临时文件先关闭再按路径核对（这台堡垒机对开着写的文件按路径查回答 “No such file”），普通服务器照旧按打开的文件核对，失败时说明是哪一步；传输管理按位置向右下或左下弹出；上传文件夹先选压缩上传（默认，只传压缩包 / 终端里解压 / 服务器上解压）或逐个上传，解压先 `mkdir` 不合并不覆盖，压缩包不带本机所有者。打包前独立审查发现并修复：第一版对所有服务器都改按路径核对、终端解压可能输入到看不见的终端且默认焦点在“输入”、解压前检查与解压之间的竞争、权限和链接等。Studio 测试 558 项，旧测试 249 项；Windows CI 未运行。
- **0.4.0-alpha.16（2026-11-28）**，交付说明见 `docs/STUDIO-ALPHA16-DELIVERY.md`：服务器结束文件通道却不关闭时立即失败并显示它的原话（原来等 30 秒超时）；这台堡垒机的 SFTP 不支持按打开的文件读取属性（FSTAT），上传、新建文件、编辑器读写和覆盖改为按路径核对；传输管理从按钮向右下弹出。两个新行为由开关控制，只有 Studio 打开，`Forterm.Desktop` 不变。打包前独立审查发现并修复：新建文件和编辑器保存没走新的核对、先到的退出码让原话丢失、库的改动对 Desktop 也生效等。Studio 测试 547 项，旧测试 249 项；Windows CI 第一次就全部通过。
- 仍未做：X11 转发（SSH.NET 不支持）、远程转发（与协议保活的全局请求假定冲突）、Studio 自己显示远程桌面和 VNC（Windows 上都交给堡垒机的客户端）；Mac 上的远程桌面只是试验（交给 Windows App，会话号当用户名，没有在真堡垒机上试过），Mac 上的 VNC 没有做。仍待现场：Windows 实机、真实凭据库、真实控制器与堡垒机；“堡垒机”标签、目标主机凭据、堡垒机上的上传和文件通道说明在真实门户上的使用。
