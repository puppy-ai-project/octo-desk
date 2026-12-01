using System.Text.Json;

namespace OctoDesk.Desktop.Services;

public sealed record OpenTabsSnapshot(
    IReadOnlyList<Guid> OpenHostIds,
    Guid? ActiveHostId);

/// <summary>
/// 顶部窗口已打开服务器 Tab 的独立本地持久化缓存（与全部已保存服务器列表解耦）。
/// 跨平台存储：macOS 位于 ~/Library/Application Support/OctoDesk/open-tabs.json，
/// Windows 位于 %LOCALAPPDATA%/OctoDesk/open-tabs.json。
/// </summary>
public sealed class OpenTabsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string? _filePath;
    private readonly bool _inMemoryOnly;
    private OpenTabsSnapshot? _memorySnapshot;

    public OpenTabsStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultFilePath()
            : filePath;
        _inMemoryOnly = false;
    }

    private OpenTabsStore(bool inMemoryOnly)
    {
        _inMemoryOnly = inMemoryOnly;
    }

    /// <summary>
    /// 创建纯内存态实例（供未注入磁盘缓存的单元测试隔离使用，避免污染宿主机真实缓存）。
    /// </summary>
    public static OpenTabsStore CreateInMemory() => new(inMemoryOnly: true);

    public string FilePath => _filePath ?? string.Empty;

    public bool HasCacheFile => !_inMemoryOnly && !string.IsNullOrEmpty(_filePath) && File.Exists(_filePath);

    public OpenTabsSnapshot? Load()
    {
        if (_inMemoryOnly)
        {
            return _memorySnapshot;
        }

        try
        {
            if (string.IsNullOrEmpty(_filePath) || !File.Exists(_filePath))
            {
                return null;
            }

            var json = File.ReadAllText(_filePath);
            var dto = JsonSerializer.Deserialize<OpenTabsDto>(json, JsonOptions);
            if (dto is null)
            {
                return null;
            }

            var distinctIds = (dto.OpenHostIds ?? [])
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToArray();

            return new OpenTabsSnapshot(distinctIds, dto.ActiveHostId);
        }
        catch
        {
            return null;
        }
    }

    public void Save(IEnumerable<Guid> openHostIds, Guid? activeHostId)
    {
        var ordered = openHostIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();

        if (_inMemoryOnly)
        {
            _memorySnapshot = new OpenTabsSnapshot(ordered, activeHostId);
            return;
        }

        try
        {
            if (string.IsNullOrEmpty(_filePath)) return;
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var dto = new OpenTabsDto(1, ordered, activeHostId);
            var json = JsonSerializer.Serialize(dto, JsonOptions);
            File.WriteAllText(_filePath, json);
        }
        catch
        {
            // 持久化失败不阻塞界面操作
        }
    }

    public static string GetDefaultFilePath()
    {
        var root = OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "OctoDesk")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OctoDesk");
        return Path.Combine(root, "open-tabs.json");
    }

    private sealed record OpenTabsDto(
        int SchemaVersion = 1,
        Guid[]? OpenHostIds = null,
        Guid? ActiveHostId = null);
}
