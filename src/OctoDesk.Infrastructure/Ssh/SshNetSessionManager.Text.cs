using System.Security.Cryptography;

namespace OctoDesk.Infrastructure.Ssh;

public sealed partial class SshNetSessionManager
{
    public async Task<byte[]> ReadRangeAsync(Guid sessionId, string path, long offset, int count, CancellationToken token)
    {
        if (offset < 0 || count is < 0 or > 262144) throw new ArgumentOutOfRangeException();
        if (count == 0) return [];
        if (!_sessions.TryGetValue(sessionId, out var session) || session.SftpClient is not { IsConnected: true } client)
            throw new IOException("SFTP 会话已断开。");
        await session.SftpLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                if (!client.GetAttributes(path).IsRegularFile) throw new IOException("仅支持普通文件。");
                using var stream = client.OpenRead(path);
                stream.Seek(offset, SeekOrigin.Begin);
                var buffer = new byte[count];
                int used = 0;
                while (used < count)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(used), token);
                    if (n == 0) break;
                    used += n;
                }
                return used == count ? buffer : buffer[..used];
            }, token).ConfigureAwait(false);
        }
        finally { session.SftpLock.Release(); }
    }

    public async Task SaveTextAsync(Guid sessionId, string path, byte[] content, string? expectedHash, DateTime? expectedModifiedUtc, CancellationToken token)
    {
        if (!path.StartsWith('/') || path.Contains('\0') || content.Length > 50 << 20 ||
            expectedHash != null && (expectedHash.Length != 64 || !expectedHash.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("无效的文件路径、版本或大小。");
        if (!_sessions.TryGetValue(sessionId, out var session)) throw new IOException("原始 SSH 会话已断开。");
        await session.SftpLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                using var resource = typeof(SshNetSessionManager).Assembly.GetManifestResourceStream("TextSave")!;
                using var reader = new StreamReader(resource);
                var script = reader.ReadToEnd();
                var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
                var mtime = expectedModifiedUtc is { } modified ? new DateTimeOffset(modified.ToUniversalTime()).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";
                var commandText = $"python3 -I -c {EscapePosixSingleQuoted(script)} {EscapePosixSingleQuoted(path)} {expectedHash?.ToLowerInvariant() ?? "new"} {hash} {content.Length} {mtime}";
                using var command = session.SshClient.CreateCommand(commandText);
                command.CommandTimeout = TimeSpan.FromMinutes(2);
                var run = command.ExecuteAsync(token);
                try
                {
                    using (var input = command.CreateInputStream()) await input.WriteAsync(content, token);
                    await run;
                }
                catch
                {
                    try { await run; } catch { }
                    if (command.ExitStatus is null or 0)
                        throw new IOException("保存结果未知，请重新读取并核对远程文件。");
                }
                if (command.ExitStatus != 0) throw new IOException(command.ExitStatus switch
                {
                    2 => "保存冲突：远程文件已变化或目标已存在。",
                    3 => "无法安全保存：请检查文件权限、链接、属主或扩展属性。",
                    127 => "服务器缺少 python3 安全保存能力，可继续查看。",
                    _ => "保存未获确认，请核对远程内容后再操作。"
                });
            }, token).ConfigureAwait(false);
        }
        finally { session.SftpLock.Release(); }
    }
}
