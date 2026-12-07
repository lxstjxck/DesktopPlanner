namespace DesktopPlanner.Domain;

public enum WidgetType { Todo, Week, Completed, Inbox, Notes, MonthTracker }
// X/Y are physical virtual-desktop pixels; Width/Height are WPF device-independent units.
public sealed class WidgetLayout
{
    public const string DefaultTrackerId = "00000000000000000000000000000000";
    public const double MinWidth = 260;
    public const double MinHeight = 180;
    public int Id { get; set; }
    public WidgetType WidgetType { get; set; }
    // These fields are used only by month-tracker widgets. Keeping them with the
    // widget layout makes a tracker and its independent desktop window one unit.
    public string TrackerId { get; set; } = "";
    public string TrackerTitle { get; set; } = "";
    public string TrackerColorHex { get; set; } = "";
    public double X { get; set; } = 60;
    public double Y { get; set; } = 60;
    public double Width { get; set; } = 340;
    public double Height { get; set; } = 360;
    public double Scale { get; set; } = 1;
    public double Opacity { get; set; } = .94;
    public string MonitorId { get; set; } = "";
    public bool IsVisible { get; set; } = true;
    public bool IsPositionLocked { get; set; }
    public void Validate()
    {
        if (!double.IsFinite(X) || !double.IsFinite(Y) || !double.IsFinite(Width) || !double.IsFinite(Height)
            || Width < MinWidth || Height < MinHeight || !double.IsFinite(Scale) || Scale < .75 || Scale > 1.75
            || !double.IsFinite(Opacity) || Opacity < .3 || Opacity > 1)
            throw new ArgumentOutOfRangeException(nameof(WidgetLayout), "Invalid widget geometry or appearance.");
    }

    public WidgetLayout WithBounds(WidgetBounds bounds)
    {
        var copy = (WidgetLayout)MemberwiseClone();
        bounds.ApplyTo(copy);
        return copy;
    }
}
public sealed record MonitorArea(string Id, double X, double Y, double Width, double Height, double DpiScale,
    bool IsPrimary, string? DeviceIdentity = null)
{
    public string Identity => DeviceIdentity ?? "gdi:" + Id.ToUpperInvariant();
    public ScreenRectangle WorkArea => new(X, Y, X + Width, Y + Height);
}

public readonly record struct WidgetBounds(double X, double Y, double Width, double Height, string MonitorId)
{
    public static WidgetBounds From(WidgetLayout layout) =>
        new(layout.X, layout.Y, layout.Width, layout.Height, layout.MonitorId);

    public void ApplyTo(WidgetLayout layout)
    {
        (layout.X, layout.Y, layout.Width, layout.Height, layout.MonitorId) = (X, Y, Width, Height, MonitorId);
    }

    public int PixelWidth(double dpi) => Pixels(Width, dpi);
    public int PixelHeight(double dpi) => Pixels(Height, dpi);
    private static int Pixels(double size, double dpi) => (int)Math.Min(int.MaxValue, Math.Ceiling(size * dpi - 1e-8));
    public ScreenRectangle On(MonitorArea monitor) => new(Math.Round(X), Math.Round(Y),
        Math.Round(X) + PixelWidth(monitor.DpiScale), Math.Round(Y) + PixelHeight(monitor.DpiScale));
}
