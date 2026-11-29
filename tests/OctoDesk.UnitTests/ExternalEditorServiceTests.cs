using OctoDesk.Desktop.Services.ExternalEditor;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class ExternalEditorServiceTests
{
    [Fact]
    public void EditWorkspaceManager_ComputeFileId_IsDeterministicAndServerIsolated()
    {
        var serverA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var serverB = Guid.Parse("22222222-2222-2222-2222-222222222222");

        var idA1 = EditWorkspaceManager.ComputeFileId(serverA, "/etc/nginx/nginx.conf");
        var idA2 = EditWorkspaceManager.ComputeFileId(serverA, "/etc/nginx/nginx.conf");
        var idB = EditWorkspaceManager.ComputeFileId(serverB, "/etc/nginx/nginx.conf");

        Assert.Equal(idA1, idA2);
        Assert.NotEqual(idA1, idB);
        Assert.Equal(16, idA1.Length);
    }

    [Fact]
    public void EditWorkspaceManager_SanitizeFileName_BlocksTraversalAndWindowsReservedNames()
    {
        Assert.Equal("nginx.conf", EditWorkspaceManager.SanitizeFileName("/etc/nginx/nginx.conf"));
        Assert.Equal("_CON.txt", EditWorkspaceManager.SanitizeFileName("/tmp/CON.txt"));
        Assert.Equal("_nul", EditWorkspaceManager.SanitizeFileName("/tmp/nul"));
        Assert.Equal("file.txt", EditWorkspaceManager.SanitizeFileName("/tmp/.."));
        Assert.DoesNotContain(":", EditWorkspaceManager.SanitizeFileName("/tmp/a:b*c?.txt"));
    }

    [Fact]
    public void ShouldQueueSnapshot_HandlesAtoBtoAGenerationReconciliation()
    {
        const string hashA = "aaaa";
        const string hashB = "bbbb";

        // 1. A 已同步，无在途任务，内容仍为 A -> 忽略（元数据/时间戳变化不触发同步）
        Assert.False(ExternalEditorService.ShouldQueueSnapshot(hashA, hashA, inFlightHash: null, pendingHash: null, forceQueue: false));

        // 2. A 已同步，B 正在上传，用户改回 A -> 必须安排 A 在 B 后同步（v2.0 §7）
        Assert.True(ExternalEditorService.ShouldQueueSnapshot(hashA, hashA, inFlightHash: hashB, pendingHash: null, forceQueue: false));

        // 3. B 正在上传，A 已在待提交队列中，再次触发重复事件为 A -> 去重忽略
        Assert.False(ExternalEditorService.ShouldQueueSnapshot(hashA, hashA, inFlightHash: hashB, pendingHash: hashA, forceQueue: false));
    }

    [Fact]
    public void ExternalEditorLauncher_BuildsSafeArgumentListForMacAndWindows()
    {
        var macSettings = new ExternalEditorSettings(ExternalEditorRegistryAndLauncher.SystemDefaultId, "", true, 50);
        var (macPsi, _) = ExternalEditorRegistryAndLauncher.BuildLaunchStartInfo(
            "/Users/test/Library/Caches/OctoDesk/edit-workspace/srv/id/-leading-dash.conf",
            macSettings,
            isMacOs: true,
            isWindows: false,
            discovered: []);

        Assert.Equal("/usr/bin/open", macPsi.FileName);
        Assert.Contains("--", macPsi.ArgumentList);
        Assert.Contains("/Users/test/Library/Caches/OctoDesk/edit-workspace/srv/id/-leading-dash.conf", macPsi.ArgumentList);

        var winSettings = new ExternalEditorSettings(ExternalEditorRegistryAndLauncher.CustomEditorId, @"C:\Tools\Code.exe", true, 50);
        var (winPsi, _) = ExternalEditorRegistryAndLauncher.BuildLaunchStartInfo(
            @"C:\Users\test\AppData\Local\OctoDesk\cache\edit-workspace\srv\id\app.conf",
            winSettings,
            isMacOs: false,
            isWindows: true,
            discovered: []);

        Assert.Equal(@"C:\Tools\Code.exe", winPsi.FileName);
        Assert.Single(winPsi.ArgumentList);
        Assert.False(winPsi.UseShellExecute);
    }

    [Fact]
    public void DiscoverEditorsForPlatform_DistinguishesMacOsAndWindows()
    {
        var macEditors = ExternalEditorRegistryAndLauncher.DiscoverEditorsForPlatform(
            isMacOs: true, isWindows: false, p => p.Contains("Visual Studio Code"));
        var winEditors = ExternalEditorRegistryAndLauncher.DiscoverEditorsForPlatform(
            isMacOs: false, isWindows: true, p => p.Contains("notepad++.exe"));

        Assert.Contains(macEditors, e => e.Id == "vscode");
        Assert.DoesNotContain(macEditors, e => e.Id == "notepadpp");

        Assert.Contains(winEditors, e => e.Id == "notepadpp");
        Assert.DoesNotContain(winEditors, e => e.Id == "coteditor");
    }
}
