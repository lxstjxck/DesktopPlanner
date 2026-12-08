using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.ComponentModel;
using Serilog;
using Forms = System.Windows.Forms;
using DesktopPlanner.Application;
using DesktopPlanner.Domain;
using DesktopPlanner.Infrastructure;
namespace DesktopPlanner.App;

public partial class WidgetWindow : UserControl
{
    public WidgetLayout Layout { get; }
    internal WidgetBounds LegacyBounds { get; }
    private readonly IPlannerStore store;
    private readonly WindowsOverlayService overlay;
    private readonly MonthTrackerViewModel? monthTracker;
    private readonly Func<bool> canEditGeometry;
    private readonly Func<WidgetWindow, WidgetBounds, bool> commitGeometry;
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool initialized, closing, refreshingDesktop, interactionLocked;
    private bool applyingBounds;
    private double monitorDpi = 1;
    private int boundsRevision, resizeRevision;
    internal bool IsMoving { get; private set; }
    private HwndSource? contentSource;
    private nint hostWindow;
    private bool desktopVisible, desktopPositionPending, desktopPositionWarningLogged;
    public nint Handle => hostWindow;
    public new bool IsVisible => desktopVisible;
    public string Title { get; private set; } = "";
    public event Action<Exception>? SaveFailed;
    public event Action? AddTrackerRequested;
    internal WidgetWindow(WidgetLayout layout, PlannerViewModel vm, IPlannerStore store, WindowsOverlayService overlay,
        MonthTrackerViewModel? monthTracker, Func<bool> canEditGeometry, Func<WidgetWindow, WidgetBounds, bool> commitGeometry)
    {
        InitializeComponent();
        Layout = layout; this.store = store; this.overlay = overlay; this.monthTracker = monthTracker; DataContext = vm;
        LegacyBounds = WidgetBounds.From(layout);
        this.canEditGeometry = canEditGeometry;
        this.commitGeometry = commitGeometry;
        var title = layout.WidgetType switch { WidgetType.Todo => "Задачи", WidgetType.Notes => "Заметки", WidgetType.Completed => "Готово", WidgetType.Week => "Неделя", WidgetType.MonthTracker => string.IsNullOrWhiteSpace(layout.TrackerTitle) ? "Трекер" : layout.TrackerTitle, _ => "События" };
        Title = Heading.Text = title;
        if (layout.WidgetType == WidgetType.MonthTracker)
        {
            Layout.TrackerId = string.IsNullOrWhiteSpace(Layout.TrackerId) ? WidgetLayout.DefaultTrackerId : Layout.TrackerId;
            Layout.TrackerTitle = title;
            Layout.TrackerColorHex = string.IsNullOrWhiteSpace(Layout.TrackerColorHex) ? "#5CC8FF" : Layout.TrackerColorHex;
            monthTracker?.SetColor(Layout.TrackerColorHex);
            TrackerHeading.Text = title; TrackerHeading.Visibility = Visibility.Visible; Heading.Visibility = Visibility.Collapsed;
        }
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("WidgetContent.xaml", UriKind.Relative) });
        if (layout.WidgetType == WidgetType.MonthTracker && monthTracker is not null)
            Body.Content = new MonthTrackerView { DataContext = monthTracker };
        else { Body.Content = vm; Body.ContentTemplate = (DataTemplate)FindResource(layout.WidgetType.ToString()); }
        if (layout.WidgetType is WidgetType.Todo or WidgetType.Completed)
        {
            var isTodo = layout.WidgetType == WidgetType.Todo;
            SaveError.SetBinding(TextBlock.TextProperty, isTodo
                ? nameof(PlannerViewModel.TodoSaveError) : nameof(PlannerViewModel.CompletedSaveError));
            var hasError = isTodo ? nameof(PlannerViewModel.HasTodoSaveError) : nameof(PlannerViewModel.HasCompletedSaveError);
            SaveErrorCard.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(hasError)
            {
                Converter = (BooleanToVisibilityConverter)FindResource("ShowSaveError")
            });
        }
        if (layout.WidgetType is WidgetType.Notes or WidgetType.Week)
        {
            WidgetPanel.Margin = new Thickness(14, 12, 14, 10);
            ResizeThumb.Margin = new Thickness(0, 0, 3, 3);
        }
        if (layout.WidgetType == WidgetType.Week) Body.Margin = new Thickness(0, 7, 0, 2);
        Width = layout.Width; Height = layout.Height; ApplyBackgroundOpacity();
        ApplyScale();
        SizeChanged += (_, _) =>
        {
            if (!applyingBounds && Handle != 0 && overlay.IsNativeWindowAlive(Handle))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var width = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
                var height = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
                overlay.ResizeDesktopWidget(Handle, width, height);
            }
            RefreshGlass();
        };
        ResizeThumb.DragStarted += (_, _) => resizeRevision = canEditGeometry() ? boundsRevision : -1;
        ResizeThumb.DragCompleted += FinishResize;
        saveTimer.Tick += async (_, _) => { saveTimer.Stop(); try { await FlushAsync(); } catch (Exception ex) { SaveFailed?.Invoke(ex); } };
        PreviewKeyDown += async (_, e) =>
        {
            if (!IsEnabled || e.Key != Key.Z || Keyboard.Modifiers != ModifierKeys.Control || Keyboard.FocusedElement is TextBoxBase) return;
            for (var current = Keyboard.FocusedElement as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
                if (current is EventEditor) return;
            e.Handled = true; await vm.Calendar.UndoCommand.ExecuteAsync(null);
        };
        initialized = true;
    }
    public void SetVisible(bool visible)
    {
        Layout.IsVisible = visible;
        RefreshDesktopVisibility();
        ScheduleSave();
    }
    public void RefreshDesktopVisibility() => RefreshDesktopVisibility(null);

    internal void RefreshDesktopVisibility(nint? desktopParent)
    {
        if (refreshingDesktop || closing) return;
        refreshingDesktop = true;
        try
        {
            var parent = desktopParent ?? (Layout.IsVisible ? overlay.GetDesktopParent() : 0);
            if (contentSource is not null && (!overlay.IsNativeWindowAlive(Handle) || !overlay.IsDesktopOwned(Handle)))
                ReleaseHost();
            if (!Layout.IsVisible || parent == 0)
            {
                Hide();
                return;
            }
            if (contentSource is null) CreateHost(parent);
            else if (desktopPositionPending) PositionDesktopHost();
            Show();
        }
        finally { refreshingDesktop = false; }
    }
    private void CreateHost(nint parent)
    {
        var bounds = WidgetBounds.From(Layout);
        var physicalWidth = bounds.PixelWidth(monitorDpi);
        var physicalHeight = bounds.PixelHeight(monitorDpi);
        var parameters = new HwndSourceParameters("DesktopPlannerWidget", physicalWidth, physicalHeight)
        {
            ParentWindow = parent,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP; Explorer owns its Z-order group.
            ExtendedWindowStyle = 0x00000080, // WS_EX_TOOLWINDOW.
            UsesPerPixelOpacity = true
        };
        parameters.SetPosition((int)Math.Round(Layout.X), (int)Math.Round(Layout.Y));
        contentSource = new HwndSource(parameters);
        contentSource.CompositionTarget.BackgroundColor = Colors.Transparent;
        contentSource.RootVisual = this;
        hostWindow = contentSource.Handle;
        overlay.PlaceDesktopOwned(Handle, Layout.X, Layout.Y);
        desktopPositionPending = true;
        PositionDesktopHost();
        if (interactionLocked) SetInteractionLock(true);
        RefreshGlass();
    }
    private void PositionDesktopHost()
    {
        try
        {
            overlay.PositionDesktopOwned(Handle);
            desktopPositionPending = false;
            if (desktopPositionWarningLogged) Log.Information("Desktop widget position recovered for {Widget}", Layout.WidgetType);
            desktopPositionWarningLogged = false;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            // Explorer can reject z-order changes while its desktop is starting or restarting.
            if (!desktopPositionWarningLogged) Log.Warning(ex, "Desktop widget position will retry for {Widget}", Layout.WidgetType);
            desktopPositionWarningLogged = true;
        }
    }
    private void ReleaseHost()
    {
        desktopVisible = false;
        desktopPositionPending = false;
        desktopPositionWarningLogged = false;
        var source = contentSource;
        contentSource = null;
        hostWindow = 0;
        if (source is { IsDisposed: false })
        {
            source.RootVisual = null;
            source.Dispose();
        }
    }
    public void Show()
    {
        if (Handle == 0 || !overlay.IsDesktopOwned(Handle)) return;
        overlay.SetDesktopWidgetVisible(Handle, true);
        desktopVisible = true;
    }
    public void Hide()
    {
        overlay.SetDesktopWidgetVisible(Handle, false);
        desktopVisible = false;
    }
    public string RenderDiagnostic() => $"nativeHost={Handle}, content={contentSource?.Handle}, rootVisible={base.IsVisible}, " +
        $"contentVisible={contentSource?.RootVisual is UIElement element && element.IsVisible}, size={ActualWidth}x{ActualHeight}, source={PresentationSource.FromVisual(this) is not null}";
    public nint ContentHandle => contentSource?.Handle ?? 0;
    public void RefreshGlass()
    {
        if (GlassRoot is null) return;
        GlassRoot.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, GlassRoot.ActualWidth), Math.Max(0, GlassRoot.ActualHeight)), 28, 28);
    }
    private void ApplyBackgroundOpacity()
    {
        BackgroundMaterial.Opacity = Layout.Opacity;
        BackgroundShadow.Opacity = Layout.Opacity;
    }
    private void GlassPointerMove(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(GlassRoot);
        Specular.Center = Specular.GradientOrigin = new Point(point.X / Math.Max(1, GlassRoot.ActualWidth), point.Y / Math.Max(1, GlassRoot.ActualHeight));
    }
    internal void ApplyPreset(WidgetLayout preset, double dpi)
    {
        if (Layout.IsPositionLocked) return;
        ApplyDisplayBounds(WidgetBounds.From(preset), dpi);
        Layout.Scale = preset.Scale; Layout.Opacity = preset.Opacity;
        ApplyBackgroundOpacity(); ApplyScale();
        ScheduleSave();
    }
    public void SetInteractionLock(bool locked)
    {
        interactionLocked = locked;
        var handle = Handle;
        if (handle == 0 || !overlay.IsNativeWindowAlive(handle)) return;
        if (locked) Keyboard.ClearFocus();
        overlay.SetInteractionLock(handle, locked);
    }
    public void SetPositionLocked(bool locked)
    {
        Layout.IsPositionLocked = locked;
        ApplyScale(); ScheduleSave();
    }
    internal void ApplyDisplayBounds(WidgetBounds bounds, double dpi)
    {
        boundsRevision++;
        monitorDpi = dpi;
        bounds.ApplyTo(Layout);
        applyingBounds = true;
        try
        {
            Width = bounds.Width; Height = bounds.Height;
            if (Handle != 0 && overlay.IsDesktopOwned(Handle))
            {
                overlay.Place(Handle, bounds.X, bounds.Y);
                overlay.ResizeDesktopWidget(Handle, bounds.PixelWidth(dpi), bounds.PixelHeight(dpi));
            }
        }
        finally { applyingBounds = false; }
    }
    private void ScheduleSave() { if (!initialized || closing) return; saveTimer.Stop(); saveTimer.Start(); }
    public Task FlushAsync()
    {
        saveTimer.Stop();
        // Keep legacy coordinates available even if a screen is missing during the first upgrade.
        // Geometry edits are written separately, using the settled display profile.
        return store.SaveLayoutAsync(Layout.WithBounds(LegacyBounds));
    }
    public void CloseForExit() { saveTimer.Stop(); closing = true; ReleaseHost(); }
    public void PrepareForRemoval() { saveTimer.Stop(); closing = true; IsEnabled = false; }
    public void CancelRemoval() { closing = false; IsEnabled = true; ScheduleSave(); }
    private void MoveWindow(object sender, MouseButtonEventArgs e)
    {
        if (Layout.IsPositionLocked || !canEditGeometry() || e.ChangedButton != MouseButton.Left) return;
        if (e.OriginalSource is DependencyObject source)
        {
            for (var current = source; current is not null && current != Header; current = VisualTreeHelper.GetParent(current))
                if (current is Button or TextBoxBase) return;
        }
        if (Handle == 0) return;
        e.Handled = true;
        var handle = Handle;
        IsMoving = true;
        try
        {
            var before = overlay.GetPosition(handle);
            var pointer = Forms.Cursor.Position;
            overlay.DragDesktopOwned(handle, pointer.X, pointer.Y);
            if (handle != Handle || !overlay.IsNativeWindowAlive(handle)) return;
            var after = overlay.GetPosition(handle);
            if (before != after)
                commitGeometry(this, WidgetBounds.From(Layout) with { X = after.X, Y = after.Y, MonitorId = after.MonitorId });
        }
        catch (Exception ex) { SaveFailed?.Invoke(ex); }
        finally { IsMoving = false; }
    }
    private void ResizeWidget(object sender, DragDeltaEventArgs e)
    {
        if (Layout.IsPositionLocked || resizeRevision != boundsRevision || !canEditGeometry()) return;
        Width = Math.Max(MinWidth, ActualWidth + e.HorizontalChange);
        Height = Math.Max(MinHeight, ActualHeight + e.VerticalChange);
    }
    private void FinishResize(object sender, DragCompletedEventArgs e)
    {
        if (resizeRevision != boundsRevision || (Width == Layout.Width && Height == Layout.Height)) return;
        try
        {
            if (!e.Canceled && !Layout.IsPositionLocked
                && commitGeometry(this, WidgetBounds.From(Layout) with { Width = Width, Height = Height })) return;
            Width = Layout.Width; Height = Layout.Height;
        }
        catch (Exception ex) { SaveFailed?.Invoke(ex); }
    }
    private void ApplyScale()
    {
        Body.LayoutTransform = new ScaleTransform(Layout.Scale, Layout.Scale);
        ResizeThumb.IsEnabled = !Layout.IsPositionLocked;
    }
    private void HideWidget(object sender, RoutedEventArgs e) => SetVisible(false);
    private void TrackerNameChanged(object sender, TextChangedEventArgs e)
    {
        if (Layout.WidgetType != WidgetType.MonthTracker) return;
        var title = TrackerHeading.Text.Trim();
        if (string.IsNullOrWhiteSpace(title)) return;
        Layout.TrackerTitle = title; Title = title; ScheduleSave();
    }
    private void TrackerNameLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (Layout.WidgetType != WidgetType.MonthTracker || !string.IsNullOrWhiteSpace(TrackerHeading.Text)) return;
        TrackerHeading.Text = Layout.TrackerTitle;
    }
    private void OpenSettings(object sender, RoutedEventArgs e) => CreateSettingsMenu((Button)sender).IsOpen = true;

    internal ContextMenu CreateSettingsMenu(Button anchor)
    {
        var menu = new ContextMenu();
        var locked = new MenuItem { Header = "Закрепить положение", IsCheckable = true, IsChecked = Layout.IsPositionLocked };
        locked.Click += (_, _) => SetPositionLocked(locked.IsChecked);
        menu.Items.Add(locked);
        var scale = new MenuItem { Header = "Масштаб", IsEnabled = !Layout.IsPositionLocked };
        foreach (var value in new[] { .75, 1, 1.25, 1.5, 1.75 })
        {
            var item = new MenuItem { Header = $"{value:P0}", IsCheckable = true, IsChecked = Layout.Scale == value };
            item.Click += (_, _) => { Layout.Scale = value; ApplyScale(); ScheduleSave(); }; scale.Items.Add(item);
        }
        menu.Items.Add(scale);
        var opacity = new MenuItem { Header = "Непрозрачность фона" };
        foreach (var value in new[] { .4, .6, .8, .94, 1 })
        {
            var item = new MenuItem { Header = $"{value:P0}" };
            item.Click += (_, _) => { Layout.Opacity = value; ApplyBackgroundOpacity(); ScheduleSave(); }; opacity.Items.Add(item);
        }
        menu.Items.Add(opacity);
        if (Layout.WidgetType == WidgetType.MonthTracker)
        {
            var color = new MenuItem { Header = "Цвет трекера…" };
            color.Click += (_, _) => ChooseTrackerColor();
            menu.Items.Add(color);
            var addTracker = new MenuItem { Header = "Добавить трекер" };
            addTracker.Click += (_, _) => AddTrackerRequested?.Invoke();
            menu.Items.Add(addTracker);
        }
        menu.PlacementTarget = anchor;
        menu.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(IsEnabled)) { Source = this });
        return menu;
    }
    private void ChooseTrackerColor()
    {
        if (monthTracker is null) return;
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(Layout.TrackerColorHex);
            using var picker = new Forms.ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb(color.R, color.G, color.B) };
            if (picker.ShowDialog(new ColorPickerOwner(Handle)) != Forms.DialogResult.OK || !IsEnabled) return;
            Layout.TrackerColorHex = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
            monthTracker.SetColor(Layout.TrackerColorHex); ScheduleSave();
        }
        catch (Exception ex) { SaveFailed?.Invoke(ex); }
    }
    private sealed record ColorPickerOwner(nint Handle) : Forms.IWin32Window;
}








