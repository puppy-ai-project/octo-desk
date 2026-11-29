using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OctoDesk.Desktop.Services.ExternalEditor;

internal sealed record PersistedEditSessionDto(
    Guid SessionId,
    Guid ServerId,
    Guid WorkspaceId,
    string HostName,
    string RemotePath,
    string LocalPath,
    string EditorName,
    string BaseRemoteHash,
    string LastSyncedHash,
    DateTime? RemoteModifiedUtc,
    long Generation,
    long? PendingGeneration,
    string? PendingSnapshotPath,
    EditSyncStatus Status,
    string LastError,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? LastSyncedAt = null,
    long FileSizeBytes = 0);

/// <summary>
/// 专有编辑工作副本与持久化恢复目录管理器（v2.0 §5）：
/// - macOS：~/Library/Caches/OctoDesk/edit-workspace/ 与 ~/Library/Application Support/OctoDesk/edit-recovery/
/// - Windows：%LOCALAPPDATA%\OctoDesk\cache\edit-workspace\ 与 %LOCALAPPDATA%\OctoDesk\edit-recovery\
/// 严格防御路径穿越、Windows 保留文件名与权限泄露。
/// </summary>
public sealed class EditWorkspaceManager
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string WorkspaceRoot { get; }
    public string RecoveryRoot { get; }
    public string RecoveryDbPath => Path.Combine(RecoveryRoot, "sessions.json");

    public EditWorkspaceManager(string? workspaceRootOverride = null, string? recoveryRootOverride = null)
    {
        WorkspaceRoot = workspaceRootOverride ?? GetDefaultWorkspaceRoot();
        RecoveryRoot = recoveryRootOverride ?? GetDefaultRecoveryRoot();
    }

    public static string GetDefaultWorkspaceRoot()
    {
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Caches", "OctoDesk", "edit-workspace");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OctoDesk", "cache", "edit-workspace");
    }

    public static string GetDefaultRecoveryRoot()
    {
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "OctoDesk", "edit-recovery");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OctoDesk", "edit-recovery");
    }

    public static string ComputeFileId(Guid serverId, string remotePath)
    {
        var input = $"{serverId:N}|{remotePath}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16].ToLowerInvariant();
    }

    public static string SanitizeFileName(string remotePath)
    {
        var raw = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "file.txt";
        var sb = new StringBuilder(raw.Length);
        var invalidChars = Path.GetInvalidFileNameChars();
        foreach (var ch in raw)
        {
            if (ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\0' ||
                char.IsControl(ch) || invalidChars.Contains(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned is "." or "..")
        {
            cleaned = "file.txt";
        }

        var baseName = Path.GetFileNameWithoutExtension(cleaned);
        if (WindowsReservedNames.Contains(baseName))
        {
            cleaned = "_" + cleaned;
        }

        if (cleaned.Length > 120)
        {
            var ext = Path.GetExtension(cleaned);
            if (ext.Length > 16) ext = string.Empty;
            cleaned = cleaned[..(120 - ext.Length)] + ext;
        }

        return cleaned;
    }

    public string ResolveWorkFilePath(Guid serverId, string remotePath)
    {
        var fileId = ComputeFileId(serverId, remotePath);
        var safeName = SanitizeFileName(remotePath);
        var dir = Path.Combine(WorkspaceRoot, serverId.ToString("N"), fileId);
        var full = Path.GetFullPath(Path.Combine(dir, safeName));
        var normalizedRoot = Path.GetFullPath(WorkspaceRoot);
        if (!full.StartsWith(normalizedRoot, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("工作副本路径越界，已拒绝。");
        }

        return full;
    }

    public void EnsureSecureDirectory(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(directoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
                // 忽略不支持 chmod 的文件系统
            }
        }
    }

    public void WriteSecureFileAtomic(string destinationPath, byte[] bytes)
    {
        var parent = Path.GetDirectoryName(destinationPath)!;
        EnsureSecureDirectory(parent);

        var tempPath = Path.Combine(parent, $".octodesk-tmp-{Guid.NewGuid():N}");
        File.WriteAllBytes(tempPath, bytes);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }

        File.Move(tempPath, destinationPath, overwrite: true);
    }

    public string SaveRecoverySnapshot(Guid sessionId, long generation, byte[] bytes)
    {
        var snapshotDir = Path.Combine(RecoveryRoot, "snapshots", sessionId.ToString("N"));
        EnsureSecureDirectory(snapshotDir);
        var snapshotPath = Path.Combine(snapshotDir, $"{generation}.bin");
        WriteSecureFileAtomic(snapshotPath, bytes);
        return snapshotPath;
    }

    public void DeleteRecoverySnapshots(Guid sessionId)
    {
        try
        {
            var dir = Path.Combine(RecoveryRoot, "snapshots", sessionId.ToString("N"));
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    public void CleanupWorkFile(string localPath)
    {
        try
        {
            if (File.Exists(localPath)) File.Delete(localPath);
            PruneEmptyDirectoriesUpToWorkspaceRoot(Path.GetDirectoryName(localPath));
        }
        catch { }
    }

    /// <summary>
    /// 从指定子目录开始向上递归检查：若目录下已无任何有效文件（忽略 macOS .DS_Store / Windows Thumbs.db、desktop.ini）且无子目录，
    /// 则逐层删除空父目录，直到 edit-workspace 根目录截止（绝不删除 edit-workspace 本身）。
    /// </summary>
    public void PruneEmptyDirectoriesUpToWorkspaceRoot(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory)) return;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootFull = Path.GetFullPath(WorkspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = rootFull + Path.DirectorySeparatorChar;

        var current = startDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var currentFull = Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(currentFull, rootFull, comparison) || !currentFull.StartsWith(rootPrefix, comparison))
            {
                break;
            }

            if (!Directory.Exists(currentFull))
            {
                current = Path.GetDirectoryName(currentFull);
                continue;
            }

            try
            {
                if (Directory.EnumerateDirectories(currentFull).Any())
                {
                    break;
                }

                var files = Directory.EnumerateFiles(currentFull).ToArray();
                if (files.Any(f => !IsOsMetadataJunkFile(f)))
                {
                    break;
                }

                foreach (var junk in files)
                {
                    try { File.Delete(junk); } catch { }
                }

                Directory.Delete(currentFull, recursive: false);
            }
            catch
            {
                break;
            }

            current = Path.GetDirectoryName(currentFull);
        }
    }

    private static bool IsOsMetadataJunkFile(string path)
    {
        var name = Path.GetFileName(path);
        return string.Equals(name, ".DS_Store", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 启动时清理不在活跃会话清单中的孤儿缓存文件与孤儿恢复快照，防止异常退出导致磁盘空间累积。
    /// </summary>
    public void CleanupOrphanedFiles(IReadOnlySet<Guid> activeSessionIds, IReadOnlySet<string> activeLocalPaths)
    {
        var normalizedActivePaths = new HashSet<string>(
            activeLocalPaths.Select(p => Path.GetFullPath(p)),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        try
        {
            if (Directory.Exists(WorkspaceRoot))
            {
                foreach (var file in Directory.EnumerateFiles(WorkspaceRoot, "*", SearchOption.AllDirectories))
                {
                    var full = Path.GetFullPath(file);
                    if (!normalizedActivePaths.Contains(full))
                    {
                        try { File.Delete(full); } catch { }
                    }
                }

                // 自底向上递归清理空目录（忽略 .DS_Store / Thumbs.db / desktop.ini），截止到 edit-workspace 根目录
                var dirs = Directory.EnumerateDirectories(WorkspaceRoot, "*", SearchOption.AllDirectories)
                    .OrderByDescending(d => d.Length)
                    .ToArray();
                foreach (var dir in dirs)
                {
                    PruneEmptyDirectoriesUpToWorkspaceRoot(dir);
                }
            }
        }
        catch { }

        try
        {
            var snapshotsRoot = Path.Combine(RecoveryRoot, "snapshots");
            if (Directory.Exists(snapshotsRoot))
            {
                var activeIdStrings = new HashSet<string>(
                    activeSessionIds.Select(id => id.ToString("N")),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var dir in Directory.EnumerateDirectories(snapshotsRoot))
                {
                    var name = Path.GetFileName(dir);
                    if (!activeIdStrings.Contains(name))
                    {
                        try { Directory.Delete(dir, recursive: true); } catch { }
                    }
                }
            }
        }
        catch { }
    }

    internal void SaveRecoveryManifest(IReadOnlyList<PersistedEditSessionDto> sessions)
    {
        try
        {
            EnsureSecureDirectory(RecoveryRoot);
            var json = JsonSerializer.Serialize(sessions, JsonOptions);
            WriteSecureFileAtomic(RecoveryDbPath, Encoding.UTF8.GetBytes(json));
        }
        catch { }
    }

    internal IReadOnlyList<PersistedEditSessionDto> LoadRecoveryManifest()
    {
        try
        {
            if (!File.Exists(RecoveryDbPath)) return [];
            var json = File.ReadAllText(RecoveryDbPath);
            return JsonSerializer.Deserialize<List<PersistedEditSessionDto>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
