using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

namespace CadenceStudio.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        // Appearance is selected by default (XAML). The selected subpage is then
        // kept for the running session, including tray hide/restore and
        // navigating away from Settings and back; it is not persisted.
        InitializeComponent();
        ApplyThemePreview(AppTheme.DarkMonochrome, DarkMonochromePreview, DarkMonochromePreviewSurface, DarkMonochromePreviewAccent, DarkMonochromePreviewContent);
        ApplyThemePreview(AppTheme.OledBlack, OledBlackPreview, OledBlackPreviewSurface, OledBlackPreviewAccent, OledBlackPreviewContent);
        ApplyThemePreview(AppTheme.Graphite, GraphitePreview, GraphitePreviewSurface, GraphitePreviewAccent, GraphitePreviewContent);
        ApplyThemePreview(AppTheme.MidnightIndigo, MidnightIndigoPreview, MidnightIndigoPreviewSurface, MidnightIndigoPreviewAccent, MidnightIndigoPreviewContent);
        ApplyThemePreview(AppTheme.ObsidianGold, ObsidianGoldPreview, ObsidianGoldPreviewSurface, ObsidianGoldPreviewAccent, ObsidianGoldPreviewContent);
        ApplyThemePreview(AppTheme.AuroraPulse, AuroraPulsePreview, AuroraPulsePreviewSurface, AuroraPulsePreviewAccent, AuroraPulsePreviewContent);
    }

    private static void ApplyThemePreview(
        AppTheme theme,
        Border background,
        Border surface,
        Border accent,
        Border content)
    {
        var colors = ThemeManager.GetPreviewColors(theme);

        background.Background = new SolidColorBrush(colors[0]);
        surface.Background = new SolidColorBrush(colors[1]);
        accent.Background = new SolidColorBrush(colors[2]);
        content.Background = new SolidColorBrush(colors[1]);
    }

    public static readonly RoutedEvent MetadataWorkshopRequestedEvent =
        EventManager.RegisterRoutedEvent(
            nameof(MetadataWorkshopRequested),
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(SettingsView));

    public event RoutedEventHandler MetadataWorkshopRequested
    {
        add => AddHandler(MetadataWorkshopRequestedEvent, value);
        remove => RemoveHandler(MetadataWorkshopRequestedEvent, value);
    }

    private void MetadataWorkshop_Click(
        object sender,
        RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(
            MetadataWorkshopRequestedEvent, this));

        e.Handled = true;
    }

    public static readonly RoutedEvent ShortcutsRequestedEvent =
        EventManager.RegisterRoutedEvent(
            nameof(ShortcutsRequested),
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(SettingsView));

    public event RoutedEventHandler ShortcutsRequested
    {
        add => AddHandler(ShortcutsRequestedEvent, value);
        remove => RemoveHandler(ShortcutsRequestedEvent, value);
    }

    private void Shortcuts_Click(
        object sender,
        RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(
            ShortcutsRequestedEvent, this));

        e.Handled = true;
    }

    public static readonly RoutedEvent AboutRequestedEvent =
        EventManager.RegisterRoutedEvent(
            nameof(AboutRequested),
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(SettingsView));

    public event RoutedEventHandler AboutRequested
    {
        add => AddHandler(AboutRequestedEvent, value);
        remove => RemoveHandler(AboutRequestedEvent, value);
    }

    private void About_Click(
        object sender,
        RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(
            AboutRequestedEvent, this));

        e.Handled = true;
    }

    public static readonly RoutedEvent WindowVisualizerRequestedEvent =
        EventManager.RegisterRoutedEvent(
            nameof(WindowVisualizerRequested),
            RoutingStrategy.Bubble,
            typeof(RoutedEventHandler),
            typeof(SettingsView));

    public event RoutedEventHandler WindowVisualizerRequested
    {
        add => AddHandler(WindowVisualizerRequestedEvent, value);
        remove => RemoveHandler(WindowVisualizerRequestedEvent, value);
    }

    private void OpenWindowVisualizer_Click(
        object sender,
        RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(
            WindowVisualizerRequestedEvent, this));

        e.Handled = true;
    }

    public void ShowAbout()
    {
        AboutNavigation.IsChecked = true;
        ResetPageScroll(AboutPage);
    }

    private void ResetPageScroll(
        System.Windows.Controls.ScrollViewer page)
    {
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() =>
            {
                if (page.IsVisible)
                    page.ScrollToTop();
            }));
    }
}
