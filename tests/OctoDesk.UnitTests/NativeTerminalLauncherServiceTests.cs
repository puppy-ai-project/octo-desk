using OctoDesk.Core.Models;
using OctoDesk.Desktop.Services;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class NativeTerminalLauncherServiceTests
{
    private static HostProfile CreateHost(
        AuthType authType = AuthType.Password,
        string? privateKeyPath = null,
        string address = "10.0.0.12",
        int port = 2222,
        string username = "ubuntu")
        => new(
            Guid.NewGuid(),
            "测试主机",
            address,
            port,
            username,
            ServerEnvironment.Development,
            "默认分组",
            "Ubuntu 24.04",
            false,
            authType,
            null,
            privateKeyPath,
            DateTimeOffset.UtcNow);

    [Fact]
    public void GetAvailableTerminalsForPlatform_DistinguishesMacOsAndWindows()
    {
        var macOptions = NativeTerminalLauncherService.GetAvailableTerminalsForPlatform(isMacOs: true, isWindows: false);
        var winOptions = NativeTerminalLauncherService.GetAvailableTerminalsForPlatform(isMacOs: false, isWindows: true);

        Assert.Contains(macOptions, o => o.Id == "system" && o.DisplayName.Contains("macOS"));
        Assert.Contains(macOptions, o => o.Id == "iterm2");
        Assert.DoesNotContain(macOptions, o => o.Id == "powershell");

        Assert.Contains(winOptions, o => o.Id == "system" && o.DisplayName.Contains("Windows"));
        Assert.Contains(winOptions, o => o.Id == "windows-terminal");
        Assert.Contains(winOptions, o => o.Id == "powershell");
        Assert.DoesNotContain(winOptions, o => o.Id == "iterm2");
    }

    [Fact]
    public void ValidateHost_RejectsControlCharsToPreventCommandInjection()
    {
        var badUser = CreateHost(username: "root\nrm -rf /");
        var badAddr = CreateHost(address: "10.0.0.1\r\necho pwned");
        var badPort = CreateHost(port: 70000);

        Assert.NotNull(NativeTerminalLauncherService.ValidateHost(badUser));
        Assert.NotNull(NativeTerminalLauncherService.ValidateHost(badAddr));
        Assert.NotNull(NativeTerminalLauncherService.ValidateHost(badPort));
        Assert.Null(NativeTerminalLauncherService.ValidateHost(CreateHost()));
    }

    [Fact]
    public void BuildMacOsLaunchScripts_PasswordAuth_UsesNativeAskPassWithoutExpectProxy()
    {
        var host = CreateHost(AuthType.Password);
        var (launcher, askPass) = NativeTerminalLauncherService.BuildMacOsLaunchScripts(
            host, "P@ss'word$1", "/tmp/askpass-test.sh");

        Assert.NotNull(askPass);
        Assert.Contains("rm -f \"$0\"", launcher);
        Assert.Contains("SSH_ASKPASS_REQUIRE=force", launcher);
        Assert.Contains("/usr/bin/ssh", launcher);
        Assert.DoesNotContain("/usr/bin/expect", launcher);
        Assert.Contains("rm -f \"$0\"", askPass);
        Assert.DoesNotContain("P@ss'word$1", askPass);
    }

    [Fact]
    public void BuildMacOsLaunchScripts_PrivateKeyWithoutPassphrase_ExecsSshDirectly()
    {
        var host = CreateHost(AuthType.PrivateKey, "~/.ssh/id_ed25519");
        var (launcher, askPass) = NativeTerminalLauncherService.BuildMacOsLaunchScripts(host, null, null);

        Assert.Null(askPass);
        Assert.Contains("rm -f \"$0\"", launcher);
        Assert.Contains("exec /usr/bin/ssh", launcher);
        Assert.Contains("'-i'", launcher);
        Assert.DoesNotContain("SSH_ASKPASS", launcher);
    }

    [Fact]
    public void BuildWindowsLaunchScripts_PasswordAuth_GeneratesAskPassAndSelfDelete()
    {
        var host = CreateHost(AuthType.Password);
        var (launcher, askPass) = NativeTerminalLauncherService.BuildWindowsLaunchScripts(
            host, "WinSecret!123", @"C:\Users\test\AppData\Local\OctoDesk\term\askpass.cmd");

        Assert.NotNull(askPass);
        Assert.Contains("SSH_ASKPASS_REQUIRE=force", launcher);
        Assert.Contains("del /f /q \"%~f0\"", launcher);
        Assert.Contains("del /f /q \"%~f0\"", askPass);
        Assert.DoesNotContain("WinSecret!123", askPass);
    }
}
