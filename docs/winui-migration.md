# WinUI 3 / C# 迁移

当前默认工程为 .NET 10：

- `ui/NorthStar.Core`：游戏安装、SHA 校验下载、Java、启动、认证、实例、内容、皮肤和联机客户端。
- `ui/NorthStar.WinUI`：Windows 原生界面，直接引用 C# 核心，不执行 Rust CLI 或加载 Rust DLL。
- `ui/NorthStar.Cli`：C# 命令行工具 `nscl-cli`。
- `ui/NorthStar.Relay`：ASP.NET Core 中继，兼容现有 frpc 房间 HTTP 协议。
- `ui/NorthStar.Core.Tests`：无第三方测试框架依赖的离线回归与真实 Java 进程测试。
- `legacy/rust`：迁移前源码参考，不参与默认构建。

## 构建、运行和验证

使用 Windows x64、.NET SDK 10.0.404，以及 Windows App SDK 的开发依赖。Visual Studio 可打开根目录 `NorthStar.slnx`。

```powershell
dotnet build NorthStar.slnx -p:Platform=x64
./scripts/Run-WinUI.ps1
./scripts/Test-Core.ps1
./scripts/Test-Relay.ps1
./scripts/Run-WinUI.ps1 -VerifyUI
dotnet run --project ui/NorthStar.Cli -- --help
./scripts/Package-WinUI.ps1
```

Java 启动回归需要本机 Java 17 JDK。核心测试不使用真实账号或公网安装源。
UI 回归使用独立的 `target/winui-test-data/<随机ID>`，截图和报告在 `target/winui-verification`。
打包脚本输出完整的 .NET、Windows App Runtime 和应用文件，不能仅复制一个 EXE。

## 当前接入

- 真实 Minecraft 版本清单、官方/镜像回退、并发下载、哈希和大小校验、损坏文件修复。
- 原版、Fabric、Quilt 安装。Forge/NeoForge 使用下载并校验的官方安装器执行客户端安装，再校验版本文件。
- Java 检测、按版本选择、缺失时从 Adoptium 下载带 SHA-256 的 Windows x64 JRE。
- 现代/传统启动参数、版本继承、Windows 原生库、游戏日志、进程结束与脱敏诊断 ZIP。
- Microsoft 浏览器 PKCE 登录、本机回调校验，保留核心设备码登录接口；Xbox/Minecraft 授权链和续期；Yggdrasil 登录与续期、authlib-injector；离线 UUID。
- Windows 凭据管理器保存续期/外置认证凭据。账号 JSON 不保存令牌或密码。
- 实例持久化、已有游戏目录扫描、固定、搜索、隔离目录、Java/内存覆盖。
- 设置页可配置新实例默认独立或共享目录，安装对话框可单次覆盖；选择会写入安装任务，重试不随默认值改变。已有实例不自动迁移目录，整合包仍强制隔离。
- 全局 JVM/游戏参数、窗口尺寸及全屏设置在实例未覆盖时生效；实例详情可切换为独立设置或恢复全局继承。克隆实例保留启动覆盖，参数继续拒绝覆盖账号和游戏目录。
- 多游戏目录列表、添加与切换、移除列表项，以及按目录保存实例选择；识别用户所选父目录下的 `.minecraft`。设置页和已有游戏迁入入口共用切换逻辑，不移动或删除游戏文件。游戏或任务运行时不能通过 WinUI 更换目录；安装任务绑定创建时的目录，跨目录重试会提示切换回原目录。
- 内容备份、恢复前自动快照、克隆、移入回收目录及恢复回收实例；不将账号或缓存纳入备份。恢复回收实例会保留原有存档与启动设置，目标目录冲突时停止，拒绝越界路径和链接。整合包升级提供变更预览、本地修改冲突确认和升级前备份，恢复时同时回退游戏版本。
- 实例详情的存档页支持勾选世界并通过「备份所选世界」生成独立恢复点。单世界恢复只替换对应 `saves/<世界目录>`，保留其他世界、模组、设置和当前游戏版本；恢复前仍创建完整快照。克隆对话框可分别选择是否包含存档、截图、服务器列表，保留模组、配置和启动设置，副本不携带源备份的内部元数据。
- 启动前自动备份仅保存非空存档，按 1–1000 份和 64–1048576 MiB 的 ZIP 总大小限制清理旧自动备份。最新一份、固定备份、手动备份和恢复前快照受保护，故保护项或单份超大时允许超限。实例的「恢复备份」可立即固定/取消固定；自动存档恢复仅替换 saves，不回退模组、配置和游戏版本。支持自定义备份目录，按游戏根目录与实例隔离；更改备份目录不搬移旧文件，旧备份可切回原目录查看。
- Modrinth 搜索、兼容内容与必要依赖安装、`.mrpack` 导入导出；本地模组识别、启停、锁定与更新。
- 皮肤解码、传统纹理规范化、软件 3D 渲染与拖动旋转；Microsoft 皮肤上传及披风选择。离线账号支持本地预览皮肤保存、手臂模型选择及移除；保存前校验 PNG 格式、大小、尺寸、CRC、压缩数据并在 WinUI 解码，图片和模型通过原子元数据更新同时发布。
- LittleSkin 按离线玩家名读取皮肤和披风，外置认证与 Microsoft 读取各自的活动纹理。披风使用可旋转的 3D 预览，支持 64×32 到 1024×512 的同比例纹理。本地皮肤覆盖保留披风；断网时使用已缓存外观。设置页可关闭 LittleSkin 网络查询，仍保留本地预览和缓存；不向纹理源发送账号令牌或 Cookie。
- frpc 校验下载、节点测速、申请房间、心跳、关闭和加入时的本地 TCP 转发；局域网广播发现及游戏/加载器/模组环境比较。
- 安装任务持久化、暂停与继续、取消、HTTP Range 续传、失败重试。重启后未完成任务显示为中断，由用户重试。
- 语义版本更新检查、校验完整 WinUI 分发 ZIP 后下载；当前采用退出后解压新目录的更新方式。
- 首页横幅支持内置插画、本地图片和纯色；图片缺失或解码失败时显示配置的回退色。本地图片只保存绝对路径，不复制文件。可自定义按钮、品牌与导航选中项的强调色，Windows 高对比度资源保持系统控制。设置页支持隐藏联机入口，同时阻止快捷键或内部导航打开联机页；隐藏不结束已有连接。

## 数据兼容

新数据默认位于 `%LOCALAPPDATA%/NorthStar/Launcher`，游戏默认在其 `games/` 子目录。
可以在设置中指定已有 `.minecraft`，读取原 `instances/*/nscl-instance.json` 与 `versions/*/*.json`。
旧实例的内存单位仍为 MiB，未知元数据字段保留。

`game_directories` 和当前 `game_directory` 会合并进 WinUI 的目录列表，按 Windows 路径规则去重。未选中的旧目录仅登记，不自动创建。每个目录独立记住所选实例，同 ID 实例的模组版本锁定记录按目录隔离；旧版 C# 的平面锁定记录只绑定原有目录，源记录保留。

设置页的「导入旧版配置」读取 `nscl-settings.json` 和 `nscl-accounts.json`，先备份新配置，再迁入目录及身份资料。
不移动游戏文件；Microsoft 和外置认证身份需要重新登录，旧凭据不自动复制到新凭据命名空间。

同时导入旧 `cache/local-skins/<离线UUID>.json` 的 Base64 皮肤与 Classic/Slim 模型，以及 `cache/littleskin/<玩家名小写>.png`、`.model`、`.cape.png` 缓存。可选择直接数据目录或其上层（含 `NSCL` 子目录）。先校验全部待导入纹理，失败时不更改配置；仅补入缺失的预览和缓存，不覆盖新版本地预览，不删除源文件，不请求网络或凭据库。

Rust 的 `default_isolation`、`launch`、`backup_directory`、`backup_policy`（enabled、keep_count、max_mib）会在验证后导入。旧 C# 无策略元数据的 ZIP 保持为手动备份，不参与自动清理。

Rust 的 `appearance.banner`（style、image、RGB color/accent、use_accent）、主题、reduced_motion 和 hide_multiplayer 同样支持导入。颜色转换为 `#RRGGBB` 后校验，非法颜色或非绝对图片路径在修改配置前拒绝。旧 HighContrast 主题映射为跟随系统，高对比度是否启用由 Windows 管理；旧 egui 的缩放系数不覆盖 WinUI 的系统 DPI 缩放。

实例页的「导入 Rust 旧快照」接受包含 `snapshot.json` 和 `data` 的 `snapshot-*` 目录，显式转换为当前实例的 ZIP 恢复点。必须匹配源游戏目录、实例 ID 和隔离类型；验证清单大小、条目数、范围、路径、大小与逐文件 SHA-256，保留范围、自动/恢复前快照标记及固定状态。支持完整实例、全部存档和单世界范围；重复导入不会覆盖现有恢复点，取消或校验失败不发布 ZIP，原快照不修改。含 `extra_roots` 自定义范围或现有 ZIP 内容白名单之外路径（如旧 `.nscl/disabled`）的快照暂拒绝转换，需保留并使用原版恢复。

## 验证边界与剩余兼容工作

当前是迁移测试版，不能将编译成功视为所有旧功能逐项等价：

- Microsoft 和第三方认证使用真实用户登录、授权、皮肤上传与披风变更，尚未执行真人账号端到端验证。
- 旧快照的自定义额外根目录和 `.nscl/disabled` 兼容仍需迁入。旧快照基础格式转换、单世界备份/恢复、克隆内容选项、首页横幅、强调色和隐藏联机入口已接入。
- Forge/NeoForge 官方安装器的所有历史分支、处理器行为、加载器版本组合还需逐版本测试。
- 已迁入旧 HTTP 字节中继、成员与房主凭证文件管理，以及 frpc 连接票据兼容接口；真实 TCP 转发覆盖二进制顺序、EOF、重复连接和凭证撤销。
- CurseForge 来源继续处于未启用状态；完整无障碍组合矩阵仍需持续回归。
- 下载采用完整文件校验和 HTTP Range 续传，不使用旧 Rust 的多连接分块实现。
- 旧版单 EXE 自替换不适用于 WinUI 的多文件分发，未沿用该机制。
- 中继已完成本地 HTTP 集成验证；Docker 镜像构建和公网 frpc 实际隧道需要部署环境继续验证。

因此 Rust 源码暂保留在 `legacy/rust`，便于后续核对这些兼容分支；新应用运行不依赖该目录。
## 本次验证记录

2026-12-08：C# 核心通过 66 项回归，WinUI 应用内通过 75 项检查。本轮覆盖外观持久化、失效本地图片仍可保存、非法颜色/图片路径/样式拒绝，以及 Rust 外观与导航设置导入。WinUI 验证设置实际保存、纯色横幅、图片加载与异步失败回退、自定义强调色、高对比度资源保留、联机隐藏/恢复与当前页回退、恢复内置插画和默认强调色。截图在 `target/winui-verification/personalized-home.png`。

上一轮已验证单世界恢复隔离、空世界恢复、恢复前快照、非法路径与取消、伪造世界范围拒绝、克隆内容选择和源文件保留、旧快照转换及固定/恢复状态、哈希错误、来源不匹配、重复路径和额外范围拒绝。WinUI 验证世界勾选、克隆选项、旧快照入口与取消行为，以及世界恢复点标签。

上一轮已验证全局参数继承与实例覆盖、真实 Java 进程接收全局 JVM/分辨率/全屏参数、非法隔离和整合包共享保护、仅存档自动备份与恢复、份数和容量清理、固定/最新/手动/恢复快照保护、自定义备份目录隔离、外来备份拒绝、递归备份路径拒绝，以及 Rust 设置导入。WinUI 验证实例继承开关、默认隔离与任务序列化、全局设置实际保存与非法参数拒绝、备份类型和固定状态；截图在 `target/winui-verification/backup-policy-dialog.png`。

此前已验证目录规范化、嵌套 `.minecraft` 启动识别、切换与重启后实例选择、移除列表项保留文件、非法元数据保护、任务目录绑定、Rust 目录列表导入和模组锁定记录隔离。WinUI 验证运行任务阻止切换、目录列表与实例刷新、跨目录重试提示、原任务保留和切换后恢复选择；截图在 `target/winui-verification/settings-game-directories.png`。

上一轮已验证 LittleSkin 皮肤与披风获取、来源和身份校验、无凭据请求、禁止重定向、缓存复用与损坏修复、断网与取消、关闭查询、PNG 完整性校验、披风渲染，以及旧缓存导入、不覆盖与损坏记录保护。WinUI 验证缩放披风 PNG 解码、皮肤与披风组合预览和查询开关；截图在 `target/winui-verification/account-cape-preview.png`。

此前已验证回收实例恢复、Rust 的 `archived-instances` 兼容恢复、共享实例内容保留、同名目录冲突、非法恢复路径、皮肤保存失败保留原内容和取消。

此前已执行真实 Java 进程参数与日志脱敏回归、中继 28 个独占隧道名额集成测试；从 Mojang 官方源完整安装并校验 Minecraft 1.21.4（4,127 个文件），完成 Fabric 和 Forge 1.21.4 的真实安装，Forge 后续校验 4,162 项文件。这些公网安装验证并非本次重新执行。

## HTTP 中继兼容入口

联机页选择「连接自建 HTTP 中继」，填写自建 HTTPS 服务地址、管理员发放的账号凭证，以及创建端口或旧房间码。凭证仅保留在连接期间，不写入设置或日志。

管理工具使用 `dotnet run --project ui/NorthStar.Relay -- init <凭证JSON>` 创建文件，`add-offline <凭证JSON> <玩家名>` 或 `add-microsoft <凭证JSON> <UUID> <玩家名>` 登记身份；`remove` 撤销成员，`issue-host` / `remove-host` 管理旧房主凭证文件。服务每次请求重读凭证，撤销不需要重启。

旧命令 `serve <凭证JSON> [127.0.0.1:17630] [节点JSON]` 与 `serve-frpc <节点JSON> [127.0.0.1:17630]` 均受支持，也可使用 `--access`、`--catalog` 和 `--urls`。HTTP 监听应位于本机回环接口，由 HTTPS 反向代理公开。
