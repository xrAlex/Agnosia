using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Agnosia.Views;

public partial class ModuleDetailsOverlayView : UserControl
{
    public ModuleDetailsOverlayView()
    {
        InitializeComponent();
    }

    private void OnPasteKeyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TextBox key }) return;
        key.SelectAll();
        key.Paste();
    }
}
