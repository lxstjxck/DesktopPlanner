using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Forms = System.Windows.Forms;

namespace DesktopPlanner.App;

internal class GlassDialogWindow : Window
{
    private Forms.Screen? screen;
    private bool dismissing;
    private readonly WindowChrome chrome = new()
    {
        CaptionHeight = 48, CornerRadius = new CornerRadius(0), GlassFrameThickness = new Thickness(0),
        ResizeBorderThickness = new Thickness(0), UseAeroCaptionButtons = false
    };
    protected virtual bool AnimateCaptionClose => true;
    internal static readonly DependencyProperty TitleIconProperty = DependencyProperty.Register(
        nameof(TitleIcon), typeof(FrameworkElement), typeof(GlassDialogWindow));

    public FrameworkElement? TitleIcon
    {
        get => (FrameworkElement?)GetValue(TitleIconProperty);
        protected set => SetValue(TitleIconProperty, value);
    }

    protected GlassDialogWindow()
    {
        SetResourceReference(StyleProperty, "GlassDialogWindow");
        // The WPF frame supplies the HWND's per-pixel outline, including during scale and fade.
        // WindowChrome still provides caption hit testing without a DWM frame.
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        WindowChrome.SetWindowChrome(this, chrome);
        SourceInitialized += PositionOnActiveScreen;
        ContentRendered += (_, _) =>
        {
            if (screen is not null) PositionWindow(center: true);
            if (Template.FindName("DialogFrame", this) is FrameworkElement frame)
                GlassMotion.Enter(frame, GlassMotion.Open, scale: true);
        };
        CommandBindings.Add(new System.Windows.Input.CommandBinding(SystemCommands.CloseWindowCommand, (_, _) =>
        {
            if (!AnimateCaptionClose || Template.FindName("DialogFrame", this) is not FrameworkElement frame)
            {
                Close();
                return;
            }
            if (dismissing) return;
            dismissing = true;
            GlassMotion.Exit(frame, () =>
            {
                dismissing = false;
                if (IsVisible) Close();
            });
        }));
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("DialogHeadingRegion") is FrameworkElement header)
            BindingOperations.SetBinding(chrome, WindowChrome.CaptionHeightProperty,
                new Binding(nameof(ActualHeight)) { Source = header });
    }

    private void PositionOnActiveScreen(object? sender, EventArgs e)
    {
        if (Owner is not null || new WindowInteropHelper(this).Owner != 0) return;
        screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        PositionWindow(center: false);
        var dpi = VisualTreeHelper.GetDpi(this);
        MaxWidth = screen.WorkingArea.Width / dpi.DpiScaleX;
        MaxHeight = screen.WorkingArea.Height / dpi.DpiScaleY;
    }

    private void PositionWindow(bool center)
    {
        var area = screen!.WorkingArea;
        var handle = new WindowInteropHelper(this).Handle;
        var x = area.Left + area.Width / 2;
        var y = area.Top + area.Height / 2;
        if (center && GetWindowRect(handle, out var rect))
        {
            x = Math.Max(area.Left, x - (rect.Right - rect.Left) / 2);
            y = Math.Max(area.Top, y - (rect.Bottom - rect.Top) / 2);
        }
        SetWindowPos(handle, 0, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after,
        int x, int y, int width, int height, uint flags);
}
