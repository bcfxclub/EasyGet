using System.Globalization;
using System.Windows.Media;
using EasyGet.Converters;
using EasyGet.Models;
using Xunit;

namespace EasyGet.Tests;

public class CommonConvertersTests
{
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, "Invert", true)]
    [InlineData(true, "Invert", false)]
    public void BooleanVisibility_RoundTripsInBothDirections(bool value, string? mode, bool visible)
    {
        var converter = new BoolToVisibilityConverter();
        var result = converter.Convert(value, typeof(System.Windows.Visibility), mode!, CultureInfo.InvariantCulture);
        Assert.Equal(visible ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed, result);
        Assert.Equal(value, converter.ConvertBack(result, typeof(bool), mode!, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("https://example.test", false)]
    public void PlaceholderAndContentAreMutuallyExclusive(string? value, bool empty)
    {
        var converter = new StringToVisibilityConverter();
        var placeholder = converter.Convert(value!, typeof(System.Windows.Visibility), "Empty", CultureInfo.InvariantCulture);
        var content = converter.Convert(value!, typeof(System.Windows.Visibility), null!, CultureInfo.InvariantCulture);
        Assert.Equal(empty ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed, placeholder);
        Assert.NotEqual(placeholder, content);
    }

    [Fact]
    public void PlatformToColorConverter_ReusesFrozenBrushesCaseInsensitively()
    {
        var converter = new PlatformToColorConverter();

        var first = Assert.IsAssignableFrom<Brush>(
            converter.Convert("YouTube", typeof(Brush), null!, CultureInfo.InvariantCulture));
        var second = Assert.IsAssignableFrom<Brush>(
            converter.Convert("youtube", typeof(Brush), null!, CultureInfo.InvariantCulture));

        Assert.Same(first, second);
        Assert.True(first.IsFrozen);
    }

    [Fact]
    public void StatusToColorConverter_ReusesFrozenBrushes()
    {
        var converter = new StatusToColorConverter();

        var first = Assert.IsAssignableFrom<Brush>(
            converter.Convert(DownloadStatus.Completed, typeof(Brush), null!, CultureInfo.InvariantCulture));
        var second = Assert.IsAssignableFrom<Brush>(
            converter.Convert(DownloadStatus.Completed, typeof(Brush), null!, CultureInfo.InvariantCulture));

        Assert.Same(first, second);
        Assert.True(first.IsFrozen);
    }

    [Fact]
    public void StatusConverters_RepresentScheduledTasksExplicitly()
    {
        var textConverter = new StatusToTextConverter();
        var colorConverter = new StatusToColorConverter();

        Assert.Equal(
            "计划下载",
            textConverter.Convert(
                DownloadStatus.Scheduled,
                typeof(string),
                null!,
                CultureInfo.InvariantCulture));
        Assert.IsAssignableFrom<Brush>(
            colorConverter.Convert(
                DownloadStatus.Scheduled,
                typeof(Brush),
                null!,
                CultureInfo.InvariantCulture));
    }
}
