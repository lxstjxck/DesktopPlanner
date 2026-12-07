using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopPlanner.Domain;
using DesktopPlanner.Application;
namespace DesktopPlanner.App;

internal static partial class SmokeDiagnostics
{
    internal static readonly string[] RestartNotes = ["First note after reset", "Active note saved at exit"];

    internal static async Task VerifyNotePagesAsync(WidgetWindow window, IPlannerStore store, string directory)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var view = Find<NotesView>(window) ?? throw new InvalidOperationException("Notes view missing");
        var notes = (NotePagesViewModel)view.DataContext;
        var firstId = notes.ActivePageId;
        var firstText = notes.Text;
        var firstSave = notes.SaveAsync();
        notes.AddPageCommand.Execute(null);
        var secondId = notes.ActivePageId;
        var longText = string.Join("\n", Enumerable.Range(1, 25).Select(n => $"Заметка о задачах на неделю · {n}"));
        view.Editor.SetCurrentValue(TextBox.TextProperty, longText);
        if (notes.Text != longText) throw new InvalidOperationException("Editor text was not sent to the active page");
        notes.AddPageCommand.Execute(null);
        var thirdId = notes.ActivePageId;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        SendHorizontalWheel(window, view, -60);
        if (notes.ActivePageId != thirdId) throw new InvalidOperationException("A partial horizontal wheel delta turned a page");
        SendHorizontalWheel(window, view, -60);
        if (notes.ActivePageId != secondId) throw new InvalidOperationException("The horizontal wheel did not turn the page");
        SendHorizontalWheel(window, view, -120);
        if (notes.ActivePageId != secondId) throw new InvalidOperationException("One wheel gesture skipped a page");
        await Task.Delay(45);
        if (SystemParameters.ClientAreaAnimation && view.EditorShift.X >= 0)
            throw new InvalidOperationException($"The previous page did not enter from the left (offset={view.EditorShift.X}, width={view.Viewport.ActualWidth})");

        await Task.Delay(240);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (view.Editor.Text != longText || view.Editor.ExtentHeight <= view.Editor.ViewportHeight
            || view.EditorShift.X != 0 || view.Outgoing.IsVisible || view.OverflowHint.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Notes transition, scrolling or overflow hint failed");
        view.Editor.ScrollToEnd();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (view.Editor.VerticalOffset <= 0) throw new InvalidOperationException("The long note cannot scroll vertically");
        view.Editor.ScrollToHome();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        SaveWidgetImage(window, Path.Combine(directory, "NotesOverflow.png"));

        window.SetInteractionLock(true);
        try { SendHorizontalWheel(window, view, 120); }
        finally { window.SetInteractionLock(false); }
        if (notes.ActivePageId != secondId) throw new InvalidOperationException("Input passed through to locked notes");

        await VerifyCompactNotesAsync(window, view, directory);
        notes.PreviousCommand.Execute(null);
        notes.NextCommand.Execute(null);
        notes.NextCommand.Execute(null);
        view.DeletePageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (notes.ActivePageId != secondId || view.Editor.Text != longText || view.Editor.CanUndo)
            throw new InvalidOperationException("Quick page navigation, deletion or undo isolation failed");
        VerifyNoteDeletionDialog(view, directory, false);
        if (notes.ActivePageId != secondId || notes.Text != longText)
            throw new InvalidOperationException("Cancelling note deletion changed the page");
        notes.AddPageCommand.Execute(null);
        notes.Text = "Страница для удаления";
        VerifyNoteDeletionDialog(view, directory, true);
        if (notes.ActivePageId != secondId || notes.Text != longText)
            throw new InvalidOperationException("Confirming note deletion did not remove the intended page");
        await firstSave;
        await notes.SaveAsync();
        var saved = await store.GetNotePagesAsync();
        if (saved.ActivePageId != secondId || !saved.Pages.Select(page => page.Id).SequenceEqual([firstId, secondId]) ||
            !saved.Pages.Select(page => page.Text).SequenceEqual([firstText, longText]))
            throw new InvalidOperationException("Concurrent note edits and navigation affected the wrong page");
        notes.PreviousCommand.Execute(null);
        await Task.Delay(280);
        Serilog.Log.Information("Note page probe passed: horizontal wheel, slide, scrolling, quick navigation and deletion");
    }

    private static void VerifyNoteDeletionDialog(NotesView view, string directory, bool confirm)
    {
        Exception? failure = null;
        var checkedDialog = false;
        var probe = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        probe.Tick += (_, _) =>
        {
            probe.Stop();
            var dialog = System.Windows.Application.Current.Windows.OfType<NotePageDeletionWindow>().SingleOrDefault();
            try
            {
                if (dialog is not { IsVisible: true, Owner: null, Topmost: false }
                    || !dialog.CancelButton.IsKeyboardFocused || !dialog.CancelButton.IsDefault || !dialog.CancelButton.IsCancel)
                    throw new InvalidOperationException("Note deletion dialog did not open independently with focus on Cancel");
                if (!confirm) SaveDialogImage(dialog, Path.Combine(directory, "NoteDeletion.png"));
                checkedDialog = true;
                if (confirm) dialog.DeleteButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else dialog.CancelButton.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(dialog), Environment.TickCount, System.Windows.Input.Key.Escape)
                    { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
                if (dialog.IsVisible) throw new InvalidOperationException("The selected action did not dismiss note deletion");
            }
            catch (Exception ex) { failure = ex; dialog?.Close(); }
        };
        probe.Start();
        try { view.DeletePageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
        finally { probe.Stop(); }
        if (failure is not null) throw failure;
        if (!checkedDialog) throw new InvalidOperationException("Note deletion confirmation did not open");
    }

    private static async Task VerifyCompactNotesAsync(WidgetWindow window, NotesView view, string directory)
    {
        var (width, height, scale) = (window.Width, window.Height, window.Body.LayoutTransform);
        try
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.Body.LayoutTransform = new ScaleTransform(1.75, 1.75);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            SaveWidgetImage(window, Path.Combine(directory, "NotesCompact.png"));
            var grip = window.ResizeThumb.TransformToAncestor(window).TransformBounds(new Rect(window.ResizeThumb.RenderSize));
            var buttons = new[] { view.PreviousPageButton, view.NextPageButton, view.AddPageButton, view.DeletePageButton };
            var targets = buttons.Select(button => button.TransformToAncestor(window).TransformBounds(new Rect(button.RenderSize))).ToArray();
            view.Editor.Select(0, 5);
            if (view.Editor.SelectedText != view.Editor.Text[..5])
                throw new InvalidOperationException("The compact notes editor did not retain text selection");
            if (view.Editor.ViewportHeight < 15 || view.PageControls.ActualWidth < 23
                || targets.Any(target => target.Width < 38 || target.Height < 41 || target.IntersectsWith(grip))
                || targets.Zip(targets.Skip(1)).Any(pair => Rect.Intersect(pair.First, pair.Second).Width > 0))
                throw new InvalidOperationException($"Compact notes: editor viewport={view.Editor.ViewportHeight}, page controls={view.PageControls.ActualWidth}, resize={grip}");
        }
        finally
        {
            window.Width = width;
            window.Height = height;
            window.Body.LayoutTransform = scale;
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static void SendHorizontalWheel(WidgetWindow window, FrameworkElement target, int delta)
    {
        var center = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
        var position = (ushort)(short)center.X | (int)(ushort)(short)center.Y << 16;
        _ = SendMessage(window.ContentHandle, 0x020E, (ushort)(short)delta << 16, position);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);

    private static void SaveWidgetImage(FrameworkElement window, string path)
    {
        var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void SaveDialogImage(Window dialog, string path)
    {
        var image = new RenderTargetBitmap((int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(dialog);
        var card = (FrameworkElement)dialog.Content;
        var bounds = card.TransformToAncestor(dialog).TransformBounds(new Rect(card.RenderSize));
        var width = Math.Min(image.PixelWidth, (int)Math.Ceiling(bounds.Right + card.Margin.Right));
        var height = Math.Min(image.PixelHeight, (int)Math.Ceiling(bounds.Bottom + card.Margin.Bottom));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new CroppedBitmap(image, new Int32Rect(0, 0, width, height))));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (Find<T>(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }

    public static async Task VerifyResetDialogAsync(Func<Task> reset, Action refreshDesktop, bool confirm, string directory)
    {
        var ticks = 0;
        Exception? failure = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            var dialog = System.Windows.Application.Current.Windows.OfType<ResetConfirmationWindow>().SingleOrDefault();
            try
            {
                if (dialog is null || !dialog.IsVisible || !dialog.IsEnabled || dialog.Owner is not null)
                    throw new InvalidOperationException("Reset dialog disappeared or inherited a desktop owner");
                refreshDesktop();
                if (++ticks < 4) return;
                timer.Stop();
                var card = (Border)dialog.Content;
                var panel = (StackPanel)card.Child;
                var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
                if (!confirm)
                {
                    VerifyDialogPalette(card, panel.Children.OfType<TextBlock>(), buttons);
                    if (!buttons.Single(b => b.IsCancel).IsKeyboardFocused)
                        throw new InvalidOperationException("The reset dialog did not focus the safe action");
                    SaveDialogImage(dialog, Path.Combine(directory, "reset-confirmation.png"));
                    dialog.Close();
                }
                else buttons.Single(b => !b.IsCancel).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch (Exception ex) { failure = ex; timer.Stop(); dialog?.Close(); }
        };
        timer.Start();
        try { await reset(); }
        finally { timer.Stop(); }
        if (failure is not null) throw failure;
        if (ticks != 4) throw new InvalidOperationException("Reset dialog closed before user action");
        Serilog.Log.Information("Reset dialog remained visible through desktop refresh; confirmed={Confirmed}", confirm);
    }

    internal static void VerifyUpdateDialog(string directory)
    {
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new UpdateConfirmationWindow(new Version(1, 0, 2), new Version(1, 1, 0),
            "Можно создавать несколько страниц заметок, переключаться между ними и проверять обновления из трея.",
            (_, _, _) => download.Task);
        Exception? failure = null;
        dialog.ContentRendered += async (_, _) =>
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try
            {
                var card = (Border)dialog.Content;
                var panel = (StackPanel)card.Child;
                var buttons = panel.Children.OfType<StackPanel>().Single().Children.OfType<Button>().ToArray();
                VerifyDialogPalette(card, panel.Children.OfType<TextBlock>().Append(
                    (TextBlock)panel.Children.OfType<ScrollViewer>().Single().Content), buttons);
                if (!buttons[0].IsKeyboardFocused) throw new InvalidOperationException("The update dialog did not focus Later");
                SaveDialogImage(dialog, Path.Combine(directory, "update-confirmation.png"));

                buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                dialog.UpdateLayout();
                var surface = (Border)buttons[1].Template.FindName("Surface", buttons[1]);
                if (buttons[1].IsEnabled || buttons[0].IsCancel) throw new InvalidOperationException("Invalid update download controls");
                RequireContrast((SolidColorBrush)buttons[1].Foreground, ((SolidColorBrush)surface.Background).Color);
                SaveDialogImage(dialog, Path.Combine(directory, "update-downloading.png"));
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                download.TrySetResult();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                dialog.Close();
            }
        };
        dialog.ShowDialog();
        if (failure is not null) throw failure;
        Serilog.Log.Information("Dialog contrast probe passed: reset, update, focus and download controls");
    }

    private static void VerifyDialogPalette(Border card, IEnumerable<TextBlock> labels, IEnumerable<Button> buttons)
    {
        foreach (var label in labels)
            foreach (var stop in ((GradientBrush)card.Background).GradientStops)
                RequireContrast((SolidColorBrush)label.Foreground, stop.Color);
        foreach (var button in buttons)
        {
            var background = ((SolidColorBrush)button.Background).Color;
            RequireContrast((SolidColorBrush)button.Foreground, background);
            foreach (var trigger in button.Template.Triggers.OfType<Trigger>().Where(t =>
                t.Property == UIElement.IsMouseOverProperty || t.Property == System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty))
            {
                var tint = ((SolidColorBrush)trigger.Setters.OfType<Setter>().Single().Value).Color;
                byte Blend(byte baseChannel, byte tintChannel) => (byte)Math.Round((baseChannel * (255 - tint.A) + tintChannel * tint.A) / 255d);
                RequireContrast((SolidColorBrush)button.Foreground,
                    Color.FromRgb(Blend(background.R, tint.R), Blend(background.G, tint.G), Blend(background.B, tint.B)));
            }
        }
    }

    private static void RequireContrast(SolidColorBrush text, Color background)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color color) => 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        var fg = Luminance(text.Color);
        var bg = Luminance(background);
        var contrast = (Math.Max(fg, bg) + 0.05) / (Math.Min(fg, bg) + 0.05);
        if (contrast < 4.5) throw new InvalidOperationException($"Dialog contrast is below 4.5:1 ({text.Color} on {background}, {contrast:F2})");
    }
    public static void CaptureDesktop(System.Drawing.Bitmap bitmap, int x, int y)
    {
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        var destination = graphics.GetHdc(); var source = GetDC(0);
        try { if (!BitBlt(destination, 0, 0, bitmap.Width, bitmap.Height, source, x, y, 0x40CC0020)) throw new System.ComponentModel.Win32Exception(); }
        finally { ReleaseDC(0, source); graphics.ReleaseHdc(destination); }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
    public static async Task VerifyAltTabAsync(DesktopPlanner.Infrastructure.WindowsOverlayService overlay, IReadOnlyList<WidgetWindow> widgets)
    {
        var foreground = GetForegroundWindow();
        try
        {
            keybd_event(0x12, 0, 0, 0); keybd_event(9, 0, 0, 0); keybd_event(9, 0, 2, 0);
            await Task.Delay(450);
            if (widgets.Any(w => w.IsVisible != w.Layout.IsVisible ||
                !overlay.IsDesktopOwned(w.Handle) ||
                !overlay.IsToolWindow(w.Handle) ||
                overlay.IsTopmost(w.Handle)))
                throw new InvalidOperationException("Alt+Tab changed desktop widget visibility or topmost state");
        }
        finally { keybd_event(9, 0, 2, 0); keybd_event(0x12, 0, 2, 0); SetForegroundWindow(foreground); }
        await Task.Delay(350);
        if (widgets.Any(w => w.IsVisible != w.Layout.IsVisible)) throw new InvalidOperationException("Alt+Tab changed desired visibility");
        Serilog.Log.Information("Real Alt+Tab probe passed: desktop widgets retained visibility");
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    public static void RunFullscreenFixture(System.Windows.Application app)
    {
        var window = new Window { Title = "DesktopPlanner fullscreen test fixture", WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, Left = 0, Top = 0, Width = SystemParameters.PrimaryScreenWidth,
            Height = SystemParameters.PrimaryScreenHeight, Background = Brushes.SlateBlue, ShowActivated = true };
        var phase = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            if (phase++ == 0) { window.WindowStyle = WindowStyle.SingleBorderWindow; window.Width = 640; window.Height = 400; window.WindowState = WindowState.Maximized; }
            else if (phase == 2) window.WindowState = WindowState.Minimized;
            else { timer.Stop(); window.Close(); app.Shutdown(); }
        };
        window.Show(); window.Hide(); window.Show(); window.Activate();
        File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("DESKTOPPLANNER_DATA_DIR")!, "fixture-state.txt"), $"visible={window.IsVisible}, active={window.IsActive}, bounds={window.Left},{window.Top},{window.ActualWidth},{window.ActualHeight}");
        timer.Start();
    }
    public static async Task RunDesktopProbeAsync(Action<int, int> verify)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!, "--fullscreen-fixture")
        { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        using var fixture = Process.Start(start) ?? throw new InvalidOperationException("Cannot start desktop fixture");
        await Task.Delay(1100); verify(fixture.Id, 0);
        await Task.Delay(2100); verify(fixture.Id, 1);
        await Task.Delay(2100); verify(fixture.Id, 2);
        await fixture.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }    public static async Task VerifySmoothScrollAsync(WidgetWindow window)
    {
        var view = Find<WeekView>(window) ?? throw new InvalidOperationException("Week view missing");
        var scroll = Find<System.Windows.Controls.ScrollViewer>(view) ?? throw new InvalidOperationException("Calendar scrolling missing");
        var start = scroll.VerticalOffset;
        scroll.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120)
            { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseWheelEvent });
        await Task.Delay(65); var middle = scroll.VerticalOffset;
        await Task.Delay(220); var finish = scroll.VerticalOffset;
        if (middle <= start || finish <= middle || finish > start + 79) throw new InvalidOperationException($"Smooth scroll failed: {start}, {middle}, {finish}");
        view.BeginAnimation(WeekView.SmoothOffsetProperty, null); scroll.ScrollToVerticalOffset(start);
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Serilog.Log.Information("Smooth scrolling probe passed: intermediate and final wheel positions verified");
        var calendar = (CalendarViewModel)view.DataContext;
        var week = calendar.WeekStart;
        var ids = calendar.Events.Select(item => item.Id).Order().ToArray();
        var next = (System.Windows.Controls.Button)view.FindName("NextButton");
        next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Task.Delay(65);
        var shift = (TranslateTransform)view.FindName("PageShift");
        if (SystemParameters.ClientAreaAnimation && shift.X >= 0) throw new InvalidOperationException("Week slide did not start to the left");
        // A repeated request during the transition must not skip a second week.
        await view.NavigateWeekAsync(1);
        await Task.Delay(600);
        if (calendar.WeekStart != week.AddDays(7)) throw new InvalidOperationException("Week navigation skipped or failed");
        await view.NavigateWeekAsync(-1);
        await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (calendar.WeekStart != week || !ids.SequenceEqual(calendar.Events.Select(item => item.Id).Order()) || Math.Abs(scroll.VerticalOffset - start) > 1 || shift.X != 0)
            throw new InvalidOperationException($"Week slide failed: week={calendar.WeekStart}, expected={week}, events={ids.SequenceEqual(calendar.Events.Select(item => item.Id).Order())}, offset={scroll.VerticalOffset}, expectedOffset={start}, shift={shift.X}");
        Serilog.Log.Information("Week slide probe passed: direction, repeated click guard, round trip and hour position");
    }
    public static void SaveLayoutPreview(IReadOnlyList<WidgetWindow> widgets, string directory)
    {
        var minX = widgets.Min(w => w.Layout.X); var minY = widgets.Min(w => w.Layout.Y);
        var dpi = VisualTreeHelper.GetDpi(widgets[0]).DpiScaleX;
        var width = (int)Math.Ceiling(widgets.Max(w => (w.Layout.X - minX) / dpi + w.ActualWidth) + 48);
        var height = (int)Math.Ceiling(widgets.Max(w => (w.Layout.Y - minY) / dpi + w.ActualHeight) + 48);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            // Neutral synthetic backdrop for comparing the actual transparent window renders.
            drawing.DrawRectangle(new LinearGradientBrush(Color.FromRgb(54, 93, 146), Color.FromRgb(120, 159, 188), 35), null, new Rect(0, 0, width, height));
            foreach (var widget in widgets)
            {
                var bitmap = new BitmapImage(new Uri(Path.Combine(directory, widget.Layout.WidgetType + ".png")));
                drawing.DrawImage(bitmap, new Rect(24 + (widget.Layout.X - minX) / dpi, 24 + (widget.Layout.Y - minY) / dpi, widget.ActualWidth, widget.ActualHeight));
            }
        }
        var render = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); render.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(render));
        using var file = File.Create(Path.Combine(directory, "DesktopLayout.png")); encoder.Save(file);
    }
}




