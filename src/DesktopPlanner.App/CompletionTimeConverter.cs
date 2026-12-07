using System.Globalization;
using System.Windows.Data;

namespace DesktopPlanner.App;

internal sealed class CompletionTimeConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is DateTime time
            ? DateTime.SpecifyKind(time, DateTimeKind.Utc).ToLocalTime()
            : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
