using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using EasyGet.Controls;

namespace EasyGet.Behaviors;

public static class Motion
{
    public static readonly DependencyProperty PageEnterProperty = DependencyProperty.RegisterAttached(
        "PageEnter", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnPageEnterChanged));

    public static void SetPageEnter(DependencyObject element, bool value)
        => element.SetValue(PageEnterProperty, value);

    public static bool GetPageEnter(DependencyObject element) => (bool)element.GetValue(PageEnterProperty);

    private static void OnPageEnterChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;
        element.Loaded -= OnPageEnterLoaded;
        if (e.NewValue is true)
            element.Loaded += OnPageEnterLoaded;
    }

    private static void OnPageEnterLoaded(object sender, RoutedEventArgs e)
        => Enter((FrameworkElement)sender, 0, 10, 160);

    internal static void Enter(FrameworkElement element, double opacity, double offset, int milliseconds)
    {
        element.BeginAnimation(UIElement.OpacityProperty, Transition(opacity, 1, milliseconds));
        Translation(element).BeginAnimation(TranslateTransform.YProperty, Transition(offset, 0, milliseconds));
    }

    // ========== AnimateRemove 附加属性 ==========

    public static readonly DependencyProperty AnimateRemoveProperty = DependencyProperty.RegisterAttached(
        "AnimateRemove", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnAnimateRemoveChanged));

    public static readonly DependencyProperty RemoveCommandProperty = DependencyProperty.RegisterAttached(
        "RemoveCommand", typeof(ICommand), typeof(Motion));

    public static readonly DependencyProperty RemoveParameterProperty = DependencyProperty.RegisterAttached(
        "RemoveParameter", typeof(object), typeof(Motion));

    public static void SetAnimateRemove(DependencyObject element, bool value)
        => element.SetValue(AnimateRemoveProperty, value);

    public static bool GetAnimateRemove(DependencyObject element) => (bool)element.GetValue(AnimateRemoveProperty);

    public static void SetRemoveCommand(DependencyObject element, ICommand value)
        => element.SetValue(RemoveCommandProperty, value);

    public static ICommand? GetRemoveCommand(DependencyObject element)
        => (ICommand?)element.GetValue(RemoveCommandProperty);

    public static void SetRemoveParameter(DependencyObject element, object value)
        => element.SetValue(RemoveParameterProperty, value);

    public static object? GetRemoveParameter(DependencyObject element)
        => element.GetValue(RemoveParameterProperty);

    private static void OnAnimateRemoveChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Button button)
            return;
        button.Click -= OnRemoveButtonClick;
        if (e.NewValue is true)
            button.Click += OnRemoveButtonClick;
    }

    private static void OnRemoveButtonClick(object sender, RoutedEventArgs e)
    {
        // Container recycling may change the button's command parameter during the animation.
        var button = (Button)sender;
        var command = GetRemoveCommand(button);
        var parameter = GetRemoveParameter(button);
        if (ItemsControl.ContainerFromElement(null, button) is not ListBoxItem row)
        {
            UiCommands.TryExecute(command, parameter);
            return;
        }

        var item = row.DataContext;
        var translate = Translation(row);
        var fade = Transition(1, 0, 180);
        fade.Completed += (_, _) =>
        {
            UiCommands.TryExecute(command, parameter);
            if (!ReferenceEquals(row.DataContext, item) ||
                ItemsControl.ItemsControlFromItemContainer(row) is not ListBox list || !list.Items.Contains(item))
                return;

            row.BeginAnimation(UIElement.OpacityProperty, Transition(0, 1, 150));
            translate.BeginAnimation(TranslateTransform.XProperty, Transition(-50, 0, 150));
        };
        row.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.XProperty, Transition(0, -50, 180));
    }

    private static DoubleAnimation Transition(double from, double to, int milliseconds)
        => new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

    private static TranslateTransform Translation(UIElement element)
    {
        var transform = element.RenderTransform;
        if (transform is TranslateTransform { IsFrozen: false } single)
            return single;
        if (transform is TransformGroup { IsFrozen: false } group)
        {
            var existing = group.Children.OfType<TranslateTransform>().FirstOrDefault(t => !t.IsFrozen);
            if (existing is not null)
                return existing;
        }

        var translation = new TranslateTransform();
        element.RenderTransform = transform is null || transform == Transform.Identity
            ? translation
            : new TransformGroup { Children = { transform, translation } };
        return translation;
    }
}
