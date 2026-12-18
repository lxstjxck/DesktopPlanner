using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DesktopPlanner.App;

internal enum NoticeTone { Information, Warning, Error }

internal sealed class GlassNotice : GlassDialogWindow
{
    private GlassNotice(string heading, string message, NoticeTone tone, bool retry, bool modeless,
        string? acceptText = null, string? cancelText = null)
    {
        Title = heading;
        Width = retry ? 460 : 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        var panel = new StackPanel();
        var icon = new Path
        {
            Data = Geometry.Parse(tone == NoticeTone.Warning
                ? "M 10,1 L 19,18 H 1 Z M 10,6 V 11 M 10,14 V 15"
                : tone == NoticeTone.Error
                    ? "M 10,1 A 9,9 0 1 1 9.99,1 Z M 7,7 L 13,13 M 13,7 L 7,13"
                    : "M 10,1 A 9,9 0 1 1 9.99,1 Z M 10,8 V 14 M 10,5 V 5.5"),
            StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false
        };
        icon.SetResourceReference(Shape.StrokeProperty, ToneBrush(tone));
        TitleIcon = icon;
        var body = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        body.SetResourceReference(ForegroundProperty, "DialogSecondaryText");
        var details = new ScrollViewer { Content = body, MaxHeight = 230, Margin = new Thickness(0, 0, 0, 16) };
        details.SetResourceReference(StyleProperty, "GlassVerticalScroll");
        System.Windows.Automation.AutomationProperties.SetName(details, "Подробности");
        panel.Children.Add(details);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var dismiss = new Button { Content = cancelText ?? (retry ? "Не повторять" : "Закрыть"), IsDefault = true, IsCancel = !modeless };
        dismiss.SetResourceReference(StyleProperty, "GlassDialogButton");
        dismiss.Click += (_, _) =>
        {
            if (modeless) Close();
            else DialogResult = false;
        };
        actions.Children.Add(dismiss);
        if (retry)
        {
            var repeat = new Button { Content = acceptText ?? "Повторить" };
            repeat.SetResourceReference(StyleProperty, "GlassDialogPrimaryButton");
            repeat.Click += (_, _) => DialogResult = true;
            actions.Children.Add(repeat);
        }
        panel.Children.Add(actions);
        var card = new Border { Child = panel };
        card.SetResourceReference(StyleProperty, "GlassDialogContent");
        Content = card;
        ContentRendered += (_, _) => dismiss.Focus();
        if (modeless) PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    private static string ToneBrush(NoticeTone tone) => tone switch
    {
        NoticeTone.Warning => "DialogWarningText",
        NoticeTone.Error => "DialogErrorText",
        _ => "GlassAccent"
    };

    internal static bool ShowPrompt(string heading, string message, NoticeTone tone,
        bool retry = false, string title = "DesktopPlanner — обновление", string? acceptText = null, string? cancelText = null)
    {
        try
        {
            if (CanShow()) return new GlassNotice(heading, message, tone, retry, modeless: false, acceptText, cancelText).ShowDialog() == true;
        }
        catch (Exception ex) when (IsPresentationFailure(ex)) { }
        return MessageBox.Show(retry ? $"{message}\n\n{heading}" : message, title, retry ? MessageBoxButton.YesNo : MessageBoxButton.OK,
            tone == NoticeTone.Error ? MessageBoxImage.Error : MessageBoxImage.Warning,
            retry ? MessageBoxResult.No : MessageBoxResult.OK) == MessageBoxResult.Yes;
    }

    internal static Window? ShowWaiting(string message)
    {
        try
        {
            if (CanShow())
            {
                var notice = new GlassNotice("Установка продолжается", message, NoticeTone.Information,
                    retry: false, modeless: true) { ShowActivated = false };
                notice.Show();
                return notice;
            }
        }
        catch (Exception ex) when (IsPresentationFailure(ex)) { }
        _ = Task.Run(() => MessageBox.Show(message, "DesktopPlanner — обновление", MessageBoxButton.OK, MessageBoxImage.Information));
        return null;
    }

    private static bool CanShow() => System.Windows.Application.Current is { } app && app.Dispatcher.CheckAccess() &&
        !app.Dispatcher.HasShutdownStarted && app.TryFindResource("GlassDialogWindow") is Style &&
        app.TryFindResource("GlassDialogContent") is Style;

    private static bool IsPresentationFailure(Exception ex) =>
        ex is InvalidOperationException or XamlParseException or Win32Exception or ResourceReferenceKeyNotFoundException;
}
