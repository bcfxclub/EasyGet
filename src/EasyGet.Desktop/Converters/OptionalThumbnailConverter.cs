using System.Globalization;
using System.Windows.Data;

namespace EasyGet.Converters;

/// <summary>Leave the placeholder visible when a source has no artwork. WPF handles nonempty URIs.</summary>
public sealed class OptionalThumbnailConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object parameter, CultureInfo culture)
        => value is string text && string.IsNullOrWhiteSpace(text) ? null : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
