using System.Windows;
using System.Windows.Controls;

namespace EasyGet.Controls;

/// <summary>
/// Only instantiate the template matching the active section. Hidden sections otherwise
/// keep their bindings, images and animations live for the lifetime of the cached page.
/// </summary>
public sealed class SectionPresenter : ContentControl
{
    public static readonly DependencyProperty SectionProperty = DependencyProperty.Register(
        nameof(Section), typeof(object), typeof(SectionPresenter),
        new PropertyMetadata(null, (owner, _) => ((SectionPresenter)owner).ShowSection()));

    public object? Section
    {
        get => GetValue(SectionProperty);
        set => SetValue(SectionProperty, value);
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        ShowSection();
    }

    private void ShowSection()
    {
        if (IsInitialized)
            Content = Section is not null && Resources[Section.ToString()!] is DataTemplate template
                ? template.LoadContent()
                : null;
    }
}
