using System.Text.Json;
using OctoDesk.Core.Models;

namespace OctoDesk.Application.Services;

/// <summary>
/// 按服务器 HostId 隔离的桌面图标位置本地持久化存储（macOS 与 Windows 双平台通用）。
/// 采用原子写入（临时文件 + 替换），确保启动时毫秒级恢复上次拖动位置。
/// </summary>
public sealed class DesktopIconLayoutStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly object _syncLock = new();

    public DesktopIconLayoutStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultFilePath()
            : filePath;
    }

    public static string GetDefaultFilePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Path.Combine(appData, "OctoDesk", "desktop-icon-layout.json");
    }

    public Dictionary<string, DesktopIconPosition> Load(Guid hostId)
    {
        lock (_syncLock)
        {
            var all = ReadAllUnsafe();
            var key = hostId.ToString("D");
            if (all.TryGetValue(key, out var map) && map is not null)
            {
                return new Dictionary<string, DesktopIconPosition>(map, StringComparer.Ordinal);
            }

            return new Dictionary<string, DesktopIconPosition>(StringComparer.Ordinal);
        }
    }

    public void Save(Guid hostId, IReadOnlyDictionary<string, DesktopIconPosition> positions)
    {
        lock (_syncLock)
        {
            try
            {
                var all = ReadAllUnsafe();
                var key = hostId.ToString("D");
                all[key] = new Dictionary<string, DesktopIconPosition>(positions, StringComparer.Ordinal);

                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
                var json = JsonSerializer.Serialize(all, JsonOptions);
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch
            {
                // 磁盘权限异常时不中断 UI 交互
            }
        }
    }

    private Dictionary<string, Dictionary<string, DesktopIconPosition>> ReadAllUnsafe()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return new Dictionary<string, Dictionary<string, DesktopIconPosition>>(StringComparer.OrdinalIgnoreCase);
            }

            var content = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new Dictionary<string, Dictionary<string, DesktopIconPosition>>(StringComparer.OrdinalIgnoreCase);
            }

            var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, DesktopIconPosition>>>(content, JsonOptions);
            return parsed is not null
                ? new Dictionary<string, Dictionary<string, DesktopIconPosition>>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, Dictionary<string, DesktopIconPosition>>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, Dictionary<string, DesktopIconPosition>>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
