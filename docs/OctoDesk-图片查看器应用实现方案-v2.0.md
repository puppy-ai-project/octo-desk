# OctoDesk 图片查看器实现方案

版本：v2.0 | 状态：待实施 | 第一个系统默认独立应用包

## 1. 定位与范围

图片查看器是独立应用模块，遵循《OctoDesk-应用程序平台完整技术方案-v2.0.md》。使用 C#/.NET 10 LTS、Avalonia/AXAML、Skia 渲染后端，必要时使用 SkiaSharp 解码；通过公共 SFTP 服务读取远程文件，不直接引用 SSH.NET 客户端，不使用 WebView、不调用宿主机默认查看器、不要求服务器安装任何工具。第一版以签名 .octoapp 随主程序分发，首次启动由 PackageManager 离线安装，可信同进程动态加载；不直接引用宿主或由宿主静态注册。

第一版支持 JPEG、PNG、BMP、WebP、GIF 首帧（实际解码能力以测试为准）；双击打开、打开方式、上一张下一张、缩放、平移、旋转、适应窗口、原始像素、虚拟桌面内全屏、图片信息、下载、多实例。动画、SVG、HEIC、TIFF、AVIF、超大图分块放后续；不支持格式明确提示。旋转仅改变视图，不修改远程文件。

## 2. 模块目录

```text
Applications/OctoDesk.Apps.ImageViewer/
  OctoDesk.Apps.ImageViewer.csproj
  ImageViewerApplication.cs
  manifest.json
  icon.png
  Views/ImageViewerView.axaml
  ViewModels/ImageViewerViewModel.cs
  Controls/ImageViewportControl.cs
  Services/RemoteImageLoader.cs
  Services/ImageDecoder.cs
  Services/ImageCache.cs
  Services/ImagePrefetchService.cs
  Services/ImageNavigationService.cs
  Models/ImageMetadata.cs
  Models/ImageViewerState.cs
  Resources/
  Settings/
tests/OctoDesk.Apps.ImageViewer.Tests/
```

模块负责图片专用 UI、解码、导航、缓存策略、渲染及状态；公共层负责远程流、会话、磁盘缓存目录、全局传输、主题和窗口。文件管理器不得直接引用本模块。缩略图可由模块提供公共契约的 IThumbnailProvider，Runtime 注册后供文件管理器调用；不要让文件管理器引用解码器实现。

## 3. 注册与打开流程

Manifest ID：com.withqq.octodesk.imageviewer；名称：图片查看器；能力：filesystem.read（下载委托全局传输服务并由用户选择本地目标）；支持多实例；扩展名 .jpg/.jpeg/.png/.bmp/.webp/.gif。可在启动台显示，直接启动时提供自定义远程文件选择器。

```text
FileManager → OpenFileAsync(RemoteFileReference)
 → FileAssociationService → ApplicationRuntime
 → ImageViewerApplication.CreateAsync
 → 自定义虚拟窗口宿主 + ImageViewerViewModel
 → RemoteImageLoader → 公共远程文件服务 → SFTP
 → ImageDecoder → ImageViewportControl
```

请求必须包含 WorkspaceId、SessionId、远程路径；禁止通过当前活动 Tab 推断服务器。打开窗口先显示文件名和加载状态，后台查询元数据并读取内容。源文件不存在、权限不足、连接中断、格式错误分别提示；失败可重试，禁止显示上一张图片冒充当前文件。

## 4. UI 设计

采用统一自定义窗口框架，不创建系统业务窗口。标题栏显示图片名、应用图标、最小化/最大化/关闭；工具栏提供前后导航、缩放、适应、100%、旋转、下载、全屏；画布使用中性深色 #171B24，透明图片可切换棋盘格；底部状态栏显示实际宽高、格式、文件大小、缩放比例、序号及加载状态。主题通过 DynamicResource，品牌 #3478F6，主按钮 #2563EB，深色强调 #83B0FF。全屏默认在当前虚拟桌面内最大化，宿主机全屏另由桌面框架管理。所有控件支持焦点和键盘访问。

快捷键：左右键切图，+/- 缩放，0 适应窗口，1 原始像素，R 顺时针旋转，Esc 退出查看器全屏；不抢占文本输入和宿主全局快捷键。鼠标滚轮以指针为中心缩放，左键拖动平移，释放或失去捕获后结束拖动。支持高 DPI 和窗口尺寸变化；手动缩放后窗口调整保持中心，适应模式则重新计算。

## 5. 加载与解码管线

1. 获取远程 stat（大小、mtime、类型），拒绝非普通文件或超限文件；符号链接按公共文件服务策略处理。
2. 分配可取消加载任务，先读取有限头部或使用受控 seekable 流检查格式、尺寸；头部解析本身也必须有读取上限。
3. 小压缩文件使用有界内存缓冲，大文件流式写入私有临时缓存；不假设所有解码器支持非 seek 流。写入 .partial，成功后在同目录提交；失败/取消清理。
4. 使用 SKCodec 等受支持 API 获取尺寸及方向，验证像素数、预计解码字节数和实际分配；按预算选择完整或降采样解码。解码能力和降采样比例依格式而异。
5. EXIF 方向（含镜像）统一处理，用户旋转独立叠加；保留原始宽高及实际解码尺寸。
6. 在后台解码，UI 线程仅发布结果及渲染；如创建 Avalonia 图像资源有线程约束，按实际 API 调度。旧请求结果不得覆盖新请求。

接口草案：

```csharp
public interface IImageLoader
{
    Task<IImageLease> LoadAsync(RemoteFileReference file,
        ImageLoadOptions options, CancellationToken ct);
}
public interface IImageLease : IDisposable
{
    ImageMetadata Metadata { get; }
    Avalonia.Media.IImage Image { get; }
}
```

租约持有解码图像资源；缓存淘汰只能释放无引用条目。切换图片时先替换渲染引用，再安全释放旧租约；不得在渲染线程仍使用时 Dispose。直接 Skia 绘制需明确 GPU/CPU 资源所有权，避免重复 Bitmap 转换。

## 6. 缓存与网络策略

以下为初始建议值，必须经 M0 压测调整，不是已测性能指标。

| 参数 | 初始值 |
|---|---|
| 单个压缩文件内存阈值 | 10 MiB |
| 压缩内存缓存总预算 | 128 MiB |
| 解码缓存预算 | 256 MiB（含在用租约计量） |
| 磁盘缓存预算 | 512 MiB |
| 单文件自动读取上限 | 256 MiB，超限提示 |
| 单图完整解码预算 | 128 MiB |
| 最大原始像素数 | 100 MP，超限拒绝或经验证降采样 |
| 并发加载 | 全局 2，交互优先 |
| 相邻预取 | 前后各 1 张，可关闭 |

预算应在分配前预留，计入解码临时缓冲和 GPU 副本估算；无法满足则降采样、淘汰未引用资源或拒绝，不能仅靠事后 LRU。RGBA 8K 约 126.6 MiB，12000×12000 约 549 MiB。使用 checked 64 位算术计算宽×高×每像素字节，防止溢出。解码库可能有不可控临时分配，同进程无法提供绝对内存隔离；必要时拒绝危险格式或后续隔离解码进程。

缓存键包含服务器稳定标识、认证主体/会话安全域、远程原始路径、大小、mtime、解码规格及方向版本。大小和 mtime 并非强内容标识，手动刷新必须绕过缓存；读取前后 stat 变化则丢弃结果，仍不能保证远程文件一致性快照。默认磁盘缓存仅当前进程使用，退出清理，启动清理遗留临时文件；持久缓存须用户主动开启，建议 TTL 24h。私有目录、最小权限、随机文件名，不用远程路径拼接本地路径；禁止记录内容。缓存关闭时仍可在用户同意后使用短期临时文件，或拒绝超出内存预算的文件。普通删除不等于安全擦除。

## 7. 渲染与交互算法

首选自定义 Control.Render(DrawingContext) 绘制已有图像，使用 Avalonia Skia 后端；不因缩放重新下载、重新解码或生成 Bitmap。高质量重采样及直接 Skia 绘制按性能验证决定。渲染只处理视口区域，拖动时可降低采样质量，停止后恢复。透明图片绘制棋盘格，保持比例。

无旋转时指针锚定缩放公式：

```csharp
var imagePoint = (pointer - offset) / oldScale;
var newScale = Math.Clamp(oldScale * factor, minScale, maxScale);
offset = pointer - imagePoint * newScale;
scale = newScale;
```

实际实现统一矩阵：图像坐标 → EXIF/用户旋转 → 缩放 → 平移 → 视口 DIP。先用旧矩阵逆变换求指针对应图像点，再计算新矩阵平移使该点不动；旋转后重新计算包围盒。适应窗口比例取旋转后宽高对应的最小比例。100% 定义为一个原始图像像素对应一个物理屏幕像素（需考虑 RenderScaling）；降采样图若无法提供原始细节，明确显示预览状态，不宣称原始清晰度。缩放范围初始 5%～1600%，适应模式可突破下限以显示全图。平移保留最小可见区域，提供重置视图。

## 8. 导航、取消与状态

同目录图片列表通过公共文件服务枚举，沿用文件管理器排序快照（可通过启动上下文传入），没有快照时采用稳定名称排序。目录巨大时分页或有界枚举，不阻塞首次打开。上一张/下一张默认不循环，删除或改名后刷新列表并明确当前项状态。预取仅在当前图加载成功后执行，慢网或预算不足自动暂停。

每次切图递增 generation 并取消旧 CTS；发布结果前校验 generation、实例未关闭及工作区一致。同步解码可能无法立即取消，应在返回后丢弃过期结果并释放；不得无限 Task.Run。状态包括当前路径、列表位置、缩放模式、矩阵、旋转、加载进度、错误、缓存租约。Tab 切换、最小化暂停预取及不必要渲染；拆分/合并 Tab 保留实例及状态。关闭释放流、CTS、订阅、图像租约；不关闭共享 SSH。断线时已加载图片可继续查看并标明离线，重新加载须等待会话恢复。

## 9. 文件管理器缩略图（第二阶段）

通过 IThumbnailProvider 注册，按可视区域懒加载，规格 128/256px，独立预算和缓存键；默认跳过大文件（初始 5 MiB），用户可关闭。SFTP 没有缩略图协议，生成小图可能仍需下载完整文件；不得进入目录就下载全部图片。滚动取消过期任务，优先当前查看器。失败显示文件类型图标，不重复高频重试。禁止远程执行未经授权的 ImageMagick 等命令。

## 10. 下载与安全

下载按钮调用全局 TransferService，使用原始远程文件而非解码图或缓存预览；目标由统一自定义本地文件选择器确定，冲突默认不覆盖，用户确认后才可替换。传输独立于查看器生命周期。远程文件不可信：验证格式魔数、尺寸、异常元数据、截断及解码错误；不执行嵌入脚本，不自动访问外部 URL，不自动写回 EXIF。未来 SVG 必须禁用外部资源及脚本。依赖版本锁定、许可证审查、及时更新安全补丁。

## 11. 测试与验收

| 类别 | 必须验证 |
|---|---|
| 格式 | 每种首期格式、透明 PNG、EXIF 8 种方向、损坏文件、伪扩展名 |
| 交互 | 指针锚定缩放误差不超过 1 DIP（未触发边界约束时）、旋转、拖动、DPI、适应模式 |
| 网络 | 慢网、断线、权限不足、远程文件变化、快速切换、取消 |
| 隔离 | 两服务器同路径、多实例、Tab 迁移、关闭查看器不影响终端 |
| 资源 | 反复打开关闭、8K、超大尺寸、缓存淘汰、磁盘满、临时文件清理 |
| UI | 浅深主题、自定义窗口、快捷键、加载/失败/离线状态 |
| 平台 | Windows x64、macOS arm64/x64 实机或对应环境验证 |

使用单元测试验证矩阵、缓存键、预算、generation 和导航；真实 SSH 集成测试验证读取、取消和断线；性能测试记录首图时间、下载字节、峰值 RSS、解码耗时、帧耗时及释放后趋势。不能用 mock 代替真实网络验收。目标为常规图片交互接近显示器刷新率，实际阈值按测试设备确定，不承诺未测帧率。

## 12. 实施阶段

M0：确认 Runtime 契约、SFTP 流 seek/取消能力、Skia 解码格式、原生依赖打包、内存预算和 DPI；输出验证记录。M1：独立包安装与动态注册、打开文件、基础查看、缩放/拖动/旋转、状态栏、错误处理。M2：导航、缓存、预取、多实例、下载及生命周期。M3：缩略图、更多元数据及性能优化。M4：动画、更多格式、分块解码（按格式能力单独评估）。每阶段可独立验收。

## 13. Codex 执行约束

先读取统一扩展规范、现有技术/UI 方案、主题配色规范、AGENTS.md、SKILL.md 及实际工程。先完成最小 Runtime、SDK、签名包管理及注册契约，再实现图片模块；不在文件管理器内添加图片查看业务。不得引入第二套 SSH/SFTP、主题、窗口或全局缓存系统。接口和参数为待验证设计，按实际工程适配并说明偏差；不将未验证格式、平台、性能或功能宣称完成。本文不修改原有文件，也不代表代码已经实现。


## 14. 默认应用分发与安装（v2.0 强制增补）

AppId 固定 com.withqq.octodesk.imageviewer，入口 ImageViewer.Application（实际命名须与 manifest 一致）。独立 csproj 以 net10.0 class library 构建，SDK/Avalonia 共享契约不复制到包，私有解码依赖按 RID 打包。使用平台方案第 3 节 manifest、integrity、signature 规范，输出 ImageViewer-1.0.0.octoapp；版本为示例。源代码可另行发布。CI 在 Windows x64、macOS x64/arm64 验证解码依赖、资源 URI、AXAML、签名及动态加载；宿主仅持有签名包资源和默认包清单，不引用图片程序集。

首次启动离线安装到用户数据 apps/<AppId>/<version>/，写入全局注册、apps.json、apps.lock.json；所有服务器启动台自动出现，默认文件关联仅在无用户选择时建立。安装失败允许重试，不阻塞主程序。用户卸载记录 tombstone，升级宿主不重装；用户可主动恢复默认应用。应用升级通过相同包管理器，关闭所有实例前检查任务，失败保留旧版本。远程服务器不安装任何图片软件。

## 15. SDK 接入与数据隔离

入口实现 IOctoApplication；InitializeAsync 仅注册应用级资源，不访问当前服务器；CreateAsync 根据 AppLaunchRequest 创建独立实例和 ViewModel。使用绑定的 IAppInstanceContext 获取远程文件、下载、配置、窗口及通知；权限仅 filesystem.read、filesystem.download，不申请 shell.exec 或写权限。直接启动时使用宿主自定义远程选择器。全局配置保存缩放偏好、背景、预取开关；服务器配置仅保存用户明确允许的业务状态。缓存按服务器及认证安全域隔离，绝不跨服务器复用同路径图片。下载任务由宿主接管，关闭查看器不取消已提交任务。

## 16. 默认包专项验收

- 新装宿主无网络，图片查看器可安装；无 .NET SDK 的用户可运行。
- 删除默认包后重启和升级宿主不复活；恢复默认应用后重新出现。
- 独立构建新版本，不重编译宿主即可升级；旧实例关闭被拒绝时不切换。
- 安装后已打开的两个服务器 Tab 立即刷新，新服务器自动可用；无 SFTP 时明确提示。
- 导出 .octoprofile 后在另一平台恢复相同版本；离线包及远程源缺失分别测试。
- 反复加载/关闭/卸载后记录 ALC 回收与原生资源释放；无法卸载时 PendingRestart，不强删占用文件。
- 不可信图片解码风险仍存在，同进程不是隔离；未来可将高风险解码移至受控进程。

本文 v2.0 的包安装与运行要求优先于旧版静态注册表述。保留原图片算法及预算建议，未做实机性能验证。
