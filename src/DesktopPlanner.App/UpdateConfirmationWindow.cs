using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using DesktopPlanner.Infrastructure;

namespace DesktopPlanner.App;

internal sealed class UpdateConfirmationWindow : Window
{
    private readonly Button later = new() { Content = "Позже", MinWidth = 100, IsCancel = true };
    private readonly Button update = new() { Content = "Обновить", MinWidth = 120 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 4) };
    private readonly ProgressBar progress = new() { Height = 8, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? downloadCancellation;
    private bool allowShutdown;

    internal UpdateConfirmationWindow(Version current, Version available, string releaseNotes,
        Func<UpdateConfirmationWindow, IProgress<int>, CancellationToken, Task> install)
    {
        Title = "Обновление DesktopPlanner";
        Width = 480; MaxHeight = SystemParameters.WorkArea.Height;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "DialogBackground");
        SetResourceReference(ForegroundProperty, "DialogForeground");
        status.SetResourceReference(ForegroundProperty, "DialogSecondaryText");

        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = $"Доступна версия {available}", FontSize = 20,
            FontWeight = FontWeights.SemiBold });
        var installed = new TextBlock { Text = $"Текущая версия {current.ToString(3)}", Margin = new Thickness(0, 8, 0, 16) };
        installed.SetResourceReference(ForegroundProperty, "DialogSecondaryText");
        panel.Children.Add(installed);
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = Math.Min(260, SystemParameters.WorkArea.Height / 3),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = string.IsNullOrWhiteSpace(releaseNotes) ? "Описание изменений отсутствует." : releaseNotes,
                TextWrapping = TextWrapping.Wrap }
        });
        System.Windows.Automation.AutomationProperties.SetName(progress, "Загрузка установщика");
        panel.Children.Add(status);
        panel.Children.Add(progress);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(later);
        buttons.Children.Add(update);
        later.SetResourceReference(StyleProperty, "GlassDialogButton");
        update.SetResourceReference(StyleProperty, "GlassDialogButton");
        panel.Children.Add(buttons);
        var card = new Border { Child = panel };
        card.SetResourceReference(StyleProperty, "GlassDialogCard");
        Content = card;
        ContentRendered += (_, _) => { Activate(); later.Focus(); };
        later.Click += (_, _) => downloadCancellation?.Cancel();
        update.Click += async (_, _) => await DownloadAsync(install);
    }

    private async Task DownloadAsync(Func<UpdateConfirmationWindow, IProgress<int>, CancellationToken, Task> install)
    {
        if (downloadCancellation is not null) return;
        using var cancellation = new CancellationTokenSource();
        downloadCancellation = cancellation;
        later.Content = "Отменить";
        later.IsCancel = false;
        update.IsEnabled = false;
        status.SetResourceReference(ForegroundProperty, "DialogSecondaryText");
        progress.Value = 0;
        progress.Visibility = Visibility.Visible;
        status.Text = "Загрузка установщика…";
        var reporter = new Progress<int>(value =>
        {
            if (downloadCancellation != cancellation || cancellation.IsCancellationRequested || !later.IsEnabled) return;
            progress.Value = value;
            status.Text = value == 100 ? "Проверка установщика…" : $"Загрузка установщика… {value} %";
        });
        try { await install(this, reporter, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { status.Text = "Загрузка отменена."; }
        catch (Exception ex)
        {
            status.SetResourceReference(ForegroundProperty, "DialogWarningText");
            status.Text = UpdateError.Message(ex);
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
        status.Text = "Сохранение данных и запуск установщика…";
    }

    internal void EndHandoff() => later.IsEnabled = true;
    internal void AllowShutdown() => allowShutdown = true;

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
