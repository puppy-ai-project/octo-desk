using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace OctoDesk.Infrastructure.Ssh;

/// <summary>
/// 基于 SSH.NET 的真实会话与数据引擎。
/// 严格遵守技术方案 v2.1：SshClient 与 SftpClient 独立连接、串行锁保护、主机指纹核验、
/// 禁止解析 ls 人类可读输出、独立 /proc 采样（不解析 top 屏幕）、参数严格校验防注入。
/// </summary>
public sealed partial class SshNetSessionManager : ISshSessionManager, IDisposable
{
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultKeepAlive = TimeSpan.FromSeconds(10);
    private static readonly HashSet<string> AllowedServiceActions = ["start", "stop", "restart"];
    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private const int MaxSettingsBytes = 64 * 1024;
    private const int UploadChunkBytes = 64 * 1024;
    private static readonly SemaphoreSlim GlobalTransferSlots = new(4, 4);
    private static readonly object TargetReserveLock = new();
    private static readonly HashSet<string> ReservedLocalTargets = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ReservedRemoteTargets = new(StringComparer.Ordinal);

    private readonly IHostRepository _hostRepository;
    private readonly ICredentialStore _credentialStore;
    private readonly ConcurrentDictionary<Guid, ActiveSshSession> _sessions = new();

    public SshNetSessionManager(IHostRepository hostRepository, ICredentialStore credentialStore)
    {
        _hostRepository = hostRepository;
        _credentialStore = credentialStore;
    }

    public bool IsRealBackendAvailable => true;

    public async Task<OperationResult<SessionConnectResult>> ConnectHostAsync(
        HostProfile host,
        string? runtimeSecret,
        bool trustPresentedHostKey,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultConnectTimeout);

        try
        {
            var secret = runtimeSecret;
            if (string.IsNullOrEmpty(secret) && !string.IsNullOrWhiteSpace(host.CredentialRef))
            {
                secret = await _credentialStore.GetSecretAsync(host.CredentialRef, cancellationToken)
                    .ConfigureAwait(false);
            }

            var knownKey = await _hostRepository.GetHostKeyAsync(host.HostId, cancellationToken)
                .ConfigureAwait(false);

            var authMethod = BuildAuthenticationMethod(host.Username, host.AuthType, host.PrivateKeyPath, secret);
            var sshInfo = CreateConnectionInfo(host.Address, host.Port, host.Username, authMethod);

            string? presentedAlgorithm = null;
            string? presentedFingerprint = null;
            var hostKeyMismatch = false;
            var requiresTrust = false;

            var sshClient = new SshClient(sshInfo) { KeepAliveInterval = DefaultKeepAlive };
            sshClient.HostKeyReceived += (_, args) =>
            {
                presentedAlgorithm = args.HostKeyName;
                presentedFingerprint = ComputeSha256Fingerprint(args.HostKey);

                if (knownKey is not null)
                {
                    if (string.Equals(knownKey.FingerprintSha256, presentedFingerprint, StringComparison.Ordinal))
                    {
                        args.CanTrust = true;
                    }
                    else
                    {
                        hostKeyMismatch = true;
                        args.CanTrust = false;
                    }
                }
                else if (trustPresentedHostKey)
                {
                    args.CanTrust = true;
                }
                else
                {
                    requiresTrust = true;
                    args.CanTrust = false;
                }
            };

            try
            {
                await sshClient.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (SshConnectionException) when (hostKeyMismatch || requiresTrust)
            {
                sshClient.Dispose();
                stopwatch.Stop();
                var pendingData = new SessionConnectResult(
                    Connected: false,
                    SessionId: Guid.Empty,
                    Generation: 0,
                    LatencyMs: null,
                    HomeDirectory: null,
                    OsPrettyName: null,
                    KernelRelease: null,
                    RequiresHostKeyTrust: requiresTrust,
                    HostKeyMismatch: hostKeyMismatch,
                    HostKeyAlgorithm: presentedAlgorithm,
                    HostKeySha256Fingerprint: presentedFingerprint,
                    ExpectedFingerprintSha256: knownKey?.FingerprintSha256,
                    ErrorMessage: hostKeyMismatch
                        ? "检测到远端主机指纹与历史记录不一致，已自动阻断连接以防范中间人攻击。"
                        : "首次连接该服务器，请核验主机 SHA-256 指纹后确认是否信任。");

                return new OperationResult<SessionConnectResult>(
                    requestId,
                    OperationStatus.Failed,
                    null,
                    pendingData,
                    pendingData.ErrorMessage,
                    stopwatch.ElapsedMilliseconds);
            }

            if (knownKey is null && trustPresentedHostKey && presentedAlgorithm is not null && presentedFingerprint is not null)
            {
                await _hostRepository.SaveHostKeyAsync(
                    new TrustedHostKey(host.HostId, presentedAlgorithm, presentedFingerprint, DateTimeOffset.UtcNow),
                    cancellationToken).ConfigureAwait(false);
            }

            // 建立独立 SFTP 连接（遵循技术方案第 5 节：SshClient 与 SftpClient 独立连接）
            var sftpAuth = BuildAuthenticationMethod(host.Username, host.AuthType, host.PrivateKeyPath, secret);
            var sftpInfo = CreateConnectionInfo(host.Address, host.Port, host.Username, sftpAuth);
            var sftpClient = new SftpClient(sftpInfo) { KeepAliveInterval = DefaultKeepAlive };
            sftpClient.HostKeyReceived += (_, args) =>
            {
                var fp = ComputeSha256Fingerprint(args.HostKey);
                args.CanTrust = string.Equals(fp, presentedFingerprint, StringComparison.Ordinal);
            };

            string? homeDir = null;
            try
            {
                await sftpClient.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
                homeDir = sftpClient.WorkingDirectory;
            }
            catch
            {
                // SFTP 未启用时明确禁用 SFTP 能力，不阻断 SSH 基础能力
                sftpClient.Dispose();
                sftpClient = null;
            }

            var (osName, kernel) = await ProbeBasicSystemInfoAsync(sshClient, timeoutCts.Token).ConfigureAwait(false);
            stopwatch.Stop();

            var sessionId = Guid.NewGuid();
            var session = new ActiveSshSession(sessionId, host, sshClient, sftpClient, osName, kernel, secret, presentedFingerprint);
            _sessions[sessionId] = session;

            var connectData = new SessionConnectResult(
                Connected: true,
                SessionId: sessionId,
                Generation: 1,
                LatencyMs: (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds),
                HomeDirectory: string.IsNullOrWhiteSpace(homeDir) ? "/" : homeDir,
                OsPrettyName: osName,
                KernelRelease: kernel,
                RequiresHostKeyTrust: false,
                HostKeyMismatch: false,
                HostKeyAlgorithm: presentedAlgorithm,
                HostKeySha256Fingerprint: presentedFingerprint,
                ExpectedFingerprintSha256: knownKey?.FingerprintSha256,
                ErrorMessage: null);

            return new OperationResult<SessionConnectResult>(
                requestId,
                OperationStatus.Ok,
                0,
                connectData,
                null,
                stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return FailureResult<SessionConnectResult>(requestId, OperationStatus.Cancelled, "已取消连接。", stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return FailureResult<SessionConnectResult>(requestId, OperationStatus.Timeout, "连接超时（15 秒），请检查主机地址、端口或网络。", stopwatch.ElapsedMilliseconds);
        }
        catch (SshAuthenticationException)
        {
            stopwatch.Stop();
            return FailureResult<SessionConnectResult>(requestId, OperationStatus.Failed, "SSH 认证失败：请检查用户名、密码或私钥及口令。", stopwatch.ElapsedMilliseconds);
        }
        catch (SocketException ex)
        {
            stopwatch.Stop();
            return FailureResult<SessionConnectResult>(requestId, OperationStatus.Failed, $"网络连接失败（{ex.SocketErrorCode}），请检查主机地址与端口。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<SessionConnectResult>(requestId, OperationStatus.Failed, $"连接失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<OperationResult<ConnectionTestResult>> TestConnectionAsync(
        CreateHostRequest request,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultConnectTimeout);

        try
        {
            var authMethod = BuildAuthenticationMethod(request.Username, request.AuthType, request.PrivateKeyPath, request.Secret);
            var connectionInfo = CreateConnectionInfo(request.Address, request.Port, request.Username, authMethod);

            string? hostKeyAlgorithm = null;
            string? hostKeySha256 = null;

            using var client = new SshClient(connectionInfo);
            client.HostKeyReceived += (_, args) =>
            {
                hostKeyAlgorithm = args.HostKeyName;
                hostKeySha256 = ComputeSha256Fingerprint(args.HostKey);
                args.CanTrust = true;
            };

            await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            client.Disconnect();
            stopwatch.Stop();

            var data = new ConnectionTestResult(
                Succeeded: true,
                Message: $"连接与认证成功（耗时 {stopwatch.ElapsedMilliseconds} ms）",
                HostKeyAlgorithm: hostKeyAlgorithm,
                HostKeySha256Fingerprint: hostKeySha256,
                DurationMs: stopwatch.ElapsedMilliseconds);

            return new OperationResult<ConnectionTestResult>(requestId, OperationStatus.Ok, 0, data, null, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return FailureResult<ConnectionTestResult>(requestId, OperationStatus.Cancelled, "已取消连接测试。", stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return FailureResult<ConnectionTestResult>(requestId, OperationStatus.Timeout, "连接超时（15 秒），请检查主机地址、端口或防火墙策略。", stopwatch.ElapsedMilliseconds);
        }
        catch (SshAuthenticationException)
        {
            stopwatch.Stop();
            return FailureResult<ConnectionTestResult>(requestId, OperationStatus.Failed, "SSH 认证失败：请检查用户名、密码或私钥及口令是否正确。", stopwatch.ElapsedMilliseconds);
        }
        catch (SocketException ex)
        {
            stopwatch.Stop();
            return FailureResult<ConnectionTestResult>(requestId, OperationStatus.Failed, $"网络不可达或端口拒绝连接（{ex.SocketErrorCode}）。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<ConnectionTestResult>(requestId, OperationStatus.Failed, $"连接测试失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<OperationResult<RemoteDirectoryListing>> ListDirectoryAsync(
        Guid sessionId,
        string? path,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<RemoteDirectoryListing>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (session.SftpClient is null || !session.SftpClient.IsConnected)
        {
            return FailureResult<RemoteDirectoryListing>(requestId, OperationStatus.Failed, "远端 SFTP 子系统不可用或已断开。", 0);
        }

        string targetPath;
        var entries = new List<RemoteFileEntry>();
        var hasRegularFiles = false;

        if (!session.IdentityProbed && session.SshClient.IsConnected)
        {
            await TryProbeRemoteIdentityAsync(session, cancellationToken).ConfigureAwait(false);
        }

        await session.SftpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            targetPath = string.IsNullOrWhiteSpace(path)
                ? session.SftpClient.WorkingDirectory
                : path;

            await foreach (var item in session.SftpClient.ListDirectoryAsync(targetPath, cancellationToken).ConfigureAwait(false))
            {
                if (item.Name is "." or "..")
                {
                    continue;
                }

                var isSymlink = item.IsSymbolicLink;
                var isDir = item.IsDirectory;
                if (isSymlink && !isDir)
                {
                    // 探测软链接目标是否为目录，支持正确渲染目录图标与双击进入
                    try
                    {
                        var targetAttrs = session.SftpClient.GetAttributes(item.FullName);
                        isDir = targetAttrs.IsDirectory;
                    }
                    catch
                    {
                        // 断链或无权 stat 目标时按普通文件展示，不阻断目录加载
                    }
                }

                if (!isDir && !isSymlink)
                {
                    hasRegularFiles = true;
                }

                var isAccessDenied = IsEntryAccessDenied(session, item, isDir);
                entries.Add(new RemoteFileEntry(
                    Name: item.Name,
                    IsDirectory: isDir,
                    SizeDisplay: isDir ? "—" : FormatFileSize(item.Length),
                    ModifiedDisplay: item.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    Permissions: FormatPermissions(item),
                    Owner: item.UserId.ToString(CultureInfo.InvariantCulture),
                    IsSymbolicLink: isSymlink,
                    IsHardLink: false,
                    IsAccessDenied: isAccessDenied));
            }
        }
        catch (Exception ex)
        {
            if (ex.Message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("access denied", StringComparison.OrdinalIgnoreCase))
            {
                session.DeniedPaths.TryAdd(NormalizeUnixDirectory(path), 0);
            }

            stopwatch.Stop();
            return FailureResult<RemoteDirectoryListing>(requestId, OperationStatus.Failed, $"读取目录失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            session.SftpLock.Release();
        }

        // 在 SFTP 锁外探测普通文件硬链接（st_nlink > 1）；子目录深层可读性改为由上层异步二次补标，避免拖慢首屏
        if (hasRegularFiles && session.SshClient.IsConnected)
        {
            var hardLinkedNames = await TryDetectHardLinkedFilesAsync(session, targetPath, cancellationToken).ConfigureAwait(false);
            if (hardLinkedNames.Count > 0)
            {
                for (var i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (!e.IsDirectory && !e.IsSymbolicLink && hardLinkedNames.Contains(e.Name))
                    {
                        entries[i] = e with { IsHardLink = true };
                    }
                }
            }
        }

        var ordered = entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        stopwatch.Stop();
        return new OperationResult<RemoteDirectoryListing>(
            requestId,
            OperationStatus.Ok,
            0,
            new RemoteDirectoryListing(targetPath, ordered),
            null,
            stopwatch.ElapsedMilliseconds);
    }

    private async Task TryProbeRemoteIdentityAsync(ActiveSshSession session, CancellationToken cancellationToken)
    {
        session.IdentityProbed = true;
        try
        {
            var output = await RunExecAsync(session, "LC_ALL=C id -u && LC_ALL=C id -G", cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output)) return;

            var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length >= 1 && int.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid))
            {
                session.RemoteUid = uid;
            }

            if (lines.Length >= 2)
            {
                foreach (var token in lines[1].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gid))
                    {
                        session.RemoteGids.Add(gid);
                    }
                }
            }
        }
        catch
        {
            // 探测失败时不阻断目录浏览
        }
    }

    private static bool IsEntryAccessDenied(ActiveSshSession session, Renci.SshNet.Sftp.ISftpFile item, bool isDirectory)
    {
        if (session.DeniedPaths.ContainsKey(NormalizeUnixDirectory(item.FullName)))
        {
            return true;
        }

        if (!session.RemoteUid.HasValue)
        {
            return false;
        }

        var uid = session.RemoteUid.Value;
        if (uid == 0)
        {
            return false;
        }

        if (uid == item.UserId)
        {
            return isDirectory ? !(item.OwnerCanRead && item.OwnerCanExecute) : !item.OwnerCanRead;
        }

        if (session.RemoteGids.Contains(item.GroupId))
        {
            return isDirectory ? !(item.GroupCanRead && item.GroupCanExecute) : !item.GroupCanRead;
        }

        return isDirectory ? !(item.OthersCanRead && item.OthersCanExecute) : !item.OthersCanRead;
    }

    public async Task<IReadOnlySet<string>> ProbeUnreadableDirectoriesAsync(
        Guid sessionId,
        string directoryPath,
        IReadOnlyList<string> directoryNames,
        CancellationToken cancellationToken)
    {
        var deniedNames = new HashSet<string>(StringComparer.Ordinal);
        if (directoryNames.Count == 0 || !_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return deniedNames;
        }

        try
        {
            var normalizedParent = NormalizeUnixDirectory(directoryPath);
            var batch = directoryNames.Take(100).ToList();
            var args = string.Join(
                ' ',
                batch.Select(name => EscapePosixSingleQuoted(CombineUnixPath(normalizedParent, name))));
            var cmd = $"LC_ALL=C sh -c 'for p in \"$@\"; do [ -r \"$p\" ] && [ -x \"$p\" ] && find \"$p\" -mindepth 1 -maxdepth 1 -print -quit >/dev/null 2>&1 || printf \"%s\\n\" \"$p\"; done' _ {args}";
            var output = await RunExecAsync(session, cmd, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output)) return deniedNames;

            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var full = rawLine.TrimEnd('\r').TrimEnd('/');
                var name = full.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
                if (!string.IsNullOrEmpty(name))
                {
                    deniedNames.Add(name);
                    session.DeniedPaths.TryAdd(CombineUnixPath(normalizedParent, name), 0);
                }
            }
        }
        catch
        {
            // 后台探测失败静默跳过，不影响正常文件浏览
        }

        return deniedNames;
    }

    private async Task<HashSet<string>> TryDetectHardLinkedFilesAsync(
        ActiveSshSession session,
        string directoryPath,
        CancellationToken cancellationToken)
    {
        var resultSet = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var escapedDir = EscapePosixSingleQuoted(NormalizeUnixDirectory(directoryPath));
            var cmd = $"LC_ALL=C find {escapedDir} -maxdepth 1 -type f -links +1 2>/dev/null";
            var output = await RunExecAsync(session, cmd, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output)) return resultSet;

            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.TrimEnd('\r', '/');
                if (string.IsNullOrEmpty(line)) continue;
                var idx = line.LastIndexOf('/');
                var name = idx >= 0 ? line[(idx + 1)..] : line;
                if (!string.IsNullOrEmpty(name))
                {
                    resultSet.Add(name);
                }
            }
        }
        catch
        {
            // 部分精简设备可能不支持 -links，静默忽略
        }

        return resultSet;
    }

    /// <summary>
    /// 远端原子防覆盖重命名：客户端不提前检查重名，直接由目标主机命令原子执行，重名立即返回失败。
    /// 优先使用 GNU coreutils 9.3+ 的 mv -T --update=none-fail（内核 renameat2 RENAME_NOREPLACE）；
    /// 不支持时：文件使用 POSIX 原子 ln + rm，目录优先通过系统调用 RENAME_NOREPLACE/RENAME_EXCL 原子执行。
    /// </summary>
    public async Task<OperationResult<string>> RenameEntryAsync(
        Guid sessionId,
        string directoryPath,
        string oldName,
        string newName,
        bool isDirectory,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        if (!IsValidSinglePathSegment(oldName) || !IsValidSinglePathSegment(newName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "文件名无效：不能为空、不能为 . 或 ..，且不能包含斜杠或控制字符。", 0);
        }

        var normalizedDir = NormalizeUnixDirectory(directoryPath);
        var oldPath = CombineUnixPath(normalizedDir, oldName);
        var newPath = CombineUnixPath(normalizedDir, newName);
        var command = BuildAtomicNoReplaceRenameCommand(oldPath, newPath, isDirectory);

        try
        {
            var (exitCode, stdout, stderr) = await RunExecDetailedAsync(session, command, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                var message = string.IsNullOrWhiteSpace(detail)
                    ? $"重命名失败（退出码 {exitCode}），目标可能已存在或无权限。"
                    : detail.Trim();
                return new OperationResult<string>(requestId, OperationStatus.Failed, exitCode, null, message, stopwatch.ElapsedMilliseconds);
            }

            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, newPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"重命名失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 在目标服务器指定目录原子创建新文件夹（mkdir，目标已存在时由系统原子报错，绝不覆盖）。
    /// </summary>
    public async Task<OperationResult<string>> CreateDirectoryAsync(
        Guid sessionId,
        string directoryPath,
        string folderName,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        if (!IsValidSinglePathSegment(folderName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "文件夹名称无效。", 0);
        }

        var fullPath = CombineUnixPath(NormalizeUnixDirectory(directoryPath), folderName);
        var escaped = EscapePosixSingleQuoted(fullPath);
        var command = $"LC_ALL=C mkdir -- {escaped}";

        try
        {
            var (exitCode, stdout, stderr) = await RunExecDetailedAsync(session, command, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return new OperationResult<string>(
                    requestId,
                    OperationStatus.Failed,
                    exitCode,
                    null,
                    string.IsNullOrWhiteSpace(detail) ? $"新建文件夹失败（退出码 {exitCode}）。" : detail.Trim(),
                    stopwatch.ElapsedMilliseconds);
            }

            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, fullPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"新建文件夹失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 在目标服务器指定目录原子创建空文件（使用 POSIX noclobber 语义 O_CREAT|O_EXCL，目标已存在则报错，绝不覆盖）。
    /// </summary>
    public async Task<OperationResult<string>> CreateFileAsync(
        Guid sessionId,
        string directoryPath,
        string fileName,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        if (!IsValidSinglePathSegment(fileName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "文件名称无效。", 0);
        }

        var fullPath = CombineUnixPath(NormalizeUnixDirectory(directoryPath), fileName);
        var escaped = EscapePosixSingleQuoted(fullPath);
        var command = $"LC_ALL=C sh -C -c ': > \"$1\"' -- {escaped}";

        try
        {
            var (exitCode, stdout, stderr) = await RunExecDetailedAsync(session, command, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return new OperationResult<string>(
                    requestId,
                    OperationStatus.Failed,
                    exitCode,
                    null,
                    string.IsNullOrWhiteSpace(detail) ? $"新建文件失败（退出码 {exitCode}）。" : detail.Trim(),
                    stopwatch.ElapsedMilliseconds);
            }

            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, fullPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"新建文件失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 永久删除目标服务器上的指定文件或目录（严格校验单段名称且禁止删除根目录）。
    /// </summary>
    public async Task<OperationResult<string>> DeleteEntryAsync(
        Guid sessionId,
        string directoryPath,
        string entryName,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        if (!IsValidSinglePathSegment(entryName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "目标名称无效，已拒绝删除。", 0);
        }

        var normalizedDir = NormalizeUnixDirectory(directoryPath);
        var fullPath = CombineUnixPath(normalizedDir, entryName);
        if (string.IsNullOrWhiteSpace(fullPath) || fullPath == "/")
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "禁止删除根目录。", 0);
        }

        var command = $"LC_ALL=C rm -rf -- {EscapePosixSingleQuoted(fullPath)}";
        try
        {
            var (exitCode, stdout, stderr) = await RunExecDetailedAsync(session, command, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return new OperationResult<string>(
                    requestId,
                    OperationStatus.Failed,
                    exitCode,
                    null,
                    string.IsNullOrWhiteSpace(detail) ? $"删除失败（退出码 {exitCode}）。" : detail.Trim(),
                    stopwatch.ElapsedMilliseconds);
            }

            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, fullPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"删除失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 同服务器内复制或移动文件/目录（严格防命令注入，并禁止将目录复制/移动到自身或子目录中）。
    /// </summary>
    public async Task<OperationResult<string>> CopyOrMoveSameSessionAsync(
        Guid sessionId,
        string sourceDirectory,
        string entryName,
        string destinationDirectory,
        string targetName,
        bool isMove,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        if (!IsValidSinglePathSegment(entryName) || !IsValidSinglePathSegment(targetName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "源或目标文件名无效。", 0);
        }

        var normalizedSrcDir = NormalizeUnixDirectory(sourceDirectory);
        var normalizedDstDir = NormalizeUnixDirectory(destinationDirectory);
        var srcPath = CombineUnixPath(normalizedSrcDir, entryName);
        var dstPath = CombineUnixPath(normalizedDstDir, targetName);

        if (string.IsNullOrWhiteSpace(srcPath) || srcPath == "/")
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "禁止复制或移动根目录。", 0);
        }

        if (string.Equals(normalizedDstDir, srcPath, StringComparison.Ordinal) ||
            normalizedDstDir.StartsWith(srcPath.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "不能将目录复制或移动到自身或其子目录中。", 0);
        }

        if (string.Equals(srcPath, dstPath, StringComparison.Ordinal))
        {
            stopwatch.Stop();
            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, dstPath, null, stopwatch.ElapsedMilliseconds);
        }

        var opVerb = isMove ? "mv" : "cp -a";
        var command = $"LC_ALL=C {opVerb} -- {EscapePosixSingleQuoted(srcPath)} {EscapePosixSingleQuoted(dstPath)}";
        try
        {
            var (exitCode, stdout, stderr) = await RunExecDetailedAsync(session, command, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                var label = isMove ? "移动" : "复制";
                return new OperationResult<string>(
                    requestId,
                    OperationStatus.Failed,
                    exitCode,
                    null,
                    string.IsNullOrWhiteSpace(detail) ? $"{label}失败（退出码 {exitCode}）。" : detail.Trim(),
                    stopwatch.ElapsedMilliseconds);
            }

            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, dstPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            var label = isMove ? "移动" : "复制";
            return FailureResult<string>(requestId, OperationStatus.Failed, $"{label}失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// 跨服务器有界流式复制/移动文件或目录（64 KB 有界缓冲，不落盘宿主机）；
    /// 当 deleteSourceAfterVerified 为 true（剪切/移动）时，必须在目标端全部文件写入并完成大小校验成功后，才允许删除源服务器文件。
    /// </summary>
    public async Task<OperationResult<int>> TransferBetweenSessionsAsync(
        Guid sourceSessionId,
        Guid targetSessionId,
        Guid taskId,
        string sourceDirectory,
        string entryName,
        bool isDirectory,
        string destinationDirectory,
        string targetName,
        bool deleteSourceAfterVerified,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sourceSessionId, out var sourceSession) || sourceSession.SftpClient is not { IsConnected: true } srcClient)
        {
            return FailureResult<int>(requestId, OperationStatus.Failed, "源服务器 SFTP 会话已断开。", 0);
        }

        if (!_sessions.TryGetValue(targetSessionId, out var targetSession) || targetSession.SftpClient is not { IsConnected: true } dstClient)
        {
            return FailureResult<int>(requestId, OperationStatus.Failed, "目标服务器 SFTP 会话已断开。", 0);
        }

        if (!IsValidSinglePathSegment(entryName) || !IsValidSinglePathSegment(targetName))
        {
            return FailureResult<int>(requestId, OperationStatus.Failed, "源或目标名称无效。", 0);
        }

        var normalizedSrcDir = NormalizeUnixDirectory(sourceDirectory);
        var normalizedDstDir = NormalizeUnixDirectory(destinationDirectory);
        var srcRoot = CombineUnixPath(normalizedSrcDir, entryName);
        var dstRoot = CombineUnixPath(normalizedDstDir, targetName);

        // 按确定性顺序获取双端 SFTP 锁，杜绝双向并发传输时的死锁
        var firstLock = sourceSessionId.CompareTo(targetSessionId) <= 0 ? sourceSession.SftpLock : targetSession.SftpLock;
        var secondLock = ReferenceEquals(firstLock, sourceSession.SftpLock) ? targetSession.SftpLock : sourceSession.SftpLock;
        var acquiredFirst = false;
        var acquiredSecond = false;

        try
        {
            await firstLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquiredFirst = true;
            if (!ReferenceEquals(firstLock, secondLock))
            {
                await secondLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquiredSecond = true;
            }

            var filesToTransfer = new List<(string SrcFile, string DstFile, long Size)>();
            var dirsToCreate = new List<string>();

            await Task.Run(() =>
            {
                if (!isDirectory)
                {
                    var attr = srcClient.GetAttributes(srcRoot);
                    if (!attr.IsRegularFile)
                    {
                        throw new IOException("仅支持跨服务器传输普通文件或目录。");
                    }

                    filesToTransfer.Add((srcRoot, dstRoot, Math.Max(0, attr.Size)));
                }
                else
                {
                    dirsToCreate.Add(dstRoot);
                    var queue = new Queue<(string Src, string Dst)>();
                    queue.Enqueue((srcRoot, dstRoot));

                    while (queue.Count > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (curSrc, curDst) = queue.Dequeue();
                        foreach (var item in srcClient.ListDirectory(curSrc))
                        {
                            if (item.Name is "." or "..") continue;
                            if (item.IsSymbolicLink) continue;

                            var childDst = CombineUnixPath(curDst, item.Name);
                            if (item.IsDirectory)
                            {
                                dirsToCreate.Add(childDst);
                                queue.Enqueue((item.FullName, childDst));
                            }
                            else if (item.IsRegularFile)
                            {
                                filesToTransfer.Add((item.FullName, childDst, Math.Max(0, item.Length)));
                            }
                        }
                    }
                }
            }, cancellationToken).ConfigureAwait(false);

            var totalBytes = filesToTransfer.Sum(f => f.Size);
            long transferredBytes = 0;
            var totalFiles = filesToTransfer.Count;
            var completedFiles = 0;
            var lastReportTick = Environment.TickCount64;
            var buffer = new byte[65536];

            // 1. 在目标服务器创建目录结构
            await Task.Run(() =>
            {
                foreach (var dir in dirsToCreate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!dstClient.Exists(dir))
                    {
                        dstClient.CreateDirectory(dir);
                    }
                }
            }, cancellationToken).ConfigureAwait(false);

            // 2. 逐文件 64 KB 有界流式传输 + 逐文件目标大小校验
            foreach (var (srcFile, dstFile, expectedSize) in filesToTransfer)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await using var input = srcClient.OpenRead(srcFile);
                await using (var output = dstClient.Create(dstFile))
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                        if (read == 0) break;

                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        transferredBytes += read;

                        var now = Environment.TickCount64;
                        if (now - lastReportTick >= 120)
                        {
                            lastReportTick = now;
                            var elapsedSec = Math.Max(0.1, stopwatch.Elapsed.TotalSeconds);
                            progress?.Report(new UploadProgressReport(
                                taskId,
                                deleteSourceAfterVerified ? "跨机流式移动中…" : "跨机流式复制中…",
                                transferredBytes,
                                Math.Max(totalBytes, transferredBytes),
                                transferredBytes / elapsedSec,
                                completedFiles,
                                Math.Max(1, totalFiles),
                                Path.GetFileName(srcFile)));
                        }
                    }

                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                // 强制目标校验：确认目标文件存在且字节数与源文件严格一致
                var verifiedSize = await Task.Run(() =>
                {
                    var dstAttr = dstClient.GetAttributes(dstFile);
                    return dstAttr.IsRegularFile ? dstAttr.Size : -1L;
                }, cancellationToken).ConfigureAwait(false);

                if (verifiedSize != expectedSize)
                {
                    throw new IOException($"目标文件校验失败：{Path.GetFileName(dstFile)}（期望 {expectedSize} B，实际 {verifiedSize} B），已保留源文件。");
                }

                completedFiles++;
            }

            // 释放双端 SFTP 锁后再执行源端删除，避免持锁阻塞其他操作
            if (acquiredSecond)
            {
                secondLock.Release();
                acquiredSecond = false;
            }
            if (acquiredFirst)
            {
                firstLock.Release();
                acquiredFirst = false;
            }

            // 3. 剪切/移动模式：仅在全部文件目标校验成功后才删除源服务器文件
            if (deleteSourceAfterVerified)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new UploadProgressReport(
                    taskId,
                    "目标校验通过，正在清理源文件…",
                    totalBytes,
                    Math.Max(1, totalBytes),
                    transferredBytes / Math.Max(0.1, stopwatch.Elapsed.TotalSeconds),
                    completedFiles,
                    Math.Max(1, totalFiles),
                    entryName));

                var deleteResult = await DeleteEntryAsync(sourceSessionId, normalizedSrcDir, entryName, cancellationToken).ConfigureAwait(false);
                if (deleteResult.Status != OperationStatus.Ok)
                {
                    stopwatch.Stop();
                    return FailureResult<int>(
                        requestId,
                        OperationStatus.Failed,
                        $"文件已成功复制到目标服务器，但删除源文件失败：{deleteResult.Error}",
                        stopwatch.ElapsedMilliseconds);
                }
            }

            stopwatch.Stop();
            progress?.Report(new UploadProgressReport(
                taskId,
                deleteSourceAfterVerified ? "跨机移动完成（已校验）" : "跨机复制完成",
                totalBytes,
                Math.Max(1, totalBytes),
                transferredBytes / Math.Max(0.1, stopwatch.Elapsed.TotalSeconds),
                completedFiles,
                Math.Max(1, totalFiles),
                entryName));

            return new OperationResult<int>(requestId, OperationStatus.Ok, 0, Math.Max(1, completedFiles), null, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return FailureResult<int>(requestId, OperationStatus.Cancelled, "跨服务器传输已取消（源文件未删除）。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<int>(requestId, OperationStatus.Failed, $"跨服务器传输失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (acquiredSecond) secondLock.Release();
            if (acquiredFirst) firstLock.Release();
        }
    }

    /// <summary>
    /// 在目标服务器上流式压缩指定文件/目录或当前整个目录为 .tar.gz（先写入临时文件并排除自身，实时上报进度，支持取消）。
    /// </summary>
    public async Task<OperationResult<string>> CompressPathAsync(
        Guid sessionId,
        Guid taskId,
        string workingDirectory,
        IReadOnlyList<string>? targetEntryNames,
        string archiveName,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (!IsValidSinglePathSegment(archiveName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "目标压缩文件名无效。", 0);
        }

        var normalizedTargets = targetEntryNames?
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (normalizedTargets is { Length: > 0 } && normalizedTargets.Any(name => !IsValidSinglePathSegment(name)))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "待压缩目标名称无效。", 0);
        }

        var normalizedDir = NormalizeUnixDirectory(workingDirectory);
        var tempArchiveName = $".octodesk.tmp.{Guid.NewGuid():N}.tar.gz";
        var tempArchivePath = CombineUnixPath(normalizedDir, tempArchiveName);
        var finalArchivePath = CombineUnixPath(normalizedDir, archiveName);

        progress?.Report(new UploadProgressReport(taskId, "统计文件中…", 0, 0, 0, 0, 0, archiveName));

        var auth = BuildAuthenticationMethod(session.Host.Username, session.Host.AuthType, session.Host.PrivateKeyPath, session.Secret);
        var info = CreateConnectionInfo(session.Host.Address, session.Host.Port, session.Host.Username, auth);
        using var execClient = new SshClient(info) { KeepAliveInterval = DefaultKeepAlive };
        execClient.HostKeyReceived += (_, args) =>
        {
            var fp = ComputeSha256Fingerprint(args.HostKey);
            args.CanTrust = string.Equals(fp, session.TrustedFingerprint, StringComparison.Ordinal);
        };

        var committed = false;
        try
        {
            await execClient.ConnectAsync(cancellationToken).ConfigureAwait(false);

            var escapedDir = EscapePosixSingleQuoted(normalizedDir);
            var escapedTemp = EscapePosixSingleQuoted(tempArchivePath);
            var escapedFinal = EscapePosixSingleQuoted(finalArchivePath);
            var escapedArchiveName = EscapePosixSingleQuoted(archiveName);

            // 1. 统计总条目数用于精确百分比计算
            string countCmd;
            string compressCmd;
            if (normalizedTargets is null || normalizedTargets.Length == 0)
            {
                countCmd = $"LC_ALL=C find {escapedDir} ! -name '.octodesk.tmp.*' ! -name {escapedArchiveName} 2>/dev/null | wc -l";
                compressCmd = $"LC_ALL=C tar -czvf {escapedTemp} --exclude='.octodesk.tmp.*' --exclude={escapedArchiveName} -C {escapedDir} . 2>&1";
            }
            else
            {
                var findPaths = string.Join(" ", normalizedTargets.Select(name => EscapePosixSingleQuoted(CombineUnixPath(normalizedDir, name))));
                var tarTargets = string.Join(" ", normalizedTargets.Select(EscapePosixSingleQuoted));
                countCmd = $"LC_ALL=C find {findPaths} 2>/dev/null | wc -l";
                compressCmd = $"LC_ALL=C tar -czvf {escapedTemp} -C {escapedDir} -- {tarTargets} 2>&1";
            }

            var totalItems = await CountCommandLinesAsync(execClient, countCmd, cancellationToken).ConfigureAwait(false);
            totalItems = Math.Max(1, totalItems);

            var (exitCode, lastErrorLine) = await RunStreamingArchiveCommandAsync(
                execClient,
                compressCmd,
                taskId,
                "压缩中",
                totalItems,
                progress,
                cancellationToken).ConfigureAwait(false);

            if (exitCode != 0)
            {
                stopwatch.Stop();
                return new OperationResult<string>(
                    requestId,
                    OperationStatus.Failed,
                    exitCode,
                    null,
                    string.IsNullOrWhiteSpace(lastErrorLine) ? $"压缩失败（退出码 {exitCode}）。" : lastErrorLine,
                    stopwatch.ElapsedMilliseconds);
            }

            // 3. 将临时压缩包原子提交为最终名称
            var commitCmd = $"LC_ALL=C mv -f -- {escapedTemp} {escapedFinal}";
            using (var mvCmd = execClient.CreateCommand(commitCmd))
            {
                await Task.Run(() => mvCmd.Execute(), cancellationToken).ConfigureAwait(false);
                if (mvCmd.ExitStatus != 0)
                {
                    throw new IOException(string.IsNullOrWhiteSpace(mvCmd.Error) ? "提交压缩文件失败。" : mvCmd.Error.Trim());
                }
            }

            committed = true;
            progress?.Report(new UploadProgressReport(taskId, "已完成", 0, 0, 0, totalItems, totalItems, archiveName));
            stopwatch.Stop();
            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, finalArchivePath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Cancelled, "压缩已取消。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"压缩失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (!committed && execClient.IsConnected)
            {
                try
                {
                    using var cleanup = execClient.CreateCommand($"rm -f -- {EscapePosixSingleQuoted(tempArchivePath)}");
                    cleanup.Execute();
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>
    /// 在目标服务器上流式解压常见归档（.tar.gz/.tgz/.tar/.tar.bz2/.tar.xz/.zip/.gz），实时上报进度并支持取消。
    /// </summary>
    public async Task<OperationResult<string>> ExtractArchiveAsync(
        Guid sessionId,
        Guid taskId,
        string directoryPath,
        string archiveName,
        string destinationFolderName,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (!IsValidSinglePathSegment(archiveName) || !IsValidSinglePathSegment(destinationFolderName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "压缩包或目标目录名称无效。", 0);
        }

        var normalizedDir = NormalizeUnixDirectory(directoryPath);
        var archivePath = CombineUnixPath(normalizedDir, archiveName);
        var destDirPath = CombineUnixPath(normalizedDir, destinationFolderName);
        var lower = archiveName.ToLowerInvariant();

        progress?.Report(new UploadProgressReport(taskId, "读取归档清单中…", 0, 0, 0, 0, 0, archiveName));

        var auth = BuildAuthenticationMethod(session.Host.Username, session.Host.AuthType, session.Host.PrivateKeyPath, session.Secret);
        var info = CreateConnectionInfo(session.Host.Address, session.Host.Port, session.Host.Username, auth);
        using var execClient = new SshClient(info) { KeepAliveInterval = DefaultKeepAlive };
        execClient.HostKeyReceived += (_, args) =>
        {
            var fp = ComputeSha256Fingerprint(args.HostKey);
            args.CanTrust = string.Equals(fp, session.TrustedFingerprint, StringComparison.Ordinal);
        };

        try
        {
            await execClient.ConnectAsync(cancellationToken).ConfigureAwait(false);

            var escapedArchive = EscapePosixSingleQuoted(archivePath);
            var escapedDestDir = EscapePosixSingleQuoted(destDirPath);

            string countCmd;
            string extractCmd;

            if (lower.EndsWith(".zip", StringComparison.Ordinal))
            {
                countCmd = $"LC_ALL=C unzip -Z1 {escapedArchive} 2>/dev/null | wc -l";
                extractCmd = $"LC_ALL=C mkdir -p -- {escapedDestDir} && LC_ALL=C unzip -o {escapedArchive} -d {escapedDestDir} 2>&1";
            }
            else if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) ||
                     lower.EndsWith(".tgz", StringComparison.Ordinal) ||
                     lower.EndsWith(".tar", StringComparison.Ordinal) ||
                     lower.EndsWith(".tar.bz2", StringComparison.Ordinal) ||
                     lower.EndsWith(".tar.xz", StringComparison.Ordinal) ||
                     lower.EndsWith(".tar.zst", StringComparison.Ordinal))
            {
                countCmd = $"LC_ALL=C tar -tf {escapedArchive} 2>/dev/null | wc -l";
                extractCmd = $"LC_ALL=C mkdir -p -- {escapedDestDir} && LC_ALL=C tar -xvf {escapedArchive} -C {escapedDestDir} 2>&1";
            }
            else if (lower.EndsWith(".gz", StringComparison.Ordinal))
            {
                var outFile = CombineUnixPath(normalizedDir, destinationFolderName);
                countCmd = "echo 1";
                extractCmd = $"LC_ALL=C gzip -dc -- {escapedArchive} > {EscapePosixSingleQuoted(outFile)} 2>&1";
            }
            else
            {
                stopwatch.Stop();
                return FailureResult<string>(requestId, OperationStatus.Failed, $"暂不支持自动解压该归档格式：{archiveName}", stopwatch.ElapsedMilliseconds);
            }

            var totalItems = await CountCommandLinesAsync(execClient, countCmd, cancellationToken).ConfigureAwait(false);
            totalItems = Math.Max(1, totalItems);

            var (exitCode, lastErrorLine) = await RunStreamingArchiveCommandAsync(
                execClient,
                extractCmd,
                taskId,
                "解压中",
                totalItems,
                progress,
                cancellationToken).ConfigureAwait(false);

            if (exitCode != 0)
            {
                stopwatch.Stop();
                return new OperationResult<string>(
                    requestId,
                    OperationStatus.Failed,
                    exitCode,
                    null,
                    string.IsNullOrWhiteSpace(lastErrorLine) ? $"解压失败（退出码 {exitCode}）。" : lastErrorLine,
                    stopwatch.ElapsedMilliseconds);
            }

            progress?.Report(new UploadProgressReport(taskId, "已完成", 0, 0, 0, totalItems, totalItems, destinationFolderName));
            stopwatch.Stop();
            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, destDirPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Cancelled, "解压已取消。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"解压失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    private static async Task<int> CountCommandLinesAsync(SshClient client, string commandText, CancellationToken cancellationToken)
    {
        try
        {
            using var cmd = client.CreateCommand(commandText);
            var text = await Task.Run(() => cmd.Execute(), cancellationToken).ConfigureAwait(false);
            return int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 1;
        }
        catch
        {
            return 1;
        }
    }

    private static async Task<(int ExitCode, string LastLine)> RunStreamingArchiveCommandAsync(
        SshClient client,
        string commandText,
        Guid taskId,
        string stateText,
        int totalItems,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        using var cmd = client.CreateCommand(commandText);
        var asyncResult = cmd.BeginExecute();

        using var reg = cancellationToken.Register(() =>
        {
            try { cmd.CancelAsync(); } catch { }
        });

        var processed = 0;
        var lastLine = string.Empty;
        var watch = Stopwatch.StartNew();
        var lastReportMs = 0L;

        using var reader = new StreamReader(cmd.OutputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                if (asyncResult.IsCompleted) break;
                await Task.Delay(30, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            lastLine = trimmed;
            processed++;

            var elapsed = watch.ElapsedMilliseconds;
            if (elapsed - lastReportMs >= 150)
            {
                lastReportMs = elapsed;
                var clampedDone = Math.Min(processed, Math.Max(1, totalItems - 1));
                progress?.Report(new UploadProgressReport(
                    taskId,
                    stateText,
                    0,
                    0,
                    0,
                    clampedDone,
                    totalItems,
                    trimmed));
            }
        }

        cmd.EndExecute(asyncResult);
        cancellationToken.ThrowIfCancellationRequested();
        return (cmd.ExitStatus ?? -1, lastLine);
    }

    internal static bool IsValidSinglePathSegment(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name is "." or "..") return false;
        return !name.Any(ch => ch is '/' or '\\' or '\0' or '\r' or '\n');
    }

    internal static string BuildAtomicNoReplaceRenameCommand(string oldPath, string newPath, bool isDirectory)
    {
        var oldEscaped = EscapePosixSingleQuoted(oldPath);
        var newEscaped = EscapePosixSingleQuoted(newPath);

        if (!isDirectory)
        {
            // 文件：优先 GNU mv -T --update=none-fail（原子 RENAME_NOREPLACE）；否则使用 POSIX 原子 ln + rm（重名直接 EEXIST 失败）
            return
                $"LC_ALL=C sh -c '" +
                $"if mv --help 2>&1 | grep -q \"none-fail\"; then " +
                $"mv -T --update=none-fail -- \"$1\" \"$2\"; " +
                $"else " +
                $"ln -- \"$1\" \"$2\" && rm -- \"$1\"; " +
                $"fi' -- {oldEscaped} {newEscaped}";
        }

        // 目录：优先 GNU mv -T --update=none-fail；否则在 macOS/Linux 上直接调用内核原子 renamex_np(RENAME_EXCL) / renameat2(RENAME_NOREPLACE)
        return
            $"LC_ALL=C sh -c '" +
            $"if mv --help 2>&1 | grep -q \"none-fail\"; then " +
            $"mv -T --update=none-fail -- \"$1\" \"$2\"; " +
            $"elif command -v python3 >/dev/null 2>&1; then " +
            $"python3 -c \"import ctypes, os, sys; " +
            $"s, d = os.fsencode(sys.argv[1]), os.fsencode(sys.argv[2]); " +
            $"libc = ctypes.CDLL(None, use_errno=True); " +
            $"r = libc.renamex_np(s, d, 4) if sys.platform == \\\"darwin\\\" else libc.renameat2(-100, s, -100, d, 1); " +
            $"e = ctypes.get_errno(); " +
            $"sys.exit(0) if r == 0 else (sys.stderr.write(os.strerror(e) + chr(10)), sys.exit(1))\" \"$1\" \"$2\"; " +
            $"else " +
            $"mv -n -- \"$1\" \"$2\"; " +
            $"fi' -- {oldEscaped} {newEscaped}";
    }

    public async Task<OperationResult<SystemMetricsSnapshot>> SampleMetricsAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<SystemMetricsSnapshot>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        const string probeScript =
            "LC_ALL=C sh -c '" +
            "OS=$(uname -s 2>/dev/null || echo Linux); " +
            "echo \"===PLATFORM===\"; echo \"$OS\"; " +
            "if [ \"$OS\" = \"Darwin\" ]; then " +
            "echo \"===CORES===\"; sysctl -n hw.logicalcpu 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 0; " +
            "echo \"===CPU_PCT===\"; ps -A -o pcpu= 2>/dev/null | awk \"{s+=\\$1} END {printf \\\"%.2f\\n\\\", s}\"; " +
            "echo \"===LOAD===\"; sysctl -n vm.loadavg 2>/dev/null | tr -d \"{}\"; " +
            "echo \"===MEM_DARWIN===\"; sysctl -n hw.memsize 2>/dev/null; vm_stat 2>/dev/null; " +
            "echo \"===SWAP_DARWIN===\"; sysctl -n vm.swapusage 2>/dev/null; " +
            "echo \"===UPTIME_DARWIN===\"; sysctl -n kern.boottime 2>/dev/null; date +%s 2>/dev/null; " +
            "echo \"===NET_DARWIN===\"; netstat -ibn 2>/dev/null | awk \"NR>1 && \\$3 ~ /^<Link#/ && \\$1 != \\\"lo0\\\" {print \\$1 \\\": \\\" \\$(NF-4) \\\" \\\" \\$(NF-1)}\"; " +
            "echo \"===DISKIO_DARWIN===\"; ioreg -c IOBlockStorageDriver -r -w 0 2>/dev/null | grep -E \"\\\"Statistics\\\"\"; " +
            "echo \"===DISK_UNIT===\"; echo K; " +
            "echo \"===DISK===\"; df -P -k / 2>/dev/null | tail -n 1; " +
            "echo \"===MOUNTS===\"; df -P -k 2>/dev/null | tail -n +2 | grep -vE \"^(devfs|map )\"; " +
            "echo \"===PROCS===\"; ps -A -r -o pid=,user=,pcpu=,pmem=,rss=,etime=,stat=,lstart=,args= 2>/dev/null | head -n 120; " +
            "else " +
            "echo \"===CPU===\"; head -n 1 /proc/stat 2>/dev/null; " +
            "echo \"===CORES===\"; nproc 2>/dev/null || echo 0; " +
            "echo \"===LOAD===\"; cat /proc/loadavg 2>/dev/null; " +
            "echo \"===MEM===\"; grep -E \"^(MemTotal|MemAvailable|Buffers|Cached|SwapTotal|SwapFree):\" /proc/meminfo 2>/dev/null; " +
            "echo \"===UPTIME===\"; cat /proc/uptime 2>/dev/null; " +
            "echo \"===NET===\"; tail -n +3 /proc/net/dev 2>/dev/null; " +
            "echo \"===DISKIO===\"; cat /proc/diskstats 2>/dev/null; " +
            "echo \"===DISK_UNIT===\"; echo B; " +
            "echo \"===DISK===\"; df -P -B1 / 2>/dev/null | tail -n 1; " +
            "echo \"===MOUNTS===\"; df -P -B1 -x tmpfs -x devtmpfs -x squashfs -x overlay -x efivarfs 2>/dev/null | tail -n +2; " +
            "echo \"===PROCS===\"; (ps -eo pid=,user:20=,pcpu=,pmem=,rss=,etime=,stat=,lstart=,args= --sort=-pcpu 2>/dev/null || ps -eo pid=,user=,pcpu=,pmem=,rss=,etime=,stat=,lstart=,args= 2>/dev/null) | head -n 120; " +
            "fi" +
            "'";

        try
        {
            var output = await RunExecAsync(session, probeScript, cancellationToken).ConfigureAwait(false);
            var snapshot = ParseMetricsOutput(session, output);
            stopwatch.Stop();

            return new OperationResult<SystemMetricsSnapshot>(
                requestId,
                OperationStatus.Ok,
                0,
                snapshot,
                null,
                stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<SystemMetricsSnapshot>(requestId, OperationStatus.Failed, $"采样系统监控失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<OperationResult<string>> TerminateProcessAsync(
        Guid sessionId,
        int pid,
        string expectedStartTime,
        bool forceKill,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (pid <= 1)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "禁止结束系统核心进程（PID <= 1）。", 0);
        }

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        var signal = forceKill ? "-KILL" : "-TERM";
        var escapedExpected = EscapePosixSingleQuoted(expectedStartTime?.Trim() ?? string.Empty);

        // 结束前先复核 PID 与启动时间，防止 PID 复用导致误杀其他进程（位置参数安全传参，零注入）
        var command =
            $"LC_ALL=C sh -c '" +
            $"PID=\"$1\"; EXPECTED=\"$2\"; " +
            $"ACTUAL=$(ps -p \"$PID\" -o lstart= 2>/dev/null | sed \"s/^ *//;s/ *$//\"); " +
            $"if [ -z \"$ACTUAL\" ]; then echo \"OCTO_GONE\"; exit 0; fi; " +
            $"if [ -n \"$EXPECTED\" ] && [ \"$ACTUAL\" != \"$EXPECTED\" ]; then echo \"OCTO_MISMATCH\"; exit 2; fi; " +
            $"kill {signal} \"$PID\" 2>&1 && echo \"OCTO_OK\"" +
            $"' -- {pid} {escapedExpected}";

        try
        {
            var output = await RunExecAsync(session, command, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            var trimmed = output.Trim();
            if (trimmed.Contains("OCTO_MISMATCH", StringComparison.Ordinal))
            {
                return FailureResult<string>(requestId, OperationStatus.Failed, $"进程 PID {pid} 的启动时间已变化（可能已退出并发生 PID 复用），已中止结束操作。", stopwatch.ElapsedMilliseconds);
            }

            if (trimmed.Contains("OCTO_GONE", StringComparison.Ordinal))
            {
                return new OperationResult<string>(requestId, OperationStatus.Ok, 0, $"进程 PID {pid} 已不存在。", null, stopwatch.ElapsedMilliseconds);
            }

            if (trimmed.Contains("OCTO_OK", StringComparison.Ordinal))
            {
                var actionText = forceKill ? "强制结束 (SIGKILL)" : "优雅结束 (SIGTERM)";
                return new OperationResult<string>(requestId, OperationStatus.Ok, 0, $"已向进程 PID {pid} 发送 {actionText} 信号。", null, stopwatch.ElapsedMilliseconds);
            }

            return FailureResult<string>(requestId, OperationStatus.Failed, string.IsNullOrWhiteSpace(trimmed) ? "结束进程失败（权限不足或进程受保护）。" : $"结束进程失败：{trimmed}", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"结束进程失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<OperationResult<IReadOnlyList<RemoteServiceEntry>>> ListServicesAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<IReadOnlyList<RemoteServiceEntry>>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        try
        {
            var manager = (await RunExecAsync(
                session,
                "command -v systemctl >/dev/null 2>&1 && echo SYSTEMD || (command -v launchctl >/dev/null 2>&1 && echo LAUNCHD || echo NONE)",
                cancellationToken).ConfigureAwait(false)).Trim();

            IReadOnlyList<RemoteServiceEntry> services;
            if (manager.Equals("SYSTEMD", StringComparison.Ordinal))
            {
                var output = await RunExecAsync(
                    session,
                    "LC_ALL=C systemctl list-units --type=service --all --no-pager --no-legend",
                    cancellationToken).ConfigureAwait(false);
                services = ParseSystemdServices(output);
            }
            else if (manager.Equals("LAUNCHD", StringComparison.Ordinal))
            {
                var output = await RunExecAsync(
                    session,
                    "LC_ALL=C launchctl list 2>/dev/null | tail -n +2",
                    cancellationToken).ConfigureAwait(false);
                services = ParseLaunchdServices(output);
            }
            else
            {
                stopwatch.Stop();
                return FailureResult<IReadOnlyList<RemoteServiceEntry>>(
                    requestId,
                    OperationStatus.Failed,
                    "当前服务器未检测到 systemd（systemctl）或 macOS launchd（launchctl）。",
                    stopwatch.ElapsedMilliseconds);
            }

            stopwatch.Stop();

            return new OperationResult<IReadOnlyList<RemoteServiceEntry>>(
                requestId,
                OperationStatus.Ok,
                0,
                services,
                null,
                stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<IReadOnlyList<RemoteServiceEntry>>(requestId, OperationStatus.Failed, $"获取服务列表失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<OperationResult<string>> ExecuteServiceActionAsync(
        Guid sessionId,
        string unitName,
        string action,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!AllowedServiceActions.Contains(action))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, $"不支持的服务操作：{action}", 0);
        }

        if (string.IsNullOrWhiteSpace(unitName) || unitName.StartsWith('-') || !SafeUnitNameRegex().IsMatch(unitName))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "服务名称包含非法字符，已拒绝执行。", 0);
        }

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.SshClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SSH 会话未连接。", 0);
        }

        var escapedUnit = EscapePosixSingleQuoted(unitName);

        try
        {
            var manager = (await RunExecAsync(
                session,
                "command -v systemctl >/dev/null 2>&1 && echo SYSTEMD || (command -v launchctl >/dev/null 2>&1 && echo LAUNCHD || echo NONE)",
                cancellationToken).ConfigureAwait(false)).Trim();

            string command;
            string managerLabel;
            if (manager.Equals("SYSTEMD", StringComparison.Ordinal))
            {
                managerLabel = "systemctl";
                command = $"LC_ALL=C sudo -n systemctl {action} -- {escapedUnit} 2>&1 || LC_ALL=C systemctl {action} -- {escapedUnit} 2>&1";
            }
            else if (manager.Equals("LAUNCHD", StringComparison.Ordinal))
            {
                managerLabel = "launchctl";
                command = action switch
                {
                    "start" => $"LC_ALL=C launchctl start -- {escapedUnit} 2>&1 || LC_ALL=C launchctl start {escapedUnit} 2>&1",
                    "stop" => $"LC_ALL=C launchctl stop -- {escapedUnit} 2>&1 || LC_ALL=C launchctl stop {escapedUnit} 2>&1",
                    _ =>
                        $"LC_ALL=C sh -c 'U=\"$1\"; UID_VAL=$(id -u); " +
                        $"launchctl kickstart -k \"gui/$UID_VAL/$U\" 2>&1 || " +
                        $"launchctl kickstart -k \"user/$UID_VAL/$U\" 2>&1 || " +
                        $"(launchctl stop \"$U\" 2>&1; launchctl start \"$U\" 2>&1)' -- {escapedUnit}"
                };
            }
            else
            {
                stopwatch.Stop();
                return FailureResult<string>(requestId, OperationStatus.Failed, "当前服务器未检测到 systemd 或 launchd 服务管理器。", stopwatch.ElapsedMilliseconds);
            }

            var (exitCode, stdout, stderr) = await RunExecDetailedAsync(session, command, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            if (exitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return new OperationResult<string>(
                    requestId,
                    OperationStatus.Failed,
                    exitCode,
                    null,
                    string.IsNullOrWhiteSpace(err) ? $"{managerLabel} {action} 执行失败（退出码 {exitCode}），可能需要管理员权限。" : err.Trim(),
                    stopwatch.ElapsedMilliseconds);
            }

            return new OperationResult<string>(
                requestId,
                OperationStatus.Ok,
                exitCode,
                $"已执行 {managerLabel} {action} {unitName}",
                null,
                stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"执行服务操作失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
    }

    public async Task<OperationResult<RemoteWorkspaceSettings>> LoadRemoteSettingsAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<RemoteWorkspaceSettings>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (session.SftpClient is null || !session.SftpClient.IsConnected)
        {
            return new OperationResult<RemoteWorkspaceSettings>(requestId, OperationStatus.Ok, 0, new RemoteWorkspaceSettings(), null, 0);
        }

        if (!session.IdentityProbed && session.SshClient.IsConnected)
        {
            await TryProbeRemoteIdentityAsync(session, cancellationToken).ConfigureAwait(false);
        }

        await session.SftpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, settingsPath) = ResolveRemoteSettingsPaths(session.SftpClient.WorkingDirectory);
            var exists = await Task.Run(() => session.SftpClient.Exists(settingsPath), cancellationToken).ConfigureAwait(false);
            if (!exists)
            {
                stopwatch.Stop();
                return new OperationResult<RemoteWorkspaceSettings>(requestId, OperationStatus.Ok, 0, new RemoteWorkspaceSettings(), null, stopwatch.ElapsedMilliseconds);
            }

            var content = await Task.Run(() =>
            {
                using var stream = session.SftpClient.OpenRead(settingsPath);
                if (stream.Length > MaxSettingsBytes)
                {
                    throw new InvalidOperationException("远端 setting.json 超过 64 KB 大小上限，已跳过读取。");
                }

                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }, cancellationToken).ConfigureAwait(false);

            var parsed = JsonSerializer.Deserialize<RemoteWorkspaceSettings>(content, SettingsJsonOptions)
                         ?? new RemoteWorkspaceSettings();
            stopwatch.Stop();

            return new OperationResult<RemoteWorkspaceSettings>(requestId, OperationStatus.Ok, 0, parsed, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new OperationResult<RemoteWorkspaceSettings>(
                requestId,
                OperationStatus.Ok,
                0,
                new RemoteWorkspaceSettings(),
                $"读取远端配置失败，已回退默认设置：{ex.Message}",
                stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            session.SftpLock.Release();
        }
    }

    public async Task<OperationResult<string>> SaveRemoteSettingsAsync(
        Guid sessionId,
        RemoteWorkspaceSettings settings,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (session.SftpClient is null || !session.SftpClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SFTP 不可用，无法保存远端设置。", 0);
        }

        if (!session.IdentityProbed && session.SshClient.IsConnected)
        {
            await TryProbeRemoteIdentityAsync(session, cancellationToken).ConfigureAwait(false);
        }

        await session.SftpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (configDir, settingsPath) = ResolveRemoteSettingsPaths(session.SftpClient.WorkingDirectory);
            var payload = settings with { UpdatedAt = DateTimeOffset.UtcNow };
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, SettingsJsonOptions));
            var tempPath = $"{settingsPath}.tmp.{Guid.NewGuid():N}";

            await Task.Run(() =>
            {
                if (!session.SftpClient.Exists(configDir))
                {
                    session.SftpClient.CreateDirectory(configDir);
                }

                using (var uploadStream = new MemoryStream(bytes))
                {
                    session.SftpClient.UploadFile(uploadStream, tempPath, canOverride: true);
                }

                try
                {
                    if (session.SftpClient.Exists(settingsPath))
                    {
                        session.SftpClient.DeleteFile(settingsPath);
                    }

                    session.SftpClient.RenameFile(tempPath, settingsPath);
                }
                catch
                {
                    // 清理临时文件并抛出错误
                    try { if (session.SftpClient.Exists(tempPath)) session.SftpClient.DeleteFile(tempPath); } catch { }
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, settingsPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"保存远端设置失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            session.SftpLock.Release();
        }
    }

    private const long MaxRemoteWallpaperBytes = 20L * 1024 * 1024;
    private static readonly HashSet<string> AllowedWallpaperExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp"
    };

    public async Task<OperationResult<string>> SaveRemoteWallpaperAsync(
        Guid sessionId,
        string localImagePath,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (session.SftpClient is null || !session.SftpClient.IsConnected)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "SFTP 不可用，无法上传壁纸。", 0);
        }

        if (string.IsNullOrWhiteSpace(localImagePath) || !File.Exists(localImagePath))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "所选本地图片文件不存在。", 0);
        }

        var ext = Path.GetExtension(localImagePath);
        if (string.IsNullOrWhiteSpace(ext) || !AllowedWallpaperExtensions.Contains(ext))
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "仅支持 PNG、JPG、JPEG、WEBP、BMP 格式的壁纸图片。", 0);
        }

        var fileInfo = new FileInfo(localImagePath);
        if (fileInfo.Length <= 0 || fileInfo.Length > MaxRemoteWallpaperBytes)
        {
            return FailureResult<string>(requestId, OperationStatus.Failed, "壁纸图片大小需在 20 MB 以内。", 0);
        }

        await session.SftpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (configDir, _) = ResolveRemoteSettingsPaths(session.SftpClient.WorkingDirectory);
            var targetPath = $"{configDir}/wallpaper{ext.ToLowerInvariant()}";
            var tempPath = $"{targetPath}.tmp.{Guid.NewGuid():N}";

            await Task.Run(() =>
            {
                if (!session.SftpClient.Exists(configDir))
                {
                    session.SftpClient.CreateDirectory(configDir);
                }

                using (var input = File.OpenRead(localImagePath))
                {
                    session.SftpClient.UploadFile(input, tempPath, canOverride: true);
                }

                try
                {
                    // 清理同目录下其他扩展名的旧壁纸文件
                    foreach (var oldExt in AllowedWallpaperExtensions)
                    {
                        var candidate = $"{configDir}/wallpaper{oldExt}";
                        if (!string.Equals(candidate, targetPath, StringComparison.Ordinal) && session.SftpClient.Exists(candidate))
                        {
                            try { session.SftpClient.DeleteFile(candidate); } catch { }
                        }
                    }

                    if (session.SftpClient.Exists(targetPath))
                    {
                        session.SftpClient.DeleteFile(targetPath);
                    }

                    session.SftpClient.RenameFile(tempPath, targetPath);
                }
                catch
                {
                    try { if (session.SftpClient.Exists(tempPath)) session.SftpClient.DeleteFile(tempPath); } catch { }
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            return new OperationResult<string>(requestId, OperationStatus.Ok, 0, targetPath, null, stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<string>(requestId, OperationStatus.Failed, $"上传服务器壁纸失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            session.SftpLock.Release();
        }
    }

    public async Task DeleteRemoteWallpaperAsync(
        Guid sessionId,
        string? remotePath,
        CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.SftpClient is not { IsConnected: true })
        {
            return;
        }

        await session.SftpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (configDir, _) = ResolveRemoteSettingsPaths(session.SftpClient.WorkingDirectory);
            await Task.Run(() =>
            {
                if (!string.IsNullOrWhiteSpace(remotePath) && remotePath.StartsWith(configDir + "/", StringComparison.Ordinal))
                {
                    try { if (session.SftpClient.Exists(remotePath)) session.SftpClient.DeleteFile(remotePath); } catch { }
                }

                foreach (var ext in AllowedWallpaperExtensions)
                {
                    var candidate = $"{configDir}/wallpaper{ext}";
                    try { if (session.SftpClient.Exists(candidate)) session.SftpClient.DeleteFile(candidate); } catch { }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 忽略远端清理失败
        }
        finally
        {
            session.SftpLock.Release();
        }
    }

    private static (string ConfigDir, string SettingsPath) ResolveRemoteSettingsPaths(string? workingDirectory)
    {
        var baseDir = string.IsNullOrWhiteSpace(workingDirectory) ? "/" : workingDirectory.TrimEnd('/');
        if (string.IsNullOrEmpty(baseDir)) baseDir = "/";
        var configDir = baseDir == "/" ? "/.octoDeskSSH" : $"{baseDir}/.octoDeskSSH";
        var settingsPath = $"{configDir}/setting.json";
        return (configDir, settingsPath);
    }

    public async Task<OperationResult<int>> UploadLocalPathAsync(
        Guid sessionId,
        Guid taskId,
        string localPath,
        string remoteDestinationDirectory,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<int>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (string.IsNullOrWhiteSpace(localPath) || (!File.Exists(localPath) && !Directory.Exists(localPath)))
        {
            return FailureResult<int>(requestId, OperationStatus.Failed, "本地源文件或目录不存在。", 0);
        }

        progress?.Report(new UploadProgressReport(taskId, "等待传输槽位…", 0, 0, 0, 0, 0, Path.GetFileName(localPath)));

        var globalAcquired = false;
        var hostAcquired = false;
        string? reservedRemoteKey = null;
        try
        {
            await GlobalTransferSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            globalAcquired = true;
            await session.TransferSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            hostAcquired = true;

            progress?.Report(new UploadProgressReport(taskId, "检查目标目录中…", 0, 0, 0, 0, 0, Path.GetFileName(localPath)));

            var normalizedRemoteRoot = NormalizeUnixDirectory(remoteDestinationDirectory);
            var isSourceDir = Directory.Exists(localPath);
            var originalName = Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(originalName)) originalName = "upload";

            // 为本次传输创建独立 SFTP 连接，不阻塞该主机的目录浏览与其他并行传输
            var auth = BuildAuthenticationMethod(session.Host.Username, session.Host.AuthType, session.Host.PrivateKeyPath, session.Secret);
            var info = CreateConnectionInfo(session.Host.Address, session.Host.Port, session.Host.Username, auth);
            using var transferSftp = new SftpClient(info) { KeepAliveInterval = DefaultKeepAlive };
            transferSftp.HostKeyReceived += (_, args) =>
            {
                var fp = ComputeSha256Fingerprint(args.HostKey);
                args.CanTrust = string.Equals(fp, session.TrustedFingerprint, StringComparison.Ordinal);
            };

            await transferSftp.ConnectAsync(cancellationToken).ConfigureAwait(false);

            // 目标目录重名检测与自动防覆盖重命名（兼容并发同名上传）
            var resolvedRootName = await Task.Run(() =>
            {
                lock (TargetReserveLock)
                {
                    var unique = FileNameConflictResolver.ResolveUniqueName(
                        originalName,
                        isSourceDir,
                        candidate =>
                        {
                            var remoteCandidate = CombineUnixPath(normalizedRemoteRoot, candidate);
                            var reserveKey = $"{session.SessionId:N}:{remoteCandidate}";
                            return ReservedRemoteTargets.Contains(reserveKey) || transferSftp.Exists(remoteCandidate);
                        });

                    var finalRemote = CombineUnixPath(normalizedRemoteRoot, unique);
                    reservedRemoteKey = $"{session.SessionId:N}:{finalRemote}";
                    ReservedRemoteTargets.Add(reservedRemoteKey);
                    return unique;
                }
            }, cancellationToken).ConfigureAwait(false);

            progress?.Report(new UploadProgressReport(
                taskId,
                "扫描文件中…",
                0,
                0,
                0,
                0,
                0,
                resolvedRootName,
                ResolvedItemName: resolvedRootName));

            var plan = await Task.Run(() => BuildUploadPlan(localPath, normalizedRemoteRoot, resolvedRootName, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            var totalBytes = plan.Files.Sum(f => f.Length);
            var totalFiles = plan.Files.Count;

            await Task.Run(() =>
            {
                foreach (var dir in plan.Directories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureRemoteDirectory(transferSftp, dir);
                }
            }, cancellationToken).ConfigureAwait(false);

            long bytesDone = 0;
            var completedFiles = 0;
            var speedWatch = Stopwatch.StartNew();
            var lastReportMs = 0L;
            var lastSpeedSampleMs = 0L;
            long lastSpeedSampleBytes = 0;
            double currentSpeed = 0;

            var buffer = new byte[UploadChunkBytes];

            foreach (var item in plan.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tempPath = $"{item.RemotePath}.octodesk.tmp.{Guid.NewGuid():N}";
                var committed = false;

                try
                {
                    await using var sourceStream = new FileStream(
                        item.LocalPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        UploadChunkBytes,
                        useAsync: true);

                    await using var remoteStream = await Task.Run(
                        () => transferSftp.Create(tempPath, UploadChunkBytes),
                        cancellationToken).ConfigureAwait(false);

                    long fileWritten = 0;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                            .ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        await Task.Run(() => remoteStream.Write(buffer, 0, read), cancellationToken).ConfigureAwait(false);
                        fileWritten += read;
                        bytesDone += read;

                        var elapsedMs = speedWatch.ElapsedMilliseconds;
                        if (elapsedMs - lastReportMs >= 150)
                        {
                            var dtSec = (elapsedMs - lastSpeedSampleMs) / 1000.0;
                            if (dtSec >= 0.25)
                            {
                                var instant = (bytesDone - lastSpeedSampleBytes) / dtSec;
                                currentSpeed = currentSpeed <= 0 ? instant : (currentSpeed * 0.4 + instant * 0.6);
                                lastSpeedSampleMs = elapsedMs;
                                lastSpeedSampleBytes = bytesDone;
                            }

                            lastReportMs = elapsedMs;
                            progress?.Report(new UploadProgressReport(
                                taskId,
                                "传输中",
                                bytesDone,
                                totalBytes,
                                currentSpeed,
                                completedFiles,
                                totalFiles,
                                item.DisplayName));
                        }
                    }

                    await Task.Run(() => remoteStream.Flush(), cancellationToken).ConfigureAwait(false);
                    await remoteStream.DisposeAsync().ConfigureAwait(false);

                    // 校验已写入字节数后提交替换目标文件
                    await Task.Run(() =>
                    {
                        var attrs = transferSftp.GetAttributes(tempPath);
                        if (attrs.Size != fileWritten)
                        {
                            throw new IOException($"文件大小校验不一致：预期 {fileWritten} 字节，远端 {attrs.Size} 字节。");
                        }

                        if (transferSftp.Exists(item.RemotePath))
                        {
                            transferSftp.DeleteFile(item.RemotePath);
                        }

                        transferSftp.RenameFile(tempPath, item.RemotePath);
                    }, cancellationToken).ConfigureAwait(false);

                    committed = true;
                    completedFiles++;
                    progress?.Report(new UploadProgressReport(
                        taskId,
                        completedFiles == totalFiles ? "已完成" : "传输中",
                        bytesDone,
                        totalBytes,
                        currentSpeed,
                        completedFiles,
                        totalFiles,
                        item.DisplayName));
                }
                finally
                {
                    if (!committed)
                    {
                        // 取消或失败时清理本任务临时文件
                        try
                        {
                            if (transferSftp.IsConnected && transferSftp.Exists(tempPath))
                            {
                                transferSftp.DeleteFile(tempPath);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }

            if (totalFiles == 0)
            {
                progress?.Report(new UploadProgressReport(taskId, "已完成（空目录）", 0, 0, 0, 0, 0, Path.GetFileName(localPath)));
            }

            stopwatch.Stop();
            return new OperationResult<int>(requestId, OperationStatus.Ok, 0, completedFiles, null, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            progress?.Report(new UploadProgressReport(taskId, "已取消", 0, 0, 0, 0, 0, Path.GetFileName(localPath)));
            return FailureResult<int>(requestId, OperationStatus.Cancelled, "传输已取消（已清理临时文件）。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<int>(requestId, OperationStatus.Failed, $"上传失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (reservedRemoteKey is not null)
            {
                lock (TargetReserveLock)
                {
                    ReservedRemoteTargets.Remove(reservedRemoteKey);
                }
            }

            if (hostAcquired) session.TransferSlots.Release();
            if (globalAcquired) GlobalTransferSlots.Release();
        }
    }

    private static (List<string> Directories, List<UploadFilePlan> Files) BuildUploadPlan(
        string localPath,
        string remoteRoot,
        string resolvedRootName,
        CancellationToken cancellationToken)
    {
        var dirs = new List<string>();
        var files = new List<UploadFilePlan>();

        var attr = File.GetAttributes(localPath);
        if ((attr & FileAttributes.ReparsePoint) != 0)
        {
            return (dirs, files);
        }

        if (File.Exists(localPath))
        {
            var fi = new FileInfo(localPath);
            var remoteFile = CombineUnixPath(remoteRoot, resolvedRootName);
            files.Add(new UploadFilePlan(fi.FullName, remoteFile, resolvedRootName, fi.Length));
            return (dirs, files);
        }

        var rootDirInfo = new DirectoryInfo(localPath);
        var remoteBaseDir = CombineUnixPath(remoteRoot, resolvedRootName);
        dirs.Add(remoteBaseDir);

        var stack = new Stack<(DirectoryInfo LocalDir, string RemoteDir)>();
        stack.Push((rootDirInfo, remoteBaseDir));

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentLocal, currentRemote) = stack.Pop();

            foreach (var subDir in currentLocal.EnumerateDirectories())
            {
                if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var subRemote = CombineUnixPath(currentRemote, subDir.Name);
                dirs.Add(subRemote);
                stack.Push((subDir, subRemote));
            }

            foreach (var file in currentLocal.EnumerateFiles())
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var remoteFile = CombineUnixPath(currentRemote, file.Name);
                files.Add(new UploadFilePlan(file.FullName, remoteFile, file.Name, file.Length));
            }
        }

        return (dirs, files);
    }

    private static void EnsureRemoteDirectory(SftpClient sftp, string remoteDir)
    {
        if (string.IsNullOrWhiteSpace(remoteDir) || remoteDir == "/") return;
        if (sftp.Exists(remoteDir)) return;

        var segments = remoteDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;
        foreach (var seg in segments)
        {
            current += "/" + seg;
            if (!sftp.Exists(current))
            {
                sftp.CreateDirectory(current);
            }
        }
    }

    private static string NormalizeUnixDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var normalized = path.Trim();
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }

    private static string CombineUnixPath(string baseDir, string name)
    {
        var cleanName = name.Replace('\\', '/').Trim('/');
        return baseDir == "/" ? $"/{cleanName}" : $"{baseDir}/{cleanName}";
    }

    private sealed record UploadFilePlan(string LocalPath, string RemotePath, string DisplayName, long Length);

    public async Task<(long Length, DateTime ModifiedUtc)> StatRegularFileAsync(Guid sessionId, string path, CancellationToken token)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.SftpClient is not { IsConnected: true } client)
            throw new IOException("远端 SFTP 会话已断开。");
        await session.SftpLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var attributes = client.GetAttributes(path);
                if (!attributes.IsRegularFile) throw new IOException("仅支持查看普通文件。");
                return (attributes.Size, attributes.LastWriteTimeUtc);
            }, token).ConfigureAwait(false);
        }
        finally { session.SftpLock.Release(); }
    }

    public async Task<Stream> ReadRegularFileAsync(Guid sessionId, string path, long maximumBytes, CancellationToken token)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.SftpClient is not { IsConnected: true } client)
            throw new IOException("远端 SFTP 会话已断开。");
        await session.SftpLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run<Stream>(async () =>
            {
                var before = client.GetAttributes(path);
                if (!before.IsRegularFile || before.Size < 0 || before.Size > Math.Min(maximumBytes, 256L << 20))
                    throw new IOException("仅支持读取 256 MiB 以内的普通文件。");
                using var input = client.OpenRead(path);
                Stream output;
                if (before.Size <= 10L << 20) output = new MemoryStream((int)before.Size);
                else
                {
                    var options = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                        Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
                    };
                    if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    output = new FileStream(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".partial"), options);
                }
                try
                {
                    var buffer = new byte[65536];
                    long remaining = before.Size;
                    while (remaining > 0)
                    {
                        var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
                        if (count == 0) throw new EndOfStreamException("文件在读取期间被截断。");
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                        remaining -= count;
                    }
                    var after = client.GetAttributes(path);
                    if (input.ReadByte() != -1 || before.Size != after.Size || before.LastWriteTimeUtc != after.LastWriteTimeUtc)
                        throw new IOException("文件在读取期间发生变化，请重新加载。");
                    output.Position = 0;
                    return output;
                }
                catch { await output.DisposeAsync(); throw; }
            }, token).ConfigureAwait(false);
        }
        finally { session.SftpLock.Release(); }
    }

    public async Task<OperationResult<int>> DownloadRemotePathAsync(
        Guid sessionId,
        Guid taskId,
        string remoteSourcePath,
        bool isDirectory,
        string localDestinationDirectory,
        IProgress<UploadProgressReport>? progress,
        CancellationToken cancellationToken,
        string? preferredLocalName = null)
    {
        var requestId = Guid.NewGuid();
        var stopwatch = Stopwatch.StartNew();

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return FailureResult<int>(requestId, OperationStatus.Failed, "会话不存在或已断开。", 0);
        }

        if (string.IsNullOrWhiteSpace(remoteSourcePath) || string.IsNullOrWhiteSpace(localDestinationDirectory))
        {
            return FailureResult<int>(requestId, OperationStatus.Failed, "下载源路径或目标目录无效。", 0);
        }

        var itemName = !string.IsNullOrWhiteSpace(preferredLocalName)
            ? preferredLocalName
            : (remoteSourcePath.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "download");
        progress?.Report(new UploadProgressReport(taskId, "等待传输槽位…", 0, 0, 0, 0, 0, itemName));

        var globalAcquired = false;
        var hostAcquired = false;
        string? reservedLocalPath = null;
        try
        {
            await GlobalTransferSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            globalAcquired = true;
            await session.TransferSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            hostAcquired = true;

            Directory.CreateDirectory(localDestinationDirectory);

            // 目标目录重名检测与自动防覆盖重命名（兼容并发同名下载）
            string resolvedRootName;
            string resolvedLocalTargetPath;
            lock (TargetReserveLock)
            {
                resolvedRootName = FileNameConflictResolver.ResolveUniqueName(
                    itemName,
                    isDirectory,
                    candidate =>
                    {
                        var candidatePath = Path.Combine(localDestinationDirectory, candidate);
                        return ReservedLocalTargets.Contains(candidatePath)
                               || File.Exists(candidatePath)
                               || Directory.Exists(candidatePath);
                    });

                resolvedLocalTargetPath = Path.Combine(localDestinationDirectory, resolvedRootName);
                reservedLocalPath = resolvedLocalTargetPath;
                ReservedLocalTargets.Add(reservedLocalPath);
            }

            progress?.Report(new UploadProgressReport(
                taskId,
                "扫描远端文件中…",
                0,
                0,
                0,
                0,
                0,
                resolvedRootName,
                ResolvedItemName: resolvedRootName,
                ResolvedDestinationPath: resolvedLocalTargetPath));

            var auth = BuildAuthenticationMethod(session.Host.Username, session.Host.AuthType, session.Host.PrivateKeyPath, session.Secret);
            var info = CreateConnectionInfo(session.Host.Address, session.Host.Port, session.Host.Username, auth);
            using var transferSftp = new SftpClient(info) { KeepAliveInterval = DefaultKeepAlive };
            transferSftp.HostKeyReceived += (_, args) =>
            {
                var fp = ComputeSha256Fingerprint(args.HostKey);
                args.CanTrust = string.Equals(fp, session.TrustedFingerprint, StringComparison.Ordinal);
            };

            await transferSftp.ConnectAsync(cancellationToken).ConfigureAwait(false);

            var plan = await Task.Run(
                () => BuildDownloadPlan(transferSftp, remoteSourcePath, isDirectory, localDestinationDirectory, resolvedRootName, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            foreach (var dir in plan.Directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(dir);
            }

            var totalBytes = plan.Files.Sum(f => f.Length);
            var totalFiles = plan.Files.Count;
            long bytesDone = 0;
            var completedFiles = 0;
            var speedWatch = Stopwatch.StartNew();
            var lastReportMs = 0L;
            var lastSpeedSampleMs = 0L;
            long lastSpeedSampleBytes = 0;
            double currentSpeed = 0;
            var buffer = new byte[UploadChunkBytes];

            foreach (var item in plan.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parentDir = Path.GetDirectoryName(item.LocalPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                var tempLocalPath = $"{item.LocalPath}.octodesk.tmp.{Guid.NewGuid():N}";
                var committed = false;

                try
                {
                    await using var remoteStream = await Task.Run(
                        () => transferSftp.OpenRead(item.RemotePath),
                        cancellationToken).ConfigureAwait(false);

                    await using var localStream = new FileStream(
                        tempLocalPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        UploadChunkBytes,
                        useAsync: true);

                    long fileWritten = 0;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var read = await Task.Run(
                            () => remoteStream.Read(buffer, 0, buffer.Length),
                            cancellationToken).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        await localStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        fileWritten += read;
                        bytesDone += read;

                        var elapsedMs = speedWatch.ElapsedMilliseconds;
                        if (elapsedMs - lastReportMs >= 150)
                        {
                            var dtSec = (elapsedMs - lastSpeedSampleMs) / 1000.0;
                            if (dtSec >= 0.25)
                            {
                                var instant = (bytesDone - lastSpeedSampleBytes) / dtSec;
                                currentSpeed = currentSpeed <= 0 ? instant : (currentSpeed * 0.4 + instant * 0.6);
                                lastSpeedSampleMs = elapsedMs;
                                lastSpeedSampleBytes = bytesDone;
                            }

                            lastReportMs = elapsedMs;
                            progress?.Report(new UploadProgressReport(
                                taskId,
                                "下载中",
                                bytesDone,
                                totalBytes,
                                currentSpeed,
                                completedFiles,
                                totalFiles,
                                item.DisplayName));
                        }
                    }

                    await localStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    await localStream.DisposeAsync().ConfigureAwait(false);

                    var writtenInfo = new FileInfo(tempLocalPath);
                    if (writtenInfo.Length != fileWritten)
                    {
                        throw new IOException($"本地写入校验不一致：预期 {fileWritten} 字节，实际 {writtenInfo.Length} 字节。");
                    }

                    File.Move(tempLocalPath, item.LocalPath, overwrite: true);
                    committed = true;
                    completedFiles++;

                    progress?.Report(new UploadProgressReport(
                        taskId,
                        completedFiles == totalFiles ? "已完成" : "下载中",
                        bytesDone,
                        totalBytes,
                        currentSpeed,
                        completedFiles,
                        totalFiles,
                        item.DisplayName));
                }
                finally
                {
                    if (!committed)
                    {
                        try
                        {
                            if (File.Exists(tempLocalPath))
                            {
                                File.Delete(tempLocalPath);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }

            if (totalFiles == 0)
            {
                progress?.Report(new UploadProgressReport(taskId, "已完成（空目录）", 0, 0, 0, 0, 0, itemName));
            }

            stopwatch.Stop();
            return new OperationResult<int>(requestId, OperationStatus.Ok, 0, completedFiles, null, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            progress?.Report(new UploadProgressReport(taskId, "已取消", 0, 0, 0, 0, 0, itemName));
            return FailureResult<int>(requestId, OperationStatus.Cancelled, "下载已取消（已清理临时文件）。", stopwatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return FailureResult<int>(requestId, OperationStatus.Failed, $"下载失败：{ex.Message}", stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (reservedLocalPath is not null)
            {
                lock (TargetReserveLock)
                {
                    ReservedLocalTargets.Remove(reservedLocalPath);
                }
            }

            if (hostAcquired) session.TransferSlots.Release();
            if (globalAcquired) GlobalTransferSlots.Release();
        }
    }

    private static (List<string> Directories, List<UploadFilePlan> Files) BuildDownloadPlan(
        SftpClient sftp,
        string remoteSourcePath,
        bool isDirectory,
        string localDestinationDirectory,
        string resolvedRootName,
        CancellationToken cancellationToken)
    {
        var dirs = new List<string>();
        var files = new List<UploadFilePlan>();

        var normalizedSource = NormalizeUnixDirectory(remoteSourcePath);

        if (!isDirectory)
        {
            var attrs = sftp.GetAttributes(normalizedSource);
            var localFile = Path.Combine(localDestinationDirectory, resolvedRootName);
            files.Add(new UploadFilePlan(localFile, normalizedSource, resolvedRootName, attrs.Size));
            return (dirs, files);
        }

        var localRootDir = Path.Combine(localDestinationDirectory, resolvedRootName);
        dirs.Add(localRootDir);

        var stack = new Stack<(string RemoteDir, string LocalDir)>();
        stack.Push((normalizedSource, localRootDir));

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentRemote, currentLocal) = stack.Pop();

            foreach (var entry in sftp.ListDirectory(currentRemote))
            {
                if (entry.Name is "." or "..") continue;
                if (entry.IsSymbolicLink) continue;

                var childLocal = Path.Combine(currentLocal, entry.Name);
                if (entry.IsDirectory)
                {
                    dirs.Add(childLocal);
                    stack.Push((entry.FullName, childLocal));
                }
                else if (entry.IsRegularFile)
                {
                    files.Add(new UploadFilePlan(childLocal, entry.FullName, entry.Name, entry.Length));
                }
            }
        }

        return (dirs, files);
    }

    public async Task<bool> CheckSessionAliveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return false;
        }

        try
        {
            var alive = await Task.Run(() =>
            {
                if (!session.SshClient.IsConnected || session.SftpClient?.IsConnected != true)
                {
                    return false;
                }

                // 主动发送轻量 SSH KeepAlive 探测链路真实存活（快速发现断网/服务端重启）
#pragma warning disable CS0618
                session.SshClient.SendKeepAlive();
#pragma warning restore CS0618
                return session.SshClient.IsConnected && session.SftpClient?.IsConnected == true;
            }, cancellationToken).ConfigureAwait(false);

            if (!alive && _sessions.TryRemove(sessionId, out var dead))
            {
                dead.Dispose();
            }

            return alive;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            if (_sessions.TryRemove(sessionId, out var dead))
            {
                dead.Dispose();
            }

            return false;
        }
    }

    public Task DisconnectAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            session.Dispose();
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var kv in _sessions)
        {
            if (_sessions.TryRemove(kv.Key, out var session))
            {
                session.Dispose();
            }
        }
    }

    private static async Task<(string OsName, string Kernel)> ProbeBasicSystemInfoAsync(
        SshClient sshClient,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cmd = sshClient.CreateCommand(
                "LC_ALL=C sh -c '" +
                "OS=$(uname -s 2>/dev/null); " +
                "if [ \"$OS\" = \"Darwin\" ]; then " +
                "echo \"$(sw_vers -productName 2>/dev/null) $(sw_vers -productVersion 2>/dev/null)\"; " +
                "else " +
                "grep -E \"^PRETTY_NAME=\" /etc/os-release 2>/dev/null | head -n 1 | cut -d= -f2- | tr -d \"\\\"\"; " +
                "fi; " +
                "echo \"---\"; uname -r 2>/dev/null'");
            cmd.CommandTimeout = TimeSpan.FromSeconds(8);
            var result = await Task.Run(() => cmd.Execute(), cancellationToken).ConfigureAwait(false);
            var parts = result.Split("---", StringSplitOptions.TrimEntries);
            var os = parts.Length > 0 && !string.IsNullOrWhiteSpace(parts[0]) ? parts[0].Trim() : "Linux";
            var kernel = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1].Trim() : "未知";
            return (os, kernel);
        }
        catch
        {
            return ("Linux", "未知");
        }
    }

    private static async Task<string> RunExecAsync(
        ActiveSshSession session,
        string commandText,
        CancellationToken cancellationToken)
    {
        var (_, stdout, _) = await RunExecDetailedAsync(session, commandText, cancellationToken).ConfigureAwait(false);
        return stdout;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunExecDetailedAsync(
        ActiveSshSession session,
        string commandText,
        CancellationToken cancellationToken)
    {
        await session.ExecLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var cmd = session.SshClient.CreateCommand(commandText);
            cmd.CommandTimeout = TimeSpan.FromSeconds(12);
            var stdout = await Task.Run(() => cmd.Execute(), cancellationToken).ConfigureAwait(false);
            return (cmd.ExitStatus ?? -1, stdout, cmd.Error);
        }
        finally
        {
            session.ExecLock.Release();
        }
    }

    public sealed class MetricsSamplingState
    {
        public bool HasPreviousCpuSample { get; set; }
        public ulong PrevCpuTotal { get; set; }
        public ulong PrevCpuIdle { get; set; }
        public bool HasPreviousNetSample { get; set; }
        public ulong PrevNetRxBytes { get; set; }
        public ulong PrevNetTxBytes { get; set; }
        public bool HasPreviousDiskIoSample { get; set; }
        public ulong PrevDiskReadBytes { get; set; }
        public ulong PrevDiskWriteBytes { get; set; }
        public DateTimeOffset? LastIoSampleAtUtc { get; set; }
    }

    private static SystemMetricsSnapshot ParseMetricsOutput(ActiveSshSession session, string output)
        => ParseMetricsOutput(session.MetricsState, session.OsPrettyName, session.KernelRelease, output);

    public static SystemMetricsSnapshot ParseMetricsOutput(
        MetricsSamplingState state,
        string osPrettyName,
        string kernelRelease,
        string output,
        DateTimeOffset? sampledAtUtcOverride = null)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? current = null;
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("===", StringComparison.Ordinal) && line.EndsWith("===", StringComparison.Ordinal))
            {
                current = line.Trim('=');
                sections[current] = [];
            }
            else if (current is not null && !string.IsNullOrWhiteSpace(line))
            {
                sections[current].Add(line);
            }
        }

        var cores = 0;
        if (sections.TryGetValue("CORES", out var coreLines) && coreLines.Count > 0)
        {
            _ = int.TryParse(coreLines[0], out cores);
        }

        double? cpuPercent = null;
        if (sections.TryGetValue("CPU", out var cpuLines) && cpuLines.Count > 0)
        {
            var tokens = cpuLines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 5 && tokens[0] == "cpu")
            {
                ulong total = 0;
                for (var i = 1; i < tokens.Length; i++)
                {
                    if (ulong.TryParse(tokens[i], out var v))
                    {
                        total += v;
                    }
                }

                var idle = ulong.TryParse(tokens[4], out var idleVal) ? idleVal : 0UL;
                if (tokens.Length > 5 && ulong.TryParse(tokens[5], out var iowait))
                {
                    idle += iowait;
                }

                if (state.HasPreviousCpuSample && total > state.PrevCpuTotal)
                {
                    var deltaTotal = total - state.PrevCpuTotal;
                    var deltaIdle = idle >= state.PrevCpuIdle ? idle - state.PrevCpuIdle : 0UL;
                    cpuPercent = Math.Clamp((1.0 - (double)deltaIdle / deltaTotal) * 100.0, 0, 100);
                }

                state.PrevCpuTotal = total;
                state.PrevCpuIdle = idle;
                state.HasPreviousCpuSample = true;
            }
        }
        else if (sections.TryGetValue("CPU_PCT", out var cpuPctLines) && cpuPctLines.Count > 0)
        {
            if (double.TryParse(cpuPctLines[0], CultureInfo.InvariantCulture, out var sumPct))
            {
                var divisor = cores > 0 ? cores : 1;
                cpuPercent = Math.Clamp(sumPct / divisor, 0, 100);
            }
        }

        var loadAvgDisplay = "未知";
        if (sections.TryGetValue("LOAD", out var loadLines) && loadLines.Count > 0)
        {
            var loadParts = loadLines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (loadParts.Length >= 3)
            {
                loadAvgDisplay = $"{loadParts[0]} / {loadParts[1]} / {loadParts[2]}";
            }
        }

        double? memPercent = null;
        var memDetail = "未知";
        double? swapPercent = null;
        var swapDetail = "未启用";
        var memCacheDetail = "未知";
        if (sections.TryGetValue("MEM", out var memLines) && memLines.Count > 0)
        {
            long totalKb = 0;
            long availKb = 0;
            long buffersKb = 0;
            long cachedKb = 0;
            long swapTotalKb = 0;
            long swapFreeKb = 0;
            foreach (var line in memLines)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out var kb))
                {
                    if (parts[0].StartsWith("MemTotal", StringComparison.Ordinal)) totalKb = kb;
                    else if (parts[0].StartsWith("MemAvailable", StringComparison.Ordinal)) availKb = kb;
                    else if (parts[0].StartsWith("Buffers", StringComparison.Ordinal)) buffersKb = kb;
                    else if (parts[0].StartsWith("Cached", StringComparison.Ordinal)) cachedKb = kb;
                    else if (parts[0].StartsWith("SwapTotal", StringComparison.Ordinal)) swapTotalKb = kb;
                    else if (parts[0].StartsWith("SwapFree", StringComparison.Ordinal)) swapFreeKb = kb;
                }
            }

            if (totalKb > 0)
            {
                var usedKb = Math.Max(0, totalKb - availKb);
                memPercent = Math.Clamp((double)usedKb / totalKb * 100.0, 0, 100);
                memDetail = $"{FormatFileSize(usedKb * 1024)} / {FormatFileSize(totalKb * 1024)}";
                memCacheDetail = FormatFileSize((buffersKb + cachedKb) * 1024);
            }

            if (swapTotalKb > 0)
            {
                var swapUsedKb = Math.Max(0, swapTotalKb - swapFreeKb);
                swapPercent = Math.Clamp((double)swapUsedKb / swapTotalKb * 100.0, 0, 100);
                swapDetail = $"{FormatFileSize(swapUsedKb * 1024)} / {FormatFileSize(swapTotalKb * 1024)}";
            }
        }
        else if (sections.TryGetValue("MEM_DARWIN", out var darwinMemLines) && darwinMemLines.Count > 0)
        {
            long totalBytes = 0;
            long pageSize = 4096;
            long pagesActive = 0;
            long pagesWired = 0;
            long pagesCompressor = 0;
            long pagesFileBacked = 0;

            foreach (var line in darwinMemLines)
            {
                if (totalBytes == 0 && long.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTotal))
                {
                    totalBytes = parsedTotal;
                    continue;
                }

                if (line.Contains("page size of", StringComparison.OrdinalIgnoreCase))
                {
                    var match = Regex.Match(line, @"page size of\s+(\d+)\s+bytes", RegexOptions.IgnoreCase);
                    if (match.Success && long.TryParse(match.Groups[1].Value, out var ps) && ps > 0)
                    {
                        pageSize = ps;
                    }
                    continue;
                }

                var colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;
                var key = line[..colonIdx].Trim();
                var valText = line[(colonIdx + 1)..].Trim().TrimEnd('.');
                if (!long.TryParse(valText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pages))
                {
                    continue;
                }

                if (key.Equals("Pages active", StringComparison.OrdinalIgnoreCase)) pagesActive = pages;
                else if (key.Equals("Pages wired down", StringComparison.OrdinalIgnoreCase)) pagesWired = pages;
                else if (key.Equals("Pages occupied by compressor", StringComparison.OrdinalIgnoreCase)) pagesCompressor = pages;
                else if (key.Equals("File-backed pages", StringComparison.OrdinalIgnoreCase)) pagesFileBacked = pages;
            }

            if (totalBytes > 0)
            {
                var usedBytes = Math.Clamp((pagesActive + pagesWired + pagesCompressor) * pageSize, 0L, totalBytes);
                memPercent = Math.Clamp((double)usedBytes / totalBytes * 100.0, 0, 100);
                memDetail = $"{FormatFileSize(usedBytes)} / {FormatFileSize(totalBytes)}";
                memCacheDetail = FormatFileSize(Math.Max(0, pagesFileBacked * pageSize));
            }

            if (sections.TryGetValue("SWAP_DARWIN", out var swapDarwinLines) && swapDarwinLines.Count > 0)
            {
                var swapLine = swapDarwinLines[0];
                var totalMatch = Regex.Match(swapLine, @"total\s*=\s*([0-9.]+)([KMGTP]?)", RegexOptions.IgnoreCase);
                var usedMatch = Regex.Match(swapLine, @"used\s*=\s*([0-9.]+)([KMGTP]?)", RegexOptions.IgnoreCase);
                if (totalMatch.Success && usedMatch.Success)
                {
                    var swapTotalBytes = ParseUnitSizeBytes(totalMatch.Groups[1].Value, totalMatch.Groups[2].Value);
                    var swapUsedBytes = ParseUnitSizeBytes(usedMatch.Groups[1].Value, usedMatch.Groups[2].Value);
                    if (swapTotalBytes > 0)
                    {
                        swapPercent = Math.Clamp((double)swapUsedBytes / swapTotalBytes * 100.0, 0, 100);
                        swapDetail = $"{FormatFileSize(swapUsedBytes)} / {FormatFileSize(swapTotalBytes)}";
                    }
                }
            }
        }

        var uptimeDisplay = "未知";
        if (sections.TryGetValue("UPTIME", out var upLines) && upLines.Count > 0)
        {
            var first = upLines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (double.TryParse(first, CultureInfo.InvariantCulture, out var seconds))
            {
                var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
                uptimeDisplay = span.Days > 0
                    ? $"{span.Days} 天 {span.Hours} 小时"
                    : $"{span.Hours} 小时 {span.Minutes} 分钟";
            }
        }
        else if (sections.TryGetValue("UPTIME_DARWIN", out var upDarwinLines) && upDarwinLines.Count >= 2)
        {
            var bootMatch = Regex.Match(upDarwinLines[0], @"sec\s*=\s*(\d+)");
            if (bootMatch.Success &&
                long.TryParse(bootMatch.Groups[1].Value, out var bootSec) &&
                long.TryParse(upDarwinLines[1].Trim(), out var nowSec))
            {
                var span = TimeSpan.FromSeconds(Math.Max(0, nowSec - bootSec));
                uptimeDisplay = span.Days > 0
                    ? $"{span.Days} 天 {span.Hours} 小时"
                    : $"{span.Hours} 小时 {span.Minutes} 分钟";
            }
        }

        var sampledAtUtc = sampledAtUtcOverride ?? DateTimeOffset.UtcNow;
        var elapsedSec = state.LastIoSampleAtUtc.HasValue
            ? (sampledAtUtc - state.LastIoSampleAtUtc.Value).TotalSeconds
            : 0.0;

        // 网络总吞吐（跳过回环网卡，按两次采样差值与实际间隔计算）
        double? netRxPerSec = null;
        double? netTxPerSec = null;
        var hasNetTotals = false;
        ulong totalRx = 0;
        ulong totalTx = 0;
        if (sections.TryGetValue("NET", out var netLines) && netLines.Count > 0)
        {
            foreach (var line in netLines)
            {
                var colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;
                var iface = line[..colonIdx].Trim();
                if (string.Equals(iface, "lo", StringComparison.OrdinalIgnoreCase)) continue;
                var nums = line[(colonIdx + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (nums.Length >= 9 &&
                    ulong.TryParse(nums[0], out var rx) &&
                    ulong.TryParse(nums[8], out var tx))
                {
                    totalRx += rx;
                    totalTx += tx;
                    hasNetTotals = true;
                }
            }
        }
        else if (sections.TryGetValue("NET_DARWIN", out var netDarwinLines) && netDarwinLines.Count > 0)
        {
            foreach (var line in netDarwinLines)
            {
                var colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;
                var iface = line[..colonIdx].Trim();
                if (string.Equals(iface, "lo0", StringComparison.OrdinalIgnoreCase)) continue;
                var nums = line[(colonIdx + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (nums.Length >= 2 &&
                    ulong.TryParse(nums[0], out var rx) &&
                    ulong.TryParse(nums[1], out var tx))
                {
                    totalRx += rx;
                    totalTx += tx;
                    hasNetTotals = true;
                }
            }
        }

        if (hasNetTotals)
        {
            if (state.HasPreviousNetSample && elapsedSec >= 0.2 &&
                totalRx >= state.PrevNetRxBytes && totalTx >= state.PrevNetTxBytes)
            {
                netRxPerSec = (totalRx - state.PrevNetRxBytes) / elapsedSec;
                netTxPerSec = (totalTx - state.PrevNetTxBytes) / elapsedSec;
            }

            state.PrevNetRxBytes = totalRx;
            state.PrevNetTxBytes = totalTx;
            state.HasPreviousNetSample = true;
        }

        // 磁盘 I/O 吞吐（统一换算为累计字节，按两次采样差值与实际间隔计算）
        double? diskReadPerSec = null;
        double? diskWritePerSec = null;
        var hasDiskIoTotals = false;
        ulong totalDiskReadBytes = 0;
        ulong totalDiskWriteBytes = 0;
        if (sections.TryGetValue("DISKIO", out var diskIoLines) && diskIoLines.Count > 0)
        {
            foreach (var line in diskIoLines)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10) continue;
                var devName = parts[2];
                // 跳过 loop/ram 设备；对于 sd/vd/xvd/hd 跳过末尾带数字的分区，对于 nvme 跳过 pN 分区
                if (devName.StartsWith("loop", StringComparison.Ordinal) ||
                    devName.StartsWith("ram", StringComparison.Ordinal) ||
                    devName.StartsWith("dm-", StringComparison.Ordinal))
                {
                    continue;
                }
                if ((devName.StartsWith("sd", StringComparison.Ordinal) ||
                     devName.StartsWith("vd", StringComparison.Ordinal) ||
                     devName.StartsWith("hd", StringComparison.Ordinal) ||
                     devName.StartsWith("xvd", StringComparison.Ordinal)) &&
                    char.IsDigit(devName[^1]))
                {
                    continue;
                }
                if (devName.StartsWith("nvme", StringComparison.Ordinal) && devName.Contains('p'))
                {
                    continue;
                }

                if (ulong.TryParse(parts[5], out var readSec) && ulong.TryParse(parts[9], out var writeSec))
                {
                    totalDiskReadBytes += readSec * 512UL;
                    totalDiskWriteBytes += writeSec * 512UL;
                    hasDiskIoTotals = true;
                }
            }
        }
        else if (sections.TryGetValue("DISKIO_DARWIN", out var diskIoDarwinLines) && diskIoDarwinLines.Count > 0)
        {
            foreach (var line in diskIoDarwinLines)
            {
                var readMatch = Regex.Match(line, "\"Bytes \\(Read\\)\"=(\\d+)");
                var writeMatch = Regex.Match(line, "\"Bytes \\(Write\\)\"=(\\d+)");
                if (readMatch.Success && ulong.TryParse(readMatch.Groups[1].Value, out var rb))
                {
                    totalDiskReadBytes += rb;
                    hasDiskIoTotals = true;
                }
                if (writeMatch.Success && ulong.TryParse(writeMatch.Groups[1].Value, out var wb))
                {
                    totalDiskWriteBytes += wb;
                    hasDiskIoTotals = true;
                }
            }
        }

        if (hasDiskIoTotals)
        {
            if (state.HasPreviousDiskIoSample && elapsedSec >= 0.2 &&
                totalDiskReadBytes >= state.PrevDiskReadBytes && totalDiskWriteBytes >= state.PrevDiskWriteBytes)
            {
                diskReadPerSec = (totalDiskReadBytes - state.PrevDiskReadBytes) / elapsedSec;
                diskWritePerSec = (totalDiskWriteBytes - state.PrevDiskWriteBytes) / elapsedSec;
            }

            state.PrevDiskReadBytes = totalDiskReadBytes;
            state.PrevDiskWriteBytes = totalDiskWriteBytes;
            state.HasPreviousDiskIoSample = true;
        }

        state.LastIoSampleAtUtc = sampledAtUtc;

        var isDarwin = sections.TryGetValue("PLATFORM", out var platformLines) &&
                       platformLines.Count > 0 &&
                       platformLines[0].Equals("Darwin", StringComparison.OrdinalIgnoreCase);

        var diskUnitMultiplier = 1L;
        if (sections.TryGetValue("DISK_UNIT", out var unitLines) && unitLines.Count > 0 &&
            unitLines[0].Equals("K", StringComparison.OrdinalIgnoreCase))
        {
            diskUnitMultiplier = 1024L;
        }

        double? diskPercent = null;
        var diskDetail = "未知";
        long rootTotalBytes = 0;
        long rootUsedBytes = 0;
        long rootAvailBytes = 0;
        if (sections.TryGetValue("DISK", out var diskLines) && diskLines.Count > 0)
        {
            var parts = diskLines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 5 && long.TryParse(parts[1], out var totalRaw) && long.TryParse(parts[2], out var usedRaw))
            {
                rootTotalBytes = totalRaw * diskUnitMultiplier;
                rootUsedBytes = usedRaw * diskUnitMultiplier;
                rootAvailBytes = long.TryParse(parts[3], out var availRaw)
                    ? Math.Max(0L, availRaw * diskUnitMultiplier)
                    : Math.Max(0L, rootTotalBytes - rootUsedBytes);
                var pctText = parts[4].TrimEnd('%');
                if (double.TryParse(pctText, CultureInfo.InvariantCulture, out var pct))
                {
                    diskPercent = pct;
                }

                diskDetail = $"{FormatDiskSize(rootUsedBytes, isDarwin)} / {FormatDiskSize(rootTotalBytes, isDarwin)}";
            }
        }

        var diskMounts = new List<DiskMountInfo>();
        if (sections.TryGetValue("MOUNTS", out var mountLines))
        {
            var seenMounts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in mountLines)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 6) continue;
                var device = parts[0];
                if (!long.TryParse(parts[1], out var totalRaw) || totalRaw <= 0) continue;
                if (!long.TryParse(parts[2], out var usedRaw)) continue;
                var totalBytes = totalRaw * diskUnitMultiplier;
                var usedBytes = usedRaw * diskUnitMultiplier;
                var availBytes = long.TryParse(parts[3], out var availRaw)
                    ? Math.Max(0L, availRaw * diskUnitMultiplier)
                    : Math.Max(0L, totalBytes - usedBytes);
                var pctText = parts[4].TrimEnd('%');
                var pct = double.TryParse(pctText, CultureInfo.InvariantCulture, out var parsedPct)
                    ? parsedPct
                    : Math.Clamp((double)usedBytes / totalBytes * 100.0, 0, 100);
                var mountPoint = string.Join(' ', parts.Skip(5));
                if (!seenMounts.Add(mountPoint)) continue;

                diskMounts.Add(new DiskMountInfo(
                    Device: device,
                    MountPoint: mountPoint,
                    UsedBytes: usedBytes,
                    TotalBytes: totalBytes,
                    UsagePercent: pct,
                    DetailDisplay: $"{FormatDiskSize(usedBytes, isDarwin)} / {FormatDiskSize(totalBytes, isDarwin)}",
                    AvailableBytes: availBytes,
                    AvailableDisplay: $"可用 {FormatDiskSize(availBytes, isDarwin)}"));
            }
        }

        // 计算全机磁盘总空间汇总（macOS APFS 按容器去重防重复计算；Linux 按物理设备去重累加）
        var (diskTotalPercent, diskTotalDetail, diskTotalAvailDetail, diskTotalCapacityDisplay, diskTotalUsedDisplay) =
            ComputeDiskTotalSummary(diskMounts, isDarwin, rootTotalBytes, rootUsedBytes, rootAvailBytes);

        var processes = ParseProcessLines(sections.TryGetValue("PROCS", out var procLines) ? procLines : []);

        return new SystemMetricsSnapshot(
            OsPrettyName: osPrettyName,
            KernelRelease: kernelRelease,
            UptimeDisplay: uptimeDisplay,
            CpuCores: cores,
            CpuPercent: cpuPercent,
            MemoryPercent: memPercent,
            MemoryDetail: memDetail,
            DiskRootPercent: diskPercent,
            DiskRootDetail: diskDetail,
            SampledAt: DateTimeOffset.Now,
            LoadAverageDisplay: loadAvgDisplay,
            SwapPercent: swapPercent,
            SwapDetail: swapDetail,
            MemoryCacheDetail: memCacheDetail,
            NetworkRxBytesPerSec: netRxPerSec,
            NetworkTxBytesPerSec: netTxPerSec,
            DiskReadBytesPerSec: diskReadPerSec,
            DiskWriteBytesPerSec: diskWritePerSec,
            DiskMounts: diskMounts,
            Processes: processes,
            DiskTotalPercent: diskTotalPercent,
            DiskTotalDetail: diskTotalDetail,
            DiskTotalAvailableDetail: diskTotalAvailDetail,
            DiskTotalCapacityDisplay: diskTotalCapacityDisplay,
            DiskTotalUsedDisplay: diskTotalUsedDisplay);
    }

    private static (double? Percent, string Detail, string AvailableDetail, string CapacityDisplay, string UsedDisplay)
        ComputeDiskTotalSummary(
            IReadOnlyList<DiskMountInfo> mounts,
            bool isDarwin,
            long rootTotalBytes,
            long rootUsedBytes,
            long rootAvailBytes)
    {
        long aggTotal = 0;
        long aggUsed = 0;
        long aggAvail = 0;

        if (mounts.Count > 0)
        {
            if (isDarwin)
            {
                // macOS APFS：同一 /dev/diskN 容器下所有卷共享 TotalBytes 与 AvailableBytes，避免重复翻倍
                var containerGroups = new Dictionary<string, (long Total, long MinAvail)>(StringComparer.Ordinal);
                var seenOtherDevices = new HashSet<string>(StringComparer.Ordinal);

                foreach (var m in mounts)
                {
                    if (!m.Device.StartsWith("/dev/", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // 跳过系统极小固件卷（xarts / iSCPreboot / Hardware）
                    if (m.MountPoint.StartsWith("/System/Volumes/xarts", StringComparison.Ordinal) ||
                        m.MountPoint.StartsWith("/System/Volumes/iSCPreboot", StringComparison.Ordinal) ||
                        m.MountPoint.StartsWith("/System/Volumes/Hardware", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var apfsMatch = Regex.Match(m.Device, @"^(/dev/disk\d+)s\d+");
                    if (apfsMatch.Success)
                    {
                        var containerKey = apfsMatch.Groups[1].Value;
                        if (containerGroups.TryGetValue(containerKey, out var existing))
                        {
                            containerGroups[containerKey] = (
                                Math.Max(existing.Total, m.TotalBytes),
                                Math.Min(existing.MinAvail, m.AvailableBytes));
                        }
                        else
                        {
                            containerGroups[containerKey] = (m.TotalBytes, m.AvailableBytes);
                        }
                    }
                    else if (seenOtherDevices.Add(m.Device))
                    {
                        aggTotal += m.TotalBytes;
                        aggUsed += m.UsedBytes;
                        aggAvail += m.AvailableBytes;
                    }
                }

                foreach (var (_, (total, minAvail)) in containerGroups)
                {
                    aggTotal += total;
                    aggAvail += minAvail;
                    aggUsed += Math.Max(0L, total - minAvail);
                }
            }
            else
            {
                // Linux：按设备去重（同一设备多次 bind mount 不重复累加）
                var seenDevices = new HashSet<string>(StringComparer.Ordinal);
                foreach (var m in mounts)
                {
                    if (!seenDevices.Add(m.Device)) continue;
                    aggTotal += m.TotalBytes;
                    aggUsed += m.UsedBytes;
                    aggAvail += m.AvailableBytes;
                }
            }
        }

        if (aggTotal <= 0 && rootTotalBytes > 0)
        {
            aggTotal = rootTotalBytes;
            aggUsed = rootUsedBytes;
            aggAvail = rootAvailBytes;
        }

        if (aggTotal <= 0)
        {
            return (null, "未知", "未知", "未知", "未知");
        }

        var pct = Math.Clamp((double)aggUsed / aggTotal * 100.0, 0, 100);
        return (
            pct,
            $"{FormatDiskSize(aggUsed, isDarwin)} / {FormatDiskSize(aggTotal, isDarwin)}",
            $"可用 {FormatDiskSize(aggAvail, isDarwin)}",
            FormatDiskSize(aggTotal, isDarwin),
            FormatDiskSize(aggUsed, isDarwin));
    }

    /// <summary>
    /// 磁盘容量格式化：macOS（Darwin）按 1000 进制（与 macOS 系统设置/访达口径一致），Linux 按 1024 进制。
    /// </summary>
    private static string FormatDiskSize(long bytes, bool useDecimalSi)
    {
        if (!useDecimalSi)
        {
            return FormatFileSize(bytes);
        }

        if (bytes < 1000) return $"{bytes} B";
        double value = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var idx = 0;
        while (value >= 1000 && idx < units.Length - 1)
        {
            value /= 1000;
            idx++;
        }

        return $"{value:0.#} {units[idx]}";
    }

    private static long ParseUnitSizeBytes(string numberText, string unitText)
    {
        if (!double.TryParse(numberText, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            return 0;
        }

        var multiplier = unitText.ToUpperInvariant() switch
        {
            "K" => 1024.0,
            "M" => 1024.0 * 1024.0,
            "G" => 1024.0 * 1024.0 * 1024.0,
            "T" => 1024.0 * 1024.0 * 1024.0 * 1024.0,
            "P" => 1024.0 * 1024.0 * 1024.0 * 1024.0 * 1024.0,
            _ => 1.0
        };

        return (long)(value * multiplier);
    }

    internal static IReadOnlyList<RemoteProcessEntry> ParseProcessLines(IReadOnlyList<string> lines)
    {
        var result = new List<RemoteProcessEntry>(lines.Count);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // 格式：PID USER PCPU PMEM RSS ETIME STAT [DAY MON DD HH:MM:SS YYYY] ARGS...
            // 共前 7 个字段 + lstart 5 个字段 = 12 个字段，剩余全部为命令 args
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 13) continue;
            if (!int.TryParse(tokens[0], out var pid) || pid <= 0) continue;

            var user = tokens[1];
            _ = double.TryParse(tokens[2], CultureInfo.InvariantCulture, out var pcpu);
            _ = double.TryParse(tokens[3], CultureInfo.InvariantCulture, out var pmem);
            _ = long.TryParse(tokens[4], out var rssKb);
            var etime = tokens[5];
            var stat = tokens[6];
            var lstart = $"{tokens[7]} {tokens[8]} {tokens[9]} {tokens[10]} {tokens[11]}";
            var command = string.Join(' ', tokens.Skip(12));

            result.Add(new RemoteProcessEntry(
                Pid: pid,
                User: user,
                CpuPercent: pcpu,
                MemoryPercent: pmem,
                RssBytes: Math.Max(0, rssKb) * 1024L,
                ElapsedTime: etime,
                State: stat,
                StartTime: lstart,
                Command: command));
        }

        return result;
    }

    private static IReadOnlyList<RemoteServiceEntry> ParseSystemdServices(string output)
    {
        var list = new List<RemoteServiceEntry>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (line.StartsWith("●", StringComparison.Ordinal))
            {
                line = line[1..].TrimStart();
            }

            var parts = line.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                continue;
            }

            var unit = parts[0];
            var active = parts[2];
            var sub = parts[3];
            var desc = parts.Length >= 5 ? parts[4] : string.Empty;
            var isRunning = string.Equals(active, "active", StringComparison.OrdinalIgnoreCase);

            list.Add(new RemoteServiceEntry(
                UnitName: unit,
                ActiveState: $"{active} ({sub})",
                IsRunning: isRunning,
                AutoStartState: parts[1],
                Description: desc,
                MainPidDisplay: "—",
                MemoryDisplay: "—"));
        }

        return list;
    }

    public static IReadOnlyList<RemoteServiceEntry> ParseLaunchdServices(string output)
    {
        var list = new List<RemoteServiceEntry>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            // launchctl list 格式：PID<TAB>Status<TAB>Label
            var parts = line.Split(['\t', ' '], 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            if (parts[0].Equals("PID", StringComparison.OrdinalIgnoreCase)) continue;

            var pidText = parts[0];
            var statusText = parts[1];
            var label = parts[2].Trim();
            if (string.IsNullOrWhiteSpace(label)) continue;

            var isRunning = pidText != "-" && int.TryParse(pidText, out var pidVal) && pidVal > 0;
            var isAbnormalExit = !isRunning && int.TryParse(statusText, out var exitCode) && exitCode > 0;

            var activeState = isRunning
                ? "active (running)"
                : isAbnormalExit
                    ? $"failed (exit {statusText})"
                    : "inactive (idle)";

            var desc = isRunning
                ? $"launchd 服务 · 运行中 (PID {pidText})"
                : $"launchd 服务 · 上次状态码 {statusText}";

            list.Add(new RemoteServiceEntry(
                UnitName: label,
                ActiveState: activeState,
                IsRunning: isRunning,
                AutoStartState: isRunning ? $"PID {pidText}" : "launchd",
                Description: desc,
                MainPidDisplay: isRunning ? pidText : "—",
                MemoryDisplay: "—"));
        }

        // 运行中的服务优先展示，同类按服务名排序
        return list
            .OrderByDescending(s => s.IsRunning)
            .ThenBy(s => s.UnitName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static ConnectionInfo CreateConnectionInfo(
        string address,
        int port,
        string username,
        AuthenticationMethod authMethod)
    {
        return new ConnectionInfo(address.Trim(), port, username.Trim(), authMethod)
        {
            Timeout = DefaultConnectTimeout
        };
    }

    private static AuthenticationMethod BuildAuthenticationMethod(
        string username,
        AuthType authType,
        string? privateKeyPath,
        string? secret)
    {
        var cleanUser = username.Trim();
        if (authType == AuthType.PrivateKey)
        {
            var rawPath = privateKeyPath?.Trim() ?? string.Empty;
            var expandedPath = ExpandHomePath(rawPath);
            if (!File.Exists(expandedPath))
            {
                throw new FileNotFoundException($"找不到私钥文件：{rawPath}");
            }

            var keyFile = string.IsNullOrEmpty(secret)
                ? new PrivateKeyFile(expandedPath)
                : new PrivateKeyFile(expandedPath, secret);
            return new PrivateKeyAuthenticationMethod(cleanUser, keyFile);
        }

        if (string.IsNullOrEmpty(secret))
        {
            throw new InvalidOperationException("未保存登录密码，请输入 SSH 密码后再连接。");
        }

        return new PasswordAuthenticationMethod(cleanUser, secret);
    }

    private static string ExpandHomePath(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path == "~")
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return path.Length == 1 ? home : Path.Combine(home, path[2..]);
        }

        return path;
    }

    private static string ComputeSha256Fingerprint(byte[] hostKey)
    {
        var hash = SHA256.HashData(hostKey);
        return $"SHA256:{Convert.ToBase64String(hash).TrimEnd('=')}";
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }

        return $"{value:0.#} {units[idx]}";
    }

    private static string FormatPermissions(ISftpFile item)
    {
        var prefix = item.IsDirectory ? 'd' : item.IsSymbolicLink ? 'l' : '-';
        return $"{prefix}" +
               $"{(item.OwnerCanRead ? 'r' : '-')}{(item.OwnerCanWrite ? 'w' : '-')}{(item.OwnerCanExecute ? 'x' : '-')}" +
               $"{(item.GroupCanRead ? 'r' : '-')}{(item.GroupCanWrite ? 'w' : '-')}{(item.GroupCanExecute ? 'x' : '-')}" +
               $"{(item.OthersCanRead ? 'r' : '-')}{(item.OthersCanWrite ? 'w' : '-')}{(item.OthersCanExecute ? 'x' : '-')}";
    }

    private static string EscapePosixSingleQuoted(string value)
        => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static OperationResult<T> FailureResult<T>(Guid requestId, OperationStatus status, string error, long durationMs)
        => new(requestId, status, null, default, error, durationMs);

    [GeneratedRegex("^[A-Za-z0-9@._:-]+$")]
    private static partial Regex SafeUnitNameRegex();

    private sealed class ActiveSshSession : IDisposable
    {
        public ActiveSshSession(
            Guid sessionId,
            HostProfile host,
            SshClient sshClient,
            SftpClient? sftpClient,
            string osPrettyName,
            string kernelRelease,
            string? secret,
            string? trustedFingerprint)
        {
            SessionId = sessionId;
            Host = host;
            SshClient = sshClient;
            SftpClient = sftpClient;
            OsPrettyName = osPrettyName;
            KernelRelease = kernelRelease;
            Secret = secret;
            TrustedFingerprint = trustedFingerprint;
        }

        public Guid SessionId { get; }
        public HostProfile Host { get; }
        public SshClient SshClient { get; }
        public SftpClient? SftpClient { get; }
        public string OsPrettyName { get; }
        public string KernelRelease { get; }
        public string? Secret { get; }
        public string? TrustedFingerprint { get; }
        public SemaphoreSlim ExecLock { get; } = new(1, 1);
        public SemaphoreSlim SftpLock { get; } = new(1, 1);
        public SemaphoreSlim TransferSlots { get; } = new(2, 2);
        public MetricsSamplingState MetricsState { get; } = new();
        public bool IdentityProbed { get; set; }
        public int? RemoteUid { get; set; }
        public HashSet<int> RemoteGids { get; } = [];
        public ConcurrentDictionary<string, byte> DeniedPaths { get; } = new(StringComparer.Ordinal);

        public void Dispose()
        {
            try { SftpClient?.Dispose(); } catch { }
            try { SshClient.Dispose(); } catch { }
            ExecLock.Dispose();
            SftpLock.Dispose();
            TransferSlots.Dispose();
        }
    }
}
