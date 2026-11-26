# SSH Desktop 技术方案

版本：1.1 · 面向 Codex 实施 · 目标平台 macOS / Windows

## 1. 产品定义与边界

SSH Desktop 是本地渲染的 Linux 虚拟管理桌面。鼠标操作转换为远程 SSH 命令，执行结果转换为结构化 UI 数据。服务器只需已有 SSH 服务及相应系统命令，不安装 Agent、Web 面板、桌面环境或额外守护进程，不额外开放端口。不提供任意远程 GUI 应用运行能力。文件传输优先使用已有 SFTP 子系统；若未启用，则明确禁用相关功能或提供经过验证的 SSH 流式传输适配，不要求用户安装软件。所有凭据、配置和日志保存在本地，不依赖云服务。

## 2. 技术选型

| 层 | 选型 | 理由 |
|---|---|---|
| 桌面 | Tauri 2 | macOS WKWebView、Windows WebView2，共用 UI |
| 核心 | Rust + Tokio | 异步 SSH、类型安全、并发任务 |
| SSH | russh + russh-sftp | 原生协议实现；先验证认证、代理及 SFTP 兼容性 |
| UI | Vue 3 + TypeScript + Vite + Pinia | 复杂桌面交互与状态管理 |
| 组件 | 自定义设计系统 + Tailwind CSS + Lucide | 统一桌面风格 |
| 终端 | xterm.js | PTY、ANSI、窗口尺寸同步 |
| 编辑器 | Monaco Editor | 文本编辑、语法高亮、差异对比 |
| 图表 | ECharts | 资源监控 |
| 存储 | SQLite + keyring | 配置与凭据分离 |
| 构建 | GitHub Actions | 分平台构建、签名与发布 |

版本锁定由 Cargo.lock 和前端 lockfile 管理。先做技术验证，不预设具体库版本兼容性。

## 3. 架构与数据流

```mermaid
flowchart TD
 A[Vue 虚拟桌面] --> B[类型化 Tauri IPC]
 B --> C[应用服务与权限策略]
 C --> D[命令注册表与 Linux 适配器]
 C --> E[SFTP / PTY 服务]
 D --> F[SSH 会话管理器]
 E --> F
 F --> G[远程 sshd 与已有系统命令]
 C --> H[SQLite / 系统密钥库]
```

GUI 发出语义操作（如 service.restart），Rust 校验会话、参数、权限和风险，选择适配器，构造安全命令，执行并收集 stdout、stderr、退出码，再查询实际状态，返回 DTO。UI 不直接拼接命令；终端是独立的显式任意命令入口。所有远程状态以服务器为准，禁止模拟成功。

## 4. 项目结构

```text
src/
  desktop/          # 桌面、Dock、窗口管理
  apps/             # files, terminal, editor, services, monitor, processes, logs
  components/       # 设计系统
  stores/           # 会话、窗口、任务状态
  api/              # 类型化 IPC
src-tauri/src/
  ssh/              # 认证、连接、channel
  session/          # 生命周期与隔离
  executor/         # 命令、超时、取消、输出限制
  adapters/         # capability, debian, rhel, generic
  modules/          # files, services, metrics, processes, logs, packages
  security/         # host key、凭据、风险策略
  storage/          # SQLite、迁移
  ipc/              # DTO 与命令入口
  audit/            # 脱敏审计
  transfer/         # 上传下载队列
 tests/fixtures/    # 命令输出样本
```

## 5. SSH 核心

每个独立认证上下文维护独立认证连接，复用多个 channel：普通操作使用 exec；终端使用 PTY shell；日志使用持续 exec；文件使用 SFTP。按需建立额外连接处理大传输或服务器 channel 限制。禁止每次点击重新认证。

状态机：Disconnected → Connecting → VerifyingHost → Authenticating → Probing → Ready → Reconnecting / Closed。首次连接展示 SHA256 主机指纹，用户确认后保存；指纹变化阻止连接，要求独立核验。支持密码、私钥及私钥口令，后续支持 SSH agent、ProxyJump、keyboard-interactive。默认 keepalive 30 秒，连接超时 15 秒，重连指数退避并设上限。断线后只自动重试只读请求；写操作结果未知时重新查询状态，不自动重放。PTY 断线不能保证恢复，明确提示。

## 6. 命令引擎

```typescript
interface OperationRequest {
  sessionId: string;
  operationId: string;
  params: Record<string, unknown>;
  requestId: string;
}
interface OperationResult<T> {
  requestId: string;
  status: 'ok' | 'failed' | 'timeout' | 'cancelled' | 'unknown';
  exitCode: number | null;
  data?: T;
  error?: string;
  durationMs: number;
}
```

操作注册表定义参数 schema、能力条件、风险级别、权限、命令构造器、解析器、超时和复查策略。示例 service.restart：校验 unit 名称（禁止选项注入），构造 systemctl restart 命令，按需 sudo，执行后 systemctl show 查询 ActiveState/SubState。远端 shell 参数必须使用经过测试的 POSIX 单引号转义；不能把 argv 当作 SSH 协议天然支持的参数数组。优先使用 -- 分隔选项（命令支持时），固定 locale LC_ALL=C，限制输出大小，区分 stderr 与 stdout。禁止把未经校验的路径、服务名、环境变量插入脚本。取消 channel 不等于远端进程一定结束，结果未知时提示复查。

## 7. 系统能力与模块

连接后读取 /etc/os-release、uname、id，探测 command -v、systemd、/proc、SFTP、sudo 等能力。第一版支持 Ubuntu/Debian 常见版本及 systemd；其他发行版提供通用文件、终端能力，后续适配 RHEL 系。容器、BusyBox、非 systemd 环境按能力降级。

| 模块 | 实现 | 关键约束 |
|---|---|---|
| 文件管理 | SFTP readdir/stat/read/write；远程 cp/mv/find | 不解析 ls 人类可读输出；处理空格、换行、符号链接、权限、非 UTF-8 名称 |
| 文件编辑 | SFTP 读取；临时文件、冲突检测、备份、原子替换 | 保留权限/所有者；无法安全保存则提示；限制大文件 |
| 终端 | PTY shell + xterm.js | resize、流式输出、输入节流；禁止日志记录密码 |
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

普通用户默认最小权限。sudo -n 探测是否可无交互提升；需要密码时使用专用交互流程，不把密码写入命令参数、日志或磁盘，不自动修改 sudoers。文件权限不足时展示原因，不偷偷切换 root。风险分级：只读、普通写入、高风险（递归删除、服务停止、重启、网络修改）。高风险操作显示服务器、对象、命令、影响，明确确认；批量操作逐项结果。禁止默认 rm -rf、chmod 777。主机密钥校验、凭据系统密钥库、IPC 参数校验、严格 CSP、禁用远程 Web 内容及不必要 Tauri 权限。终端输出与文件名视为不可信文本，禁止 HTML 注入及危险终端控制序列自动触发本地动作。

## 9. 数据与接口

SQLite 表：hosts(id,name,address,port,username,auth_type,credential_ref,group_id)、host_keys(host_id,algorithm,fingerprint)、groups、preferences、workspace_layout(workspace_id,host_id,layout_json)、native_windows、workspace_tabs、bookmarks、audit_events、transfer_tasks。凭据仅保存引用；不存密码或明文私钥。迁移事务化；导出默认不包含凭据。

IPC：connect/disconnect/list_hosts/save_host/probe_capabilities/execute_operation/cancel_operation/list_directory/read_file/save_file/start_transfer/open_terminal/write_terminal/resize_terminal/close_terminal/subscribe_metrics/unsubscribe_metrics。事件包含 sessionId/requestId/sequence；输出分批发送，防止 IPC 洪泛。所有接口返回统一错误类型：认证失败、主机指纹变化、权限不足、能力缺失、网络错误、冲突、超时、未知结果。

## 10. 性能与可靠性

监控默认 3 秒采样（可调），隐藏窗口降频或停止；同一服务器合并采集，多个组件共享结果。每主机普通命令并发初始上限 4，传输 2，可按实测调整；日志与终端独立调度。大文件流式处理，禁止整文件进 IPC；限制日志环形缓冲。UI 使用虚拟列表，图表增量更新。目标：常见机器冷启动 3 秒内、本地窗口操作 60fps、局域网简单操作 P95 500ms 内；这些是验收目标，不是已测结果，网络延迟单独记录。

## 11. 测试与发布

单元测试覆盖命令转义（空格、引号、换行、前导 -）、解析器、权限策略、状态机；集成测试使用隔离 SSH 测试环境，覆盖 Ubuntu/Debian、普通用户、sudo、SFTP 禁用、断线、指纹变化、并发与大文件；端到端测试覆盖连接、文件编辑、服务管理、窗口切换。危险命令仅在测试机执行。macOS Intel/Apple Silicon 与 Windows x64 实机验证，Windows ARM64 后续评估。CI 执行 fmt/clippy/test、前端 lint/typecheck/test，再分平台构建 DMG、MSI/NSIS。macOS 签名与公证、Windows 签名需要相应证书；无证书时明确分发限制。更新包签名验证，数据库迁移可恢复。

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

采用单应用进程、多个 Tauri WebviewWindow、每窗口多个服务器 Tab、每 Tab 多个虚拟应用窗口。Rust 全局 AppState 是会话、工作区归属、传输任务和跨窗口剪贴板的唯一权威；各 WebView 的 Pinia 仅维护视图缓存。新窗口通过 Rust 创建，独立窗口标签、尺寸和显示器位置；支持 Cmd/Ctrl+N。每个 Tab 对应 workspaceId，绑定 hostId、sessionId、连接代次 generation；允许同一主机多个工作区，认证上下文不同不得复用连接。每个工作区保存文件路径、虚拟窗口布局、终端 ID、编辑缓冲区及选中状态；切换 Tab 不关闭 SSH 或 PTY。隐藏工作区暂停非必要采样，后台任务继续。

### 13.1 数据模型与生命周期

- NativeWindow: windowId, label, orderedWorkspaceIds, activeWorkspaceId, bounds, revision。
- Workspace: workspaceId, hostId, sessionId, ownerWindowId, layout, revision。
- Session: sessionId, authContextId, generation, state, referenceCount；终端、工作区及任务分别持有租约。
- TransferTask: taskId, sourceSessionId, destinationSessionId, sourcePaths, destinationPath, mode, state, bytesDone, totalBytes, conflictPolicy, checkpoint。

同一 workspace 同时只能归属一个原生窗口。拖动 Tab 排序只改变顺序；拖出创建新窗口，拖入其他窗口执行两阶段迁移：目标窗口就绪、源视图冻结并同步编辑状态、Rust 原子更新归属、目标挂载成功后销毁源视图；失败回滚。PTY 在 Rust 持续存在，输出通过有界缓冲和序列号补齐；编辑器未保存内容不得因迁移丢失。跨 WebView 拖拽不能假定 HTML Drag API 可直接工作，需验证原生窗口坐标、拖拽桥接；始终提供右键移动菜单作为可靠替代。关闭 Tab 或窗口前检查未保存内容；活动传输可选择继续或取消，关闭最后窗口时默认提示任务未完成，选择继续则保留后台进程。显式断开连接应展示受影响工作区和任务。应用退出后不承诺继续传输或恢复原 PTY。

### 13.2 IPC 与事件

新增 create_window、close_window、create_workspace、activate_workspace、reorder_tabs、move_workspace、get_window_snapshot、set_file_clipboard、get_file_clipboard、start_cross_host_transfer、pause_transfer、resume_transfer。请求携带 workspaceId、sessionId、generation、requestId；Rust 从调用窗口身份校验工作区归属，不信任前端传入的窗口标签。跨主机操作单独校验两端身份和权限。事件包含 windowId（或明确全局广播）、workspaceId、sessionId、generation、sequence；过期响应丢弃，事件丢失通过快照恢复。任务中心跨窗口同步，敏感数据只发给授权视图。SQLite 保存窗口及 Tab 布局，重启恢复为待连接状态，不自动执行历史写操作。

## 14. 跨服务器文件通信（M2 必须实现）

默认使用两端已启用的 SFTP，通过本地 Rust 进程有界流式中转，不需要两台服务器互通、不转发私钥、不要求额外服务。GUI 剪贴板保存源 workspace/session、主机身份、路径及文件元数据，不把远程路径误写为本地文件剪贴板。复制粘贴、跨窗口拖拽、发送到服务器菜单、双栏选择均调用同一传输服务。目标必须明确显示主机、账号及绝对路径。普通文本剪贴板与远程文件剪贴板分离。

传输步骤：探测两端能力与权限 → 枚举文件和冲突 → 用户选择跳过/重命名/覆盖 → 在目标目录创建唯一临时文件 → 有界缓冲读取源并写入目标 → 校验大小与可用的 SHA-256（必要时回读计算）及源文件未变更 → 同目录提交，按服务器支持的 rename 语义处理原子替换 → 刷新两端目录。禁止在校验失败时删除源文件；跨主机移动不是原子操作，只有目标提交并验证后才允许逐项删除源，删除失败显示“已复制，源未删除”。目录递归默认不跟随符号链接，特殊文件默认跳过并报告；保留时间与权限为可选，所有者不默认复制。禁止路径穿越及覆盖意外目标，检查目标剩余空间（可用时）。

任务状态：queued → preparing → transferring → verifying → committing → completed；另有 paused、failed、cancelled、unknown。默认全局并发 4、每主机 2，按实测调整；缓冲初始每任务 1 MiB，实施背压，文件不经过 WebView IPC。进度事件节流，展示字节、速度、预计时间、逐项错误。暂停保留临时文件及检查点；恢复时核验源身份、目标临时文件长度及已传内容，不匹配则重新开始。取消清理本任务临时文件，失败时记录残留位置；断线提交结果未知时先检查目标，禁止盲目重放。任务持有两端会话租约，Tab 切换/迁移不影响。若 SFTP 不可用，明确禁用或使用经验证的 SSH 流式适配。服务器直传仅作为后续可选功能，须验证网络、认证及工具能力，不默认执行、不开放额外端口。

## 15. 新增验收标准

- 两个原生窗口各连接至少两台测试服务器；并行命令、终端、监控不串主机，切换保留状态。
- Tab 排序、跨窗口移动、拖出新窗口及迁移失败回滚；未保存编辑和终端输出不丢失。
- A→B、B→A、跨窗口复制粘贴及目录传输；源目标同名冲突、权限不足、空间不足、符号链接、特殊文件均有明确结果。
- 大文件传输内存不随文件大小线性增长；断线、取消、恢复、目标提交失败及移动删除失败均测试。
- 关闭窗口时后台传输策略有效；退出重启后恢复布局但不假装恢复连接；两平台多显示器及 DPI 实测。
- M0 增加 Tauri 多 WebView 全局状态、跨窗口事件、拖拽桥接及双 SSH 流式中转验证；M1/M2 未通过上述验收不得进入后续阶段。
