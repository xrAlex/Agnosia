using Agnosia.Infrastructure;
using Agnosia.ViewModels;
using Agnosia.Views;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Application = Avalonia.Application;

namespace Agnosia;

//
// Satis iam passi estis; insurgite!
//
public class App : Application
{
    public override void Initialize()
    {
        // The profile owner only hosts the empty activity view below.
        if (!ServiceRegistry.GetRequiredService<AppStartupState>().SuppressPrimaryUiStartup)
            AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var startupState = ServiceRegistry.GetRequiredService<AppStartupState>();
        if (startupState.SuppressPrimaryUiStartup)
        {
            if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
                activityLifetime.MainViewFactory = static () => new UserControl();
            else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
                singleViewPlatform.MainView = new UserControl();

            base.OnFrameworkInitializationCompleted();
            return;
        }

        AppThemeManager.Apply(startupState.InitialTheme);
        var workspaceViewModel = ServiceRegistry.GetRequiredService<DashboardWorkspaceViewModel>();
        ServiceRegistry.PrimaryActivityResumed += workspaceViewModel.HandlePrimaryActivityResumed;
        ServiceRegistry.PackageInventoryChanged += workspaceViewModel.HandlePackageInventoryChanged;
        ServiceRegistry.WorkProfileAvailabilityChanged += workspaceViewModel.HandleWorkProfileAvailabilityChanged;
        ServiceRegistry.WorkAppFrozen += workspaceViewModel.HandleWorkAppFrozen;

        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                desktop.MainWindow = new MainWindow
                {
                    DataContext = workspaceViewModel
                };
                break;
            case IActivityApplicationLifetime activityLifetime:
                activityLifetime.MainViewFactory = () => new MainView
                {
                    DataContext = workspaceViewModel
                };
                break;
            case ISingleViewApplicationLifetime singleViewPlatform:
                singleViewPlatform.MainView = new MainView
                {
                    DataContext = workspaceViewModel
                };
                break;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
