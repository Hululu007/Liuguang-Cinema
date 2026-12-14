using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TV.Views;

namespace TV.Controls;

public static class ControlMotion
{
    public static readonly DependencyProperty RespondProperty = DependencyProperty.RegisterAttached(
        "Respond", typeof(bool), typeof(ControlMotion), new PropertyMetadata(false, OnRespondChanged));

    public static bool GetRespond(DependencyObject target) => (bool)target.GetValue(RespondProperty);
    public static void SetRespond(DependencyObject target, bool value) => target.SetValue(RespondProperty, value);

    private static void OnRespondChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Control button) return;
        button.Loaded -= OnReady;
        if (args.NewValue is not true) return;
        if (button.IsLoaded) Attach(button);
        else button.Loaded += OnReady;
    }

    private static void OnReady(object sender, RoutedEventArgs e)
    {
        if (sender is not Control button) return;
        button.Loaded -= OnReady;
        Attach(button);
    }

    // Keep text at its native scale. Dedicated transport and media tile animations take precedence.
    private static void Attach(Control button) => MotionService.AttachTactile(button, 1f, .975f, 0f);
}
