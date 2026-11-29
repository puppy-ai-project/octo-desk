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
    string LastError);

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
            var parent = Path.GetDirectoryName(localPath);
            if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent);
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
