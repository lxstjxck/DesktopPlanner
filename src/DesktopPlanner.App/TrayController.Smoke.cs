using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DesktopPlanner.Domain;

namespace DesktopPlanner.App;

internal sealed partial class TrayController
{
    internal async Task VerifyMenuAppearanceAsync(string directory)
    {
        var staysOpen = menu.StaysOpen;
        var target = menu.PlacementTarget;
        var placement = menu.Placement;
        var tracker = widgets.First(widget => widget.Layout.WidgetType == WidgetType.MonthTracker);
        // The probe opens the production menu from a widget without a native NotifyIcon mouse click.
        menu.Opened -= ActivateMenu;
        try
        {
            menu.StaysOpen = true;
            menu.PlacementTarget = tracker.SettingsButton;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            await Task.Delay(220);
            if (!menu.IsVisible || menu.Template?.FindName("MenuSurface", menu) is not Border)
                throw new InvalidOperationException($"Tray menu did not open with the glass template: open={menu.IsOpen}, visible={menu.IsVisible}.");
            var manual = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Проверить обновления"));
            if (menu.Items[menu.Items.IndexOf(manual) + 1] is not MenuItem { IsCheckable: true, IsChecked: false, Header: "Автоматически обновлять приложение" })
                throw new InvalidOperationException("The automatic update item was missing or enabled by default.");
            SmokeDiagnostics.SaveVisualImage(menu, Path.Combine(directory, "tray-menu.png"));
            ShowDeleteConfirmation(tracker);
            await Task.Delay(220);
            var card = (Border)confirmationItem!.Header;
            var buttons = ((StackPanel)card.Child).Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
            if (!buttons[0].IsKeyboardFocused || !buttons[0].IsDefault)
                throw new InvalidOperationException("Inline tracker deletion did not focus the safe action.");
            SmokeDiagnostics.SaveVisualImage(menu, Path.Combine(directory, "tracker-deletion.png"));
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (confirmationItem is not null) throw new InvalidOperationException("Tracker deletion did not cancel.");
        }
        finally
        {
            CloseMenu();
            menu.StaysOpen = staysOpen;
            menu.PlacementTarget = target;
            menu.Placement = placement;
            menu.Opened += ActivateMenu;
        }
    }
}
