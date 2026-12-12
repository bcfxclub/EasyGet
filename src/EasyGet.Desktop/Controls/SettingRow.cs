using System.Windows;
using System.Windows.Controls;

namespace EasyGet.Controls;

/// <summary>Caption and explanatory text next to a switch, selector, or action.</summary>
public sealed class SettingRow : HeaderedContentControl
{
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingRow));

    public string? Description
    {
        get => (string?)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }
}
