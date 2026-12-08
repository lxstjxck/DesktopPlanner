using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DesktopPlanner.Infrastructure;

namespace DesktopPlanner.App;

internal sealed class UpdateConfirmationWindow : GlassDialogWindow
{
    private readonly Button later = new() { Content = "Позже", MinWidth = 100, IsCancel = true };
    private readonly Button update = new() { Content = "Обновить", MinWidth = 120 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 6), Visibility = Visibility.Collapsed };
    private readonly ProgressBar progress = new() { Visibility = Visibility.Collapsed };
    private CancellationTokenSource? downloadCancellation;
    private bool allowShutdown;
    protected override bool AnimateCaptionClose => downloadCancellation is null && !allowShutdown;

    internal UpdateConfirmationWindow(Version current, Version available, string releaseNotes,
        Func<UpdateConfirmationWindow, IProgress<int>, CancellationToken, Task> install)
    {
        Title = "Доступно обновление";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        status.SetResourceReference(ForegroundProperty, "DialogSecondaryText");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        progress.SetResourceReference(StyleProperty, "GlassDialogProgress");

        var panel = new StackPanel();
        var versions = new Grid { Margin = new Thickness(0, 4, 0, 12) };
        versions.ColumnDefinitions.Add(new ColumnDefinition());
        versions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        versions.ColumnDefinitions.Add(new ColumnDefinition());
        AddVersion(versions, 0, "Установлено", current);
        AddVersion(versions, 2, "Доступно", available);
        var arrow = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 1,6 H 15 M 10,1 L 15,6 10,11"), StrokeThickness = 1.5,
            Margin = new Thickness(4, 0, 20, 0), VerticalAlignment = VerticalAlignment.Center
        };
        arrow.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "GlassAccent");
        Grid.SetColumn(arrow, 1);
        versions.Children.Add(arrow);
        panel.Children.Add(versions);
        var changes = new ScrollViewer
        {
            MaxHeight = 205, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 3, 10, 3),
            Content = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(releaseNotes) ? "Описание изменений отсутствует." : releaseNotes,
                TextWrapping = TextWrapping.Wrap
            }
        };
        changes.SetResourceReference(StyleProperty, "GlassVerticalScroll");
        AutomationProperties.SetName(changes, "Список изменений");
        panel.Children.Add(changes);
        AutomationProperties.SetName(progress, "Загрузка установщика");
        panel.Children.Add(status);
        panel.Children.Add(progress);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(later);
        buttons.Children.Add(update);
        later.SetResourceReference(StyleProperty, "GlassDialogButton");
        update.SetResourceReference(StyleProperty, "GlassDialogPrimaryButton");
        panel.Children.Add(buttons);
        var card = new Border { Child = panel };
        card.SetResourceReference(StyleProperty, "GlassDialogContent");
        Content = card;
        ContentRendered += (_, _) => { Activate(); later.Focus(); };
        later.Click += (_, _) => downloadCancellation?.Cancel();
        update.Click += async (_, _) => await DownloadAsync(install);
    }

    private static void AddVersion(Grid versions, int column, string label, Version version)
    {
        var columnContent = new StackPanel();
        var caption = new TextBlock { Text = label, FontSize = 12 };
        caption.SetResourceReference(ForegroundProperty, "DialogSecondaryText");
        columnContent.Children.Add(caption);
        columnContent.Children.Add(new TextBlock
        {
            Text = version.ToString(3), FontSize = 17, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetColumn(columnContent, column);
        versions.Children.Add(columnContent);
    }

    private void SetStatus(string message, string color = "DialogSecondaryText")
    {
        status.SetResourceReference(ForegroundProperty, color);
        status.Text = message;
        status.Visibility = Visibility.Visible;
        GlassMotion.Enter(status, GlassMotion.State);
        UIElementAutomationPeer.FromElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private async Task DownloadAsync(Func<UpdateConfirmationWindow, IProgress<int>, CancellationToken, Task> install)
    {
        if (downloadCancellation is not null) return;
        using var cancellation = new CancellationTokenSource();
        downloadCancellation = cancellation;
        later.Content = "Отменить";
        later.IsCancel = false;
        update.IsEnabled = false;
        GlassMotion.SetProgress(progress, 0, animate: false);
        progress.Visibility = Visibility.Visible;
        SetStatus("Загрузка установщика…");
        var reporter = new Progress<int>(value =>
        {
            if (downloadCancellation != cancellation || cancellation.IsCancellationRequested || !later.IsEnabled) return;
            GlassMotion.SetProgress(progress, value);
            if (value == 100) SetStatus("Проверка установщика…");
            else status.Text = $"Загрузка установщика… {value} %";
        });
        try { await install(this, reporter, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { SetStatus("Загрузка отменена."); }
        catch (Exception ex)
        {
            SetStatus(UpdateError.Message(ex), "DialogErrorText");
        }
        finally
        {
            downloadCancellation = null;
            later.Content = "Позже";
            later.IsCancel = true;
            progress.Visibility = Visibility.Collapsed;
            update.IsEnabled = true;
        }
    }

    internal void BeginHandoff()
    {
        later.IsEnabled = false;
        SetStatus("Сохранение данных и запуск установщика…");
    }

    internal void EndHandoff() => later.IsEnabled = true;
    internal void AllowShutdown() => allowShutdown = true;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && downloadCancellation is not null)
        {
            if (later.IsEnabled) downloadCancellation.Cancel();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (downloadCancellation is not null && !allowShutdown)
        {
            if (later.IsEnabled) downloadCancellation.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }
}
