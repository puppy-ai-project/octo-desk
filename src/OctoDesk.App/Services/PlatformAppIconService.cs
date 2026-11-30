using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace OctoDesk.App.Services;

/// <summary>
/// 跨平台应用图标加载服务（macOS + Windows 双平台）：
/// - 通用：为 Avalonia 顶层 Window 设置 WindowIcon（Windows 任务栏 / Alt+Tab）
/// - macOS：在主窗口 Opened 后通过 AppKit NSApplication.setApplicationIconImage: 与 dockTile.display 刷新系统 Dock 图标
/// </summary>
internal static class PlatformAppIconService
{
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";
    private static readonly Uri IconAssetUri = new("avares://OctoDesk.App/Assets/octodesk-icon.png");

    // 静态持有 NSImage 指针防止被提前释放
    private static IntPtr _retainedMacAppIcon;

    public static void ApplyAppIcon(Window mainWindow)
    {
        try
        {
            if (!AssetLoader.Exists(IconAssetUri))
            {
                return;
            }

            byte[] pngBytes;
            using (var stream = AssetLoader.Open(IconAssetUri))
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                pngBytes = ms.ToArray();
            }

            if (pngBytes.Length == 0) return;

            using (var iconStream = new MemoryStream(pngBytes))
            {
                mainWindow.Icon = new WindowIcon(iconStream);
            }

            if (OperatingSystem.IsMacOS())
            {
                // 立即应用一次，并在窗口 Opened 后（NSApplication 完成 finishLaunching 之后）再次应用并刷新 dockTile
                ApplyMacOsDockIcon(pngBytes);
                mainWindow.Opened += (_, _) =>
                {
                    Dispatcher.UIThread.Post(() => ApplyMacOsDockIcon(pngBytes), DispatcherPriority.Background);
                };
            }
        }
        catch
        {
            // 图标设置失败不影响主程序启动
        }
    }

    private static void ApplyMacOsDockIcon(byte[] pngBytes)
    {
        var handle = GCHandle.Alloc(pngBytes, GCHandleType.Pinned);
        try
        {
            if (_retainedMacAppIcon == IntPtr.Zero)
            {
                var nsDataClass = objc_getClass("NSData");
                var nsData = objc_msgSend_IntPtr_IntPtr_nuint(
                    nsDataClass,
                    sel_registerName("dataWithBytes:length:"),
                    handle.AddrOfPinnedObject(),
                    (nuint)pngBytes.Length);
                if (nsData == IntPtr.Zero) return;

                var nsImageClass = objc_getClass("NSImage");
                var nsImageAlloc = objc_msgSend_IntPtr(nsImageClass, sel_registerName("alloc"));
                var nsImage = objc_msgSend_IntPtr_IntPtr(nsImageAlloc, sel_registerName("initWithData:"), nsData);
                if (nsImage == IntPtr.Zero) return;

                _retainedMacAppIcon = nsImage;
            }

            var nsAppClass = objc_getClass("NSApplication");
            var sharedApp = objc_msgSend_IntPtr(nsAppClass, sel_registerName("sharedApplication"));
            if (sharedApp == IntPtr.Zero) return;

            objc_msgSend_void_IntPtr(sharedApp, sel_registerName("setApplicationIconImage:"), _retainedMacAppIcon);

            var dockTile = objc_msgSend_IntPtr(sharedApp, sel_registerName("dockTile"));
            if (dockTile != IntPtr.Zero)
            {
                objc_msgSend_void(dockTile, sel_registerName("display"));
            }
        }
        finally
        {
            handle.Free();
        }
    }

    [DllImport(ObjCLib)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjCLib)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void(IntPtr receiver, IntPtr selector);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend_IntPtr_IntPtr_nuint(IntPtr receiver, IntPtr selector, IntPtr arg1, nuint arg2);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);
}
