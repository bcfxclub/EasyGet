using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;

namespace EasyGet.Controls;

/// <summary>
/// Shared static Grid layouts. Each comma-separated size is a standard WPF GridLength.
/// Keep regular definitions when a row or column needs a binding or min/max limits.
/// </summary>
public static class Tracks
{
    // Cache only immutable lengths. Each Grid needs independent row/column objects.
    private static readonly ConcurrentDictionary<string, GridLength[]> Sizes = new();

    public static readonly DependencyProperty RowsProperty = DependencyProperty.RegisterAttached(
        "Rows", typeof(string), typeof(Tracks), new PropertyMetadata(null, Apply));
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.RegisterAttached(
        "Columns", typeof(string), typeof(Tracks), new PropertyMetadata(null, Apply));

    public static string? GetRows(Grid grid) => (string?)grid.GetValue(RowsProperty);
    public static void SetRows(Grid grid, string? value) => grid.SetValue(RowsProperty, value);
    public static string? GetColumns(Grid grid) => (string?)grid.GetValue(ColumnsProperty);
    public static void SetColumns(Grid grid, string? value) => grid.SetValue(ColumnsProperty, value);

    private static void Apply(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var grid = (Grid)owner;
        var lengths = args.NewValue is string text ? Sizes.GetOrAdd(text, Parse) : [];
        if (args.Property == ColumnsProperty)
        {
            grid.ColumnDefinitions.Clear();
            foreach (var length in lengths)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = length });
        }
        else
        {
            grid.RowDefinitions.Clear();
            foreach (var length in lengths)
                grid.RowDefinitions.Add(new RowDefinition { Height = length });
        }
    }

    private static GridLength[] Parse(string sizes)
    {
        var converter = new GridLengthConverter();
        return [.. sizes.Split(',', StringSplitOptions.TrimEntries).Select(size => (GridLength)converter.ConvertFromInvariantString(size)!)];
    }
}
