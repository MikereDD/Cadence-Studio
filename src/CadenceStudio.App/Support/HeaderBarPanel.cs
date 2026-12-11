using System.Windows;
using System.Windows.Controls;

namespace CadenceStudio.App.Support;

/// <summary>Where a child of <see cref="HeaderBarPanel"/> is placed.</summary>
public enum HeaderBarSlot
{
    /// <summary>Takes no space (for example a <see cref="System.Windows.Controls.Primitives.Popup"/>).</summary>
    None,
    Leading,
    Center,
    Trailing,
}

/// <summary>
/// Lays out a single header row: a leading title block, a centre field and trailing actions.
/// A Grid cannot do this: it always grants an Auto column its full desired width, so a long title pushes a fixed-width
/// centre field into its neighbours (TD-05).
/// <para>Allocation, in priority order:</para>
/// <list type="number">
/// <item>The trailing child keeps its desired width at the far edge.</item>
/// <item>The centre child receives the column left after the leading child's natural width and the two gaps, limited to
/// its own <see cref="FrameworkElement.MaxWidth"/>. A capped centre is centred in that column; otherwise it fills it.</item>
/// <item>The leading child is narrowed (its text trims) before the centre drops below <see cref="CenterMinWidth"/>.</item>
/// <item>Only when no leading width remains does the centre contract below <see cref="CenterMinWidth"/>.</item>
/// </list>
/// A collapsed centre releases its column to the leading child. Each slot holds at most one child.
/// </summary>
public sealed class HeaderBarPanel : Panel
{
    public static readonly DependencyProperty SlotProperty = DependencyProperty.RegisterAttached(
        "Slot", typeof(HeaderBarSlot), typeof(HeaderBarPanel),
        new FrameworkPropertyMetadata(HeaderBarSlot.None, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static readonly DependencyProperty CenterMinWidthProperty = RegisterLength(nameof(CenterMinWidth));
    public static readonly DependencyProperty LeadingGapProperty = RegisterLength(nameof(LeadingGap));
    public static readonly DependencyProperty TrailingGapProperty = RegisterLength(nameof(TrailingGap));

    // Widths the leading and centre children were last measured at, and whether ArrangeOverride is re-measuring them.
    private double _leadingMeasureWidth = double.NaN;
    private double _centerMeasureWidth = double.NaN;
    private bool _remeasuringForArrange;

    // Natural widths from the last measure. Arrange must not re-read DesiredSize: after the constrained measure a trimmed
    // TextBlock reports its trimmed text width, which is narrower than its slot.
    private double _leadingNatural;
    private double _trailingNatural;

    public static HeaderBarSlot GetSlot(UIElement element) => (HeaderBarSlot)element.GetValue(SlotProperty);

    public static void SetSlot(UIElement element, HeaderBarSlot value) => element.SetValue(SlotProperty, value);

    /// <summary>Width the centre keeps while the leading child can still be narrowed.</summary>
    public double CenterMinWidth
    {
        get => (double)GetValue(CenterMinWidthProperty);
        set => SetValue(CenterMinWidthProperty, value);
    }

    /// <summary>Space between the leading child and the centre column.</summary>
    public double LeadingGap
    {
        get => (double)GetValue(LeadingGapProperty);
        set => SetValue(LeadingGapProperty, value);
    }

    /// <summary>Space between the centre column (or the leading child when the centre is collapsed) and the trailing child.</summary>
    public double TrailingGap
    {
        get => (double)GetValue(TrailingGapProperty);
        set => SetValue(TrailingGapProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (leading, center, trailing) = Slots();
        var unconstrained = new Size(double.PositiveInfinity, availableSize.Height);
        trailing?.Measure(unconstrained);
        leading?.Measure(unconstrained);
        if (double.IsPositiveInfinity(availableSize.Width))
        {
            center?.Measure(unconstrained);
        }

        _leadingNatural = DesiredWidth(leading);
        _trailingNatural = DesiredWidth(trailing);
        var layout = Allocate(availableSize.Width, center);

        // Re-measure at the allotted width so trimming text reports its trimmed size.
        _leadingMeasureWidth = layout.Leading;
        _centerMeasureWidth = layout.Center;
        leading?.Measure(new Size(layout.Leading, availableSize.Height));
        center?.Measure(new Size(layout.Center, availableSize.Height));
        foreach (UIElement child in InternalChildren)
        {
            if (GetSlot(child) == HeaderBarSlot.None)
            {
                child.Measure(new Size(0, 0));
            }
        }

        var height = Math.Max(DesiredHeight(leading), Math.Max(DesiredHeight(center), DesiredHeight(trailing)));
        return new Size(layout.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (leading, center, trailing) = Slots();
        var layout = Allocate(finalSize.Width, center);
        if (!layout.Leading.Equals(_leadingMeasureWidth) || !layout.Center.Equals(_centerMeasureWidth))
        {
            // Arranged at a different width than measured: re-measure so trimming matches the arranged width.
            _remeasuringForArrange = true;
            try
            {
                _leadingMeasureWidth = layout.Leading;
                _centerMeasureWidth = layout.Center;
                leading?.Measure(new Size(layout.Leading, finalSize.Height));
                center?.Measure(new Size(layout.Center, finalSize.Height));
            }
            finally
            {
                _remeasuringForArrange = false;
            }
        }

        leading?.Arrange(new Rect(0, 0, layout.Leading, finalSize.Height));
        center?.Arrange(new Rect(layout.CenterX, 0, layout.Center, finalSize.Height));
        trailing?.Arrange(new Rect(layout.TrailingX, 0, layout.Trailing, finalSize.Height));
        foreach (UIElement child in InternalChildren)
        {
            if (GetSlot(child) == HeaderBarSlot.None)
            {
                child.Arrange(new Rect(0, 0, 0, 0));
            }
        }

        return finalSize;
    }

    /// <summary>
    /// A child's new desired size normally invalidates this panel's measure. Not while arrange re-measures a child for its
    /// arranged width: the allocation depends only on natural widths recorded in measure, so nothing upstream changes,
    /// and invalidating would make a parent that measures and arranges at different widths loop forever.
    /// </summary>
    protected override void OnChildDesiredSizeChanged(UIElement child)
    {
        if (!_remeasuringForArrange)
        {
            base.OnChildDesiredSizeChanged(child);
        }
    }

    private readonly record struct Layout(double Width, double Leading, double CenterX, double Center, double TrailingX, double Trailing);

    // Uses the natural widths recorded by MeasureOverride; with unconstrained width the centre must be measured too.
    private Layout Allocate(double width, UIElement? center)
    {
        var natural = _leadingNatural;
        var trailingWidth = _trailingNatural;
        var centerShown = center is not null && center.Visibility != Visibility.Collapsed;

        if (!centerShown)
        {
            if (double.IsPositiveInfinity(width))
            {
                return new Layout(natural + TrailingGap + trailingWidth, natural, 0, 0, natural + TrailingGap, trailingWidth);
            }

            var leadingOnly = Math.Min(natural, Math.Max(0, width - trailingWidth - TrailingGap));
            return new Layout(width, leadingOnly, 0, 0, Math.Max(0, width - trailingWidth), trailingWidth);
        }

        var maximum = center is FrameworkElement element ? element.MaxWidth : double.PositiveInfinity;
        if (double.IsPositiveInfinity(width))
        {
            // Unconstrained parent: report the uncompressed layout.
            var wide = double.IsPositiveInfinity(maximum) ? Math.Max(CenterMinWidth, center!.DesiredSize.Width) : maximum;
            var x = natural + LeadingGap;
            return new Layout(x + wide + TrailingGap + trailingWidth, natural, x, wide, x + wide + TrailingGap, trailingWidth);
        }

        var space = Math.Max(0, width - trailingWidth - LeadingGap - TrailingGap);
        var centerWidth = Math.Min(Math.Max(space - natural, Math.Min(CenterMinWidth, space)), Math.Min(maximum, space));
        var leadingWidth = Math.Min(natural, space - centerWidth);
        var column = space - leadingWidth;
        var centerX = leadingWidth + LeadingGap + ((column - centerWidth) / 2);
        return new Layout(width, leadingWidth, centerX, centerWidth, Math.Max(0, width - trailingWidth), trailingWidth);
    }

    private (UIElement? Leading, UIElement? Center, UIElement? Trailing) Slots()
    {
        UIElement? leading = null, center = null, trailing = null;
        foreach (UIElement child in InternalChildren)
        {
            switch (GetSlot(child))
            {
                case HeaderBarSlot.Leading: leading = Single(leading, child, HeaderBarSlot.Leading); break;
                case HeaderBarSlot.Center: center = Single(center, child, HeaderBarSlot.Center); break;
                case HeaderBarSlot.Trailing: trailing = Single(trailing, child, HeaderBarSlot.Trailing); break;
            }
        }

        return (leading, center, trailing);
    }

    private static UIElement Single(UIElement? existing, UIElement child, HeaderBarSlot slot) =>
        existing is null ? child : throw new InvalidOperationException($"HeaderBarPanel allows one {slot} child.");

    private static double DesiredWidth(UIElement? element) =>
        element is null || element.Visibility == Visibility.Collapsed ? 0 : element.DesiredSize.Width;

    private static double DesiredHeight(UIElement? element) =>
        element is null || element.Visibility == Visibility.Collapsed ? 0 : element.DesiredSize.Height;

    private static DependencyProperty RegisterLength(string name) => DependencyProperty.Register(
        name, typeof(double), typeof(HeaderBarPanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure),
        value => value is double length && length >= 0 && !double.IsInfinity(length));
}
