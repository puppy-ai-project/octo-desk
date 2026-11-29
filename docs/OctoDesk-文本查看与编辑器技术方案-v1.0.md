# OctoDesk 文本查看与编辑器技术方案 v1.0

> 状态：待实施与验证；面向 Codex 开发。本文替代 FileViewer 与 TextEditor 分别打包的设计，不修改其他现有文档。

## 1. 定位与约束

作为图片查看器之后的第二个系统默认应用，统一提供普通文本查看、编辑、超大文件查看、HEX 和实时日志。应用 ID `com.withqq.octodesk.texteditor`，独立 C# 项目及 `TextEditor.octoapp` 安装包。随主程序离线分发，通过统一包管理器安装；当前本地用户一次安装，所有现有及未来服务器可用。允许独立升级、卸载、恢复；主动卸载后不得在宿主升级时自动重装。

- C# / .NET 10 LTS / Avalonia / AvaloniaEdit / SSH.NET（仅宿主服务层）。禁止 HTML、WebView、Monaco、内嵌终端及自研普通文本编辑引擎。
- 所有业务窗口、对话框、菜单使用 OctoDesk 自定义窗口及主题组件；不使用系统文件选择器或 MessageBox。外部终端仍由宿主统一服务调用。
- 远程服务器不安装代理，不新增端口，不自动 sudo；所有文件操作通过 SDK 的授权服务执行。
- 应用以托管 DLL 正式发布，源码独立开发；首版仅加载可信应用。AssemblyLoadContext 不是安全沙箱。

## 2. 功能范围与模式选择

| 模式 | 引擎 | 默认策略 |
|---|---|---|
| 普通查看 | AvaloniaEdit 只读 | 小文本、右键查看 |
| 普通编辑 | AvaloniaEdit | 0–5 MiB，权限允许 |
| 优化编辑 | AvaloniaEdit | >5–20 MiB，关闭昂贵高亮及折叠 |
| 大文件查看 | VirtualDocument | >20 MiB；20–50 MiB 可在预算检查及确认后切换编辑 |
| HEX | VirtualHexView | 二进制或用户主动切换，只读 |
| 实时日志 | LogFollowEngine | 用户主动开启，只读 |

50 MiB 为初始硬编辑上限，不承诺所有低于上限的文件均可编辑。根据解码内存、行数、最长行、全局文档预算及可用内存提前降级；读取中也必须执行上限检查，防止文件增长绕过限制。阈值为待压测的初始值。大文件模式支持 100 GiB 及以上随机访问，不承诺瞬时全文搜索或准确总行数。

文件管理器通过 FileAssociationService 分发 `open/view/edit/follow/hex` 意图；图片等已关联格式交给相应应用。未知文件先有限采样，文本/二进制判断可由用户纠正。编辑权限检查只是预判，实际服务端操作结果为准。模式切换前处理未保存内容，禁止丢弃修改；超限时解释原因并提供只读查看。

## 3. 架构与项目组织

```text
FileManager → FileAssociationService → ApplicationRuntime
                                      ↓
                            TextEditor.octoapp
                  Workspace / Tabs / DocumentController
                    ├─ AvaloniaEditEngine
                    ├─ LargeFileEngine / VirtualTextView
                    ├─ HexEngine / VirtualHexView
                    └─ LogFollowEngine
                  Encoding / Search / Save / Conflict / Cache
                                      ↓
                      OctoDesk SDK scoped services
                                      ↓
                              SSH / SFTP
```

```text
OctoDesk.Apps.TextEditor/
  manifest.json
  OctoDesk.Apps.TextEditor.csproj
  Application.cs
  Views/ WorkspaceView.axaml, Toolbar.axaml, Dialogs/
  ViewModels/ WorkspaceViewModel.cs, DocumentViewModel.cs
  Engines/ Editing/, LargeFile/, Hex/, LogFollow/
  Models/ DocumentIdentity.cs, FileVersion.cs, DocumentState.cs
  Services/ EngineSelector.cs, EncodingService.cs, SearchService.cs,
            DocumentSaveService.cs, ConflictService.cs, DraftRecoveryService.cs
  Resources/ icon.png, Grammars/, Themes/
  Tests/ Unit/, Integration/, Performance/
```

SDK 公共能力由宿主维护；应用不得引用 FileManager 实现、直接创建 SftpClient、获取原始凭据或自行关闭共享 SSH 连接。依赖版本与宿主 SDK/Avalonia 类型身份一致，第三方依赖及许可证随包分发。

## 4. 应用注册与生命周期

以下为 manifest 设计示例，字段须与宿主正式 schema 对齐后使用：

```json
{
  "schemaVersion": 1,
  "id": "com.withqq.octodesk.texteditor",
  "name": "文本查看与编辑器",
  "version": "1.0.0",
  "sdkVersion": "1.0.0",
  "entry": {"type":"dotnet-assembly","assembly":"lib/OctoDesk.Apps.TextEditor.dll","class":"OctoDesk.Apps.TextEditor.Application"},
  "permissions": ["filesystem.read","filesystem.write"],
  "supportsMultipleInstances": true,
  "fileAssociations": [".txt", ".log", ".conf", ".json", ".xml", ".yaml", ".sql", ".sh", ".php", ".go"]
}
```

远程搜索及日志命令使用单独授权的受限 SDK 操作，不默认授予任意命令权限。Manifest 权限不是同进程代码安全边界。

每个文档固定绑定 ServerId、远程路径、连接代次、DesktopId、InstanceId；重连时重新授权并验证服务器身份及文件版本，不依赖当前活动 Tab。支持多窗口、多文档 Tab；切换服务器、窗口分离/合并时保留文档状态。关闭、卸载、升级前检查未保存文档及进行中的保存；取消任务、释放句柄、订阅、缓存及渲染资源。卸载失败或程序集不能卸载时提示重启，不强制破坏运行实例。应用版本纳入 apps.json、apps.lock.json 与 .octoprofile 迁移体系；默认不迁移远程文件内容或草稿。

## 5. SDK 随机读取接口

以下为拟议接口，不代表现有 SDK 已实现：

```csharp
public interface IRemoteRandomAccessReader : IAsyncDisposable
{
    long Length { get; }
    ValueTask<int> ReadAtAsync(long offset, Memory<byte> buffer,
        CancellationToken cancellationToken = default);
}
```

宿主另提供 Stat/LStat、OpenReader、受控创建临时文件、验证及替换、受限搜索、日志追踪、窗口、主题、存储等接口。所有操作接受明确服务器上下文和 CancellationToken。

SSH.NET SftpFileStream 使用 Seek + Read；同一可变位置流的操作必须串行化，或使用独立句柄。处理短读、EOF、断线、超时、取消；不能假设一次 Read 填满缓冲区。64 位偏移与 checked 算术，禁止将文件长度转换为 int。底层异步能力不足时使用有界后台工作队列，禁止阻塞 UI；取消后忽略过期请求结果。逻辑块大小不等于 SFTP 协议单包大小。读取句柄关联文件代次，文件变化时使缓存失效。

## 6. 超大文件引擎

首次打开只获取属性及有限头部样本（建议 256 KiB），识别编码、读取首屏，不等待全文下载或行索引。支持按字节百分比、十进制/十六进制偏移、文件头尾跳转。滚动定位后在有界范围内寻找换行及字符边界；超长单行采用分段显示，明确续行标识，不无限回扫。

| 参数 | 初始值 |
|---|---:|
| 逻辑块 | 256 KiB |
| 单文档原始块缓存 | 16 MiB |
| 全局原始块缓存 | 128 MiB |
| 前向/后向预读 | 2 / 1 块 |
| 单文档读取并发 | 2（独立句柄时） |
| 行索引间隔 | 1024 行 |

LRU 按字节计费；正在使用的块引用计数保护，合并重复请求；快速滚动取消旧预读，前台优先，网络慢时减少预读。另设解码文本、索引、布局、搜索结果及编辑文档预算；原始缓存上限不是进程总内存上限。默认不落盘。

缓存键至少包含服务器身份、规范化路径、文件代次、块号。SFTP size/mtime 不能可靠识别所有同尺寸替换；有条件使用服务端身份信息，无法确认时刷新并提示。普通查看不是文件系统快照，不承诺并发写入期间全文件一致。

稀疏行索引保存已确认的绝对行号及字节偏移；只有从已知锚点连续扫描才能建立准确行号。未索引区域显示偏移或未知行号，禁止伪造行号。用户明确请求精确跳行或全量索引时才扫描所需范围，显示进度及取消；索引自身有预算，必要时降低密度。处理 CRLF 跨块、UTF-8/UTF-16/GB18030 多字节边界、BOM、无末尾换行。任意偏移解码需重新同步编码边界，无法可靠同步时标记不确定或使用 HEX。

## 7. 原生虚拟化渲染

大文件使用 Avalonia 自定义 Control + DrawingContext/TextLayout，仅绘制可视行及少量缓冲，不创建每行控件，不构造完整 TextDocument。滚动条使用归一化位置映射 long 偏移，避免巨大布局尺寸和精度问题。支持选择、复制、字体缩放、横向滚动；大文件默认关闭自动换行及复杂语法高亮。复制范围设字节上限，超限提供显式导出操作。UI 线程只负责短时间布局与绘制，解码、索引、搜索在后台完成；使用请求代次防止旧结果覆盖新页面。无障碍、键盘导航及焦点恢复需测试。

HEX 每行默认 16 字节，偏移使用 64 位；支持偏移跳转、HEX/ASCII 展示、字节模式搜索及有限复制，不支持二进制编辑。对不可打印字符显示占位符，不执行文件中的控制序列。

## 8. 小文件编辑

使用 AvaloniaEdit TextDocument，异步有限读取后创建内存文档，UI 线程绑定控件。支持多 Tab、行号、撤销重做、查找替换、自动缩进、括号匹配、可选折叠。TextMate 语法规则离线随包分发；高亮失败降级为纯文本。首版不引入 LSP、调试器、项目索引。

记录原始字节哈希、size、mtime、编码、BOM、换行形式、文档修订号、保存状态及服务器身份。保存时捕获不可变文本快照，保存过程中继续编辑则成功后仍保持新修订为 dirty。编辑模式支持 UTF-8、UTF-16 LE/BE、GBK、GB18030、Big5、ASCII 等；BOM 优先，严格 UTF-8 验证，其余为启发式并允许手动选择。注册 CodePagesEncodingProvider；严格解码/编码回退，避免静默替换字符。保留 BOM、原始换行（包括混合换行，除非用户明确转换）及末尾换行。重新按编码打开前保护未保存内容。

## 9. 远程安全保存（强制）

1. 获取文档快照，严格编码，检查大小预算及授权；同一服务器/路径的本地保存请求串行化。
2. LStat/Stat 检查文件身份、链接、权限及原始版本；对小文件重新计算内容哈希。发生变化进入冲突对话框，不自动覆盖。
3. 在目标同目录独占创建随机临时文件（初始权限尽量为 0600），禁止跟随预先存在的链接；上传完整快照，关闭写句柄并验证大小及内容哈希。
4. 检查并恢复必须保留的 mode、UID/GID、ACL、xattr、SELinux 等属性；无法验证或保留关键属性时阻止默认替换。普通 SFTP 不保证能获取全部属性，必要时使用经授权的服务端能力检查。
5. 再次检查原文件版本，支持时使用 OpenSSH posix-rename 原子覆盖（SSH.NET 对应 API 及服务器扩展需验证）。禁止先删除原文件再 rename，禁止默认直接 truncate 原文件。新建文件使用不覆盖语义。
6. 替换后重新获取属性及必要哈希，更新文档基线；失败时保留本地编辑内容，清理本次拥有的临时文件。若连接在提交阶段断开，标记结果未知，重连核对后再决定，不盲目重试。

原子 rename 保证支持条件下的名称替换，不等于断电持久性，也不是比较并交换。属性检查与 rename 之间仍有外部并发竞态；严格并发控制需服务器端协作，不虚假承诺。需要持久性时探测 fsync 等能力并说明限制。符号链接默认解析并明确展示真实目标，不能替换链接本身；硬链接或特殊文件默认阻止原子替换，提示影响。目录无写权限时不能安全替换，即使文件本身可写。不得自动 sudo。

冲突界面提供取消、重新加载（确认丢弃）、比较 Base/Local/Remote、另存为、明确确认覆盖；确认覆盖仍需重新检查最新版本。默认关闭远程自动保存。草稿恢复默认关闭或经用户开启，使用系统凭据保护的加密存储，限制容量与 TTL，不进入迁移包或日志；无法安全存储则禁用。

## 10. 搜索与实时日志

普通编辑搜索使用文档模型；大文件搜索优先经授权的服务器端固定字符串搜索（例如 GNU grep -nF/-bF），通过流式 SSH Exec 获取有限结果。探测命令及参数支持，固定模板、安全 shell 引号、绝对路径和 `--`；禁止拼接未转义用户输入。grep 字节偏移通常是匹配行起点，不是匹配字符位置；解析时区分退出码 0/1/错误，处理超长行、二进制及编码限制。结果数、输出字节、运行时间、并发均有限制；取消需验证远端进程停止，不能只取消 UI。无能力或无授权时使用本地有界流式搜索，全文扫描前告知流量；跨块匹配保留必要重叠，支持取消及进度。正则搜索限制复杂度及超时，首版可仅支持固定字符串。

实时日志优先受控 `tail -n 200 -F -- <path>`，无能力时 SFTP 轮询 size 并读取增量。处理轮转、截断、替换、断线及重连；SFTP 仅凭属性不能可靠识别所有轮转，显示可能的缺口，不承诺无损追踪。环形缓冲区最多 20000 行或 16 MiB（先达到者），超长行分段；暂停显示不无限积压，恢复时标记丢弃内容。支持跟随底部、过滤、暂停、停止。关闭文档时取消远端任务并释放资源。无需终端模拟器。

## 11. UI 与交互

统一自定义窗口、工具栏、文档 Tab、状态栏。主题使用宿主 DynamicResource，主色 #3478F6；不硬编码独立主题。工具栏按模式显示保存、撤销/重做、搜索、跳转、编码、HEX、实时追踪。状态栏显示服务器、路径、大小、编码、换行、只读/未保存、偏移或已确认行号、加载及连接状态。大文件明确标识只读，保存按钮禁用；普通查看可切换编辑。搜索结果面板虚拟化。快捷键支持 Cmd/Ctrl+S/F、关闭 Tab、跳转；关闭脏文档弹出自定义确认框。错误、权限不足、断线、提交未知状态均明确展示，不伪造成功。

## 12. 安装与数据管理

安装包包含 manifest、icon、lib 托管程序集及依赖、resources、许可证、签名；可选源码，不要求普通用户安装 .NET SDK。使用宿主统一包管理器校验签名、哈希、SDK 与平台兼容性，事务安装及回滚。macOS `~/Library/Application Support/OctoDesk/apps/`，Windows `%LOCALAPPDATA%/OctoDesk/apps/` 下按应用 ID/版本存放；不写入主程序目录或远程服务器。配置按应用全局及 ServerId 隔离，缓存、草稿与日志分开。使用 SDK 路径服务，不硬编码实际路径。日志禁止记录文件正文、密码及令牌。

## 13. 实施阶段

| 阶段 | 交付及退出条件 |
|---|---|
| M0 | 验证 AvaloniaEdit 动态加载、IME、SFTP 64 位随机读取、POSIX rename、权限属性能力；不通过则先解决阻塞 |
| M1 | 独立应用注册、统一窗口、多 Tab、普通只读及编辑、编码与状态管理 |
| M2 | 安全保存、冲突、权限保护、断线恢复；故障注入通过后才开放编辑保存 |
| M3 | 大文件缓存、虚拟化文本、偏移跳转、HEX、索引及超长行保护 |
| M4 | 流式搜索、实时日志、轮转及取消；验证资源释放 |
| M5 | 默认应用离线安装、升级/卸载、迁移、跨平台性能及回归验收 |

每阶段必须有可运行实现及自动化测试，不用模拟成功替代真实 SSH 测试。未完成能力应禁用并说明，不留下静默降级。

## 14. 验收矩阵

平台：Windows x64、macOS Intel/Apple Silicon；服务器：Ubuntu/Debian OpenSSH，另测试不支持 POSIX rename 的 SFTP 服务。记录实际版本、硬件、RTT、带宽、文件数据分布、峰值内存、首屏耗时和传输字节。

| 场景 | 验收目标 |
|---|---|
| 1 MiB 普通文本 | 查看编辑、撤销重做、保存后字节正确 |
| 1/10/100 GiB 文件 | 无全量下载即可首屏及随机跳转；超过 4 GiB 偏移正确 |
| 低延迟网络首屏 | 目标 1 秒内（非保证）；记录冷缓存及已连接条件 |
| 缓存命中滚动 | 目标 60 FPS；记录帧耗时及长帧 |
| 多文档及超长单行 | 缓存及解码预算有效，无 OOM、UI 长时间卡死 |
| 编码边界 | UTF-8/16、GB18030、CRLF 跨块、混合换行、无末尾换行、非法字节 |
| 保存故障 | 上传中断、磁盘满、权限不足、目标变化、提交断线；不得静默破坏原文件 |
| 链接及元数据 | 符号/硬链接、ACL/xattr、属主、目录权限、无安全替换能力 |
| 实时日志 | 24 小时压力测试，内存无持续线性增长，轮转/截断可识别或提示缺口 |
| 搜索 | 跨块匹配、无结果、取消、输出超限、特殊路径及命令注入测试 |
| 生命周期 | 多服务器同名文件隔离、Tab 分离、重连、关闭、升级及卸载不丢未保存内容 |
| 安全 | 不泄漏凭据/正文，不执行文件控制字符，不自动提权 |

## 15. 决策与待验证事项

已采用统一 TextEditor.octoapp、独立引擎、共享 SDK；不再单独分发 FileViewer.octoapp。本文中的接口名、manifest 字段、缓存和大小阈值为设计建议，需与现有应用平台实际契约核对。动态程序集加载、AvaloniaEdit 输入法及大文档表现、SSH.NET 异步/取消、服务器属性保护、原子替换与远端任务取消均尚未实际验证。若安全保存条件不满足，第一版应保留只读能力而非降低安全标准。主技术方案、应用平台文档、AGENTS.md 与 SKILL.md 需后续同步；本次不修改这些文件。
