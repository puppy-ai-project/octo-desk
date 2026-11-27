using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using OctoDesk.Core.Abstractions;

namespace OctoDesk.Infrastructure.Security;

/// <summary>
/// 跨平台系统凭据库适配：macOS 使用 Keychain，Windows 使用 Credential Manager。
/// 遵循 SKILL.md 第 8 节：系统凭据库不可用时明确报错，绝不降级为明文保存。
/// </summary>
public sealed class PlatformCredentialStore : ICredentialStore
{
    private const string ServiceName = "com.withqq.octodesk";

    public string ProviderName =>
        OperatingSystem.IsMacOS() ? "macOS Keychain" :
        OperatingSystem.IsWindows() ? "Windows Credential Manager" :
        "未受支持的凭据库";

    public Task SaveSecretAsync(string credentialRef, string secret, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialRef);
        ArgumentNullException.ThrowIfNull(secret);

        if (OperatingSystem.IsMacOS())
        {
            return SaveMacKeychainAsync(credentialRef, secret, cancellationToken);
        }

        if (OperatingSystem.IsWindows())
        {
            SaveWindowsCredential(credentialRef, secret);
            return Task.CompletedTask;
        }

        throw new PlatformNotSupportedException("当前平台未提供受支持的系统凭据库，出于安全要求不会降级保存明文密码。");
    }

    public Task<string?> GetSecretAsync(string credentialRef, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialRef);

        if (OperatingSystem.IsMacOS())
        {
            return GetMacKeychainAsync(credentialRef, cancellationToken);
        }

        if (OperatingSystem.IsWindows())
        {
            return Task.FromResult(GetWindowsCredential(credentialRef));
        }

        throw new PlatformNotSupportedException("当前平台未提供受支持的系统凭据库。");
    }

    public Task DeleteSecretAsync(string credentialRef, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialRef);

        if (OperatingSystem.IsMacOS())
        {
            return DeleteMacKeychainAsync(credentialRef, cancellationToken);
        }

        if (OperatingSystem.IsWindows())
        {
            DeleteWindowsCredential(credentialRef);
            return Task.CompletedTask;
        }

        return Task.CompletedTask;
    }

    private static async Task SaveMacKeychainAsync(string account, string secret, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("/usr/bin/security")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("add-generic-password");
        psi.ArgumentList.Add("-U");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(ServiceName);
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(account);
        psi.ArgumentList.Add("-w");
        psi.ArgumentList.Add(secret);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法调用 macOS Keychain（/usr/bin/security）。");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"写入 macOS Keychain 失败（退出码 {process.ExitCode}），未降级保存明文凭据。");
        }
    }

    private static async Task<string?> GetMacKeychainAsync(string account, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("/usr/bin/security")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("find-generic-password");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(ServiceName);
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(account);
        psi.ArgumentList.Add("-w");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法调用 macOS Keychain（/usr/bin/security）。");
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        return process.ExitCode == 0 ? output.TrimEnd('\r', '\n') : null;
    }

    private static async Task DeleteMacKeychainAsync(string account, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("/usr/bin/security")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("delete-generic-password");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(ServiceName);
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add(account);

        using var process = Process.Start(psi);
        if (process is not null)
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void SaveWindowsCredential(string account, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blobPtr = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blobPtr, bytes.Length);
            var credential = new NativeCredential
            {
                Type = 1, // CRED_TYPE_GENERIC
                TargetName = $"{ServiceName}:{account}",
                UserName = account,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blobPtr,
                Persist = 2 // CRED_PERSIST_LOCAL_MACHINE
            };

            if (!CredWriteW(ref credential, 0))
            {
                throw new InvalidOperationException("写入 Windows Credential Manager 失败，未降级保存明文凭据。");
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(blobPtr);
        }
    }

    private static string? GetWindowsCredential(string account)
    {
        if (!CredReadW($"{ServiceName}:{account}", 1, 0, out var credPtr))
        {
            return null;
        }

        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0)
            {
                return null;
            }

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.Unicode.GetString(bytes);
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void DeleteWindowsCredential(string account)
    {
        CredDeleteW($"{ServiceName}:{account}", 1, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW([In] ref NativeCredential userCredential, [In] uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree([In] IntPtr cred);
}
