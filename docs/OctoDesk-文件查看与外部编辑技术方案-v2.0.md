# OctoDesk 文件查看与外部编辑技术方案 v2.0

> 状态：开发实施规范（待工程验证）  
> 技术栈：C# / .NET 10 LTS / Avalonia / SSH.NET  
> 适用平台：macOS Intel、Apple Silicon、Windows x64

## 1. 架构决策（强制）

本方案替代此前《文本查看与编辑器技术方案 v1.0》中内置编辑器及查看编辑合并应用的设计。取消自行实现文本编辑器，取消 AvaloniaEdit、TextDocument、TextMate 等仅为内置编辑服务的依赖。若其他模块确有独立依赖，须另行评估，不得盲目删除。

- 查看仍由 OctoDesk 自主实现，不调用宿主机查看器作为默认实现。
- FileViewer.octoapp 为继 ImageViewer.octoapp 之后的第二个系统默认应用，独立安装、升级、卸载，全局对所有服务器可用。
- 编辑由宿主机用户指定的编辑器完成，ExternalEditorService 为核心服务，不是独立安装应用。
- OctoDesk 负责下载、工作副本管理、内容监听、自动同步、冲突处理及恢复。
- 不开发内置文本编辑 UI，不使用 WebView，不要求远程服务器安装代理。
- 终端仍采用外部终端集成，不因本方案重新引入终端模拟器。
- OctoDesk 自身窗口使用统一自定义窗口与主题；外部编辑器窗口由宿主机应用管理。

## 2. 用户入口与职责

| 入口 | 行为 |
|---|---|
| 双击文本或日志 | 默认打开 FileViewer，只读 |
| 右键查看 | 打开 FileViewer |
| 右键编辑 | 创建或复用编辑工作副本并启动外部编辑器 |
| 查看器工具栏编辑 | 调用统一外部编辑服务 |
| 图片等其他类型 | 交由文件关联服务选择对应应用 |
| 打开方式 | 用户选择已安装的适用应用或外部编辑器 |

查看器与编辑任务独立；查看器关闭不终止编辑同步。编辑任务必须绑定不可变 ServerId、认证配置引用和远程路径，不得使用当前激活 Tab 推断目标。

```mermaid
flowchart TD
    A[文件管理器] --> B[FileAssociationService]
    B --> C[FileViewer.octoapp]
    A --> D[ExternalEditorService]
    C --> D
    D --> E[专有工作副本]
    E --> F[宿主机编辑器]
    F --> G[内容检测与同步队列]
    C --> H[SDK 随机读取服务]
    G --> I[SDK 安全保存服务]
    H --> J[SSH/SFTP]
    I --> J
```

## 3. 自主文件查看器

应用 ID：`com.withqq.octodesk.fileviewer`。随主程序提供默认离线安装包，使用统一 PackageManager 安装；用户主动卸载后不应被普通主程序升级强制恢复。应用使用 SDK 的受控远程文件接口，不直接获得 SSH 凭据。

### 3.1 功能范围

普通文本、源代码、配置文件、JSON/XML 原始文本、日志、HEX 二进制查看；支持搜索、复制、编码切换、字节偏移跳转、文件首尾跳转、实时日志追踪。所有模式只读。小文件可完整读取到受限内存；大文件按需读取。第一版不要求结构化 JSON 树、复杂语法高亮或大文件编辑。

### 3.2 大文件读取

使用 SFTP 随机访问，偏移和长度采用 64 位整数。读取首块即可显示，不等待全文件下载或索引。拖动滚动条按字节比例定位；向前后寻找换行边界时必须限制扫描量，超长单行以片段显示。禁止将整个大文件加载到字符串或 TextDocument。

```csharp
public interface IRemoteRandomAccessReader : IAsyncDisposable
{
    long Length { get; }
    ValueTask<int> ReadAtAsync(long offset, Memory<byte> buffer,
        CancellationToken cancellationToken = default);
}
```

接口为建议契约，具体 SSH.NET 版本需验证。单个 SFTP stream 的 Seek/Read 必须串行；并发使用独立句柄并受全局限流。处理短读、EOF、断线、文件变化、取消及过期请求。禁止把短读当成完整数据块。

| 参数 | 初始建议 |
|---|---|
| 数据块 | 256 KiB |
| 单文件原始块缓存 | 16 MiB |
| 全局原始块缓存 | 128 MiB |
| 预读 | 前 2 块、后 1 块 |
| 单文件并发 | 最多 2 个独立读取句柄 |
| 小文件完整读取阈值 | 5 MiB，受总内存预算约束 |

LRU 淘汰；解码文本、索引、渲染缓存另设预算；不默认落盘。缓存键包含服务器、路径、文件版本/读取代次。文件截断、替换或刷新时失效。异步预读不得阻塞 UI，快速跳转取消旧请求。

### 3.3 渲染、编码与索引

采用 Avalonia 自定义 Control、DrawingContext/TextLayout，按可见区域绘制；不创建与总行数成比例的控件。支持文本选择、复制（限制单次大小）、横向滚动、字体缩放。大文件默认不自动换行。处理 UTF-8/UTF-16 BOM、GB18030/GBK、Big5 等编码；随机读取时处理跨块字符、CRLF、UTF-16 对齐，无法可靠识别时允许手动选择或 HEX 查看。

稀疏行索引建议每 1024 行记录偏移。只有从已知行号连续扫描后才可给出准确绝对行号；未索引位置显示字节偏移，不伪造行号。索引按需建立，不默认扫描整个 100GB 文件。HEX 每行 16 字节，按偏移直接定位，支持十六进制搜索。

### 3.4 搜索与实时日志

优先使用服务器已有 grep 等工具进行大文件字面量搜索（例如 `grep -bF -- pattern path`，返回匹配行起始偏移，不等同匹配字符偏移）。参数必须安全转义，限制输出字节、结果数、运行时间，区分无匹配与错误。工具不可用时使用 SFTP 分块流式搜索，处理跨块匹配；全文扫描前提示可能的网络开销。支持取消和结果定位。

日志追踪可使用 `tail -n 200 -F -- path` 的 SSH 流式 Exec 或 SFTP 轮询。环形缓冲区最多 20000 行或 16 MiB（先达到者为准），限制超长行；处理日志轮转、截断、替换、断线及重连，明确可能丢失的区间。暂停显示不意味着无限积累数据。取消追踪时释放远程通道。无需终端渲染器。

## 4. 外部编辑器配置

设置页支持系统默认文本编辑器、自动发现常用编辑器、用户指定程序路径、启动参数、按扩展名关联及测试启动。macOS 支持 VS Code、Sublime Text、CotEditor 等；Windows 支持 VS Code、Notepad++、Sublime Text 等。实际安装情况需检测，不保证每个程序的命令行参数一致。

macOS 使用 LaunchServices/NSWorkspace 或 `/usr/bin/open -a` 打开指定应用；Windows 使用 ProcessStartInfo.ArgumentList 或明确的系统关联启动适配器。自定义参数以参数数组存储，`{file}` 为本地绝对路径占位符；不得拼接 shell 命令，不允许远程文件名变成启动选项。编辑器不存在或启动失败时保留工作副本并提示重新配置。不得自动执行脚本或打开可执行文件作为编辑器关联。

建议配置：自动同步默认开启；远程冲突检查、内容校验不可关闭；最大编辑文件初始 50 MiB，可配置但受资源硬限制；超限文件默认仅查看。外部编辑器自动保存也会触发同步，设置页明确说明。

## 5. 专有缓存与工作副本

路径由 IAppPathService 统一提供：

- macOS：`~/Library/Caches/OctoDesk/edit-workspace/`
- Windows：`%LOCALAPPDATA%\OctoDesk\cache\edit-workspace\`
- 持久化恢复目录：OctoDesk 用户数据根目录下 `edit-recovery/`，不受普通缓存清理策略影响。

```text
edit-workspace/
  <ServerId>/
    <FileId>/
      nginx.conf
edit-recovery/
  sessions.db
  snapshots/<SessionId>/<Generation>
```

FileId 使用服务器稳定 ID 与远程路径的确定性哈希；路径规范化遵守远程大小写规则，符号链接身份单独处理。原始文件名尽量保留，Windows 非法字符、保留名称及路径长度需安全映射。禁止路径穿越、本地符号链接或重解析点逃逸。工作目录仅当前用户可访问（Unix 0700/0600，Windows 受限 ACL）。

首次编辑先检查远程属性、类型及大小，下载至本地临时文件，校验后发布工作副本，再注册监听并启动编辑器。下载前后检查远程版本，避免不一致基线。重复打开同一文件优先复用已有任务；不得覆盖未同步副本。已同步副本重新打开前检查远程是否变化，必要时提示刷新。

任务元数据至少包含 SessionId、ServerId、RemotePath、LocalPath、EditorId、BaseRemoteHash、LastSyncedHash、远程属性、Generation、PendingSnapshot、SyncStatus、LastError。认证信息仅保存安全存储引用，不写入缓存或数据库。

## 6. 只同步内容变化（强制）

| 本地行为 | 远程行为 |
|---|---|
| 内容修改并保存 | 自动同步到绑定的原文件 |
| 清空内容并保存 | 稳定确认后同步空文件 |
| 内容相同、仅时间或权限变化 | 忽略 |
| 删除工作文件 | 不删除、不清空、不重建远程文件 |
| 重命名工作文件 | 不重命名远程文件，不跟踪新路径 |
| 新建其他文件、备份、临时文件 | 忽略 |
| 编辑器原子替换原工作路径 | 检查该路径的新内容并同步 |

业务只监听内容，底层使用 FileSystemWatcher 的 Changed/Created/Renamed/Deleted/Error 作为重新检查信号。Deleted 只影响本地状态，不产生远程操作。监听父目录而非旧 inode，以兼容编辑器原子保存。原路径暂时不存在时不读取、不上传；重新出现后检查内容。明确结束任务后取消监听。

建议防抖 500ms、稳定检查间隔 200ms、补偿扫描 5 秒。事件溢出时重新检查活跃任务。元数据仅用于优化，最终以 SHA256 判断内容变化。文件被锁定或仍在写入时退避重试；两次稳定检查只是启发式，无法保证所有编辑器写入已经结束。读取前后校验文件身份和属性，必要时重新获取快照。

## 7. 自动同步队列

实时同步定义为编辑器保存到磁盘后自动同步，而非逐键输入。每次稳定变化生成不可变快照，先持久化恢复记录，再入队。上传不得直接读取仍可能被编辑的工作文件。

- 每个远程目标串行上传，全局默认最多 3 个任务并发。
- 上传期间再次保存：保留最新待同步代次，当前提交完成后处理最新快照。
- 仅在远程提交确认后更新 LastSyncedHash；不能用当前工作文件哈希替代已上传快照哈希。
- 失败、断线保留待同步快照，指数退避；冲突暂停，不盲目重试覆盖。
- 删除本地文件不生成新任务，也不撤销已经确认的内容修改；已持久化的待同步快照继续按正常规则处理。此行为应在任务管理器明确显示。

```csharp
// 伪代码：实际实现须包含并发控制、快照持久化和错误处理。
async Task CheckContentAsync(EditSession session, CancellationToken ct)
{
    if (!File.Exists(session.LocalPath)) return;
    var snapshot = await snapshots.CaptureStableAsync(session, ct);
    if (snapshot is null) return;
    await queue.ReconcileLatestAsync(session.Id, snapshot, ct);
}
```

ReconcileLatestAsync 必须同时考虑已提交、正在提交及待提交代次。例如 A 已同步、B 正上传、用户改回 A 时，仍须安排 A 在 B 后同步，不能仅因 A 等于 LastSyncedHash 而丢弃。

## 8. 远程安全保存（强制）

1. 重新确认服务器身份、远程目标及权限，比较当前远程内容哈希与上次确认基线；文件删除、替换或冲突时暂停。
2. 在原文件同目录以独占创建方式生成随机临时文件，初始权限限制为当前用户；禁止复用未知临时路径。
3. 上传不可变快照，验证长度和 SHA256（可通过受控服务器命令或 SFTP 回读）。
4. 检查并保留原文件必要权限、所有者、组、ACL、xattr、SELinux 属性等；无法可靠保留时阻止自动提交并提示。符号链接、硬链接及特殊文件默认禁止自动替换，需单独安全策略。
5. 提交前再次验证原文件基线，服务器支持时使用 POSIX rename 原子替换；不支持则停止并提示，不得先删除原文件或直接截断覆盖。
6. 确认远程内容及属性，更新任务基线和提交代次，清理已完成快照与本任务临时文件。

普通文件管理器重命名仍采用不覆盖语义；编辑保存的原子替换是独立操作。POSIX rename 保证的原子可见性不等于断电持久性或原子条件更新；SFTP 属性检查与 rename 之间仍存在竞态，不能承诺绝对无并发覆盖。严格并发控制需要额外服务器协调，本期不引入代理。提交请求后断线时标记 CommitUnknown，重连回读哈希确认是已提交、未提交还是冲突，不盲目重复提交。服务器不支持必要属性检测或安全替换时只读或阻止自动同步。

## 9. 冲突、生命周期与恢复

状态：Downloading、Watching、Pending、Uploading、Synced、Offline、Conflict、Failed、CommitUnknown、LocalMissing、Ended。状态与待提交代次分别持久化。

远程冲突提供查看远程版本、保留本地副本、重新下载（须确认）、明确授权覆盖（重新检查基线）等操作。不得静默覆盖。远程删除不得自动重建；用户可通过独立明确操作另存为。外部编辑器退出不代表编辑完成，不依赖 Process.Exited。

任务全局管理，不随查看器关闭而停止。建议关闭服务器 Tab 后仍允许已授权任务继续；显式断开服务器时暂停，重新连接并验证身份后恢复。关闭 OctoDesk 前检查待同步任务，允许等待、取消退出或保留恢复副本后退出；退出期间不承诺继续监听。启动后恢复任务并重新检查工作副本与远程基线。未同步快照不得被缓存清理删除。若用户在 OctoDesk 退出期间编辑且系统清理了缓存，无法保证恢复未被捕获的修改，需在退出时明确提示。

已同步且明确结束的任务可清理；未同步、冲突或提交未知的任务必须保留。敏感文件本地存储应限制权限，可选加密恢复快照；外部编辑器需要明文工作文件，无法保证其备份、云同步或历史记录不泄露内容。不得记录文件内容或密码到普通日志。

## 10. UI 与应用集成

文件查看器：自定义窗口、文件 Tab、文本/HEX/日志模式、搜索、编码、跳转、刷新、外部编辑按钮；状态栏显示大小、编码、偏移、只读及连接状态。远程编辑任务管理器：显示服务器、路径、编辑器、状态、最后同步时间、错误；提供重新打开、立即同步、暂停、恢复、处理冲突、结束任务。设置页提供编辑器路径、参数、文件类型关联、同步开关及大小限制。所有 OctoDesk 对话框遵守自定义窗口规范。

## 11. 项目结构与 SDK

```text
src/
  OctoDesk.Services.ExternalEditor/
    ExternalEditorService.cs
    EditorRegistry.cs
    EditorLauncher.cs
    EditWorkspaceManager.cs
    EditSessionManager.cs
    FileContentWatcher.cs
    FileSnapshotService.cs
    FileSyncQueue.cs
    EditRecoveryService.cs
    WorkspaceCleanupService.cs
  OctoDesk.Services.Sftp/
    RemoteRandomAccessReader.cs
    RemoteSafeSaveService.cs
  OctoDesk.Platform.MacOS/Editor/
  OctoDesk.Platform.Windows/Editor/
apps/
  OctoDesk.Apps.FileViewer/
    manifest.json
    Application.cs
    Views/
    Engines/VirtualText/
    Engines/Hex/
    Engines/LogFollow/
    Services/BlockCache.cs
    Services/SparseLineIndex.cs
    Services/FileSearchService.cs
```

SDK 提供 IRemoteRandomAccessReader、IRemoteFileSystem、IRemoteSafeSaveService、IExternalEditorService 等受控接口。扩展应用调用外部编辑需经过权限及用户操作授权，不得自行启动任意本地程序或读取认证凭据。具体接口名称可在实现时统一，但职责不可混淆。

## 12. 实施阶段

| 阶段 | 内容 |
|---|---|
| M0 | 验证 SFTP 随机读取、POSIX rename、属性保护、macOS/Windows 编辑器启动及原子保存监听 |
| M1 | 外部编辑器设置、工作副本下载、内容监听及任务管理 |
| M2 | 安全同步、并发代次、冲突、断线及崩溃恢复；通过后才启用自动上传 |
| M3 | FileViewer 默认包、文本/HEX 虚拟化、编码与随机跳转 |
| M4 | 搜索、稀疏索引、实时日志、缓存调优 |
| M5 | 跨平台集成测试、性能与安全回归、文档更新 |

## 13. 验收清单

- [ ] 1MB、1GB、10GB、100GB 文件打开及随机跳转；大文件不完整下载，内存不随大小线性增长。
- [ ] 超过 4GB 偏移、跨块 UTF-8/UTF-16、超长单行、空文件、短读及文件截断正确处理。
- [ ] 低延迟网络首屏目标 1 秒内，缓存命中滚动目标 60 FPS；记录实际网络、硬件和测量结果，不作为未验证承诺。
- [ ] 日志追踪 24 小时无持续内存增长，轮转及断线正确提示。
- [ ] VS Code、Sublime Text 及至少一个平台原生编辑器保存、原子替换、重复事件和事件丢失测试。
- [ ] 本地删除、重命名、备份文件、权限变化均不产生远程删除、重命名或覆盖；空内容保存正确同步。
- [ ] 多服务器同名文件、Tab 切换、快速连续保存、A→B→A 代次测试。
- [ ] 上传中断、提交后断线、进程崩溃、缓存清理、重启恢复均不静默丢弃已捕获修改。
- [ ] 远程并发修改、删除、符号链接、硬链接、ACL/所有者保护及不支持 POSIX rename 的服务器安全失败。
- [ ] 本地路径穿越、符号链接逃逸、启动参数注入、敏感信息日志及权限测试。
- [ ] macOS Intel/ARM 与 Windows x64 实机验证；无内置编辑器或终端渲染器回归。

## 14. Codex 执行约束与文档同步

本文件优先于旧文本查看与编辑器方案中相冲突的内容。实施前检查主技术方案、应用平台方案、UI 方案、AGENTS.md、SKILL.md 及现有代码；同步更新内置编辑器相关描述、应用 ID、文件关联和依赖。已有用户配置或旧应用数据需设计迁移，不得直接删除。不得为完成任务静默降低安全保存要求。

本方案中的缓存容量、时间间隔、大小限制、接口名称、阶段安排为初始设计建议，须通过 M0 与实际测试调整。本次仅生成方案，不代表代码已经实现或原有文档已经修改。
