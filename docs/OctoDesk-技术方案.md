# OctoDesk 技术方案

版本：2.1 · 面向 Codex 实施 · 目标平台 macOS / Windows

## 1. 产品定义与边界

OctoDesk 是本地渲染的 Linux 虚拟管理桌面。鼠标操作转换为远程 SSH 命令，执行结果转换为结构化 UI 数据。服务器只需已有 SSH 服务及相应系统命令，不安装 Agent、Web 面板、桌面环境或额外守护进程，不额外开放端口。不提供任意远程 GUI 应用运行能力。文件传输优先使用已有 SFTP 子系统；若未启用，则明确禁用相关功能或提供经过验证的 SSH 流式传输适配，不要求用户安装软件。所有凭据、配置和日志保存在本地，不依赖云服务。

## 2. 技术选型

| 层 | 选型 | 理由 |
|---|---|---|
| 语言与运行时 | C# + .NET 10 LTS | 单语言实现，异步 IO 与跨平台发布 |
| 桌面 UI | Avalonia + AXAML | 不使用 HTML、JavaScript、WebView；Skia 渲染 |
| 状态管理 | CommunityToolkit.Mvvm + Microsoft.Extensions.DependencyInjection | MVVM、应用级服务与窗口级视图模型 |
| SSH/SFTP | SSH.NET | 认证、exec、ShellStream、SFTP；验证所锁版本的异步接口与取消能力 |
| 终端 | 原生 Avalonia 终端控件或自研 VT/ANSI 核心 | 不嵌入 xterm.js；M0 必须验证 |
| 编辑器 | AvaloniaEdit | 文本编辑与语法高亮 |
| 图表 | LiveCharts2 的 Avalonia 集成 | 实时监控，限制刷新频率 |
| 存储 | Microsoft.Data.Sqlite + 系统凭据库 | 配置与凭据分离 |
| 动画 | Avalonia Transitions、Keyframes、Composition | 统一动效规范，优先渲染变换 |
| 构建 | dotnet CLI + GitHub Actions | 分平台测试、构建与发布 |

使用 global.json 锁定 SDK，Directory.Packages.props 管理依赖版本，packages.lock.json 锁定 NuGet 依赖。M0 核查组件兼容性、许可证及平台支持，不预设具体第三方版本。第一版不引入 Rust 或额外核心进程。

## 3. 架构与数据流

```mermaid
flowchart TD
 A[Avalonia Views / AXAML] --> B[MVVM ViewModels]
 B --> C[应用服务与权限策略]
 C --> D[命令注册表与 Linux 适配器]
 C --> E[SFTP / PTY 服务]
 D --> F[SSH.NET 会话管理器]
 E --> F
 F --> G[远程 sshd 与已有系统命令]
 C --> H[SQLite / 系统凭据库]
```

GUI 发出语义操作（如 service.restart），应用服务校验会话、参数、权限和风险，选择适配器，构造安全命令，执行并收集 stdout、stderr、退出码，再查询实际状态，返回 DTO。UI 不直接拼接命令；终端是独立的显式任意命令入口。所有远程状态以服务器为准，禁止模拟成功。使用 Task、CancellationToken、有限容量 Channel 和 SemaphoreSlim 调度；仅通过 Dispatcher.UIThread 更新 UI，不在 UI 线程阻塞等待网络。应用级服务通过依赖注入共享，窗口级 ViewModel 独立。

## 4. 项目结构

```text
OctoDesk.sln
src/
  OctoDesk.App/             # Avalonia 启动、Views、ViewModels、主题、平台窗口
  OctoDesk.Desktop/         # 虚拟桌面、Dock、Tab、窗口管理、动画
  OctoDesk.Core/            # DTO、接口、状态机、风险策略
  OctoDesk.Application/     # 工作区、命令注册、模块、任务调度
  OctoDesk.Infrastructure/  # SSH.NET、SFTP、SQLite、凭据库、Linux 适配器
  OctoDesk.Terminal/        # 原生终端渲染与 VT 状态机
  OctoDesk.Modules/         # 文件、编辑器、服务、监控、进程、日志
tests/
  OctoDesk.UnitTests/
  OctoDesk.IntegrationTests/
  OctoDesk.UiTests/
docs/
```

Core 不依赖 Avalonia 或 SSH.NET；Infrastructure 实现 Core 接口，Application 编排业务，App 作为组合根。Desktop 与 Modules 不直接访问 SSH 客户端。采用模块化单进程，不引入本地 HTTP 服务。

## 5. SSH 核心

每个独立认证上下文维护逻辑会话及受限连接池。SSH.NET 的 SshClient 用于 exec 与 ShellStream，SftpClient 使用独立 SSH 连接；不假定两种客户端可共享底层连接，也不假定实例可任意并发调用。终端和长日志按需独立连接，普通命令及传输按客户端能力隔离或串行化。优先使用所锁版本真实支持的异步 API；同步接口使用有界后台工作队列，取消需结合超时与专属连接释放，不误断其他任务。禁止每次点击重新认证。

状态机：Disconnected → Connecting → VerifyingHost → Authenticating → Probing → Ready → Reconnecting / Closed。首次连接展示 SHA256 主机指纹，用户确认后保存；指纹变化阻止连接，要求独立核验。支持密码、私钥及私钥口令，后续支持 SSH agent、ProxyJump、keyboard-interactive。默认 keepalive 30 秒，连接超时 15 秒，重连指数退避并设上限。断线后只自动重试只读请求；写操作结果未知时重新查询状态，不自动重放。PTY 断线不能保证恢复，明确提示。

## 6. 命令引擎

```csharp
public sealed record OperationRequest(Guid SessionId, string OperationId,
    IReadOnlyDictionary<string, object?> Parameters, Guid RequestId);
public enum OperationStatus { Ok, Failed, Timeout, Cancelled, Unknown }
public sealed record OperationResult<T>(Guid RequestId, OperationStatus Status,
    int? ExitCode, T? Data, string? Error, long DurationMs);
```

操作注册表定义参数 schema、能力条件、风险级别、权限、命令构造器、解析器、超时和复查策略。示例 service.restart：校验 unit 名称（禁止选项注入），构造 systemctl restart 命令，按需 sudo，执行后 systemctl show 查询 ActiveState/SubState。远端 shell 参数必须使用经过测试的 POSIX 单引号转义；不能把 argv 当作 SSH 协议天然支持的参数数组。优先使用 -- 分隔选项（命令支持时），固定 locale LC_ALL=C，限制输出大小，区分 stderr 与 stdout。禁止把未经校验的路径、服务名、环境变量插入脚本。取消 channel 不等于远端进程一定结束，结果未知时提示复查。

## 7. 系统能力与模块

连接后读取 /etc/os-release、uname、id，探测 command -v、systemd、/proc、SFTP、sudo 等能力。第一版支持 Ubuntu/Debian 常见版本及 systemd；其他发行版提供通用文件、终端能力，后续适配 RHEL 系。容器、BusyBox、非 systemd 环境按能力降级。

| 模块 | 实现 | 关键约束 |
|---|---|---|
| 文件管理 | SFTP readdir/stat/read/write；远程 cp/mv/find | 不解析 ls 人类可读输出；处理空格、换行、符号链接、权限、非 UTF-8 名称 |
| 文件编辑 | SFTP 读取；临时文件、冲突检测、备份、原子替换 | 保留权限/所有者；无法安全保存则提示；限制大文件 |
| 终端 | PTY ShellStream + 原生终端控件 | resize、流式输出、输入节流；禁止日志记录密码 |
| 服务 | systemctl list-units/list-unit-files/show/start/stop/restart | 区分运行状态和自启动状态；无 systemd 则禁用 |
| 进程 | ps 指定字段、/proc | PID 复用检查；默认 TERM，KILL 二次确认 |
| 监控 | /proc/stat、meminfo、net/dev、df | CPU/网络用两次采样差值；缺失指标显示未知 |
| 日志 | journalctl -o json、tail -F | 流式缓冲、暂停、过滤、行数上限 |
| 磁盘 | df、lsblk（支持时 JSON）、du | 大目录扫描可取消，限制并发，不默认跨挂载点 |
| Docker | docker ps/inspect/stats/logs | 仅已有 Docker 且有权限时启用；删除操作高风险 |
| 软件包 | dpkg-query、apt-cache、apt-get；后续 dnf/rpm | 安装前展示计划；处理锁、交互提示，不默认自动确认 |
| 定时任务 | crontab -l / crontab 文件更新 | 保留原内容、注释、环境变量，修改前备份 |
| 网络/防火墙 | ip、ss、ufw 等 | 后期实现；防止断开 SSH，支持验证和恢复计划 |

文件上传下载支持队列、进度、取消、覆盖确认；断点续传需验证文件身份与偏移。大目录分页/虚拟列表，避免一次渲染全部条目。远端复制优先远端命令，不绕行本地。

## 8. 权限与安全

普通用户默认最小权限。sudo -n 探测是否可无交互提升；需要密码时使用专用交互流程，不把密码写入命令参数、日志或磁盘，不自动修改 sudoers。文件权限不足时展示原因，不偷偷切换 root。风险分级：只读、普通写入、高风险（递归删除、服务停止、重启、网络修改）。高风险操作显示服务器、对象、命令、影响，明确确认；批量操作逐项结果。禁止默认 rm -rf、chmod 777。主机密钥校验、凭据系统密钥库、应用服务参数校验、禁用不可信内容触发本地执行。终端输出与文件名视为不可信文本，禁止将远程文本解释为 AXAML 或可执行内容，禁止危险终端控制序列自动触发本地动作。

## 9. 数据与接口

SQLite 表：hosts(id,name,address,port,username,auth_type,credential_ref,group_id)、host_keys(host_id,algorithm,fingerprint)、groups、preferences、workspace_layout(workspace_id,host_id,layout_json)、native_windows、workspace_tabs、bookmarks、audit_events、transfer_tasks。macOS 使用 Keychain，Windows 使用 Credential Manager（平台适配器）；不可用时提示用户且不降级为明文。凭据仅保存引用；不存密码或明文私钥。迁移事务化；导出默认不包含凭据。

应用服务接口：connect/disconnect/list_hosts/save_host/probe_capabilities/execute_operation/cancel_operation/list_directory/read_file/save_file/start_transfer/open_terminal/write_terminal/resize_terminal/close_terminal/subscribe_metrics/unsubscribe_metrics。事件包含 sessionId/requestId/sequence；输出分批发送，防止 UI 消息队列洪泛。所有接口返回统一错误类型：认证失败、主机指纹变化、权限不足、能力缺失、网络错误、冲突、超时、未知结果。

## 10. 性能与可靠性

监控默认 3 秒采样（可调），隐藏窗口降频或停止；同一服务器合并采集，多个组件共享结果。每主机普通命令并发初始上限 4，传输 2，可按实测调整；日志与终端独立调度。大文件流式处理，禁止整文件进入 UI 层；限制日志环形缓冲。UI 使用虚拟列表，图表增量更新。目标：常见机器冷启动 3 秒内、本地窗口操作 60fps、局域网简单操作 P95 500ms 内；这些是验收目标，不是已测结果，网络延迟单独记录。

## 11. 测试与发布

单元测试覆盖命令转义（空格、引号、换行、前导 -）、解析器、权限策略、状态机；集成测试使用隔离 SSH 测试环境，覆盖 Ubuntu/Debian、普通用户、sudo、SFTP 禁用、断线、指纹变化、并发与大文件；端到端测试覆盖连接、文件编辑、服务管理、窗口切换。危险命令仅在测试机执行。macOS Intel/Apple Silicon 与 Windows x64 实机验证，Windows ARM64 后续评估。CI 执行 dotnet restore --locked-mode、dotnet format --verify-no-changes、dotnet build、dotnet test，再分平台构建 macOS .app/DMG、Windows MSI 或 EXE 安装包。macOS 签名与公证、Windows 签名需要相应证书；无证书时明确分发限制。更新包签名验证，数据库迁移可恢复。

## 12. 实施阶段与验收

| 阶段 | 交付 | 验收 |
|---|---|---|
| M0 | 技术验证 | 两平台连接、主机校验、exec、PTY、SFTP 并行 |
| M1 | 桌面与连接管理 | 多原生窗口、多服务器 Tab、跨窗口迁移、会话隔离、凭据安全、断线提示 |
| M2 | 文件、编辑器、终端 | 浏览、上传下载、跨服务器及跨窗口复制移动、冲突检测、终端 resize |
| M3 | 服务、进程、监控、日志 | 真实状态、权限处理、轮询释放、流式日志 |
| M4 | 磁盘、Docker、软件包、定时任务 | 能力降级、危险操作确认、测试覆盖 |
| M5 | 发布与扩展 | 安装包、升级、文档、兼容性测试 |

Codex 执行要求：先建立 ADR 与接口契约，再逐阶段实现；每阶段必须可运行、可测试；禁止用假数据替代真实 SSH 功能；UI 演示数据仅限显式 mock 模式。未验证的功能不得标记完成。第三方依赖许可证需审核；项目许可证由所有者决定。插件系统先做内置模块注册，不在 MVP 开放任意第三方命令插件。


## 13. 多原生窗口与服务器 Tab（M1 必须实现）

采用单应用进程、多个无默认系统装饰的 Avalonia Window、每窗口多个服务器 Tab、每 Tab 多个虚拟应用窗口。C# 应用级 WorkspaceManager 与 SessionManager 是会话、工作区归属、传输任务和跨窗口剪贴板的唯一权威；各窗口 ViewModel 仅维护视图状态。新窗口通过 Avalonia WindowManager 在 UI 线程创建，独立窗口标签、尺寸和显示器位置；支持 Cmd/Ctrl+N。每个 Tab 对应 workspaceId，绑定 hostId、sessionId、连接代次 generation；允许同一主机多个工作区，认证上下文不同不得复用连接。每个工作区保存文件路径、虚拟窗口布局、终端 ID、编辑缓冲区及选中状态；切换 Tab 不关闭 SSH 或 PTY。隐藏工作区暂停非必要采样，后台任务继续。

### 13.1 数据模型与生命周期

- NativeWindow: windowId, label, orderedWorkspaceIds, activeWorkspaceId, bounds, revision。
- Workspace: workspaceId, hostId, sessionId, ownerWindowId, layout, revision。
- Session: sessionId, authContextId, generation, state, referenceCount；终端、工作区及任务分别持有租约。
- TransferTask: taskId, sourceSessionId, destinationSessionId, sourcePaths, destinationPath, mode, state, bytesDone, totalBytes, conflictPolicy, checkpoint。

同一 workspace 同时只能归属一个原生窗口。拖动 Tab 排序只改变顺序；拖出创建新窗口，拖入其他窗口执行两阶段迁移：目标窗口就绪、源视图冻结并同步编辑状态、应用级工作区服务原子更新归属、目标挂载成功后销毁源视图；失败回滚。PTY 在应用级终端服务持续存在，输出持续解析为权威终端状态，通过有界快照及序列号同步视图；编辑器未保存内容不得因迁移丢失。跨原生窗口拖拽使用 Avalonia DragDrop 与应用内拖拽协调器，需验证平台坐标、DPI、捕获与释放；始终提供右键移动菜单作为可靠替代。关闭 Tab 或窗口前检查未保存内容；活动传输可选择继续或取消，关闭最后窗口时默认提示任务未完成，选择继续则保留后台进程。显式断开连接应展示受影响工作区和任务。应用退出后不承诺继续传输或恢复原 PTY。

### 13.2 应用服务与事件

新增 create_window、close_window、create_workspace、activate_workspace、reorder_tabs、move_workspace、get_window_snapshot、set_file_clipboard、get_file_clipboard、start_cross_host_transfer、pause_transfer、resume_transfer。请求携带 workspaceId、sessionId、generation、requestId；应用服务从窗口上下文校验工作区归属，不仅依赖调用参数。跨主机操作单独校验两端身份和权限。事件包含 windowId（或明确全局广播）、workspaceId、sessionId、generation、sequence；过期响应丢弃，事件丢失通过快照恢复。任务中心跨窗口同步，敏感数据只发给授权视图。SQLite 保存窗口及 Tab 布局，重启恢复为待连接状态，不自动执行历史写操作。

## 14. 跨服务器文件通信（M2 必须实现）

默认使用两端已启用的 SFTP，通过本地 .NET 进程有界流式中转，不需要两台服务器互通、不转发私钥、不要求额外服务。GUI 剪贴板保存源 workspace/session、主机身份、路径及文件元数据，不把远程路径误写为本地文件剪贴板。复制粘贴、跨窗口拖拽、发送到服务器菜单、双栏选择均调用同一传输服务。目标必须明确显示主机、账号及绝对路径。普通文本剪贴板与远程文件剪贴板分离。

传输步骤：探测两端能力与权限 → 枚举文件和冲突 → 用户选择跳过/重命名/覆盖 → 在目标目录创建唯一临时文件 → 有界缓冲读取源并写入目标 → 校验大小与可用的 SHA-256（必要时回读计算）及源文件未变更 → 同目录提交，按服务器支持的 rename 语义处理原子替换 → 刷新两端目录。禁止在校验失败时删除源文件；跨主机移动不是原子操作，只有目标提交并验证后才允许逐项删除源，删除失败显示“已复制，源未删除”。目录递归默认不跟随符号链接，特殊文件默认跳过并报告；保留时间与权限为可选，所有者不默认复制。禁止路径穿越及覆盖意外目标，检查目标剩余空间（可用时）。

任务状态：queued → preparing → transferring → verifying → committing → completed；另有 paused、failed、cancelled、unknown。默认全局并发 4、每主机 2，按实测调整；缓冲初始每任务 1 MiB，实施背压，文件不经过 UI 层或事件总线。进度事件节流，展示字节、速度、预计时间、逐项错误。暂停保留临时文件及检查点；恢复时核验源身份、目标临时文件长度及已传内容，不匹配则重新开始。取消清理本任务临时文件，失败时记录残留位置；断线提交结果未知时先检查目标，禁止盲目重放。任务持有两端会话租约，Tab 切换/迁移不影响。若 SFTP 不可用，明确禁用或使用经验证的 SSH 流式适配。服务器直传仅作为后续可选功能，须验证网络、认证及工具能力，不默认执行、不开放额外端口。

## 15. 新增验收标准

- 两个原生窗口各连接至少两台测试服务器；并行命令、终端、监控不串主机，切换保留状态。
- Tab 排序、跨窗口移动、拖出新窗口及迁移失败回滚；未保存编辑和终端输出不丢失。
- A→B、B→A、跨窗口复制粘贴及目录传输；源目标同名冲突、权限不足、空间不足、符号链接、特殊文件均有明确结果。
- 大文件传输内存不随文件大小线性增长；断线、取消、恢复、目标提交失败及移动删除失败均测试。
- 关闭窗口时后台传输策略有效；退出重启后恢复布局但不假装恢复连接；两平台多显示器及 DPI 实测。
- M0 增加 Avalonia 多窗口全局状态、跨窗口事件、拖拽桥接及双 SSH 流式中转验证；M1/M2 未通过上述验收不得进入后续阶段。


## 16. 原生 UI、动画与终端实施规范

虚拟应用窗口是同一服务器工作区内的 Avalonia 控件，不为每个虚拟窗口创建系统 Window。使用 Canvas 或自定义 Panel 管理位置、尺寸、ZIndex、焦点、最大化和最小化；原生 Window 仅作为顶层承载容器，所有窗口遵循下述自定义规范。通过应用级状态保存工作区，视图迁移时重新绑定，避免同一 Visual 同时挂载两处。关闭最后一个窗口时通过显式应用生命周期策略保留后台任务，完成后按用户选择退出。

统一 MotionTokens 与 AnimationManager：悬浮 100ms、菜单 150ms、窗口打开 220ms、关闭 180ms、最小化 280ms、Tab 切换 180ms。普通属性使用 Transitions，关键帧用于多阶段动画，性能敏感的透明度与变换优先使用 Composition（验证所锁版本 API）。动画可中断、反向，最终状态以窗口模型为准；支持减少动态效果。拖动期间优先 RenderTransform，结束后提交布局。模糊优先局部或缓存，系统毛玻璃按平台能力降级，不要求两平台像素一致。目标稳定 60 FPS，记录帧时间与内存，120Hz 为可选优化。

原生终端是 M0 阻断项：先评估许可证兼容的 Avalonia 原生控件；若不足则实现独立 VT 状态机、字符网格和 Skia/Avalonia 绘制。必须验证 UTF-8 分片、宽字符、组合字符、ANSI/VT、备用屏幕、滚动缓冲、光标、选区、复制粘贴、中文 IME、键盘映射、颜色、Vim/top、PTY resize。核实 SSH.NET 所锁版本是否提供所需窗口尺寸变更能力；若不足，评估受维护的扩展或替代实现，不以 WebView 偷换需求。OSC 剪贴板等敏感动作默认禁止或确认。终端后台缓冲有界，协议状态失步时明确标记，不静默丢弃控制序列。

## 17. M0 技术验证与发布补充

- 两平台实测原生终端、Tab 跨窗口拖拽与菜单迁移、双 SFTP 大文件中转、取消与断线、动画帧时间、高 DPI 与中文输入法。未通过则记录 ADR 并修正方案后再进入 M1。
- 使用 xUnit（或经验证的同类框架）及 Avalonia Headless 测试布局与 ViewModel；原生拖拽、GPU、IME 必须实机测试。
- 分别发布 osx-arm64、osx-x64、win-x64 自包含构建；初期不启用 Native AOT 或裁剪，避免反射、绑定与第三方库兼容问题。macOS .app 设置 Bundle ID `com.withqq.octodesk`，Windows 保持稳定应用标识。签名、公证和安装器按平台单独验证。
- 禁止引入 WebView、HTML UI、Electron、Tauri 或本地 Web 服务。第三方组件版本、实际性能、终端兼容性均待 M0 验证；本文不是已完成实现或测试报告。

## 18. 自定义窗口统一规范（强制）

所有应用可控窗口必须采用统一自定义外观：主窗口、独立窗口、设置、关于、登录、文件选择、确认、错误提示、菜单及弹层。顶层 Avalonia Window 仅作为操作系统承载容器，关闭默认系统装饰（以锁定版本 API 为准）；虚拟窗口及普通弹层使用内部控件。统一 CustomWindow、WindowChrome、DialogHost、DialogService、DesktopWindowManager 和 AnimationManager，自己实现标题栏、控制按钮、边框、圆角、阴影、拖动、八方向缩放、双击最大化、焦点、键盘导航和动画。允许调用平台 API 完成真实顶层移动、缩放及窗口状态变更，保留任务栏/Dock、系统切换、工作区边界、多显示器及 DPI 集成。禁止系统默认业务对话框、文件选择器及静默回退系统装饰；自定义本地/远程文件选择器须遵守访问权限。系统强制权限授权、安全认证及不可控系统界面除外，不得仿冒或绕过。

## 19. 实时命令与终端生命周期（强制）

- 普通短命令使用 SSH Exec，分别收集 stdout/stderr、退出码；长日志可用非 PTY 流式通道；交互命令使用 SSH.NET ShellStream + PTY。不得通过命令名称猜测执行模式，用户在终端输入的命令直接交给远端 shell。
- 每个终端拥有独立 terminalId、会话租约、PTY、输入队列和 VT 状态；请求绑定 sessionId/generation。持续双向传输字节，增量 UTF-8 解码和 ANSI/VT 解析，不能用 TextBox 追加文本模拟终端。按序处理光标、清屏、滚动区域、备用屏幕、宽字符、组合字符、颜色及鼠标报告；按协商能力设置 TERM。
- 支持 top、htop、vim、watch、tail -f、less、tmux（远端已有时），Ctrl+C、Ctrl+D、方向键、中文 IME、选区、复制粘贴。Ctrl+C 在终端焦点下发送控制字节，复制使用独立快捷键；多行粘贴确认。不得自动安装远端程序。
- 根据可用区域和字符尺寸计算行列，合并 resize 请求，向远端发送 SSH window-change；必须验证锁定 SSH.NET 版本的 API，未通过时记录阻断并提交替代方案审批，不得假装已同步。
- 后台终端持续读取并按序解析，隐藏时暂停绘制而非暂停协议处理；使用有界队列、背压、有限滚动历史和合并 UI 更新，不任意丢弃控制序列。若无法维持正确状态，明确标记失步并提供重新连接/新建终端，不伪造恢复。Tab 迁移只重绑视图；断线不保证恢复原 PTY。关闭终端释放其专属资源，不误断其他任务。
- OSC 剪贴板及危险本地动作默认禁止或确认；不默认持久化终端输入输出。原生终端组件、PTY resize、IME、双平台渲染均为 M0 阻断验证项，禁止 WebView/xterm.js。

## 20. 图形化实时监控

图形化任务管理器独立于交互式终端，不解析 top 的 ANSI 屏幕。通过 SSH Exec 采集 /proc/stat、/proc/meminfo、/proc/loadavg、/proc/uptime、/proc/net/dev、/proc/diskstats、ps 指定字段及 df -P（按能力启用）。CPU、网络、磁盘 IO 使用两次采样差值及实际间隔，首次或计数器重置显示未知；默认 3 秒可调，同一认证会话共享采样，禁止重叠轮询。隐藏视图停止非必要订阅，恢复立即刷新；断线标记过期。进程列表虚拟化、稳定选中 PID 与启动时间，结束前复核身份，默认 TERM，KILL 二次确认。

## 21. 补充验收

M0 在 macOS 与 Windows 验证自定义顶层窗口、文件选择器、PTY resize、实时命令、后台切换及多终端隔离；M1 验收自定义窗口与迁移；M2 验收完整终端；M3 验收真实采样及进程管理。记录实际测试环境和结果，未通过不得标记完成。

### 默认应用包与图片打开入口（2026-11-28）

开发构建通过 OctoDesk.Pack 生成默认包和签名清单，宿主携带包与验证公钥。Debug 缺省生成临时开发密钥；正式构建通过 OCTODESK_APP_SIGNING_KEY 指定发布者持有的 P-256 PEM 文件。同一发布者的独立更新须使用相同密钥。宿主启动后离线验签，按包 ID 和版本安装并写入 SQLite 注册信息。首次打开才加载入口程序集。当前桌面管理入口覆盖随宿主分发的默认应用，支持卸载、恢复以及从本地包更新。第三方来源、通用多包应用中心和迁移功能仍待实施。

文件管理器的列表与图标视图从实际命中的条目和所属虚拟窗口发起打开请求。查看器经 SDK 使用绑定的工作区、会话和 generation 读取远程普通文件，下载进入全局传输队列。压缩文件超过 10 MiB 时使用关闭即删除的临时文件，超过 256 MiB 拒绝读取。首期支持 JPEG、PNG、BMP、WebP 和 GIF 首帧。

本次在 macOS arm64 上验证了五种格式解码、两种视图的双击到显示图片、包篡改拒绝、默认包卸载与恢复。独立回环 OpenSSH/SFTP 验证了固定主机指纹、图片字节校验、12 MiB 文件临时存储、大小限制和断线后拒绝读取。三个目标 RID 使用临时验证密钥完成自包含构建。Windows 与 Intel Mac 的原生界面、跨屏 DPI、跨窗口迁移及大图性能仍需实机验收。

图片查看器 1.1.0 增加 .heic 和 .heif 关联，选择器和同目录导航同步支持。查看器检查容器品牌，macOS 通过 Image I/O 读取主图并应用方向变换，Windows 使用 WIC 与系统安装的 HEIF/HEVC 解码扩展。读取和预览计入现有解码预算，服务器无需安装图像工具。
