using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CadenceStudio.App.Views;

public static class SettingsSwitchMotion
{
    private const double ThumbTravel = 24;
    private static readonly Duration TransitionDuration =
        new(TimeSpan.FromMilliseconds(160));

    public static readonly DependencyProperty IsOnProperty =
        DependencyProperty.RegisterAttached(
            "IsOn",
            typeof(bool),
            typeof(SettingsSwitchMotion),
            new PropertyMetadata(false, OnMotionChanged));

    public static readonly DependencyProperty ReduceMotionProperty =
        DependencyProperty.RegisterAttached(
            "ReduceMotion",
            typeof(bool),
            typeof(SettingsSwitchMotion),
            new PropertyMetadata(true, OnMotionChanged));

    public static bool GetIsOn(DependencyObject element) =>
        (bool)element.GetValue(IsOnProperty);

    public static void SetIsOn(
        DependencyObject element, bool value) =>
        element.SetValue(IsOnProperty, value);

    public static bool GetReduceMotion(DependencyObject element) =>
        (bool)element.GetValue(ReduceMotionProperty);

    public static void SetReduceMotion(
        DependencyObject element, bool value) =>
        element.SetValue(ReduceMotionProperty, value);

    private static void OnMotionChanged(
        DependencyObject sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement thumb)
            return;

        var target = GetIsOn(thumb) ? ThumbTravel : 0d;

        if (thumb.RenderTransform is not TranslateTransform transform ||
            transform.IsFrozen)
        {
            transform = new TranslateTransform(
                GetIsOn(thumb) && !thumb.IsLoaded ? target : 0d,
                0d);

            thumb.RenderTransform = transform;
        }

        // Read the effective animated value before removing its clock.
        // Rapid reversals begin at the current visual position.
        var current = transform.X;

        transform.BeginAnimation(
            TranslateTransform.XProperty, null);

        // The base value is always the final authoritative position.
        transform.X = target;

        if (!thumb.IsLoaded ||
            !thumb.IsVisible ||
            GetReduceMotion(thumb) ||
            !SystemParameters.ClientAreaAnimation ||
            Math.Abs(current - target) < 0.01)
        {
            return;
        }

        var animation = new DoubleAnimation
        {
            From = current,
            To = target,
            Duration = TransitionDuration,
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new QuadraticEase
            {
                EasingMode = EasingMode.EaseOut
            }
        };

        transform.BeginAnimation(
            TranslateTransform.XProperty,
            animation,
            HandoffBehavior.SnapshotAndReplace);
    }
}
