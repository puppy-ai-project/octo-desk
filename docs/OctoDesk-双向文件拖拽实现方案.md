# OctoDesk 双向文件拖拽实现方案

版本：1.0｜适用于 v2.1 技术体系｜面向 Codex 实施

## 1. 目标与约束

- 本地 Finder / Windows Explorer 与远程文件管理器之间双向拖拽，支持单文件、多文件、目录及大文件。
- 主体使用 C#、.NET 10 LTS、Avalonia、SSH.NET；所有应用窗口自定义，不使用 HTML、WebView。
- 统一 SFTP 传输，不调用外部 scp，不安装远端 Agent，不新增服务端端口。
- 复用已授权的 SSH 认证信息；SftpClient 可使用独立连接，不假定与 ShellStream 共用 TCP。认证失效时明确提示，不承诺绕过 MFA。
- 默认复制，绝不因系统拖拽返回 Move 而删除源文件。

## 2. 总体架构

```text
Avalonia FileManager / Desktop / Server Tabs
    ├─ LocalDropController（本地拖入）
    ├─ RemoteDragController（远程拖出）
    └─ InternalDragController（应用内部拖拽）
              ↓
DragCoordinator / TransferManager / SessionManager
              ↓
IRemoteFileService → SSH.NET SFTP
              ↑
INativeFileDragService
    ├─ Windows：OLE IDataObject / IStream
    └─ macOS：AppKit NSFilePromiseProvider
```

业务层与平台桥接分离。平台层只负责系统拖拽协议、生命周期和本地目标交付，不自行维护 SSH 密码。传输任务独立于窗口、Tab 和拖拽对象的可见状态。

## 3. 本地拖入服务器

1. Avalonia 启用目标控件的 DragDrop，处理 DragEnter、DragOver、DragLeave、Drop；按实际锁定版本选择文件数据传输 API（新版 DataTransfer/StorageProvider，避免依赖已废弃 API）。
2. 从系统数据对象提取文件或目录，验证可读性；非本地存储项使用其读取流或明确提示不支持，不假定所有项都有本地路径。
3. 命中目录图标时目标为该目录；命中空白区时为当前目录；虚拟桌面使用已配置的远程目录（默认用户主目录）。悬停 Tab 可切换，但不得直接写入未知目录。
4. Drop 时固定 sessionId、目标绝对路径及源清单；异步扫描目录、检测冲突、权限和空间，确认后进入全局任务中心。
5. 使用 SFTP 流式上传，先写同目录唯一临时文件，验证后重命名；目标存在时按明确冲突策略处理，不假定服务器支持原子覆盖。
6. 完成后刷新对应服务器目录，不影响其他 Tab。

目录递归默认不跟随符号链接，避免循环与越界；空目录也要创建。扫描期间总大小未知时显示计算中。

## 4. 远程拖出：虚拟文件机制

拖动时只准备远端文件元数据，不预下载完整内容。目标程序接受拖拽并请求内容后才开始传输；目标可能提前请求数据，因此不能将鼠标释放作为唯一启动条件。

```text
选择远程文件 → 固定远程清单及会话租约 → 注册原生拖拽数据
→ 目标请求内容 → SFTP 流式读取 → 平台交付 → 完成/失败/取消
```

拖拽清单至少包含 sessionId、远端绝对路径、相对路径、文件名、类型、大小、修改时间及可用的身份信息。拖拽后不得因切换 Tab 改变源服务器。开始读取前重新检查源文件是否变化；发现变化则失败或要求重新发起。

## 5. macOS 实现

使用 AppKit NSFilePromiseProvider 和 NSFilePromiseProviderDelegate，配合 NSDraggingItem、NSDraggingSession。C# 主体通过 Objective-C 互操作或小型原生桥接调用 AppKit；桥接不承担 SSH 逻辑。

关键代理接口（Swift 签名仅用于说明系统契约）：

```swift
func filePromiseProvider(_ provider: NSFilePromiseProvider,
                         fileNameForType fileType: String) -> String
func filePromiseProvider(_ provider: NSFilePromiseProvider,
                         writePromiseTo url: URL,
                         completionHandler: @escaping (Error?) -> Void)
```

- 提供准确的文件名与 UTType；通过原生 NSView 发起拖拽，验证 Avalonia 指针事件与 AppKit 事件的桥接。
- Finder 接受文件承诺后，回调提供写入目标 URL；以实际回调 URL 为准，不推测 Finder 当前目录，不重复拼接文件名。
- 在后台队列通过 SFTP 写入目标，遵守系统授予的访问范围；若允许，在同目录使用临时文件并提交，否则按文件承诺契约写入并处理失败残留。
- completionHandler 必须且只能调用一次；成功须在内容完整写入并关闭流后报告。失败返回 NSError。
- 多文件使用多个 promise；目录承诺需验证 Finder 对目录类型和递归写入的支持。未验证前提供显式下载入口。
- 保持 provider、delegate、回调及会话租约存活至传输结束；处理应用退出、取消、权限拒绝。
- AppKit UI 调用在主线程；网络和磁盘 IO 不阻塞主线程。验证 Intel 与 Apple Silicon 打包、签名和权限行为。

## 6. Windows 实现

使用 OLE Drag & Drop，提供 COM IDataObject、IDropSource，通过 DoDragDrop 发起系统拖拽。仅允许 DROPEFFECT_COPY。

| 格式 | 用途 |
|---|---|
| CFSTR_FILEDESCRIPTORW（FileGroupDescriptorW） | FILEGROUPDESCRIPTORW / FILEDESCRIPTORW，文件名、大小、属性、时间 |
| CFSTR_FILECONTENTS（FileContents） | 按 FORMATETC.lindex 提供对应文件内容，TYMED_ISTREAM |
| CFSTR_PREFERREDDROPEFFECT | 声明复制意图 |

- 实现 IDataObject.QueryGetData、GetData、EnumFormatEtc 等必要契约；校验格式、索引、TYMED、DVASPECT，正确释放 STGMEDIUM 与 COM 引用。
- Explorer 请求文件流后自行创建目标文件并写入磁盘。OctoDesk 通常不知道目标绝对路径，不读取 Explorer 窗口信息，不猜测鼠标位置。
- IStream 支持 Read、Seek、Stat 等目标需要的操作；使用 SFTP 可定位读取流或按偏移重新打开读取，支持重复请求、独立游标和 64 位文件长度。Clone 等能力按契约实现或明确返回不支持。
- 不将整份文件读入内存，不以空文件冒充成功；远端读取错误映射为合适 HRESULT，区分 EOF 与传输失败。
- OLE 初始化和拖拽在合适的 STA 线程执行；DoDragDrop 可能进入嵌套消息循环。验证 IDataObjectAsyncCapability 的异步协商；不能假定所有接收方支持异步，不能承诺所有目标均不阻塞。
- IStream.Read 是同步 COM 契约，可在独立 IO 层按需读取并有限预取，避免在 Avalonia UI 线程等待网络或造成 STA 死锁。
- 多文件按 lindex 映射；目录使用相对路径描述符及目录属性，验证 Explorer 兼容性、空目录和名称长度限制。
- DoDragDrop 返回成功不代表所有内容已经落盘。分别记录流交付完成与目标最终写入状态；无法确认目标落盘时不得宣称已校验本地文件。

## 7. 共用 C# 接口建议

以下为架构接口草案，不是已验证的第三方 API 签名。

```csharp
public sealed record RemoteDragItem(
    string SessionId, string RemotePath, string RelativePath,
    bool IsDirectory, long? Size, DateTimeOffset? ModifiedAt);

public interface IRemoteFileReader
{
    Task<Stream> OpenReadAsync(RemoteDragItem item, CancellationToken ct);
}

public interface INativeFileDragService
{
    Task StartCopyDragAsync(IReadOnlyList<RemoteDragItem> items,
                            CancellationToken ct);
}
```

原生拖拽所需窗口句柄、鼠标事件及平台上下文由平台适配层补充。StartCopyDragAsync 的返回不作为文件传输成功依据。读取流必须明确是否可 Seek，独立管理连接租约及释放。SSH.NET 具体异步 API 和线程安全约束以锁定版本实测为准；不要在多个线程无保护共享同一 SftpClient。

## 8. 传输任务与资源控制

状态：Preparing → AwaitingTarget → Transferring → Verifying/Delivering → Completed / Failed / Cancelled / OutcomeUnknown。

- 单任务缓冲区建议 256 KiB–1 MiB（可调初值），全局限制并发与总内存；网络读取按消费者速度背压。
- 文件大小使用 long，支持超过 4 GiB；任务中心显示真实字节数、速度和可计算的 ETA。
- Windows 进度需区分重复读取与实际文件覆盖范围，不把重复请求累计成超过 100%。
- 关闭窗口或切换 Tab 不释放仍被任务持有的会话；关闭最后窗口时提示继续后台、取消或返回。
- 断线后不盲目续传；检查源版本、偏移、目标状态。系统拖拽流失败时可能需要重新拖拽，普通下载任务可另行支持断点续传。
- macOS 可在有权限时校验本地文件；Windows 虚拟流通常只能校验交付字节或流摘要，不能保证目标最终落盘完整性。
- 取消时释放网络流和 COM/ObjC 对象；仅清理本任务创建且确认归属的临时文件。Windows 目标残留由接收方管理，提示用户检查。

## 9. 安全与冲突处理

- 禁止路径穿越、绝对相对路径、NUL、非法名称；Windows 保留名称、尾随点/空格及大小写冲突需要检测并明确重命名策略。
- 不跟随远端符号链接进行递归；对链接提供明确提示。目录树深度和文件数量设上限或分批处理。
- 本地拖入远端时覆盖必须由用户选择；远端拖出时优先尊重 Finder/Explorer 的冲突处理，不擅自覆盖现有文件。
- 不自动 sudo、不修改 sshd 配置、不绕过沙箱或系统权限。SFTP 不可用时禁用拖拽并解释原因；SSH Exec 兼容另行设计，不静默降级。
- 验证 SSH 主机指纹；凭据仅在授权范围内复用，持久化使用 Keychain/Credential Manager，不写明文日志。

## 10. UI 交互规范

- 拖入显示目标主机、目录及复制标识；不可写或未知目标显示禁止状态。
- 拖出显示文件名/数量及系统复制光标；实际开始传输后在全局任务中心显示进度。
- 自定义应用弹窗、菜单、确认框；Finder/Explorer 自身的系统冲突提示不属于 OctoDesk 可控窗口。
- 内部跨服务器拖拽走独立 SFTP 中继任务，不触发系统虚拟文件下载；通过有界缓冲区边读边写。
- 不支持虚拟文件的第三方目标，提供显式“下载到…”入口。可选临时目录兼容模式必须由用户明确触发，不默认预下载大文件。

## 11. M0 技术验证与实施顺序

| 阶段 | 交付 |
|---|---|
| M0 | 两个平台自定义窗口接收真实文件；Finder promise 与 Explorer IStream 最小原型；记录版本、线程及生命周期行为 |
| M1 | 本地单文件、多文件、目录上传；统一任务中心与冲突处理 |
| M2 | 远程单文件原生拖出、进度、取消、断线、会话租约 |
| M3 | 多文件、目录、大文件、跨窗口与跨服务器拖拽 |
| M4 | 兼容性、性能、签名打包、错误恢复及回归测试 |

以上为本功能子阶段，不替换主技术方案的 M0–M5 总体里程碑。

## 12. 验收矩阵

- macOS Intel / Apple Silicon、Windows x64：真实 Finder/Explorer 与桌面双向拖拽；自定义无边框窗口、不同 DPI、多显示器。
- 文件：0 字节、中文/Unicode、空格、同名、多文件、空目录、嵌套目录、超过 4 GiB 文件；校验 SHA256（可获得目标时）。
- 验证 Windows 随机 Seek、重复 GetData、提前释放流、同步/异步目标；验证 macOS 回调 URL、completionHandler 一次性调用、目标权限。
- 取消拖拽、传输中取消、网络断开、源文件变更、目标空间不足、权限不足、关闭窗口、切换 Tab、退出应用。
- 验证无重复密码提示（认证仍有效时）、无完整预下载、内存有界、UI 可响应、源文件未删除。
- 记录真实传输速度、峰值内存、失败原因与平台差异；未通过测试的能力不得标记为已支持。

## 13. 给 Codex 的实施要求

先完成 M0 原型并提交真实测试记录，再确定平台桥接库及正式 API。优先 C#，仅在必要时引入小型原生桥接，记录许可证、构建和签名方式。不得通过监控鼠标坐标、读取其他应用窗口标题、模拟键鼠或预下载完整文件来冒充虚拟文件拖拽。不得以静态 UI 或模拟数据替代真实 SSH 测试。

本方案为独立功能设计，尚未修改 v2.1 四份主文档。原生桥接、目录承诺、Windows 异步拖拽及目标兼容性均为待验证项，不代表已经实现。
