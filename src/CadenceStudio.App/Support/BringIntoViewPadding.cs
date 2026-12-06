using System.Windows;

namespace CadenceStudio.App.Support;

/// <summary>
/// Extends the area that WPF scrolls into view when an element inside a scrolled region asks to be shown,
/// for example when it receives keyboard focus.
/// By default WPF scrolls only far enough to show the element's own bounds. A focus ring drawn outside the control
/// (the Cadence action styles draw theirs 3 DIP outside) would then be clipped at the viewport edge.
/// Set on a panel inside a ScrollViewer. It affects only requests that name no explicit rectangle.
/// </summary>
public static class BringIntoViewPadding
{
    public static readonly DependencyProperty PaddingProperty = DependencyProperty.RegisterAttached(
        "Padding", typeof(double), typeof(BringIntoViewPadding), new PropertyMetadata(0d, OnPaddingChanged));

    public static double GetPadding(DependencyObject element) => (double)element.GetValue(PaddingProperty);

    public static void SetPadding(DependencyObject element, double value) => element.SetValue(PaddingProperty, value);

    private static void OnPaddingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        element.RequestBringIntoView -= OnRequestBringIntoView;
        if ((double)e.NewValue > 0d)
        {
            element.RequestBringIntoView += OnRequestBringIntoView;
        }
    }

    private static void OnRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // Only requests for a whole element (TargetRect empty) are widened; re-raised requests carry a rectangle
        // and pass through unchanged, so this never recurses.
        if (sender is not FrameworkElement host || e.TargetObject is not FrameworkElement target
            || ReferenceEquals(target, host) || !e.TargetRect.IsEmpty)
        {
            return;
        }

        var padding = GetPadding(host);
        var area = new Rect(-padding, -padding, target.ActualWidth + 2 * padding, target.ActualHeight + 2 * padding);
        e.Handled = true;
        target.BringIntoView(area);
    }
}
