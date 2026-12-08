using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DesktopPlanner.Infrastructure;

namespace DesktopPlanner.App;

internal static partial class SmokeDiagnostics
{
    internal static void VerifyUpdateDialog(string directory)
    {
        var checkedHash = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;
        var cancelled = false;
        var accepted = false;
        var dialog = new UpdateConfirmationWindow(new Version(1, 0, 2), new Version(1, 1, 0),
            """
            • Виджеты восстанавливают положение после смены монитора.

            • В заметках можно переключаться между сохранёнными страницами.

            • Календарь быстрее переключает недели с большим числом событий.

            • При сохранении события ошибки видны рядом с полями.

            • Настройки и резервные копии остаются доступны после обновления.

            • В трее можно повторить проверку наличия новой версии.
            """,
            async (window, progress, token) =>
            {
                if (++attempt == 2) throw new UpdateException("Контрольная сумма установщика не совпадает. Повторите загрузку.");
                progress.Report(47);
                try
                {
                    await checkedHash.Task.WaitAsync(token);
                    progress.Report(100);
                    await handoff.Task.WaitAsync(token);
                    window.BeginHandoff();
                    accepted = true;
                    await saved.Task;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled = true;
                    throw;
                }
            });
        Exception? failure = null;
        dialog.ContentRendered += async (_, _) =>
        {
            try
            {
                await Task.Delay(250);
                var card = (Border)dialog.Content;
                var panel = (StackPanel)card.Child;
                var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
                var status = panel.Children.OfType<TextBlock>().Last();
                var scroller = panel.Children.OfType<ScrollViewer>().Single();
                VerifyDialogPalette(dialog, panel.Children.OfType<TextBlock>().Concat(
                    panel.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<StackPanel>()).SelectMany(p => p.Children.OfType<TextBlock>()))
                    .Append((TextBlock)scroller.Content), buttons);
                if (!buttons[0].IsKeyboardFocused || scroller.ExtentHeight <= scroller.ViewportHeight)
                    throw new InvalidOperationException("The update dialog lost its safe focus or clipped the release notes.");
                VerifyDialogWorkArea(dialog);
                SaveDialogImage(dialog, Path.Combine(directory, "update-confirmation.png"));

                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(220);
                var surface = (Border)buttons[1].Template.FindName("Surface", buttons[1]);
                if (buttons[1].IsEnabled || buttons[0].IsCancel || !status.Text.Contains("47", StringComparison.Ordinal))
                    throw new InvalidOperationException("Invalid update download controls.");
                RequireContrast((SolidColorBrush)buttons[1].Foreground, ((SolidColorBrush)surface.Background).Color);
                SaveDialogImage(dialog, Path.Combine(directory, "update-downloading.png"));
                RaiseEscape(dialog);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (!cancelled || !dialog.IsVisible || !buttons[1].IsEnabled || !status.Text.Contains("отменена", StringComparison.Ordinal))
                    throw new InvalidOperationException("Escape did not cancel the active download.");
                await Task.Delay(200);
                SaveDialogImage(dialog, Path.Combine(directory, "update-cancelled.png"));

                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(220);
                if (!status.Text.Contains("Контрольная сумма", StringComparison.Ordinal) || !buttons[1].IsEnabled)
                    throw new InvalidOperationException("The update error did not enable another attempt.");
                VerifyDialogPalette(dialog, [status], buttons);
                SaveDialogImage(dialog, Path.Combine(directory, "update-error.png"));

                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                checkedHash.TrySetResult();
                await Task.Delay(220);
                if (!status.Text.Contains("Проверка", StringComparison.Ordinal)) throw new InvalidOperationException("Missing verification state.");
                SaveDialogImage(dialog, Path.Combine(directory, "update-verifying.png"));
                handoff.TrySetResult();
                await Task.Delay(220);
                if (!accepted || !status.Text.Contains("Сохранение", StringComparison.Ordinal))
                    throw new InvalidOperationException("Missing save state.");
                SaveDialogImage(dialog, Path.Combine(directory, "update-saving.png"));
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                checkedHash.TrySetResult();
                handoff.TrySetResult();
                dialog.AllowShutdown();
                dialog.Close();
                saved.TrySetResult();
            }
        };
        dialog.ShowDialog();
        if (failure is not null) throw failure;
        Serilog.Log.Information("Dialog contrast probe passed: reset, update, focus and download controls");
    }

    internal static async Task VerifyUpdateNoticesAsync(string directory)
    {
        const string waitingText = "Установка идёт дольше обычного. DesktopPlanner дождётся её завершения. Не запускайте второй установщик.";
        var timer = Stopwatch.StartNew();
        var waiting = GlassNotice.ShowWaiting(waitingText) ?? throw new InvalidOperationException("The waiting notice fell back to the system window.");
        try
        {
            // The waiting window remains visible while work on its dispatcher continues.
            await Task.Delay(240);
            if (!waiting.IsVisible || timer.Elapsed > TimeSpan.FromSeconds(4))
                throw new InvalidOperationException("The waiting notice blocked its dispatcher.");
            VerifyDialogWorkArea(waiting);
            SaveDialogImage(waiting, Path.Combine(directory, "update-waiting.png"));
            RaiseEscape(waiting);
            if (waiting.IsVisible) throw new InvalidOperationException("Escape did not close the waiting notice.");
        }
        finally { if (waiting.IsVisible) waiting.Close(); }

        VerifyNotice("Повторить установку?", "Установщик завершился с кодом 7.", NoticeTone.Warning, true, true, "update-retry.png");
        VerifyNotice("Повторить установку?", "Установщик завершился с кодом 7.", NoticeTone.Warning, true, false, null);
        VerifyNotice("Ошибка обновления", "Не удалось открыть DesktopPlanner автоматически. Запустите его через меню «Пуск».",
            NoticeTone.Error, false, false, "update-restart-error.png");
        VerifyNotice("Обновление прервано", "Истекло время ожидания завершения DesktopPlanner.",
            NoticeTone.Warning, false, false, "update-interrupted.png");
        VerifyNotice("Не удалось запустить DesktopPlanner",
            string.Join("\n", Enumerable.Repeat("Не удалось открыть синтетическую базу данных. Проверьте доступ к файлу.", 14)),
            NoticeTone.Error, false, false, "startup-error.png");

        void VerifyNotice(string heading, string text, NoticeTone tone, bool retry, bool confirm, string? screenshot)
        {
            Exception? failure = null;
            var probe = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
            probe.Tick += (_, _) =>
            {
                probe.Stop();
                var window = System.Windows.Application.Current.Windows.OfType<GlassNotice>().SingleOrDefault(w => w.IsVisible);
                try
                {
                    if (window is null) throw new InvalidOperationException("The notice did not use the shared window.");
                    var card = (Border)window.Content;
                    var panel = (StackPanel)card.Child;
                    var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
                    var details = panel.Children.OfType<ScrollViewer>().Single();
                    VerifyDialogPalette(window, [(TextBlock)details.Content], buttons);
                    if (text.Contains('\n') && details.ScrollableHeight <= 0)
                        throw new InvalidOperationException("The long notice did not scroll independently of its actions.");
                    VerifyDialogWorkArea(window);
                    if (!buttons[0].IsKeyboardFocused || !buttons[0].IsDefault || !buttons[0].IsCancel)
                        throw new InvalidOperationException("The notice did not focus the safe action.");
                    if (screenshot is not null) SaveDialogImage(window, Path.Combine(directory, screenshot));
                    if (screenshot == "startup-error.png") SystemCommands.CloseWindowCommand.Execute(null, window);
                    else if (confirm) buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    else buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception ex) { failure = ex; window?.Close(); }
            };
            probe.Start();
            try
            {
                if (GlassNotice.ShowPrompt(heading, text, tone, retry) != confirm)
                    throw new InvalidOperationException("Unexpected installer retry or dismiss result.");
            }
            finally { probe.Stop(); }
            if (failure is not null) throw failure;
        }
    }

    internal static async Task VerifyContextMenusAsync(WidgetWindow tracker, WidgetWindow calendar, WidgetWindow tasks, string directory)
    {
        var week = Find<WeekView>(calendar) ?? throw new InvalidOperationException("Calendar view missing.");
        var settings = tracker.CreateSettingsMenu(tracker.SettingsButton);
        await CaptureMenuAsync(settings, "widget-menu.png", "Масштаб", "widget-submenu.png");
        var eventBlock = week.Board.Children.OfType<Border>().FirstOrDefault(block => block.ContextMenu is not null)
            ?? throw new InvalidOperationException("Calendar event menu missing.");
        eventBlock.ContextMenu.PlacementTarget = eventBlock;
        await CaptureMenuAsync(eventBlock.ContextMenu, "calendar-menu.png", "Цвет", "calendar-color-menu.png");
        var taskRow = Descendants<FrameworkElement>(tasks).FirstOrDefault(element => element.ContextMenu is not null)
            ?? throw new InvalidOperationException("Task menu missing.");
        taskRow.ContextMenu.PlacementTarget = taskRow;
        await CaptureMenuAsync(taskRow.ContextMenu, "task-menu.png");

        async Task CaptureMenuAsync(ContextMenu menu, string image, string? submenu = null, string? submenuImage = null)
        {
            var staysOpen = menu.StaysOpen;
            try
            {
                menu.StaysOpen = true;
                menu.IsOpen = true;
                await Task.Delay(210);
                if (!menu.IsVisible || menu.Template.FindName("MenuSurface", menu) is not Border ||
                    menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.IsEnabled) is not { } first)
                    throw new InvalidOperationException($"Menu fixture {image} is inaccessible: open={menu.IsOpen}, visible={menu.IsVisible}, enabled={menu.IsEnabled}.");
                first.Focus();
                SaveVisualImage(menu, Path.Combine(directory, image));
                if (submenu is null) return;
                var item = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, submenu));
                item.IsSubmenuOpen = true;
                await Task.Delay(210);
                if (item.Template.FindName("PART_Popup", item) is not Popup { Child: FrameworkElement panel, IsOpen: true } ||
                    !item.Items.OfType<MenuItem>().Any(choice => choice.IsChecked))
                    throw new InvalidOperationException("The native submenu lost its popup or checked value.");
                var popupVisual = PresentationSource.FromVisual(panel)?.RootVisual as FrameworkElement ?? panel;
                SaveVisualImage(popupVisual, Path.Combine(directory, submenuImage!));
            }
            finally { menu.IsOpen = false; menu.StaysOpen = staysOpen; }
        }
    }

    private static void VerifyDialogWorkArea(Window dialog)
    {
        var header = (FrameworkElement)dialog.Template.FindName("DialogHeadingRegion", dialog);
        var close = (Button)dialog.Template.FindName("DialogClose", dialog);
        var frame = (Border)dialog.Template.FindName("DialogFrame", dialog);
        var handle = new WindowInteropHelper(dialog).Handle;
        if (PresentationSource.FromVisual(dialog) is not HwndSource { CompositionTarget.UsesPerPixelOpacity: true } ||
            frame.CornerRadius != new CornerRadius(15) || frame.BorderThickness != new Thickness(1))
            throw new InvalidOperationException("The HWND and glass frame no longer share the animated, rounded silhouette.");
        if (dialog.Content is Border { Background: not null } ||
            Math.Abs(System.Windows.Shell.WindowChrome.GetWindowChrome(dialog).CaptionHeight - header.ActualHeight) > .5 ||
            HitTest(handle, header.PointToScreen(new Point(18, header.ActualHeight / 2))) != 2 ||
            HitTest(handle, close.PointToScreen(new Point(close.ActualWidth / 2, close.ActualHeight / 2))) != 1)
            throw new InvalidOperationException("The dialog gained an inner surface or lost its native drag region.");
        var origin = dialog.PointToScreen(new Point());
        var dpi = VisualTreeHelper.GetDpi(dialog);
        var bounds = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)origin.X, (int)origin.Y)).WorkingArea;
        if (origin.X < bounds.Left || origin.Y < bounds.Top ||
            origin.X + dialog.ActualWidth * dpi.DpiScaleX > bounds.Right + 1 ||
            origin.Y + dialog.ActualHeight * dpi.DpiScaleY > bounds.Bottom + 1)
            throw new InvalidOperationException("The dialog extends beyond the active screen working area.");
    }

    private static nint HitTest(nint window, Point screen)
    {
        var location = ((uint)(int)screen.X & 0xffff) | ((uint)(int)screen.Y << 16);
        return SendMessage(window, 0x0084, 0, (nint)location); // WM_NCHITTEST
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    private static void RaiseEscape(Window dialog) => dialog.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
        PresentationSource.FromVisual(dialog), Environment.TickCount, Key.Escape)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
}
