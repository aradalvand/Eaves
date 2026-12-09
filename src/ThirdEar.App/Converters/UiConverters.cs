using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace ThirdEar.App.Converters;

public sealed partial class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool flag = value is bool b && b;
        if (parameter is string s && s.Equals("Invert", StringComparison.OrdinalIgnoreCase))
            flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is Visibility.Visible;
}

public sealed partial class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        DependencyProperty.UnsetValue;
}

public sealed partial class AudioLevelToWidthConverter : IValueConverter
{
    public double MaxWidth { get; set; } = 22.0;

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        double max = MaxWidth;
        if (parameter is string s && double.TryParse(s, CultureInfo.InvariantCulture, out double parsed))
            max = parsed;

        double level = value switch
        {
            float f => f,
            double d => d,
            _ => 0
        };

        double normalized = Math.Clamp(Math.Sqrt(Math.Max(0, level) * 4.5), 0, 1);
        return normalized * max;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        DependencyProperty.UnsetValue;
}

/// <summary>
/// Converts non-nullable <see cref="bool"/> ViewModel properties to/from WinUI 3's
/// nullable <c>bool?</c> <c>CheckBox.IsChecked</c> and <c>ToggleButton.IsChecked</c> for TwoWay <c>{x:Bind}</c>.
/// </summary>
public sealed partial class NullableBoolToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is bool b ? (bool?)b : false;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        value is bool b && b;
}
