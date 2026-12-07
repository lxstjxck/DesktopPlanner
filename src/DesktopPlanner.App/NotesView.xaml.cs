using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopPlanner.App;

public partial class NotesView : UserControl
{
    private const int HorizontalWheelMessage = 0x020E;
    private const int CancelModeMessage = 0x001F;
    private const int WheelThreshold = 120;
    private const int WheelPauseMs = 180;
    private static readonly Brush OverflowAccent = new SolidColorBrush(Color.FromArgb(0x50, 0x75, 0xAC, 0xED));
    private NotePagesViewModel? model;
    private HwndSource? host;
    private bool mouseDragging, touchDragging;
    private Point gestureStart;
    private TouchDevice? touch;
    private int transition, wheelDelta, wheelDirection;
    private long wheelTime;
    private bool wheelTurned, textOverflows;

    public NotesView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Editor.ApplyTemplate();
            if (Editor.Template.FindName("PART_ContentHost", Editor) is ScrollViewer scroll)
                scroll.PanningMode = PanningMode.VerticalFirst;
            host = PresentationSource.FromVisual(this) as HwndSource;
            host?.AddHook(HostMessage);
            ConnectModel(DataContext as NotePagesViewModel);
        };
        Unloaded += (_, _) =>
        {
            if (host is { IsDisposed: false }) host.RemoveHook(HostMessage);
            host = null;
            ConnectModel(null);
            ResetGesture();
            StopTransition();
        };
        DataContextChanged += (_, e) => { if (IsLoaded) ConnectModel(e.NewValue as NotePagesViewModel); };
        IsEnabledChanged += (_, _) => { if (!IsEnabled) CancelGesture(); };
    }

    private void ConnectModel(NotePagesViewModel? next)
    {
        if (model == next) return;
        if (model is not null) model.PageChanged -= ChangePage;
        model = next;
        if (model is not null) model.PageChanged += ChangePage;
    }

    private void ChangePage(int direction)
    {
        var dragOffset = mouseDragging || touchDragging ? EditorShift.X : 0;
        ResetGesture();
        StopTransition();
        var width = Viewport.ActualWidth;
        if (direction != 0 && width > 0 && SystemParameters.ClientAreaAnimation)
        {
            Outgoing.Text = Editor.Text;
            Outgoing.Visibility = Visibility.Visible;
            Outgoing.ScrollToVerticalOffset(Editor.VerticalOffset);
            Animate(OutgoingShift, dragOffset, -direction * width, 230);
            Animate(EditorShift, dragOffset + direction * width, 0, 230, StopTransition);
        }

        // TextBox undo is local to the currently displayed page.
        Editor.IsUndoEnabled = false;
        Editor.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        Editor.CaretIndex = 0;
        Editor.ScrollToHome();
        Editor.IsUndoEnabled = true;
    }

    private void Animate(TranslateTransform transform, double start, double end, int milliseconds, Action? complete = null)
    {
        var animation = new DoubleAnimation(start, end, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        var current = transition;
        if (complete is not null)
            animation.Completed += (_, _) => { if (transition == current) complete(); };
        transform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void StopTransition()
    {
        transition++;
        EditorShift.BeginAnimation(TranslateTransform.XProperty, null);
        OutgoingShift.BeginAnimation(TranslateTransform.XProperty, null);
        EditorShift.X = 0;
        Outgoing.Visibility = Visibility.Hidden;
        Outgoing.ClearValue(TextBox.TextProperty);
    }

    private void MouseDragStarted(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice is not null || touch is not null || !DragHandle.CaptureMouse()) return;
        StopTransition();
        gestureStart = e.GetPosition(this);
        mouseDragging = true;
        e.Handled = true;
    }

    private void MouseDragMoved(object sender, MouseEventArgs e)
    {
        if (!mouseDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed) CancelGesture();
        else PreviewDrag(e.GetPosition(this));
        e.Handled = true;
    }

    private void MouseDragEnded(object sender, MouseButtonEventArgs e)
    {
        if (!mouseDragging) return;
        FinishDrag(e.GetPosition(this));
        e.Handled = true;
    }

    private void MouseDragLost(object sender, MouseEventArgs e)
    {
        if (mouseDragging) CancelGesture();
    }

    private void TouchStarted(object sender, TouchEventArgs e)
    {
        if (touch is not null || mouseDragging) return;
        if (!new Rect(Viewport.RenderSize).Contains(e.GetTouchPoint(Viewport).Position) &&
            !new Rect(DragHandle.RenderSize).Contains(e.GetTouchPoint(DragHandle).Position)) return;
        touch = e.TouchDevice;
        gestureStart = e.GetTouchPoint(this).Position;
    }

    private void TouchMoved(object sender, TouchEventArgs e)
    {
        if (e.TouchDevice != touch) return;
        var point = e.GetTouchPoint(this).Position;
        if (!touchDragging)
        {
            var delta = point - gestureStart;
            if (Math.Abs(delta.Y) >= 10 && Math.Abs(delta.Y) >= Math.Abs(delta.X)) { touch = null; return; }
            if (Math.Abs(delta.X) < 10 || Math.Abs(delta.X) < Math.Abs(delta.Y) * 1.25 || !e.TouchDevice.Capture(this)) return;
            StopTransition();
            touchDragging = true;
        }
        PreviewDrag(point);
        e.Handled = true;
    }

    private void TouchEnded(object sender, TouchEventArgs e)
    {
        if (e.TouchDevice != touch) return;
        if (!touchDragging) { touch = null; return; }
        FinishDrag(e.GetTouchPoint(this).Position);
        e.Handled = true;
    }

    private void TouchCaptureLost(object sender, TouchEventArgs e)
    {
        if (touchDragging && e.TouchDevice == touch && e.OriginalSource == this) CancelGesture();
    }

    private void TouchLeft(object sender, TouchEventArgs e)
    {
        if (!touchDragging && e.TouchDevice == touch && e.OriginalSource == this) touch = null;
    }

    private void PreviewDrag(Point point)
    {
        if (model is null || !SystemParameters.ClientAreaAnimation) return;
        var delta = point.X - gestureStart.X;
        var command = delta < 0 ? model.NextCommand : model.PreviousCommand;
        var limit = Viewport.ActualWidth * (command.CanExecute(null) ? .36 : .12);
        EditorShift.X = Math.Clamp(delta, -limit, limit);
    }

    private void FinishDrag(Point point)
    {
        var delta = point - gestureStart;
        var threshold = Math.Clamp(Viewport.ActualWidth * .18, 30, 72);
        if (Math.Abs(delta.X) >= threshold && Math.Abs(delta.X) >= Math.Abs(delta.Y) * 1.25
            && model?.Move(delta.X < 0 ? 1 : -1) == true) return;
        CancelGesture();
    }

    private void ResetGesture()
    {
        var device = touch;
        mouseDragging = false;
        touchDragging = false;
        touch = null;
        if (DragHandle.IsMouseCaptured) DragHandle.ReleaseMouseCapture();
        if (device?.Captured == this) device.Capture(null);
    }

    private void CancelGesture()
    {
        if (!mouseDragging && !touchDragging) { touch = null; return; }
        var offset = EditorShift.X;
        ResetGesture();
        StopTransition();
        if (offset != 0 && SystemParameters.ClientAreaAnimation) Animate(EditorShift, offset, 0, 140);
    }

    private void ViewportResized(object sender, SizeChangedEventArgs e)
    {
        ResetGesture();
        StopTransition();
        var compact = e.NewSize.Height < 45;
        Editor.Padding = Outgoing.Padding = compact ? new Thickness(8, 1, 8, 1) : new Thickness(8, 6, 8, 6);
        Editor.Margin = Outgoing.Margin = compact ? new Thickness(0) : new Thickness(0, 3, 0, 3);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (mouseDragging || touchDragging))
        {
            CancelGesture();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey is Key.Left or Key.Right)
        {
            model?.Move(e.SystemKey == Key.Left ? -1 : 1);
            e.Handled = true;
        }
    }

    private nint HostMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == CancelModeMessage) CancelGesture();
        if (message != HorizontalWheelMessage || !IsEnabled || !IsVisible || !IsWindowEnabled(hwnd)) return 0;
        var screen = new Point(unchecked((short)lParam.ToInt64()), unchecked((short)(lParam.ToInt64() >> 16)));
        if (!new Rect(RenderSize).Contains(PointFromScreen(screen))) return 0;
        var delta = unchecked((short)(wParam.ToInt64() >> 16));
        var direction = Math.Sign(delta);
        var now = Environment.TickCount64;
        if (now - wheelTime > WheelPauseMs || direction != wheelDirection)
        {
            wheelDelta = 0;
            wheelTurned = false;
        }
        wheelTime = now;
        wheelDirection = direction;
        if (!wheelTurned && Math.Abs(wheelDelta += delta) >= WheelThreshold)
        {
            model?.Move(direction);
            wheelTurned = true;
        }
        handled = true;
        return 0;
    }

    private void EditorScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scroll) return;
        textOverflows = scroll.ScrollableHeight > 1 && Editor.Text.Length > 0;
        UpdateOverflowHint();
    }

    private void PageControlsResized(object sender, SizeChangedEventArgs e) => UpdateOverflowHint();

    private void UpdateOverflowHint()
    {
        var showHint = textOverflows && PageControls.ActualWidth >= 132;
        OverflowHint.Visibility = showHint ? Visibility.Visible : Visibility.Collapsed;
        Indicators.HorizontalAlignment = showHint ? HorizontalAlignment.Right : HorizontalAlignment.Center;
        AddPageButton.Background = textOverflows ? OverflowAccent : Brushes.Transparent;
        AddPageButton.ToolTip = textOverflows ? "Текст выходит за видимую область. Создать страницу" : "Создать страницу";
    }

    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (model is not { CanDelete: true } notes) return;
        var id = notes.ActivePageId;
        // A regular WPF dialog stays independent of the desktop-hosted widget.
        var confirmed = notes.Text.Length == 0 || new NotePageDeletionWindow().ShowDialog() == true;
        if (confirmed && IsLoaded && IsEnabled)
            notes.DeletePage(id);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint hwnd);
}
