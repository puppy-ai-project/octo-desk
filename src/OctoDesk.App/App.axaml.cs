using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using OctoDesk.App.Services;
using OctoDesk.App.Views;
using OctoDesk.Application.Services;
using OctoDesk.Core.Abstractions;
using OctoDesk.Desktop.ViewModels;
using OctoDesk.Infrastructure.Security;
using OctoDesk.Infrastructure.Ssh;
using OctoDesk.Infrastructure.Storage;

namespace OctoDesk.App;

public partial class App : Avalonia.Application
{
    private ServiceProvider? _serviceProvider;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = _serviceProvider.GetRequiredService<DesktopShellViewModel>();
            RequestedThemeVariant = viewModel.IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
            viewModel.ThemeChanged += isDark =>
            {
                RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            };

            _ = viewModel.InitializeApplicationsAsync();
            viewModel.RequestShutdownHandler = () => Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.Shutdown());
            _serviceProvider.GetRequiredService<AppUpdateService>().StartPeriodicChecks();
            var mainWindow = new MainWindow(viewModel);
            PlatformAppIconService.ApplyAppIcon(mainWindow);
            desktop.MainWindow = mainWindow;
            desktop.Exit += (_, _) =>
            {
                _serviceProvider.DisposeAsync().AsTask().GetAwaiter().GetResult();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IHostRepository>(_ => new SqliteHostRepository());
        services.AddSingleton<ICredentialStore, PlatformCredentialStore>();
        services.AddSingleton<HostManagementService>();
        services.AddSingleton<AppUpdateService>();
        services.AddSingleton<OctoDesk.Desktop.Services.OpenTabsStore>();
        services.AddSingleton<ISshSessionManager, SshNetSessionManager>();
        services.AddSingleton(_ => new OctoDesk.Applications.Runtime.BundledApplication(typeof(App).Assembly,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OctoDesk", "apps")));
        services.AddTransient<DesktopShellViewModel>();
    }
}
