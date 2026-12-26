using Agnosia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace Agnosia.Views;

public partial class LogOverlayView : UserControl
{
    public LogOverlayView()
    {
        InitializeComponent();
    }

    private async void OnCopyLogsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DashboardWorkspaceViewModel viewModel) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        await viewModel.CopyLogsAsync(clipboard is null ? null : text => clipboard.SetTextAsync(text));
    }
}
