using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OctoDesk.App.Views;
using OctoDesk.Application.Services;
using OctoDesk.Applications.Runtime;
using OctoDesk.Core.Models;
using OctoDesk.Desktop.ViewModels;
using OctoDesk.Modules.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(OctoDesk.UnitTests.TestApplicationBuilder))]

namespace OctoDesk.UnitTests;

public static class TestApplicationBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<OctoDesk.App.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed partial class DesktopShellTests
{
    [AvaloniaTheory]
    [InlineData(false, "photo.png")]
    [InlineData(true, "photo.png")]
    [InlineData(false, "notes.txt")]
    [InlineData(false, "IMG_3642.HEIC")]
    [InlineData(true, "IMG_3642.HEIF")]
    public async Task DoubleClickOpensExactlyOneViewerInOriginatingWindow(bool grid, string filename)
    {
        var root = Directory.CreateTempSubdirectory();
        await using var apps = new BundledApplication(typeof(OctoDesk.App.App).Assembly, root.FullName);
        var host = new HostProfile(Guid.NewGuid(), "图片测试", "localhost", 22, "test", default, "", "", false, CredentialRef: "test:fixture");
        var entry = new RemoteFileEntry(filename, false, "68 B", "", "", "");
        var ssh = new StubSshSessionManager { StubDirectoryEntries = [entry] };
        var dimensions = "1 × 1";
        if (filename.StartsWith("IMG_", StringComparison.Ordinal))
        {
            using var image = typeof(DesktopShellTests).Assembly.GetManifestResourceStream("viewer-icon.heic")!;
            using var bytes = new MemoryStream();
            image.CopyTo(bytes);
            ssh.FileContents = bytes.ToArray();
            dimensions = "64 × 64";
        }
        if (filename == "notes.txt")
        {
            ssh.FileContents = "hello editor"u8.ToArray();
            dimensions = "编辑";
        }
        using var vm = new DesktopShellViewModel(ssh,
            new HostManagementService(new InMemoryHostRepository(host), new NoopCredentialStore()), apps);
        var window = new MainWindow(vm) { Width = 1440, Height = 900 };
        try
        {
            window.Show();
            await vm.InitializeApplicationsAsync();
            await vm.ConnectActiveWorkspaceAsync(default);
            await vm.TrustHostKeyAndConnectAsync(default);
            vm.ActiveWorkspace!.IsFileGridView = grid;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            await Task.Delay(100);
            using var frame = window.CaptureRenderedFrame();
            var manager = window.GetVisualDescendants().OfType<FileManagerView>().Single(f => f.IsEffectivelyVisible);
            var row = manager.GetVisualDescendants().OfType<ListBoxItem>().Single(i => i.IsEffectivelyVisible && Equals(i.DataContext, entry));
            var point = row.TranslatePoint(new Point(20, row.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            for (int i = 0; i < 2; i++)
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            Dispatcher.UIThread.RunJobs();
            for (var attempt = 0; attempt < 20 && !vm.ActiveWindows.Any(w => w.IsApplication); attempt++) await Task.Delay(10);
            Assert.False(vm.IsDialogOpen, vm.DialogMessage);
            var viewer = Assert.Single(vm.ActiveWindows, w => w.IsApplication);
            Assert.Equal(filename, viewer.Title);
            Assert.True(viewer.IsVisibleOnDesktop);
            var content = viewer.ApplicationView!;
            for (int i = 0; i < 100 && !content.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains(dimensions) == true); i++)
                await Task.Delay(10);
            Assert.Contains(content.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(dimensions) == true);
        }
        finally { window.Close(); root.Delete(true); }
    }
}
