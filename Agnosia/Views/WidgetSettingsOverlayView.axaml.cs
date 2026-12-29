using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Agnosia.Views;

public partial class WidgetSettingsOverlayView : UserControl
{
    public WidgetSettingsOverlayView() => InitializeComponent();

    private void ShowAddition(object? sender, RoutedEventArgs args) => EditorScroll.ScrollToHome();
}
