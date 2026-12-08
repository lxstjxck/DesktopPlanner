using System.Windows;
using System.Windows.Controls;

namespace DesktopPlanner.App;

internal partial class GlassControls : ResourceDictionary
{
    public GlassControls() => InitializeComponent();

    private static FrameworkElement? MenuSurface(object sender) => sender is ContextMenu menu
        ? menu.Template?.FindName("MenuSurface", menu) as FrameworkElement : null;

    private void MenuOpened(object sender, RoutedEventArgs e)
    {
        if (MenuSurface(sender) is { } surface) GlassMotion.Enter(surface, GlassMotion.Menu);
    }

    private void MenuClosed(object sender, RoutedEventArgs e) =>
        MenuSurface(sender)?.BeginAnimation(UIElement.OpacityProperty, null);
}
