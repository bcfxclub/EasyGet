using System.Xml.Linq;

namespace EasyGet.Tests;

internal static class GridLayout
{
    private static readonly XNamespace Controls = "clr-namespace:EasyGet.Controls";

    public static string[] Columns(this XElement grid) => Sizes(grid, "Column", "Width");
    public static string[] Rows(this XElement grid) => Sizes(grid, "Row", "Height");

    private static string[] Sizes(XElement grid, string axis, string property)
    {
        if (grid.Attribute(Controls + $"Tracks.{axis}s") is { } tracks)
            return tracks.Value.Split(',', StringSplitOptions.TrimEntries);
        var definitions = grid.Elements().SingleOrDefault(node => node.Name.LocalName == $"Grid.{axis}Definitions");
        return definitions?.Elements().Select(node => node.Attribute(property)?.Value ?? "*").ToArray() ?? [];
    }
}
