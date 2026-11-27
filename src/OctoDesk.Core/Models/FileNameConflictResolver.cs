namespace OctoDesk.Core.Models;

/// <summary>
/// 目标目录重名冲突解析器：自动生成不冲突的文件或目录名称（如 report (1).pdf、archive (1).tar.gz、docs (1)），
/// 避免静默覆盖已有文件或因同名文件/目录类型冲突导致传输失败。
/// </summary>
public static class FileNameConflictResolver
{
    private static readonly string[] CompoundExtensions =
    [
        ".tar.gz",
        ".tar.bz2",
        ".tar.xz",
        ".tar.zst",
        ".tar.lz4"
    ];

    public static string ResolveUniqueName(string originalName, bool isDirectory, Func<string, bool> exists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalName);
        ArgumentNullException.ThrowIfNull(exists);

        if (!exists(originalName))
        {
            return originalName;
        }

        var (stem, extension) = SplitStemAndExtension(originalName, isDirectory);

        for (var index = 1; index <= 9999; index++)
        {
            var candidate = $"{stem} ({index}){extension}";
            if (!exists(candidate))
            {
                return candidate;
            }
        }

        return $"{stem} ({Guid.NewGuid().ToString("N")[..8]}){extension}";
    }

    private static (string Stem, string Extension) SplitStemAndExtension(string name, bool isDirectory)
    {
        if (isDirectory)
        {
            return (name, string.Empty);
        }

        foreach (var compound in CompoundExtensions)
        {
            if (name.Length > compound.Length &&
                name.EndsWith(compound, StringComparison.OrdinalIgnoreCase))
            {
                return (name[..^compound.Length], name[^compound.Length..]);
            }
        }

        var lastDot = name.LastIndexOf('.');
        // 隐藏文件如 ".bashrc"（仅首字符为点）视作无扩展名；".env.local" 则保留 ".local"
        if (lastDot <= 0 || lastDot == name.Length - 1)
        {
            return (name, string.Empty);
        }

        return (name[..lastDot], name[lastDot..]);
    }
}
