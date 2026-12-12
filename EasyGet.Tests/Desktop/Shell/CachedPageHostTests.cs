using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using EasyGet.Controls;
using Xunit;

namespace EasyGet.Tests;

public class CachedPageHostTests
{
    [Fact]
    public void TracksBuildIndependentWpfDefinitionsWithAllThreeUnits()
    {
        RunInSta(() =>
        {
            var first = new Grid();
            var second = new Grid();
            Tracks.SetRows(first, "Auto, 18, *");
            Tracks.SetRows(second, "Auto, 18, *");
            Tracks.SetColumns(first, "*, 2*, 44");
            Assert.Equal(GridLength.Auto, first.RowDefinitions[0].Height);
            Assert.Equal(new GridLength(18), first.RowDefinitions[1].Height);
            Assert.Equal(new GridLength(1, GridUnitType.Star), first.RowDefinitions[2].Height);
            Assert.Equal(new GridLength(2, GridUnitType.Star), first.ColumnDefinitions[1].Width);
            Assert.Equal(new GridLength(44), first.ColumnDefinitions[2].Width);
            first.RowDefinitions[1].Height = new GridLength(35);
            Assert.Equal(new GridLength(18), second.RowDefinitions[1].Height);
            Tracks.SetColumns(first, null);
            Assert.Empty(first.ColumnDefinitions);
        });
    }

    [Fact]
    public void SectionPresenterInstantiatesOnlyTheActiveTemplateAndDropsPreviousBindings()
    {
        RunInSta(() =>
        {
            var presenter = new SectionPresenter();
            presenter.BeginInit();
            presenter.Section = "Idle";
            foreach (var key in new[] { "Idle", "Ready" })
                presenter.Resources.Add(key, (DataTemplate)XamlReader.Parse($"""
                    <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                        <TextBlock Text="{key}"/>
                    </DataTemplate>
                    """));
            presenter.EndInit();
            var idle = Assert.IsType<TextBlock>(presenter.Content);
            Assert.Equal("Idle", idle.Text);
            presenter.Section = "Ready";
            Assert.Null(idle.Parent);
            Assert.Equal("Ready", Assert.IsType<TextBlock>(presenter.Content).Text);
            presenter.Section = null;
            Assert.Null(presenter.Content);
        });
    }

    [Fact]
    public void PageViewsAreCreatedOncePerViewModelReference()
    {
        RunInSta(() =>
        {
            var host = new CachedPageHost();
            var template = (DataTemplate)XamlReader.Parse("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                    <Border />
                </DataTemplate>
                """);
            host.Resources.Add(new DataTemplateKey(typeof(EquivalentPage)), template);

            var firstPage = new EquivalentPage("first");
            var equivalentPage = new EquivalentPage("second");

            host.Page = firstPage;
            var firstView = Assert.IsType<Border>(host.Content);
            Assert.Same(firstPage, firstView.DataContext);

            host.Page = equivalentPage;
            var secondView = Assert.IsType<Border>(host.Content);
            Assert.NotSame(firstView, secondView);
            Assert.Same(equivalentPage, secondView.DataContext);

            host.Page = firstPage;
            Assert.Same(firstView, host.Content);
        });
    }

    private static void RunInSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class EquivalentPage(string name)
    {
        public string Name { get; } = name;

        public override bool Equals(object? obj) => obj is EquivalentPage;

        public override int GetHashCode() => 0;
    }
}
