# OctoDesk 应用程序平台完整技术方案

版本：2.0｜状态：待实施｜面向 Codex｜替代旧版静态扩展规范中有关发布、注册及安装的规定

## 1. 产品目标与决策

OctoDesk 是宿主机上的远程桌面应用运行平台，不是远程 Linux 软件包管理器。C#、.NET 10 LTS、Avalonia 原生 UI、SSH.NET 公共服务；Windows x64、macOS Intel/ARM64。Ubuntu/Debian 优先。无 WebView、HTML、远端 Agent、额外服务端端口或强制云账号。应用一次安装，对所有现有及未来服务器可见；按服务器/工作区独立运行。所有业务窗口、对话框、文件选择器使用统一自定义 UI；系统强制安全提示除外。

系统核心不可卸载；必要内置应用可继续静态注册；默认分发应用采用独立包，由主程序首次启动自动安装。图片查看器为第一个默认包，可卸载、独立升级；用户卸载后不得在下次启动或主程序升级时自动重装。第三方可信应用采用同一安装协议。默认应用不等于核心组件，也不等于每台服务器安装一次。

第一版正式运行格式为托管程序集；源码开发模式支持外部 SDK 构建；不内置任意源码编译器，不开放不可信同进程代码。后续独立进程和真正沙箱是单独里程碑，不以权限声明冒充安全隔离。

## 2. 工程分层与依赖

保留现有 v2.1 工程命名，先盘点实际代码，不大规模重命名。建议新增：

```text
src/
  OctoDesk.App/                       # 组合根
  OctoDesk.Core/                      # 公共领域模型
  OctoDesk.Infrastructure/            # SSH.NET、SQLite、凭据
  OctoDesk.Desktop/                   # Shell、窗口、Dock、Tab
  OctoDesk.Applications.Abstractions/ # 稳定 SDK 契约
  OctoDesk.Applications.Runtime/      # 加载、实例、生命周期
  OctoDesk.PackageManager/            # 安装、更新、恢复、签名
  OctoDesk.UI.Shared/                 # 主题及公共控件
  OctoDesk.Applications.Security/     # 信任、授权、审计
sdk/                                  # NuGet 发布、模板、文档
apps/OctoDesk.Apps.ImageViewer/        # 独立构建，不由宿主直接引用
tools/OctoDesk.Cli/
tests/
```

Runtime 不引用具体应用；应用只引用 SDK 和声明的依赖；禁止 Apps 互引、直接 SSH.NET、全局 IServiceProvider、直接读取凭据库。Host 提供公共服务和窗口容器。SDK 对外只发布稳定契约及必要 UI 组件，不暴露内部实现。CI 通过架构测试阻止反向依赖。

## 3. 安装包规范

`.octoapp` 为 ZIP，UTF-8 路径；文件布局：

```text
manifest.json
icon.png
lib/ImageViewer.dll
lib/ImageViewer.deps.json
lib/其他私有依赖.dll
runtimes/win-x64/native/...
runtimes/osx-x64/native/...
runtimes/osx-arm64/native/...
resources/...
LICENSE
integrity.json
signature.json
src/                 # 可选，仅供阅读或开发模式
```

Manifest 示例（字段为拟定契约）：

```json
{
  "schemaVersion": 1,
  "id": "com.withqq.octodesk.imageviewer",
  "name": "图片查看器",
  "version": "1.0.0",
  "publisher": "withqq",
  "entry": {"type":"dotnet-assembly","assembly":"lib/ImageViewer.dll","class":"ImageViewer.Application"},
  "sdkRange": ">=1.0.0 <2.0.0",
  "hostRange": ">=1.0.0 <2.0.0",
  "platforms": ["win-x64","osx-x64","osx-arm64"],
  "permissions": ["filesystem.read","filesystem.download"],
  "fileAssociations": [".jpg",".jpeg",".png",".bmp",".webp",".gif"],
  "supportsMultipleInstances": true,
  "icon": "icon.png"
}
```

版本使用 SemVer 2.0；AppId 小写反域名且稳定，发布者身份由可信密钥绑定而非 manifest 自称。入口路径必须在包内；类必须实现 SDK 接口。schema 不支持则拒绝。默认应用身份来自宿主签名的默认包清单，不接受第三方自行声明 system。第一版禁止应用间安装依赖；私有 NuGet 依赖随包提供，宿主共享 SDK/Avalonia 版本不得重复打包。未来才引入依赖求解。

完整性协议：integrity.json 列出除自身和 signature.json 外所有文件的规范相对路径、字节长度、SHA256，按 ordinal 排序；拒绝额外文件和重复路径。signature.json 记录算法、keyId、签名；建议 ECDSA P-256/SHA256，签署 integrity.json 原始 UTF-8 字节（签名编码固定为 IEEE P1363，Base64），验证前不重新序列化。仓库另记录整个 ZIP SHA256。签名不等于代码安全。限制包压缩/展开大小、文件数、深度，拒绝绝对路径、..、链接、大小写碰撞、Windows 保留名及特殊文件；流式解压，检查真实写入大小，防 ZIP bomb。初始上限 256 MiB 压缩、1 GiB 展开、10000 文件，可按可信应用策略调整。

## 4. SDK 与应用运行契约

以下为设计草案，需与现有 Workspace/Session 类型合并，不复制模型。

```csharp
public interface IOctoApplication : IAsyncDisposable
{
    ValueTask InitializeAsync(IAppGlobalContext context, CancellationToken ct);
    ValueTask<IAppInstance> CreateAsync(AppLaunchRequest request,
        IAppInstanceContext context, CancellationToken ct);
}
public interface IAppInstance : IAsyncDisposable
{
    Guid InstanceId { get; }
    Avalonia.Controls.Control CreateView();
    ValueTask<bool> CanCloseAsync(CancellationToken ct);
    ValueTask SetVisualSuspendedAsync(bool suspended, CancellationToken ct);
}
public sealed record AppLaunchRequest(string AppId, Guid ServerId,
    Guid WorkspaceId, Guid SessionId, Guid InstanceId, RemoteFileReference? File);
```

全局上下文只提供应用配置、日志、主题、受控注册；实例上下文提供绑定服务器的 IRemoteFileSystem、IRemoteCommandService（需授权）、ITransferService、IWindowService、IAppStorage、INotificationService、IApplicationService。每次调用校验会话租约、认证主体、能力及撤销状态；不接受应用任意替换 ServerId。远程路径保持 Linux 语义。重连由宿主更新绑定的会话租约，不从当前 Tab 推断目标。应用不得自行关闭共享 SSH。

生命周期：安装元数据 Registered → 首次加载 Loaded → 实例 Creating → Running ↔ VisualSuspended → Closing → Disposed；失败 Faulted。每版本一个加载上下文，实例独立 scope/CTS；关闭前 CanClose，拒绝则不关闭；释放流、订阅、任务、视图及租约。Tab 拆分/合并保持实例 ID 和业务状态，必要时重建视图；最小化只暂停不必要渲染。全局传输不随实例关闭。所有 UI 访问按 Avalonia Dispatcher 契约执行。

## 5. 动态加载与跨平台

使用 collectible AssemblyLoadContext + AssemblyDependencyResolver，明确共享 SDK、Avalonia 及宿主 UI 契约程序集来自 Default context，校验版本；私有依赖从包内解析，禁止任意路径探测。原生库按 RID 选择并校验；禁止修改主程序签名包。入口类型校验后实例化。注册阶段只读元数据，不执行应用代码。首次启动才加载程序集。禁止 NativeAOT/激进 trimming 作为未验证的动态插件宿主发布方式；优先普通 CoreCLR 自包含发布，验证单文件发布与资源解析后再决定。

卸载先阻止新实例，协调所有工作区关闭，解除事件、资源、样式、线程及缓存引用，再调用 Unload；WeakReference 验证回收仅用于诊断。不能保证立即卸载，Windows 文件占用或原生库未释放时标记 PendingRestart，重启后清理。升级允许先下载新版本，默认所有旧实例关闭后切换；不同时混用版本及共享数据迁移。macOS Hardened Runtime/library validation、签名公证和第三方原生库兼容性必须实测，不默认关闭安全保护。

## 6. 存储与全局注册

macOS `~/Library/Application Support/OctoDesk/`，Windows `%LOCALAPPDATA%/OctoDesk/`，Linux 后续遵循 XDG。当前 OS 用户级全局，不是所有 OS 账号共享。

```text
DataRoot/
  apps/<appId>/<version>/
  app-data/<appId>/global/
  app-data/<appId>/servers/<serverId>/
  apps.json
  apps.lock.json
  registry.db
  repositories/
  trusted-publishers/
  packages/
  staging/
  journal/
```

缓存、日志使用平台标准目录；凭据仅系统 Keychain/Credential Manager。IAppPathService 统一路径，应用只获得自己的存储接口。服务器删除不卸载应用，清理该服务器数据须确认。支持自定义根目录作为后续功能：关闭实例、复制校验、切换配置、回滚；跨卷不能假定原子 rename。应用安装目录与数据分离，不写 OctoDesk.app 内部。

Registry 全局维护包版本、状态、启用、默认关联、实例索引；所有桌面订阅同一版本化快照。实例键包含 WorkspaceId/InstanceId；业务数据按 ServerId 及认证安全域隔离。安装后所有桌面刷新；新增服务器自动读取注册表。服务器能力不足显示不可用原因，不重复安装。

## 7. PackageManager 事务与默认应用

状态：Resolving → Downloading → Verifying → Staging → Committing → Installed；失败 Failed/Rollback，卸载或升级可 PendingRestart。单写入锁覆盖 GUI/CLI/多进程；网络下载在锁外可并行，提交前重新校验计划。下载到随机临时文件，限制大小、超时、重定向，验证哈希与签名；不执行安装脚本。staging 与 apps 同卷，验证后移动到版本目录。版本目录不可变，禁止原地覆盖 DLL。

SQLite 是本地提交权威：事务写入安装版本、期望清单、锁定数据、默认应用 tombstone、generation；文件系统与 SQLite 无跨资源原子事务，使用持久 journal 记录准备/移动/提交阶段，启动时根据数据库 generation 恢复或清理孤儿目录。apps.json/lock 为可重建的原子替换快照，带相同 generation；导出从一致数据库快照生成。崩溃注入覆盖每个边界。旧版本保留一份作为建议默认；配置迁移前备份，回滚须检查数据 schema，不能只回滚 DLL。

宿主发布物附带签名 default-apps.json 及图片查看器 .octoapp（放在只读分发资源中）；首次启动走同一 PackageManager 离线安装，不需要网络。已安装版本不被低版本覆盖；用户卸载记录 tombstone；用户主动恢复默认应用才清除。默认包失败不阻塞 SSH 桌面，应用中心提供重试。宿主升级先检查 SDK 兼容性，不能运行的包标记不兼容并提示。

## 8. 仓库、版本及迁移

仓库 index.json 仅作发现，版本记录含 appId、version、host/sdk range、RID、下载 URL、大小、SHA256、publisherKeyId；索引采用签名及有效期/单调版本，防回滚，HTTPS 不代替签名。初期 GitHub Releases + 静态索引，无需后台。多仓库按显式来源绑定，禁止同名包自动跨仓库替换。私有仓库凭据独立保存；URL 禁止嵌入 token，默认禁止 file:// 和本地网络地址，私有源需明确配置。密钥轮换/撤销需受信任的更新链，离线时明确撤销信息时效。

```json
{"schemaVersion":1,"applications":{"com.withqq.octodesk.imageviewer":{"version":"^1.0.0","repository":"official","enabled":true}}}
```

apps.json 描述需求，apps.lock.json 锁定实际版本、来源、发布者密钥 ID、各 RID 或 any 的 URL/大小/SHA256。初期只支持固定版本及明确实现的 ^/~ 范围；不静默选择预发布版本。锁定恢复默认精确版本；跨平台使用同版本对应 RID 的已验证元数据，缺失则提示。版本下架、离线、本地包无 URL 时需要原包或明确选择替代版本。

`.octoprofile` ZIP 含 profile.json、apps.json、apps.lock.json、file-associations.json、可选脱敏配置及离线包。导入先预览差异，默认合并不删除现有应用，替换模式须确认；新仓库/发布者重新确认信任，权限重新授权；禁止携带 SSH 密码、私钥、token。迁移不是服务器备份；服务器配置另行导出。批量恢复逐包提交并报告失败，可重试，不能宣称全部成功。无网络仍可从离线包恢复。

## 9. 安全边界与第三方生态

同进程 DLL 可访问宿主权限范围内的文件、网络、内存，Manifest 权限只约束 SDK 调用，不是沙箱。第一版只允许官方签名及用户明确认可的可信开发者代码，开发模式显著标识；签名身份不保证无恶意。权限新增需重新确认；禁止自动 sudo、直接凭据访问、未经授权远程命令。应用中心显示信任来源和风险。不能宣称对任意第三方代码安全隔离。

未来独立 AppHost 进程 + OS 沙箱 + 受控 IPC，宿主代理远程文件和命令，按实例能力令牌、资源配额、撤销及审计。独立进程本身不够；Windows/macOS 沙箱和虚拟窗口 UI 采用宿主渲染协议或经验证的其他原生方案，不假定跨进程 Avalonia Control 可直接嵌入。未完成隔离前不开放不可信应用市场。

## 10. 开发者工具与源码

SDK NuGet：OctoDesk.SDK.Abstractions、OctoDesk.SDK.UI、OctoDesk.SDK.Testing；模板和示例独立发布。开发者可使用 C# + AXAML 或纯 C# UI，引用锁定 SDK，dotnet build 后打包。CI 生成各 RID 产物、许可证清单、签名和校验值。正式安装不要求用户安装 SDK。源码可随包或 Git 仓库发布，默认不编译；源码与二进制一致性需可复现构建验证。

开发者模式支持显式选择可信源码目录，使用本机已安装 SDK 在独立构建进程构建，显示 restore/build 日志，生成同样的 .octoapp，再走安装流程；MSBuild/NuGet 任务可执行任意代码，独立构建进程不是沙箱，不自动构建陌生源码。未来受限纯 C# Roslyn 编译另行评估，AXAML 编译仍需完整工具链。预留 dotnet-source/script/process 类型，第一版不支持的类型明确拒绝。

CLI 拟定：`octodesk app require/remove/update/install/list/verify/export/import`，`octodesk dev build/pack/validate`。GUI 与 CLI 共用 PackageManager，CLI 不直接修改 registry.db。签名私钥仅发布者持有，不随 SDK 分发。

## 11. 应用中心与文件关联

全局应用中心：已安装、默认应用、更新、本地安装、仓库、权限、存储、导入导出、诊断。安装确认展示来源、签名、权限、平台及版本；升级展示变更，卸载协调所有实例及任务，允许保留配置。应用安装后 Launcher/Dock 实时刷新。所有界面自定义窗口，主题 DynamicResource，品牌 #3478F6、主按钮 #2563EB、深色强调 #83B0FF。

FileAssociationService 依据用户全局默认、可用应用、默认分发关联选择；扩展名只是路由，应用验证内容。文件管理器只提交 RemoteFileReference，不直接引用应用。禁用/卸载清理失效关联并显示打开方式；用户自定义关联不得被升级覆盖。应用间仅类型化请求和事件，不共享 ViewModel。

## 12. 实施顺序与验收

M0：最小 DLL + AXAML 动态加载、SDK 类型身份、依赖隔离、资源卸载、三 RID 签名发布、跨窗口迁移；记录实际结果。M1：Registry/Runtime/SDK/生命周期与现有静态模块适配。M2：包格式、签名、事务安装、卸载、默认包离线安装；签名验证必须在首次动态执行之前完成。M3：图片查看器独立包及真实 SSH 测试。M4：仓库、升级回滚、锁定清单、迁移、应用中心。M5：CLI、模板、可信开发者发布。M6：不可信应用隔离验证后再开放市场。

验收：不重新编译宿主即可安装新应用；三平台安装/升级/卸载；默认包离线安装及卸载不复活；两服务器同路径不串数据；Tab 切换/拆分保持实例；签名错误、路径穿越、ZIP bomb、SDK 不兼容拒绝；升级关闭被拒绝不切换；崩溃注入恢复；锁定版本跨平台恢复；无源包明确失败；凭据不出现在导出及日志；应用关闭不影响 SSH 和全局任务。记录实际内存、启动时间及资源释放，不以模拟 UI 代替真实测试。

## 13. Codex 执行要求

先读取实际工程、AGENTS.md、SKILL.md、v2.1 技术/UI 方案、配色及拖拽规范，提交差异与迁移计划。本文替代旧静态扩展规范中关于发布安装的冲突条款，其余公共窗口、会话及安全约束保留。接口、版本、配额及签名协议为拟定设计，尚未编译或实机验证。不得声称已实现；不得绕过 macOS 安全机制；不得为图片查看器创建第二套运行框架。采用后同步主技术方案和开发规范。
