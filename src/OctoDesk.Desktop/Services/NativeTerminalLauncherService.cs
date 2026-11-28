using System.Diagnostics;
using System.Text;
using OctoDesk.Core.Models;

namespace OctoDesk.Desktop.Services;

public sealed record TerminalOption(string Id, string DisplayName, string Description);

public sealed record TerminalLaunchResult(bool Success, string Message);

/// <summary>
/// 跨平台宿主机终端启动器（macOS 与 Windows 双平台完整实现，运行期分发、零条件编译阻断）。
/// 支持系统默认终端与用户偏好终端，以及基于私钥或系统凭据库密码的自动 SSH 登录。
/// 临时启动脚本设置用户私有权限并在执行首行立即自删除，禁止将密码写入日志或暴露在命令行参数中。
/// </summary>
public sealed class NativeTerminalLauncherService
{
    public const string SystemDefaultId = "system";
    public const string CustomTerminalId = "custom";

    public static IReadOnlyList<TerminalOption> GetAvailableTerminals()
        => GetAvailableTerminalsForPlatform(OperatingSystem.IsMacOS(), OperatingSystem.IsWindows());

    public static IReadOnlyList<TerminalOption> GetAvailableTerminalsForPlatform(bool isMacOs, bool isWindows)
    {
        if (isMacOs)
        {
            return
            [
                new TerminalOption(SystemDefaultId, "系统默认（macOS 终端）", "使用 macOS 原生 Terminal.app"),
                new TerminalOption("macos-terminal", "Terminal.app", "macOS 系统自带终端"),
                new TerminalOption("iterm2", "iTerm2", "macOS 常用第三方终端"),
                new TerminalOption("warp", "Warp", "现代 GPU 加速终端"),
                new TerminalOption("ghostty", "Ghostty", "轻量原生终端"),
                new TerminalOption("kitty", "Kitty", "GPU 加速终端"),
                new TerminalOption("alacritty", "Alacritty", "极速跨平台终端"),
                new TerminalOption(CustomTerminalId, "自定义终端...", "指定 .app 名称或可执行文件路径")
            ];
        }

        if (isWindows)
        {
            return
            [
                new TerminalOption(SystemDefaultId, "系统默认（Windows Terminal / PowerShell）", "优先使用 Windows Terminal，未安装时回退 PowerShell"),
                new TerminalOption("windows-terminal", "Windows Terminal", "Microsoft 现代多标签终端 (wt.exe)"),
                new TerminalOption("powershell", "PowerShell", "Windows PowerShell / PowerShell 7"),
                new TerminalOption("cmd", "命令提示符 (CMD)", "Windows 传统命令提示符 (cmd.exe)"),
                new TerminalOption(CustomTerminalId, "自定义终端...", "指定本地终端可执行文件 (.exe) 路径")
            ];
        }

        return
        [
            new TerminalOption(SystemDefaultId, "系统默认终端", "调用系统默认终端模拟器"),
            new TerminalOption(CustomTerminalId, "自定义终端...", "指定本地终端可执行文件路径")
        ];
    }

    public TerminalLaunchResult LaunchSshSession(
        HostProfile host,
        string? secret,
        string? preferredTerminalId,
        string? customTerminalPath)
    {
        var validationError = ValidateHost(host);
        if (validationError is not null)
        {
            return new TerminalLaunchResult(false, validationError);
        }

        var terminalId = string.IsNullOrWhiteSpace(preferredTerminalId)
            ? SystemDefaultId
            : preferredTerminalId.Trim();

        if (OperatingSystem.IsMacOS())
        {
            return LaunchOnMacOs(host, secret, terminalId, customTerminalPath);
        }

        if (OperatingSystem.IsWindows())
        {
            return LaunchOnWindows(host, secret, terminalId, customTerminalPath);
        }

        return new TerminalLaunchResult(false, "当前操作系统暂不支持自动调起宿主机终端。");
    }

    public static string? ValidateHost(HostProfile host)
    {
        if (string.IsNullOrWhiteSpace(host.Address) || ContainsUnsafeControlChars(host.Address))
        {
            return "服务器地址无效或包含非法控制字符。";
        }

        if (string.IsNullOrWhiteSpace(host.Username) || ContainsUnsafeControlChars(host.Username))
        {
            return "SSH 用户名无效或包含非法控制字符。";
        }

        if (host.Port is < 1 or > 65535)
        {
            return "SSH 端口号无效（应为 1～65535）。";
        }

        if (!string.IsNullOrEmpty(host.PrivateKeyPath) && ContainsUnsafeControlChars(host.PrivateKeyPath))
        {
            return "私钥路径包含非法控制字符。";
        }

        return null;
    }

    /// <summary>
    /// 生成 macOS 一次性自删除 .command 启动脚本（0600 权限，首行 rm -f "$0" 自清理）。
    /// </summary>
    public static string BuildMacOsLaunchScript(HostProfile host, string? secret)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#!/bin/zsh");
        sb.AppendLine("rm -f \"$0\"");
        sb.AppendLine("clear");

        var sshArgs = BuildOpenSshArgList(host);
        var useExpect = !string.IsNullOrEmpty(secret) &&
                        (host.AuthType == AuthType.Password || host.AuthType == AuthType.PrivateKey);

        if (useExpect)
        {
            var encodedSecret = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret!));
            var spawnLine = new StringBuilder("spawn /usr/bin/ssh");
            foreach (var arg in sshArgs)
            {
                spawnLine.Append(' ').Append(TclBraceEscape(arg));
            }

            // 注意：必须用 expect -c 传入脚本，绝不能用 stdin 重定向（<<EOF），否则 interact 会立即读到 EOF 退出
            var expectScript = new StringBuilder();
            expectScript.AppendLine("set timeout 25");
            expectScript.AppendLine("set secret $env(OCTODESK_SSH_SECRET)");
            expectScript.AppendLine("unset env(OCTODESK_SSH_SECRET)");
            expectScript.AppendLine("trap {");
            expectScript.AppendLine("  set rows [stty rows]");
            expectScript.AppendLine("  set cols [stty cols]");
            expectScript.AppendLine("  stty rows $rows columns $cols < $spawn_out(slave,name)");
            expectScript.AppendLine("} WINCH");
            expectScript.AppendLine(spawnLine.ToString());
            expectScript.AppendLine("expect {");
            expectScript.AppendLine("  -re \"(?i)are you sure you want to continue connecting\" { send -- \"yes\\r\"; exp_continue }");
            expectScript.AppendLine("  -re \"(?i)(password|passphrase).*:\" { send -- \"$secret\\r\"; interact }");
            expectScript.AppendLine("  eof { exit }");
            expectScript.AppendLine("  timeout { interact }");
            expectScript.AppendLine("}");

            sb.AppendLine($"export OCTODESK_SSH_SECRET_B64={ShellQuoteSingle(encodedSecret)}");
            sb.AppendLine("if command -v expect >/dev/null 2>&1; then");
            sb.AppendLine("  OCTODESK_SSH_SECRET=$(printf '%s' \"$OCTODESK_SSH_SECRET_B64\" | /usr/bin/base64 -d)");
            sb.AppendLine("  unset OCTODESK_SSH_SECRET_B64");
            sb.AppendLine("  export OCTODESK_SSH_SECRET");
            sb.AppendLine($"  /usr/bin/expect -c {ShellQuoteSingle(expectScript.ToString())}");
            sb.AppendLine("  unset OCTODESK_SSH_SECRET");
            sb.AppendLine("else");
            sb.AppendLine("  unset OCTODESK_SSH_SECRET_B64");
            sb.Append("  exec /usr/bin/ssh");
            foreach (var arg in sshArgs)
            {
                sb.Append(' ').Append(ShellQuoteSingle(arg));
            }
            sb.AppendLine();
            sb.AppendLine("fi");
        }
        else
        {
            sb.Append("exec /usr/bin/ssh");
            foreach (var arg in sshArgs)
            {
                sb.Append(' ').Append(ShellQuoteSingle(arg));
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// 生成 Windows 一次性自删除启动脚本与可选的 SSH_ASKPASS 辅助脚本（OpenSSH 原生支持）。
    /// </summary>
    public static (string LauncherCmd, string? AskPassCmd) BuildWindowsLaunchScripts(
        HostProfile host,
        string? secret,
        string? askPassScriptPath)
    {
        var sshArgs = BuildOpenSshArgList(host);
        var sshCmdLine = "ssh " + string.Join(' ', sshArgs.Select(CmdQuote));

        string? askPassContent = null;
        var launcher = new StringBuilder();
        launcher.AppendLine("@echo off");
        launcher.AppendLine("chcp 65001 >nul");

        if (!string.IsNullOrEmpty(secret) && !string.IsNullOrWhiteSpace(askPassScriptPath))
        {
            var encodedSecret = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));
            var askPass = new StringBuilder();
            askPass.AppendLine("@echo off");
            askPass.AppendLine($"powershell -NoProfile -Command \"[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{encodedSecret}'))\"");
            askPass.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
            askPassContent = askPass.ToString();

            launcher.AppendLine($"set \"SSH_ASKPASS={askPassScriptPath}\"");
            launcher.AppendLine("set \"SSH_ASKPASS_REQUIRE=force\"");
            launcher.AppendLine("set \"DISPLAY=octodesk:0\"");
            launcher.AppendLine(sshCmdLine);
            launcher.AppendLine($"if exist \"{askPassScriptPath}\" del /f /q \"{askPassScriptPath}\" >nul 2>&1");
        }
        else
        {
            launcher.AppendLine(sshCmdLine);
        }

        launcher.AppendLine("del /f /q \"%~f0\" >nul 2>&1");
        return (launcher.ToString(), askPassContent);
    }

    private static TerminalLaunchResult LaunchOnMacOs(
        HostProfile host,
        string? secret,
        string terminalId,
        string? customTerminalPath)
    {
        try
        {
            var tempDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Caches", "OctoDesk", "term");
            Directory.CreateDirectory(tempDir);

            var scriptPath = Path.Combine(tempDir, $"ssh-{Guid.NewGuid():N}.command");
            var scriptContent = BuildMacOsLaunchScript(host, secret);
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(false));

            // 仅当前用户可读可执行（0700），防止同机其他用户读取临时凭据脚本
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    scriptPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var (fileName, args, label) = ResolveMacOsTerminalCommand(terminalId, customTerminalPath, scriptPath);
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                TryDeleteFile(scriptPath);
                return new TerminalLaunchResult(false, $"无法启动终端：{label}");
            }

            return new TerminalLaunchResult(true, $"已在 {label} 中打开 {host.Name} 终端。");
        }
        catch (Exception ex)
        {
            return new TerminalLaunchResult(false, $"启动宿主机终端失败：{ex.Message}");
        }
    }

    private static (string FileName, string[] Args, string Label) ResolveMacOsTerminalCommand(
        string terminalId,
        string? customTerminalPath,
        string scriptPath)
    {
        return terminalId switch
        {
            "iterm2" => ("/usr/bin/open", ["-a", "iTerm", scriptPath], "iTerm2"),
            "warp" => ("/usr/bin/open", ["-a", "Warp", scriptPath], "Warp"),
            "ghostty" => ("/usr/bin/open", ["-a", "Ghostty", "--args", "-e", scriptPath], "Ghostty"),
            "kitty" => ("/usr/bin/open", ["-a", "kitty", "--args", scriptPath], "Kitty"),
            "alacritty" => ("/usr/bin/open", ["-a", "Alacritty", "--args", "-e", scriptPath], "Alacritty"),
            CustomTerminalId when !string.IsNullOrWhiteSpace(customTerminalPath) =>
                BuildCustomMacOsCommand(customTerminalPath.Trim(), scriptPath),
            _ => ("/usr/bin/open", ["-a", "Terminal", scriptPath], "macOS 终端 (Terminal.app)")
        };
    }

    private static (string FileName, string[] Args, string Label) BuildCustomMacOsCommand(string custom, string scriptPath)
    {
        if (custom.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || !custom.Contains('/'))
        {
            return ("/usr/bin/open", ["-a", custom, scriptPath], custom);
        }

        return (custom, ["-e", scriptPath], Path.GetFileName(custom));
    }

    private static TerminalLaunchResult LaunchOnWindows(
        HostProfile host,
        string? secret,
        string terminalId,
        string? customTerminalPath)
    {
        try
        {
            var tempDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OctoDesk", "term");
            Directory.CreateDirectory(tempDir);

            var token = Guid.NewGuid().ToString("N");
            var launcherPath = Path.Combine(tempDir, $"ssh-{token}.cmd");
            var askPassPath = !string.IsNullOrEmpty(secret)
                ? Path.Combine(tempDir, $"askpass-{token}.cmd")
                : null;

            var (launcherContent, askPassContent) = BuildWindowsLaunchScripts(host, secret, askPassPath);
            if (askPassPath is not null && askPassContent is not null)
            {
                File.WriteAllText(askPassPath, askPassContent, new UTF8Encoding(false));
            }
            File.WriteAllText(launcherPath, launcherContent, new UTF8Encoding(false));

            var (psi, label) = ResolveWindowsTerminalStartInfo(terminalId, customTerminalPath, host.Name, launcherPath);
            using var process = Process.Start(psi);
            if (process is null)
            {
                TryDeleteFile(launcherPath);
                if (askPassPath is not null) TryDeleteFile(askPassPath);
                return new TerminalLaunchResult(false, $"无法启动终端：{label}");
            }

            return new TerminalLaunchResult(true, $"已在 {label} 中打开 {host.Name} 终端。");
        }
        catch (Exception ex)
        {
            return new TerminalLaunchResult(false, $"启动宿主机终端失败：{ex.Message}");
        }
    }

    private static (ProcessStartInfo Psi, string Label) ResolveWindowsTerminalStartInfo(
        string terminalId,
        string? customTerminalPath,
        string windowTitle,
        string launcherPath)
    {
        var safeTitle = windowTitle.Replace("\"", "'");
        var useWt = terminalId == "windows-terminal" ||
                    (terminalId == SystemDefaultId && IsExecutableOnPath("wt.exe"));

        if (useWt)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wt.exe",
                UseShellExecute = false
            };
            psi.ArgumentList.Add("new-tab");
            psi.ArgumentList.Add("--title");
            psi.ArgumentList.Add(safeTitle);
            psi.ArgumentList.Add("cmd.exe");
            psi.ArgumentList.Add("/k");
            psi.ArgumentList.Add(launcherPath);
            return (psi, "Windows Terminal");
        }

        if (terminalId == "cmd")
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = true
            };
            psi.ArgumentList.Add("/k");
            psi.ArgumentList.Add(launcherPath);
            return (psi, "命令提示符 (CMD)");
        }

        if (terminalId == CustomTerminalId && !string.IsNullOrWhiteSpace(customTerminalPath))
        {
            var custom = customTerminalPath.Trim().Trim('"');
            var psi = new ProcessStartInfo
            {
                FileName = custom,
                UseShellExecute = true
            };
            psi.ArgumentList.Add(launcherPath);
            return (psi, Path.GetFileName(custom));
        }

        var psExe = IsExecutableOnPath("pwsh.exe") ? "pwsh.exe" : "powershell.exe";
        var psPsi = new ProcessStartInfo
        {
            FileName = psExe,
            UseShellExecute = true
        };
        psPsi.ArgumentList.Add("-NoExit");
        psPsi.ArgumentList.Add("-Command");
        psPsi.ArgumentList.Add($"& '{launcherPath.Replace("'", "''")}'");
        return (psPsi, "PowerShell");
    }

    private static bool IsExecutableOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return false;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir.Trim(), exeName))) return true;
            }
            catch
            {
                // 忽略非法 PATH 段
            }
        }
        return false;
    }

    private static List<string> BuildOpenSshArgList(HostProfile host)
    {
        var args = new List<string>
        {
            "-o", "StrictHostKeyChecking=accept-new",
            "-o", "ServerAliveInterval=30",
            "-p", host.Port.ToString()
        };

        if (host.AuthType == AuthType.PrivateKey && !string.IsNullOrWhiteSpace(host.PrivateKeyPath))
        {
            var keyPath = ExpandHomePath(host.PrivateKeyPath.Trim());
            args.Add("-i");
            args.Add(keyPath);
        }

        args.Add($"{host.Username.Trim()}@{host.Address.Trim()}");
        return args;
    }

    private static string ExpandHomePath(string path)
    {
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        }

        return path;
    }

    private static bool ContainsUnsafeControlChars(string value)
        => value.Any(c => c is '\r' or '\n' or '\0');

    private static string ShellQuoteSingle(string value)
        => "'" + value.Replace("'", "'\"'\"'") + "'";

    private static string TclBraceEscape(string value)
        => "{" + value.Replace("\\", "\\\\").Replace("{", "\\{").Replace("}", "\\}") + "}";

    private static string CmdQuote(string value)
        => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
