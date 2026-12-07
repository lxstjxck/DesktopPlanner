using System.Windows;
using System.Windows.Controls;

namespace DesktopPlanner.App;

// A standalone window: neither the tray popup nor a desktop widget owns its lifetime.
internal sealed class ResetConfirmationWindow : Window
{
    public ResetConfirmationWindow()
    {
        Title = "Сбросить все данные";
        Width = 460; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true; ShowActivated = true;
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "DialogBackground");
        SetResourceReference(ForegroundProperty, "DialogForeground");
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "Удалить все данные виджетов?", FontSize = 20,
            FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var summary = new TextBlock { Margin = new Thickness(0, 12, 0, 8), TextWrapping = TextWrapping.Wrap,
            Text = "Будут удалены все задачи, включая выполненные, события календаря, входящие события и заметки. Расположение и настройки виджетов сохранятся." };
        summary.SetResourceReference(ForegroundProperty, "DialogSecondaryText");
        panel.Children.Add(summary);
        var warning = new TextBlock { Margin = new Thickness(0, 0, 0, 20), Text = "Отменить сброс нельзя." };
        warning.SetResourceReference(ForegroundProperty, "DialogWarningText");
        panel.Children.Add(warning);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Отмена", IsCancel = true, IsDefault = true, MinWidth = 100 };
        var confirm = new Button { Content = "Удалить все данные", MinWidth = 170 };
        cancel.SetResourceReference(StyleProperty, "GlassDialogButton");
        confirm.SetResourceReference(StyleProperty, "GlassDialogDangerButton");
        confirm.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(confirm); panel.Children.Add(buttons);
        var card = new Border { Child = panel };
        card.SetResourceReference(StyleProperty, "GlassDialogCard");
        Content = card;
        ContentRendered += (_, _) => { Activate(); cancel.Focus(); };
    }
}
