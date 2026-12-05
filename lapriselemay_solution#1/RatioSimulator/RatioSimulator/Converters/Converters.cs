using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace RatioSimulator.Converters;

public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type t, object p, CultureInfo c)
        => value is Visibility.Visible;
}

public class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is false;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => value is false;
}

public class StatusToColorConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        return value?.ToString() switch
        {
            "Seeding" => new SolidColorBrush(Color.FromRgb(76, 175, 80)),
            "Downloading" => new SolidColorBrush(Color.FromRgb(33, 150, 243)),
            "Stopped" or "Idle" => new SolidColorBrush(Color.FromRgb(158, 158, 158)),
            "Error" => new SolidColorBrush(Color.FromRgb(244, 67, 54)),
            "Starting..." or "Stopping..." => new SolidColorBrush(Color.FromRgb(255, 193, 7)),
            string status when status.StartsWith("Retrying", StringComparison.Ordinal)
                => new SolidColorBrush(Color.FromRgb(255, 193, 7)),
            _ => new SolidColorBrush(Color.FromRgb(158, 158, 158))
        };
    }

    public object ConvertBack(object value, Type t, object p, CultureInfo c)
        => throw new NotSupportedException();
}
