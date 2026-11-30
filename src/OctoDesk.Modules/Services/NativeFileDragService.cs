using Avalonia;
using Avalonia.Media.Imaging;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Services;

/// <summary>
/// 跨平台原生文件拖出统一分发服务（同时支持 macOS 与 Windows 双平台）。
/// - macOS：AppKit NSFilePromiseProvider + NSDraggingSession（鼠标跟随文件列表预览 + Finder 任意目录落盘）
/// - Windows：OLE DoDragDrop + IDataObject (CF_HDROP 延迟渲染) + IDragSourceHelper（鼠标跟随文件列表预览 + Explorer 任意目录落盘）
/// </summary>
internal static class NativeFileDragService
{
    public static bool TryBeginRemoteFileDrag(
        Visual sourceVisual,
        RemoteFileEntry entry,
        Func<string, string, Task<bool>> writeToDestinationAsync,
        IReadOnlyList<RemoteFileEntry>? previewEntries = null,
        IReadOnlyDictionary<string, Bitmap>? thumbnails = null)
    {
        var entries = previewEntries is { Count: > 0 } ? previewEntries : [entry];

        if (OperatingSystem.IsMacOS())
        {
            return MacNativeFileDragService.TryBeginRemoteFileDrag(sourceVisual, entry, writeToDestinationAsync, entries, thumbnails);
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsNativeFileDragService.TryBeginRemoteFileDrag(sourceVisual, entry, writeToDestinationAsync, entries, thumbnails);
        }

        return false;
    }
}
