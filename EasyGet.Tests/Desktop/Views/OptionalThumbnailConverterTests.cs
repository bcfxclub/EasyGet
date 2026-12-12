using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using EasyGet.Converters;
using EasyGet.Models;
using Xunit;

namespace EasyGet.Tests;

public class OptionalThumbnailConverterTests
{
    [Fact]
    public void ImageBinding_MissingCoverRemainsValidAndRecycledRowsClearPreviousImage()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var task = new DownloadTask();
                var image = new Image();
                var binding = image.SetBinding(Image.SourceProperty, new Binding(nameof(task.ThumbnailUrl))
                {
                    Source = task,
                    Converter = new OptionalThumbnailConverter()
                });
                Assert.Null(image.Source);
                Assert.Equal(BindingStatus.Active, binding.Status);

                task.ThumbnailUrl = "pack://application:,,,/EasyGet;component/Assets/app.png";
                Assert.True(Assert.IsAssignableFrom<BitmapSource>(image.Source).PixelWidth > 0);

                task.ThumbnailUrl = "  ";
                Assert.Null(image.Source);
                Assert.Equal(BindingStatus.Active, binding.Status);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
