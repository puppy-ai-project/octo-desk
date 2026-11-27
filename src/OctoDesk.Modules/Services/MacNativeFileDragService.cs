using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Services;

/// <summary>
/// macOS AppKit 原生文件承诺拖拽桥接（基于 NSFilePromiseProvider + NSDraggingSession）。
/// 支持拖动远端文件/目录时在鼠标旁实时显示文件图标与名称，松手后由 Finder/系统直接回传目标宿主机路径并触发 SFTP 流式下载。
/// </summary>
internal static class MacNativeFileDragService
{
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private const string SystemLib = "/usr/lib/libSystem.B.dylib";

    private sealed record DragContext(
        string FileName,
        bool IsDirectory,
        Func<string, string, Task<bool>> WriteToDestinationAsync,
        IntPtr DelegateObj,
        IntPtr SourceObj);

    private static readonly object InitLock = new();
    private static bool _initialized;
    private static IntPtr _delegateClass;
    private static IntPtr _sourceClass;
    private static IntPtr _operationQueue;

    private static readonly ConcurrentDictionary<IntPtr, DragContext> ActiveContexts = new();

    // 静态持有托管委托防止被 GC 回收（Objective-C Runtime 长期持有函数指针）
    private static FileNameForTypeCallback? _fileNameCallback;
    private static WritePromiseToUrlCallback? _writePromiseCallback;
    private static OperationQueueCallback? _operationQueueCallback;
    private static SourceOperationMaskCallback? _sourceMaskCallback;
    private static DraggingEndedCallback? _draggingEndedCallback;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr FileNameForTypeCallback(IntPtr self, IntPtr cmd, IntPtr provider, IntPtr fileType);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void WritePromiseToUrlCallback(IntPtr self, IntPtr cmd, IntPtr provider, IntPtr url, IntPtr completionHandler);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr OperationQueueCallback(IntPtr self, IntPtr cmd, IntPtr provider);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong SourceOperationMaskCallback(IntPtr self, IntPtr cmd, IntPtr session, long context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DraggingEndedCallback(IntPtr self, IntPtr cmd, IntPtr session, CGPoint screenPoint, ulong operation);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ObjCCompletionBlockInvoke(IntPtr block, IntPtr error);

    [StructLayout(LayoutKind.Sequential)]
    private struct CGPoint
    {
        public double X;
        public double Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGSize
    {
        public double Width;
        public double Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect
    {
        public CGPoint Origin;
        public CGSize Size;
    }

    public static bool TryBeginRemoteFileDrag(
        Visual sourceVisual,
        RemoteFileEntry entry,
        Func<string, string, Task<bool>> writeToDestinationAsync)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            EnsureInitialized();
            if (_delegateClass == IntPtr.Zero || _sourceClass == IntPtr.Zero)
            {
                return false;
            }

            var topLevel = TopLevel.GetTopLevel(sourceVisual);
            var handle = topLevel?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            // 获取 NSView（Avalonia macOS 窗口句柄一般为 NSWindow，需取其 contentView）
            var nsWindowClass = objc_getClass("NSWindow");
            var isWindow = objc_msgSend_bool_IntPtr(handle, sel_registerName("isKindOfClass:"), nsWindowClass);
            var nsView = isWindow
                ? objc_msgSend_IntPtr(handle, sel_registerName("contentView"))
                : handle;
            if (nsView == IntPtr.Zero)
            {
                return false;
            }

            // 获取当前 AppKit 鼠标拖拽事件
            var nsAppClass = objc_getClass("NSApplication");
            var nsApp = objc_msgSend_IntPtr(nsAppClass, sel_registerName("sharedApplication"));
            var nsEvent = objc_msgSend_IntPtr(nsApp, sel_registerName("currentEvent"));
            if (nsEvent == IntPtr.Zero)
            {
                return false;
            }

            // 分配并持有本次拖拽的 Delegate 和 DraggingSource 实例
            var delegateObj = objc_msgSend_IntPtr(objc_msgSend_IntPtr(_delegateClass, sel_registerName("alloc")), sel_registerName("init"));
            var sourceObj = objc_msgSend_IntPtr(objc_msgSend_IntPtr(_sourceClass, sel_registerName("alloc")), sel_registerName("init"));
            var context = new DragContext(entry.Name, entry.IsDirectory, writeToDestinationAsync, delegateObj, sourceObj);
            ActiveContexts[delegateObj] = context;
            ActiveContexts[sourceObj] = context;

            // 创建 NSFilePromiseProvider（目录用 public.folder，文件用 public.data）
            var utiStr = CreateNSString(entry.IsDirectory ? "public.folder" : "public.data");
            var providerClass = objc_getClass("NSFilePromiseProvider");
            var providerAlloc = objc_msgSend_IntPtr(providerClass, sel_registerName("alloc"));
            var provider = objc_msgSend_IntPtr_IntPtr_IntPtr(
                providerAlloc,
                sel_registerName("initWithFileType:delegate:"),
                utiStr,
                delegateObj);

            if (provider == IntPtr.Zero)
            {
                CleanupContext(context);
                return false;
            }

            // 创建 NSDraggingItem 并渲染跟随鼠标的高清文件/目录拖拽预览图
            var draggingItemClass = objc_getClass("NSDraggingItem");
            var draggingItemAlloc = objc_msgSend_IntPtr(draggingItemClass, sel_registerName("alloc"));
            var draggingItem = objc_msgSend_IntPtr_IntPtr(
                draggingItemAlloc,
                sel_registerName("initWithPasteboardWriter:"),
                provider);

            var (dragImage, logicalWidth, logicalHeight) = CreateDragPreviewNSImage(entry);
            var windowLocation = objc_msgSend_CGPoint(nsEvent, sel_registerName("locationInWindow"));
            var viewPoint = objc_msgSend_CGPoint_CGPoint_IntPtr(
                nsView,
                sel_registerName("convertPoint:fromView:"),
                windowLocation,
                IntPtr.Zero);

            var dragFrame = new CGRect
            {
                Origin = new CGPoint
                {
                    X = viewPoint.X - 24,
                    Y = viewPoint.Y - (logicalHeight * 0.5)
                },
                Size = new CGSize
                {
                    Width = logicalWidth,
                    Height = logicalHeight
                }
            };

            objc_msgSend_void_CGRect_IntPtr(
                draggingItem,
                sel_registerName("setDraggingFrame:contents:"),
                dragFrame,
                dragImage);

            // 构造 @[draggingItem]
            var nsArrayClass = objc_getClass("NSArray");
            var itemsArray = objc_msgSend_IntPtr_IntPtr(nsArrayClass, sel_registerName("arrayWithObject:"), draggingItem);

            // 启动 macOS 原生拖拽会话
            var session = objc_msgSend_IntPtr_IntPtr_IntPtr_IntPtr(
                nsView,
                sel_registerName("beginDraggingSessionWithItems:event:source:"),
                itemsArray,
                nsEvent,
                sourceObj);

            if (session == IntPtr.Zero)
            {
                CleanupContext(context);
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (InitLock)
        {
            if (_initialized) return;

            var nsObject = objc_getClass("NSObject");

            // 1. 注册 NSFilePromiseProviderDelegate 实现类
            _delegateClass = objc_allocateClassPair(nsObject, "OctoDeskFilePromiseDelegate", 0);
            if (_delegateClass != IntPtr.Zero)
            {
                _fileNameCallback = OnFileNameForType;
                _writePromiseCallback = OnWritePromiseToUrl;
                _operationQueueCallback = OnOperationQueueForProvider;

                class_addMethod(
                    _delegateClass,
                    sel_registerName("filePromiseProvider:fileNameForType:"),
                    Marshal.GetFunctionPointerForDelegate(_fileNameCallback),
                    "@@:@@");

                class_addMethod(
                    _delegateClass,
                    sel_registerName("filePromiseProvider:writePromiseToURL:completionHandler:"),
                    Marshal.GetFunctionPointerForDelegate(_writePromiseCallback),
                    "v@:@@@");

                class_addMethod(
                    _delegateClass,
                    sel_registerName("operationQueueForFilePromiseProvider:"),
                    Marshal.GetFunctionPointerForDelegate(_operationQueueCallback),
                    "@@:@");

                objc_registerClassPair(_delegateClass);
            }
            else
            {
                _delegateClass = objc_getClass("OctoDeskFilePromiseDelegate");
            }

            // 2. 注册 NSDraggingSource 实现类
            _sourceClass = objc_allocateClassPair(nsObject, "OctoDeskDraggingSource", 0);
            if (_sourceClass != IntPtr.Zero)
            {
                _sourceMaskCallback = OnSourceOperationMask;
                _draggingEndedCallback = OnDraggingEnded;

                class_addMethod(
                    _sourceClass,
                    sel_registerName("draggingSession:sourceOperationMaskForDraggingContext:"),
                    Marshal.GetFunctionPointerForDelegate(_sourceMaskCallback),
                    "Q@:@q");

                class_addMethod(
                    _sourceClass,
                    sel_registerName("draggingSession:endedAtPoint:operation:"),
                    Marshal.GetFunctionPointerForDelegate(_draggingEndedCallback),
                    "v@:@{CGPoint=dd}Q");

                objc_registerClassPair(_sourceClass);
            }
            else
            {
                _sourceClass = objc_getClass("OctoDeskDraggingSource");
            }

            // 3. 后台 NSOperationQueue 供 Finder 异步拉取文件，不阻塞主线程 UI
            var opQueueClass = objc_getClass("NSOperationQueue");
            _operationQueue = objc_msgSend_IntPtr(objc_msgSend_IntPtr(opQueueClass, sel_registerName("alloc")), sel_registerName("init"));

            _initialized = true;
        }
    }

    private static IntPtr OnFileNameForType(IntPtr self, IntPtr cmd, IntPtr provider, IntPtr fileType)
    {
        if (ActiveContexts.TryGetValue(self, out var ctx))
        {
            return CreateNSString(ctx.FileName);
        }

        return CreateNSString("download");
    }

    private static IntPtr OnOperationQueueForProvider(IntPtr self, IntPtr cmd, IntPtr provider)
    {
        return _operationQueue;
    }

    private static void OnWritePromiseToUrl(IntPtr self, IntPtr cmd, IntPtr provider, IntPtr url, IntPtr completionHandler)
    {
        var copiedBlock = completionHandler != IntPtr.Zero ? _Block_copy(completionHandler) : IntPtr.Zero;

        if (!ActiveContexts.TryGetValue(self, out var ctx))
        {
            CompletePromiseBlock(copiedBlock, success: false);
            return;
        }

        var pathPtr = objc_msgSend_IntPtr(url, sel_registerName("path"));
        var targetPath = ReadNSString(pathPtr);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            CompletePromiseBlock(copiedBlock, success: false);
            CleanupContext(ctx);
            return;
        }

        var targetDir = Path.GetDirectoryName(targetPath);
        var targetName = Path.GetFileName(targetPath);
        if (string.IsNullOrWhiteSpace(targetDir) || string.IsNullOrWhiteSpace(targetName))
        {
            CompletePromiseBlock(copiedBlock, success: false);
            CleanupContext(ctx);
            return;
        }

        _ = Task.Run(async () =>
        {
            var succeeded = false;
            try
            {
                succeeded = await ctx.WriteToDestinationAsync(targetDir, targetName).ConfigureAwait(false);
            }
            catch
            {
                succeeded = false;
            }
            finally
            {
                CompletePromiseBlock(copiedBlock, succeeded);
                CleanupContext(ctx);
            }
        });
    }

    private static ulong OnSourceOperationMask(IntPtr self, IntPtr cmd, IntPtr session, long context)
    {
        // NSDragOperationCopy = 1
        return 1UL;
    }

    private static void OnDraggingEnded(IntPtr self, IntPtr cmd, IntPtr session, CGPoint screenPoint, ulong operation)
    {
        // 若用户取消拖拽（operation == 0），立刻释放上下文；若已松手触发 Promise，等待 OnWritePromiseToUrl 完成后释放
        if (operation == 0 && ActiveContexts.TryGetValue(self, out var ctx))
        {
            CleanupContext(ctx);
        }
    }

    private static void CleanupContext(DragContext ctx)
    {
        ActiveContexts.TryRemove(ctx.DelegateObj, out _);
        ActiveContexts.TryRemove(ctx.SourceObj, out _);
    }

    private static void CompletePromiseBlock(IntPtr copiedBlock, bool success)
    {
        if (copiedBlock == IntPtr.Zero) return;
        try
        {
            // macOS 64-bit ObjC Block ABI: offset 16 为 invoke 函数指针
            var invokePtr = Marshal.ReadIntPtr(copiedBlock, 16);
            if (invokePtr != IntPtr.Zero)
            {
                var invoke = Marshal.GetDelegateForFunctionPointer<ObjCCompletionBlockInvoke>(invokePtr);
                var errorPtr = success ? IntPtr.Zero : CreateNSError();
                invoke(copiedBlock, errorPtr);
            }
        }
        finally
        {
            _Block_release(copiedBlock);
        }
    }

    private static IntPtr CreateNSError()
    {
        var nsErrorClass = objc_getClass("NSError");
        var domain = CreateNSString("OctoDeskTransferErrorDomain");
        return objc_msgSend_IntPtr_IntPtr_long_IntPtr(
            nsErrorClass,
            sel_registerName("errorWithDomain:code:userInfo:"),
            domain,
            -1,
            IntPtr.Zero);
    }

    /// <summary>
    /// 使用 Avalonia 离屏渲染 2x Retina 高清「文件/目录图标 + 文件名」拖拽预览胶囊，并转换为 NSImage。
    /// </summary>
    private static (IntPtr NsImage, double LogicalWidth, double LogicalHeight) CreateDragPreviewNSImage(RemoteFileEntry entry)
    {
        const double scale = 2.0;
        var displayName = entry.Name.Length > 28 ? entry.Name[..25] + "…" : entry.Name;
        var logicalWidth = Math.Clamp(64 + (displayName.Length * 7.8), 118, 280);
        const double logicalHeight = 36.0;

        var iconResourceKey = entry.IsDirectory ? "IconFolderFill" : "IconFileDoc";
        Geometry? iconGeometry = null;
        if (Avalonia.Application.Current is { } app &&
            app.TryFindResource(iconResourceKey, app.ActualThemeVariant, out var res) &&
            res is Geometry geom)
        {
            iconGeometry = geom;
        }

        var pathControl = new Avalonia.Controls.Shapes.Path
        {
            Data = iconGeometry,
            Fill = entry.IsDirectory ? new SolidColorBrush(Color.Parse("#3B9BFF")) : null,
            Stroke = entry.IsDirectory ? null : new SolidColorBrush(Color.Parse("#6754D9")),
            StrokeThickness = 1.9,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };

        var badge = new Border
        {
            Width = logicalWidth,
            Height = logicalHeight,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.Parse("#EBFFFFFF")),
            BorderBrush = new SolidColorBrush(Color.Parse("#6754D9")),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(10, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Viewbox
                    {
                        Width = 18,
                        Height = 18,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = pathControl
                    },
                    new TextBlock
                    {
                        Text = displayName,
                        FontSize = 12.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = new SolidColorBrush(Color.Parse("#111827")),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            }
        };

        badge.Measure(new Size(logicalWidth, logicalHeight));
        badge.Arrange(new Rect(0, 0, logicalWidth, logicalHeight));

        using var bitmap = new RenderTargetBitmap(
            new PixelSize((int)(logicalWidth * scale), (int)(logicalHeight * scale)),
            new Vector(96 * scale, 96 * scale));
        bitmap.Render(badge);

        using var ms = new MemoryStream();
        bitmap.Save(ms);
        var pngBytes = ms.ToArray();

        var unmanagedBytes = Marshal.AllocHGlobal(pngBytes.Length);
        try
        {
            Marshal.Copy(pngBytes, 0, unmanagedBytes, pngBytes.Length);
            var nsDataClass = objc_getClass("NSData");
            var nsData = objc_msgSend_IntPtr_IntPtr_nuint(
                nsDataClass,
                sel_registerName("dataWithBytes:length:"),
                unmanagedBytes,
                (nuint)pngBytes.Length);

            var nsImageClass = objc_getClass("NSImage");
            var nsImageAlloc = objc_msgSend_IntPtr(nsImageClass, sel_registerName("alloc"));
            var nsImage = objc_msgSend_IntPtr_IntPtr(nsImageAlloc, sel_registerName("initWithData:"), nsData);
            if (nsImage != IntPtr.Zero)
            {
                objc_msgSend_void_CGSize(
                    nsImage,
                    sel_registerName("setSize:"),
                    new CGSize { Width = logicalWidth, Height = logicalHeight });
            }

            return (nsImage, logicalWidth, logicalHeight);
        }
        finally
        {
            Marshal.FreeHGlobal(unmanagedBytes);
        }
    }

    private static IntPtr CreateNSString(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text + '\0');
        var ptr = Marshal.AllocHGlobal(utf8.Length);
        try
        {
            Marshal.Copy(utf8, 0, ptr, utf8.Length);
            var nsStringClass = objc_getClass("NSString");
            return objc_msgSend_IntPtr_IntPtr(nsStringClass, sel_registerName("stringWithUTF8String:"), ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static string? ReadNSString(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero) return null;
        var utf8Ptr = objc_msgSend_IntPtr(nsString, sel_registerName("UTF8String"));
        return utf8Ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8Ptr);
    }

    [DllImport(ObjCLib)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjCLib)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjCLib)]
    private static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nuint extraBytes);

    [DllImport(ObjCLib)]
    private static extern void objc_registerClassPair(IntPtr cls);

    [DllImport(ObjCLib)]
    private static extern bool class_addMethod(IntPtr cls, IntPtr name, IntPtr imp, string types);

    [DllImport(SystemLib)]
    private static extern IntPtr _Block_copy(IntPtr block);

    [DllImport(SystemLib)]
    private static extern void _Block_release(IntPtr block);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern bool objc_msgSend_bool_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr_nuint(IntPtr receiver, IntPtr selector, IntPtr arg1, nuint arg2);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr_long_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, long arg2, IntPtr arg3);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr_IntPtr_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2, IntPtr arg3);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern CGPoint objc_msgSend_CGPoint(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern CGPoint objc_msgSend_CGPoint_CGPoint_IntPtr(IntPtr receiver, IntPtr selector, CGPoint arg1, IntPtr arg2);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_CGSize(IntPtr receiver, IntPtr selector, CGSize arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_CGRect_IntPtr(IntPtr receiver, IntPtr selector, CGRect arg1, IntPtr arg2);
}
