using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Track = CadenceStudio.Core.Models.Track;
using CadenceStudio.App.Support;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Enums;

namespace CadenceStudio.App;

public partial class MainWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmWindowPosChanging = 0x0046;
    private const int WmHotKey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkMediaNextTrack = 0xB0;
    private const uint VkMediaPreviousTrack = 0xB1;
    private const uint VkMediaStop = 0xB2;
    private const uint VkMediaPlayPause = 0xB3;
    private const int MediaHotKeyPrevious = 0xCA01;
    private const int MediaHotKeyPlayPause = 0xCA02;
    private const int MediaHotKeyStop = 0xCA03;
    private const int MediaHotKeyNext = 0xCA04;
    private const double RestoredLibraryPanelWidth = 350;
    private const double MaximizedLibraryPanelWidth = 480;
    private const double RestoredEnrichmentPanelWidth = 232;
    private const double MaximizedEnrichmentPanelWidth = 340;
    private const double RestoredArtworkSize = 196;
    private const double MaximizedArtworkSize = 244;
    private const double RestoredExpandedArtworkSize = 260;
    private const double MaximizedExpandedArtworkSize = 300;
    private const double RestoredExpandedEnrichmentWidth = 340;
    private const double MaximizedExpandedEnrichmentWidth = 430;

    private readonly MainWindowViewModel _viewModel;
    private readonly HashSet<int> _registeredMediaHotKeyIds = [];
    private HwndSource? _windowSource;
    private IntPtr _windowHandle;
    private System.Windows.Point _queueDragStart;
    private Track? _queueDragTrack;
    private bool _queueDragBlocked;
    private bool _lastNativePlaying;
    private WindowState _lastNonMinimizedWindowState = WindowState.Normal;
    private byte[]? _lastArtworkBytes;
    private string _lastArtworkFingerprint = "fallback";
    private WindowVisualizerWindow? _windowVisualizer;
    private bool _replacingWindowVisualizer;
    private NowPlayingPopupWindow? _nowPlayingPopup;
    private string _lastPopupTrackTitle = string.Empty;
    private readonly ObservableCollection<GlobalSearchResult> _globalSearchResults = [];
    private readonly GlobalSearchKeyboard _globalSearchKeyboard;
    private bool _keyboardFocusNavigationActive;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        Title = CadenceStudio.App.Services.TestProfileMarker.Decorate(Title);
        ProductStatusLabel.Text = CadenceStudio.App.Services.TestProfileMarker.Decorate(ProductStatusLabel.Text);
        DataContext = viewModel;
        GlobalSearchResultsList.ItemsSource = _globalSearchResults;
        _globalSearchKeyboard = new GlobalSearchKeyboard(
            GlobalSearchTextBox,
            GlobalSearchResultsList,
            () => GlobalSearchPopup.IsOpen,
            () => GlobalSearchPopup.IsOpen = false,
            ActivateGlobalSearchResult);
        _lastArtworkBytes = _viewModel.NowPlayingArtwork;
        _lastArtworkFingerprint = CreateArtworkFingerprint(_lastArtworkBytes);
        _lastPopupTrackTitle = _viewModel.NowPlayingTitle;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _lastNativePlaying = _viewModel.IsPlaybackPlaying;
        _viewModel.PropertyChanged += OnNativePlaybackStateChanged;

        AmazonMusicWorkspace.AudioBecameAudible += OnAmazonAudioBecameAudible;
        AmazonMusicWorkspace.AudibleStateChanged += OnAmazonAudibleStateChanged;
        AmazonMusicWorkspace.ExplicitPauseRequested += OnAmazonExplicitPauseRequested;
        AmazonMusicWorkspace.NowPlayingObserved += OnAmazonNowPlayingObserved;
        AmazonMusicWorkspace.BrowserUnavailable += OnAmazonBrowserUnavailable;
        AmazonMusicWorkspace.ListenInNativeViewRequested += OnAmazonListenInNativeViewRequested;
        AmazonMusicWorkspace.TransportDiagnostic += _viewModel.LogAmazonTransportDiagnostic;
        _viewModel.PlaylistDestinationRequested += ViewModel_PlaylistDestinationRequested;
        _viewModel.WindowVisualizerAutoOpenRequested += OnWindowVisualizerAutoOpenRequested;
        PreviewMouseDown += MainWindow_PreviewMouseDown;
        RestoreWindowPlacement();

        Loaded += (_, _) =>
        {
            if (_viewModel.SavedWindowMaximized)
            {
                WindowState = WindowState.Maximized;
                _lastNonMinimizedWindowState = WindowState.Maximized;
            }

            UpdateResponsivePanelWidths();
        };
        StateChanged += MainWindow_StateChanged;
        SizeChanged += MainWindow_SizeChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _windowHandle = new WindowInteropHelper(this).Handle;
        _windowSource = HwndSource.FromHwnd(_windowHandle);
        _windowSource?.AddHook(WindowProcedure);
        RegisterMediaHotKeys();
        if (_viewModel.AmazonOwnsMediaKeys)
            UnregisterMediaHotKeys();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        CaptureWindowPlacement();

        if (Application.Current is App app && !app.IsExiting)
        {
            if (_viewModel.CloseToTray)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            // Explicit-shutdown mode keeps Cadence alive after its main window closes,
            // so route a real close through the application shutdown path.
            e.Cancel = true;
            app.RequestExit(CadenceStudio.App.Services.ShutdownTrigger.MainWindowClose);
            return;
        }

        base.OnClosing(e);
    }

    private void CaptureWindowPlacement()
    {
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;

        _viewModel.CaptureWindowPlacement(
            bounds.Left,
            bounds.Top,
            bounds.Width,
            bounds.Height,
            _lastNonMinimizedWindowState == WindowState.Maximized);
    }

    public void HideToTray()
    {
        if (WindowState != WindowState.Minimized)
        {
            _lastNonMinimizedWindowState = WindowState;
        }

        Hide();
    }

    public void RestoreFromTray()
    {
        Show();
        WindowState = _lastNonMinimizedWindowState == WindowState.Maximized
            ? WindowState.Maximized
            : WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.PropertyChanged -= OnNativePlaybackStateChanged;

        _amazonPauseCoordinationClosed = true;
        ++_amazonPauseEpoch;
        _viewModel.PlaylistDestinationRequested -= ViewModel_PlaylistDestinationRequested;
        _viewModel.WindowVisualizerAutoOpenRequested -= OnWindowVisualizerAutoOpenRequested;
        UnregisterMediaHotKeys();
        _windowSource?.RemoveHook(WindowProcedure);
        _windowSource = null;
        _windowHandle = IntPtr.Zero;
        AmazonMusicWorkspace.AudioBecameAudible -= OnAmazonAudioBecameAudible;
        AmazonMusicWorkspace.AudibleStateChanged -= OnAmazonAudibleStateChanged;
        AmazonMusicWorkspace.ExplicitPauseRequested -= OnAmazonExplicitPauseRequested;
        AmazonMusicWorkspace.NowPlayingObserved -= OnAmazonNowPlayingObserved;
        AmazonMusicWorkspace.ListenInNativeViewRequested -= OnAmazonListenInNativeViewRequested;
        AmazonMusicWorkspace.TransportDiagnostic -= _viewModel.LogAmazonTransportDiagnostic;
        PreviewMouseDown -= MainWindow_PreviewMouseDown;
        _viewModel.ResetImmersiveSource();
        CloseAmazonNotification();

        var remainingPopup = _nowPlayingPopup;
        _nowPlayingPopup = null;
        remainingPopup?.Close();

        AmazonMusicWorkspace.BrowserUnavailable -= OnAmazonBrowserUnavailable;
        AmazonMusicWorkspace.DisposeBrowser();
        base.OnClosed(e);
    }


    private void OpenWindowVisualizer_Click(object sender, RoutedEventArgs e) => OpenOrActivateWindowVisualizer();

    private void OpenOrActivateWindowVisualizer(VisualizerWindowMode? requestedMode = null)
    {
        if (requestedMode is { } mode)
        {
            _viewModel.SetWindowVisualizerModeCommand.Execute(mode.ToString());
            if (_windowVisualizer is { IsLoaded: true })
            {
                // Re-presenting in another mode is not a dismissal of the visualizer.
                _replacingWindowVisualizer = true;
                try
                {
                    _windowVisualizer.Close();
                }
                finally
                {
                    _replacingWindowVisualizer = false;
                }
            }
        }

        if (_windowVisualizer is { IsLoaded: true })
        {
            if (_windowVisualizer.WindowState == WindowState.Minimized)
                _windowVisualizer.WindowState = WindowState.Normal;
            _windowVisualizer.Show();
            _windowVisualizer.Activate();
            _windowVisualizer.Focus();
            UpdateWindowVisualizerLaunchState(true);
            return;
        }

        ShowWindowVisualizer(activate: true);
    }

    private void ShowWindowVisualizer(bool activate)
    {
        var window = new WindowVisualizerWindow(_viewModel) { ShowActivated = activate };
        var closedWhileActive = false;
        window.Closing += (_, _) => closedWhileActive = window.IsActive;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_windowVisualizer, window))
            {
                _windowVisualizer = null;
            }
            UpdateWindowVisualizerLaunchState(false);
            _viewModel.NotifyWindowVisualizerClosed(closedByUser: !_replacingWindowVisualizer);
            // V1.6: the visualizer is an unowned window, so Windows otherwise activates whatever window is next in z-order
            // (often another application), and Ctrl+Shift+V / Space then go there instead of Cadence. Leaving immersive
            // listening returns keyboard ownership to the main window; WPF restores its previously focused element.
            // Playback is untouched. Not when replacing modes, minimized, hidden to tray or shutting down.
            if (closedWhileActive && !_replacingWindowVisualizer && IsVisible && WindowState != WindowState.Minimized &&
                !Dispatcher.HasShutdownStarted)
                Activate();
        };
        _windowVisualizer = window;
        window.Show();
        UpdateWindowVisualizerLaunchState(true);
        _viewModel.NotifyWindowVisualizerOpened();
    }

    /// <summary>Auto-open on playback: never duplicates an open window and never takes focus.</summary>
    private void OnWindowVisualizerAutoOpenRequested(object? sender, EventArgs e)
    {
        if (_windowVisualizer is { IsLoaded: true })
            return;
        ShowWindowVisualizer(activate: false);
    }

    private void WindowVisualizerMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is { } menu)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private void OpenWindowVisualizerPopOut_Click(object sender, RoutedEventArgs e) => OpenOrActivateWindowVisualizer(VisualizerWindowMode.PopOut);
    private void OpenWindowVisualizerFloating_Click(object sender, RoutedEventArgs e) => OpenOrActivateWindowVisualizer(VisualizerWindowMode.Floating);
    private void OpenWindowVisualizerFullscreen_Click(object sender, RoutedEventArgs e) => OpenOrActivateWindowVisualizer(VisualizerWindowMode.Fullscreen);
    private void BringWindowVisualizerToFront_Click(object sender, RoutedEventArgs e) => OpenOrActivateWindowVisualizer();

    private void CloseWindowVisualizer_Click(object sender, RoutedEventArgs e)
    {
        _windowVisualizer?.Close();
        _windowVisualizer = null;
        UpdateWindowVisualizerLaunchState(false);
    }

    private void UpdateWindowVisualizerLaunchState(bool isOpen)
    {
        if (WindowVisualizerMenuButton is null)
            return;
        // v1.6: keep the audio-bars icon intact, updating only its tooltip.
        WindowVisualizerMenuButton.ToolTip = isOpen
            ? "Window Visualizer (open) - choose a mode or bring to front"
            : "Window Visualizer — immersive listening (Ctrl+Shift+V)";
    }


    private void ShowNowPlayingPopup()
    {
        if (_amazonPauseCoordinationClosed ||
            _viewModel.AmazonOwnsMediaKeys ||
            !_viewModel.LocalSongChangePopupEnabled) return;
        if (_viewModel.SuppressPopupWhileCadenceFocused && IsActive) return;
        _nowPlayingPopup?.Close();
        _amazonPopupModel = null;
        CancelAmazonPopupArtwork();
        var window = new NowPlayingPopupWindow(_viewModel, this);
        _nowPlayingPopup = window;

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_nowPlayingPopup, window))
                _nowPlayingPopup = null;
        };

        window.Show();
    }

    private void RestoreWindowPlacement()
    {
        Width = Math.Clamp(_viewModel.SavedWindowWidth, MinWidth, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth));
        Height = Math.Clamp(_viewModel.SavedWindowHeight, MinHeight, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight));

        if (!_viewModel.HasSavedWindowPlacement ||
            _viewModel.SavedWindowLeft is not { } savedLeft ||
            _viewModel.SavedWindowTop is not { } savedTop)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        const double minimumVisiblePixels = 96;
        var minimumLeft = SystemParameters.VirtualScreenLeft - Width + minimumVisiblePixels;
        var maximumLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - minimumVisiblePixels;
        var minimumTop = SystemParameters.VirtualScreenTop;
        var maximumTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - minimumVisiblePixels;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Clamp(savedLeft, minimumLeft, maximumLeft);
        Top = Math.Clamp(savedTop, minimumTop, maximumTop);
    }

    // ClipToBounds is rectangular in WPF; clip the expanded shell to its real 12-DIP (V1.4 card radius)
    // corner radius so blurred artwork/gradients cannot paint through the corners.
    private bool _expandedViewportUpdatePending;

    // V1.5: the expanded artwork is sized from the stage viewport height, which is known only after layout.
    private void ExpandedStageScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged || _expandedViewportUpdatePending || !IsLoaded)
        {
            return;
        }

        _expandedViewportUpdatePending = true;
        _ = Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() =>
            {
                _expandedViewportUpdatePending = false;
                UpdateResponsivePanelWidths();
            }));
    }

    private void ExpandedNowPlayingMainStage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Border stage)
        {
            return;
        }

        var width = Math.Max(0d, e.NewSize.Width);
        var height = Math.Max(0d, e.NewSize.Height);
        stage.Clip = new RectangleGeometry(new Rect(0d, 0d, width, height), 12d, 12d);
    }

    // Both spectrum surfaces render gradients, particles and glow effects.  WPF's
    // ClipToBounds is rectangular, so apply an actual rounded clip to each grid.
    // SizeChanged keeps both masks correct while resizing, restoring or maximizing.
    private void ExpandedVisualizerClip_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not FrameworkElement layer)
        {
            return;
        }

        var width = Math.Max(0d, e.NewSize.Width);
        var height = Math.Max(0d, e.NewSize.Height);
        var targetRadius = 11d; // V1.5: inside the 12 DIP card radius
        var radius = Math.Min(targetRadius, Math.Min(width, height) * 0.5d);
        layer.Clip = new RectangleGeometry(new Rect(0d, 0d, width, height), radius, radius);
    }

    private void MainWindow_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (WindowState != WindowState.Minimized)
        {
            UpdateResponsivePanelWidths();
        }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _viewModel.MinimizeToTray)
        {
            _ = Dispatcher.BeginInvoke(new Action(HideToTray));
            return;
        }

        if (WindowState != WindowState.Minimized)
        {
            _lastNonMinimizedWindowState = WindowState;
        }

        UpdateResponsivePanelWidths();
    }

    private bool _compactInsightsDocked = true;
    private bool _expandedInsightsDocked = true;
    private bool _compactInsightsOpen;
    private bool _expandedInsightsOpen;
    private bool _compactExpandedHero;

    private void NowPlayingInsightsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsNowPlayingExpanded)
        {
            _expandedInsightsOpen = !_expandedInsightsOpen;
        }
        else
        {
            _compactInsightsOpen = !_compactInsightsOpen;
        }
        UpdateResponsivePanelWidths();
    }

    private bool _compactStageHeightUpdatePending;

    private void CompactStage_SizeChanged(
        object sender, SizeChangedEventArgs e)
    {
        ScheduleCompactStageHeightUpdate();
    }

    private void CompactSpectrum_SizeChanged(
        object sender, SizeChangedEventArgs e)
    {
        if (_viewModel is null || e.NewSize.Height <= 0d)
        {
            return;
        }

        _viewModel.SetCompactVisualizerHeight(
            Math.Max(6d, e.NewSize.Height - 4d));
    }

    private void ScheduleCompactStageHeightUpdate()
    {
        if (_compactStageHeightUpdatePending ||
            CompactNowPlayingMainStage is null ||
            CompactHeroMetadata is null ||
            !IsLoaded)
        {
            return;
        }

        _compactStageHeightUpdatePending = true;

        _ = Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() =>
            {
                _compactStageHeightUpdatePending = false;
                UpdateCompactStageHeight();
            }));
    }

    private void UpdateCompactStageHeight()
    {
        if (!IsLoaded ||
            WindowState == WindowState.Minimized ||
            !CompactNowPlayingMainStage.IsVisible)
        {
            return;
        }

        var stageWidth = CompactNowPlayingMainStage.ActualWidth;
        var stageHeight = CompactNowPlayingMainStage.ActualHeight;

        if (!double.IsFinite(stageWidth) ||
            !double.IsFinite(stageHeight) ||
            stageWidth <= 0d || stageHeight <= 0d)
        {
            return;
        }

        var sideBySide = Grid.GetColumn(CompactHeroMetadata) == 2;

        // V1.5: artwork is the centrepiece. The spectrum keeps a proportionate band; the artwork takes the rest of
        // the stage (bounded by width), so it grows with the window instead of stopping at a fixed size.
        const double minimumArtwork = 64d;
        const double maximumArtwork = 720d;
        const double minimumVisualizer = 104d;
        var preferredVisualizer = Math.Clamp(stageHeight * 0.28d, 120d, 230d);
        var clearance = sideBySide ? 12d : 20d;
        var artworkWidthBudget = sideBySide
            ? Math.Min(stageWidth * 0.45d, 480d)
            : stageWidth - 48d;

        // Large stacked stages use the expanded track-title role; both roles follow the typography presets.
        var largeTitle = !sideBySide && stageHeight >= 560d && stageWidth >= 440d;
        var titleKey = largeTitle ? "AppExpandedTrackTitleFontSize" : "AppCompactTrackTitleFontSize";
        if (!Equals(CompactHeroTitleText.Tag, titleKey))
        {
            CompactHeroTitleText.Tag = titleKey;
            CompactHeroTitleText.SetResourceReference(TextBlock.FontSizeProperty, titleKey);
        }
        var titleSize = TryFindResource(titleKey) is double size ? size : 22d;
        // At most three title lines; longer titles end with an ellipsis and keep the full title as a tooltip.
        CompactHeroTitleText.MaxHeight = Math.Ceiling(titleSize * 1.34d * 3d);

        // Measure metadata with its actual typography and the artwork's horizontal space.
        var metadataWidth = sideBySide
            ? Math.Clamp(stageWidth - 24d - artworkWidthBudget - 18d, 1d, 560d)
            : Math.Max(1d, stageWidth - 36d);

        // Metadata DesiredSize includes its own margin. Measure with the supporting lines shown; if even the minimum
        // spectrum and smallest artwork leave no room for them, hide only those lines (title/artist/album stay).
        CompactHeroSupportingText.Visibility = Visibility.Visible;
        CompactHeroMetadata.Measure(
            new Size(metadataWidth, double.PositiveInfinity));
        var metadataHeight =
            CompactHeroMetadata.DesiredSize.Height;
        var maximumHero = stageHeight - minimumVisualizer - clearance - 16d;
        var fullHeroNeeded = sideBySide ? metadataHeight : 96d + metadataHeight;
        if (fullHeroNeeded > maximumHero)
        {
            CompactHeroSupportingText.Visibility = Visibility.Collapsed;
            CompactHeroMetadata.Measure(
                new Size(metadataWidth, double.PositiveInfinity));
            metadataHeight = CompactHeroMetadata.DesiredSize.Height;
        }

        var visualizerHeight = preferredVisualizer;
        double ArtworkHeightBudget(double visualizer)
        {
            // 16 DIP: artwork top margin plus the hero grid's vertical margins.
            var hero = Math.Max(0d, stageHeight - visualizer - clearance - 16d);
            return sideBySide ? hero : hero - metadataHeight;
        }

        // Only when the artwork would become very small, or side-by-side metadata would not fit, does the spectrum
        // give up height (down to its minimum). Text is never shrunk to make room.
        var requiredHero = sideBySide ? Math.Max(140d, metadataHeight + 16d) : 140d + metadataHeight;
        if (stageHeight - visualizerHeight - clearance < requiredHero)
        {
            visualizerHeight = Math.Clamp(
                stageHeight - clearance - requiredHero,
                minimumVisualizer, preferredVisualizer);
        }

        var artworkSize = Math.Floor(Math.Clamp(
            Math.Min(artworkWidthBudget, ArtworkHeightBudget(visualizerHeight)),
            minimumArtwork,
            maximumArtwork));

        visualizerHeight = Math.Floor(visualizerHeight);

        if (Math.Abs(
            CompactVisualizerRow.Height.Value -
            visualizerHeight) >= 1d)
        {
            CompactVisualizerRow.Height =
                new GridLength(visualizerHeight);
        }

        if (Math.Abs(
            NowPlayingArtworkBorder.Width -
            artworkSize) >= 1d)
        {
            NowPlayingArtworkBorder.Width = artworkSize;
            NowPlayingArtworkBorder.Height = artworkSize;
        }

        if (sideBySide)
        {
            var artworkColumnWidth = artworkSize + 6d;
            var heroMaxWidth = artworkSize + 18d + Math.Max(280d, metadataWidth);

            if (Math.Abs(
                CompactHeroArtworkColumn.Width.Value -
                artworkColumnWidth) >= 1d)
            {
                CompactHeroArtworkColumn.Width =
                    new GridLength(artworkColumnWidth);
            }

            if (Math.Abs(
                CompactHeroGrid.MaxWidth -
                heroMaxWidth) >= 1d)
            {
                CompactHeroGrid.MaxWidth = heroMaxWidth;
            }
        }

        // At exceptionally constrained sizes the hero's
        // ScrollViewer keeps remaining content accessible.
    }

    private void UpdateResponsivePanelWidths()
    {
        if (LibraryPanelColumn is null || NowPlayingPanelColumn is null)
        {
            return;
        }

        // Grid dimensions are device-independent pixels, reflecting current window size
        // and DPI. WindowState alone is not a reliable measure of usable content space.
        var workspaceWidth = LibraryWorkspaceGrid.ActualWidth > 100d
            ? LibraryWorkspaceGrid.ActualWidth
            : Math.Max(760d, ActualWidth - 280d);
        var expanded = _viewModel.IsNowPlayingExpanded;

        if (expanded)
        {
            LibraryPanelColumn.Width = new GridLength(0d);
            LibraryNowPlayingSpacerColumn.Width = new GridLength(0d);
            NowPlayingQueueSpacerColumn.Width = new GridLength(0d);
            QueuePanelColumn.Width = new GridLength(0d);
        }
        else
        {
            var (libraryWidth, queueWidth) = LibraryWorkspaceColumns.Calculate(workspaceWidth);
            const double gap = 12d;
            LibraryPanelColumn.Width = new GridLength(libraryWidth);
            LibraryNowPlayingSpacerColumn.Width = new GridLength(gap);
            NowPlayingQueueSpacerColumn.Width = new GridLength(gap);
            QueuePanelColumn.Width = new GridLength(queueWidth);
        }

        // Content-width breakpoints, with a 30-DIP return band to avoid flicker.
        var compactWidth = workspaceWidth - LibraryPanelColumn.Width.Value - QueuePanelColumn.Width.Value
                           - LibraryNowPlayingSpacerColumn.Width.Value - NowPlayingQueueSpacerColumn.Width.Value;
        _compactInsightsDocked = compactWidth >= (_compactInsightsDocked ? 650d : 680d);
        _expandedInsightsDocked = workspaceWidth >= (_expandedInsightsDocked ? 1010d : 1040d);

        CompactInsightSpacerColumn.Width = new GridLength(_compactInsightsDocked ? 14d : 0d);
        EnrichmentPanelColumn.Width = new GridLength(_compactInsightsDocked
            ? Math.Clamp(compactWidth * 0.38d, 258d, 340d) : 0d);
        Grid.SetColumn(CompactInsightsBorder, _compactInsightsDocked ? 2 : 0);
        CompactNowPlayingMainStage.Visibility = (!_compactInsightsDocked && _compactInsightsOpen)
            ? Visibility.Collapsed : Visibility.Visible;
        CompactInsightsBorder.Visibility = (_compactInsightsDocked || _compactInsightsOpen)
            ? Visibility.Visible : Visibility.Collapsed;

        ExpandedEnrichmentPanelColumn.Width = new GridLength(_expandedInsightsDocked
            ? Math.Clamp(workspaceWidth * 0.285d, 315d, 430d) : 0d);
        Grid.SetColumn(ExpandedInsightsBorder, _expandedInsightsDocked ? 2 : 0);
        ExpandedNowPlayingMainStage.Visibility = (!_expandedInsightsDocked && _expandedInsightsOpen)
            ? Visibility.Collapsed : Visibility.Visible;
        ExpandedInsightsBorder.Visibility = (_expandedInsightsDocked || _expandedInsightsOpen)
            ? Visibility.Visible : Visibility.Collapsed;

        var showInsightsToggle = expanded ? !_expandedInsightsDocked : !_compactInsightsDocked;
        NowPlayingInsightsToggleButton.Visibility = showInsightsToggle ? Visibility.Visible : Visibility.Collapsed;
        var insightsOpen = expanded ? _expandedInsightsOpen : _compactInsightsOpen;
        NowPlayingInsightsToggleButton.Content = insightsOpen ? "NOW PLAYING" : "INSIGHTS";
        NowPlayingInsightsToggleButton.ToolTip = insightsOpen
            ? "Return to the Now Playing artwork and visualizer"
            : "Show track details, lyrics, and artist biography";

        // 1. All responsive choices use actual available WPF DIPs, never only WindowState.
        var verticalRoom = Math.Clamp((ActualHeight - 720d) / 360d, 0d, 1d);
        // Compact stage height is allocated after WPF layout.

        // At restored sizes, stack artwork to the left of a readable two-line title.
        // This prevents the art/title/metadata column from growing taller than the
        // remaining stage above the visualizer. Full-sized layouts remain centered.
        var availableCompactHeroWidth = compactWidth - (_compactInsightsDocked
            ? EnrichmentPanelColumn.Width.Value + CompactInsightSpacerColumn.Width.Value : 0d) - 36d;
        // V1.5: wide but short stages (ultrawide, 1080p and lower) also place the artwork beside the metadata, so the
        // artwork can use the stage height instead of sharing it with the stacked title block.
        var compactWideShortStage = availableCompactHeroWidth >= 760d && ActualHeight <= 1100d;
        var compactSideBySide = (!_compactInsightsDocked && availableCompactHeroWidth < 670d) || compactWideShortStage;
        CompactHeroArtworkColumn.Width = compactSideBySide
            ? new GridLength(NowPlayingArtworkBorder.Width + 6d)
            : new GridLength(1d, GridUnitType.Star);
        CompactHeroGapColumn.Width = new GridLength(compactSideBySide ? 12d : 0d);
        CompactHeroGrid.ColumnDefinitions[2].Width = compactSideBySide
            ? new GridLength(1d, GridUnitType.Star) : new GridLength(0d);
        Grid.SetColumn(CompactHeroMetadata, compactSideBySide ? 2 : 0);
        Grid.SetRow(CompactHeroMetadata, compactSideBySide ? 0 : 1);
        CompactHeroMetadata.Margin = compactSideBySide
            ? new Thickness(4d, 0d, 4d, 0d) : new Thickness(18d, 10d, 18d, 4d);

        // Center artwork and metadata as one bounded group in the
        // horizontal compact hero. Restore the original layout when
        // the hero returns to its vertically stacked presentation.
        CompactHeroGrid.HorizontalAlignment = compactSideBySide
            ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        CompactHeroGrid.MaxWidth = compactSideBySide
            ? NowPlayingArtworkBorder.Width + 18d + 280d
            : double.PositiveInfinity;
        CompactHeroGrid.Margin = compactSideBySide
            ? new Thickness(12d, 4d, 12d, 4d)
            : new Thickness(0d, 4d, 0d, 4d);

        NowPlayingArtworkBorder.VerticalAlignment = compactSideBySide
            ? VerticalAlignment.Center : VerticalAlignment.Top;
        NowPlayingArtworkBorder.Margin = compactSideBySide
            ? new Thickness(0d)
            : new Thickness(0d, 8d, 0d, 0d);

        CompactHeroMetadata.VerticalAlignment = compactSideBySide
            ? VerticalAlignment.Center : VerticalAlignment.Stretch;

        ScheduleCompactStageHeightUpdate();

        // Queue rows use a 192-DIP intrinsic minimum after the XAML fix. Leave
        // enough content room for play/remove actions and a visible track title.
        if (!expanded && QueuePanelColumn.Width.Value < 250d)
        {
            var additional = 250d - QueuePanelColumn.Width.Value;
            var candidate = Math.Max(250d, LibraryPanelColumn.Width.Value - additional);
            var recovered = LibraryPanelColumn.Width.Value - candidate;
            if (recovered > 0d)
            {
                LibraryPanelColumn.Width = new GridLength(candidate);
                QueuePanelColumn.Width = new GridLength(QueuePanelColumn.Width.Value + recovered);
            }
        }

        // The playback dock is independent of the Library view, so it must also
        // resize. Reduce its side columns before clipping any transport buttons.
        var dockWidth = PlayerDockLayoutGrid.ActualWidth > 400d
            ? PlayerDockLayoutGrid.ActualWidth : Math.Max(700d, ActualWidth - 310d);
        var trackWidth = Math.Clamp(dockWidth * 0.215d, 174d, 300d);
        var volumeWidth = Math.Clamp(dockWidth * 0.175d, 158d, 300d);
        PlayerDockTrackColumn.Width = new GridLength(trackWidth);
        PlayerDockVolumeColumn.Width = new GridLength(volumeWidth);
        PlayerDockControlsGrid.Margin = new Thickness(dockWidth < 1120d ? 8d : 20d, 0d,
            dockWidth < 1120d ? 8d : 20d, 0d);
        var shortDock = dockWidth < 950d;
// Expanded stage keeps artwork and title balanced at normal-window sizes.
        var availableExpandedStageWidth = workspaceWidth - (_expandedInsightsDocked
            ? ExpandedEnrichmentPanelColumn.Width.Value + 18d : 0d) - 44d;
        // Restored windows often have nearly the same height as maximized ones,
        // but significantly less width. Adapt the hero to available stage size,
        // not WindowState, so the entire visualizer fits above the player dock.
        // A 40-DIP hysteresis band avoids jumping repeatedly at the threshold.
        if (_compactExpandedHero)
        {
            _compactExpandedHero = availableExpandedStageWidth < 875d || ActualHeight < 790d;
        }
        else
        {
            _compactExpandedHero = availableExpandedStageWidth < 835d || ActualHeight < 770d;
        }

        // V1.5: the expanded artwork scales with the stage viewport and width instead of stopping at a fixed 300 DIP.
        var expandedVisualizerHeight = _compactExpandedHero
            ? Math.Clamp(ActualHeight * 0.16d, 132d, 155d)
            : 155d + (85d * verticalRoom);
        var expandedQueueMinimum = 178d + (46d * verticalRoom);
        var expandedPadding = _compactExpandedHero ? 12d : 18d;
        var expandedGap = _compactExpandedHero ? 8d : 14d;
        var expandedViewport = ExpandedStageScrollViewer.ActualHeight > 100d
            ? ExpandedStageScrollViewer.ActualHeight
            : Math.Max(400d, ActualHeight - 330d);
        // Never smaller than the accepted V1.4 size; grows into the viewport height that remains after the spectrum and
        // the Up Next minimum, so Up Next stays in view wherever it was in view before.
        var legacyArtworkSize = _compactExpandedHero
            ? Math.Clamp(Math.Min(availableExpandedStageWidth * 0.26d, ActualHeight * 0.19d), 155d, 178d)
            : Math.Clamp(Math.Min(availableExpandedStageWidth * 0.35d,
                Math.Clamp((ActualHeight - 720d) * 0.25d + 165d, 175d, 300d)), 175d, 300d);
        var expandedArtByHeight = expandedViewport - (2d * expandedPadding) - expandedGap
                                  - expandedVisualizerHeight - expandedQueueMinimum - 12d;
        var expandedArtByWidth = availableExpandedStageWidth * (_compactExpandedHero ? 0.34d : 0.42d);
        var expandedArtworkSize = Math.Floor(Math.Min(620d,
            Math.Max(legacyArtworkSize, Math.Min(expandedArtByHeight, expandedArtByWidth))));
        ExpandedNowPlayingArtworkBorder.Width = expandedArtworkSize;
        ExpandedNowPlayingArtworkBorder.Height = expandedArtworkSize;
        ExpandedNowPlayingMainStage.Padding = new Thickness(expandedPadding);
        ExpandedHeroArtColumn.Width = new GridLength(expandedArtworkSize + (_compactExpandedHero ? 10d : 16d));
        ExpandedHeroGapColumn.Width = new GridLength(_compactExpandedHero ? 12d : 24d);
        ExpandedHeroGrid.MinHeight = expandedArtworkSize + (_compactExpandedHero ? 4d : 12d);
        ExpandedHeroToVisualizerGapRow.Height = new GridLength(expandedGap);

        // Title size follows the typography preset (AppExpandedTrackTitleFontSize); only spacing adapts here.
        ExpandedHeroTitleText.Margin = new Thickness(0d,
            _compactExpandedHero ? 8d : (ActualHeight < 950d ? 12d : 20d), 0d, 0d);
        ExpandedHeroArtistText.Margin = new Thickness(0d, _compactExpandedHero ? 6d : 10d, 0d, 0d);
        ExpandedHeroAlbumText.Margin = new Thickness(0d, _compactExpandedHero ? 3d : 7d, 0d, 0d);
        ExpandedHeroMetadataWrap.Margin = new Thickness(0d, _compactExpandedHero ? 9d : 20d, 0d, 0d);
        ExpandedHeroAccentRule.Margin = new Thickness(0d, _compactExpandedHero ? 9d : 22d, 0d, 0d);

        ExpandedVisualizerBorder.Height = expandedVisualizerHeight;
        ExpandedVisualizerBars.Height = expandedVisualizerHeight - 48d;
        _viewModel.SetExpandedVisualizerHeight(ExpandedVisualizerBars.Height - 4d);

        // Up Next occupies available remaining space but its cards do not grow.
        // The scroll viewer keeps all contents reachable when height is limited.
        ExpandedQueueBorder.Height = double.NaN;
        ExpandedQueueBorder.MinHeight = expandedQueueMinimum;
        ExpandedHorizontalQueueListBox.Height = 128d + (20d * verticalRoom);
    }
    private void NowPlayingMode_Click(object sender, RoutedEventArgs e)
    {
        // The command toggles the persisted VM state; update columns after WPF
        // has completed command execution, then introduce the new stage gently.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateResponsivePanelWidths();
            AnimateNowPlayingModeSwitch();
        }));
    }

    private void OnAmazonBrowserUnavailable(object? sender, EventArgs e)
    {
        if (_amazonPauseCoordinationClosed)
            return;

        CloseAmazonNotification();
        ++_amazonPauseEpoch;

        if (_viewModel.AmazonOwnsMediaKeys)
            _viewModel.SetPlaybackSource(false, interrupted: true);
        _viewModel.UpdateAmazonAudio(null, false, explicitStop: true);
        RegisterMediaHotKeys();

        _viewModel.ReportAmazonPauseFailure(
            "Amazon Music browser stopped. Local playback remains available.");
    }

    private void OnAmazonAudibleStateChanged(object? sender, bool audible)
    {
        if (_amazonPauseCoordinationClosed)
            return;

        _viewModel.UpdateAmazonAudio(
            AmazonMusicWorkspace.BrowserProcessId,
            audible,
            explicitStop: !audible && AmazonMusicWorkspace.LastSilenceWasDeliberate);
    }

    private void OnAmazonExplicitPauseRequested(object? sender, EventArgs e)
    {
        if (_amazonPauseCoordinationClosed)
            return;

        _viewModel.NoteAmazonExplicitPause();
    }

    private void OnAmazonListenInNativeViewRequested(object? sender, EventArgs e)
    {
        if (_amazonPauseCoordinationClosed)
            return;

        AmazonMusicWorkspace.RequestImmediateNowPlayingObservation();
        NavigateTo("Library");
    }

    private void OnAmazonAudioBecameAudible(object? sender, EventArgs e)
    {
        if (_amazonPauseCoordinationClosed)
            return;

        // Supersede a queued local-source pause request.
        ++_amazonPauseEpoch;

        try
        {
            if (!PrepareAmazonAudio())
            {
                _viewModel.ReportAmazonPauseFailure(
                    "Local playback could not be paused. " +
                    "Use Cadence's Pause button.");
                return;
            }

            _viewModel.SetPlaybackSource(true);
            UnregisterMediaHotKeys();
            AmazonMusicWorkspace.RequestImmediateNowPlayingObservation();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon playback handoff failed: {ex.GetType().Name}");
            _viewModel.ReportAmazonPauseFailure(
                "Amazon playback handoff unavailable.");
        }
    }
    private bool PrepareAmazonAudio()
    {
        if (_viewModel.IsPlaybackPlaying)
        {
            _viewModel.TogglePlaybackCommand.Execute(null);
        }

        return !_viewModel.IsPlaybackPlaying;
    }

    // All requests originate from the WPF dispatcher.
    private readonly CadenceStudio.App.Services.AmazonPauseQueue
        _amazonPauseQueue = new();

    private int _amazonPauseEpoch;
    private bool _amazonPauseCoordinationClosed;

    private System.Threading.Tasks.Task<bool?> PauseAmazonForLocalAsync(
        int requestedEpoch)
    {
        return _amazonPauseQueue.EnqueueAsync(
            () => !_amazonPauseCoordinationClosed &&
                  requestedEpoch == _amazonPauseEpoch &&
                  !_viewModel.AmazonOwnsMediaKeys,
            () => AmazonMusicWorkspace.TryPauseForLocalAudioAsync());
    }
    private void ReportCurrentAmazonPauseFailure(
        int requestedEpoch, string message)
    {
        if (!_amazonPauseCoordinationClosed &&
            requestedEpoch == _amazonPauseEpoch &&
            !_viewModel.AmazonOwnsMediaKeys)
        {
            _viewModel.ReportAmazonPauseFailure(message);
        }
    }

    private async void OnNativePlaybackStateChanged(
        object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (
            nameof(MainWindowViewModel.IsPlaybackPlaying) or
            nameof(MainWindowViewModel.CurrentTrack)))
            return;

        var playing = _viewModel.IsPlaybackPlaying;
        var started = playing &&
            (!_lastNativePlaying ||
             e.PropertyName == nameof(MainWindowViewModel.CurrentTrack));

        _lastNativePlaying = playing;

        if (!started || _amazonPauseCoordinationClosed)
            return;

        // A real local playback start takes ownership, regardless of tab.
        CloseAmazonNotification();
        _viewModel.SetPlaybackSource(false);
        RegisterMediaHotKeys();

        var epoch = ++_amazonPauseEpoch;

        try
        {
            var paused = await PauseAmazonForLocalAsync(epoch);

            if (paused == false)
            {
                ReportCurrentAmazonPauseFailure(
                    epoch,
                    "Amazon could not be paused automatically. " +
                    "Use Amazon Music's Pause button.");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon handoff error: {ex.GetType().Name}");

            ReportCurrentAmazonPauseFailure(
                epoch,
                "Amazon pause unavailable. Use its Pause button.");
        }
    }
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_amazonPauseCoordinationClosed)
            return;

        if (e.PropertyName ==
            nameof(MainWindowViewModel.AmazonOwnsMediaKeys))
        {
            AmazonMusicWorkspace.SetNowPlayingOwnership(
                _viewModel.AmazonOwnsMediaKeys);

            if (_viewModel.AmazonOwnsMediaKeys &&
                _amazonPopupModel is null)
            {
                var localPopup = _nowPlayingPopup;
                _nowPlayingPopup = null;
                localPopup?.Close();
            }

            return;
        }

        if (e.PropertyName is
            nameof(MainWindowViewModel.SongChangePopupEnabled) or
            nameof(MainWindowViewModel.LocalSongChangePopupEnabled) or
            nameof(MainWindowViewModel.AmazonSongChangePopupEnabled))
        {
            ApplyNotificationPreferences();
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.NowPlayingTitle))
        {
            var title = _viewModel.NowPlayingTitle;
            if (!string.IsNullOrWhiteSpace(title) && title != "Nothing playing" && title != _lastPopupTrackTitle)
            {
                _lastPopupTrackTitle = title;
                ShowNowPlayingPopup();
            }
        }

        if (e.PropertyName == nameof(MainWindowViewModel.NowPlayingArtwork))
        {
            QueueArtworkAnimationIfChanged();
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.ImmersiveSource))
        {
            ScheduleCompactStageHeightUpdate();
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.SelectedNowPlayingTab))
        {
            _ = Dispatcher.BeginInvoke(new Action(AnimateInsightTab));
        }
    }

    private void AnimateNowPlayingModeSwitch()
    {
        var target = _viewModel.IsNowPlayingExpanded
            ? ExpandedNowPlayingView
            : CompactNowPlayingView;
        AnimateEntrance(target, 10d, 220d);
    }

    private void QueueArtworkAnimationIfChanged()
    {
        var artworkBytes = _viewModel.NowPlayingArtwork;

        // Playback snapshots update position and state frequently. Those updates
        // also raise NowPlayingArtwork for binding refresh, even when the visual
        // artwork is unchanged. Ignore the same byte-array instance immediately,
        // then compare a content fingerprint when a different track supplies a
        // separate copy of the same album image.
        if (ReferenceEquals(artworkBytes, _lastArtworkBytes))
        {
            return;
        }

        var fingerprint = CreateArtworkFingerprint(artworkBytes);
        _lastArtworkBytes = artworkBytes;
        if (string.Equals(fingerprint, _lastArtworkFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        _lastArtworkFingerprint = fingerprint;
        _ = Dispatcher.BeginInvoke(new Action(AnimateArtworkChange));
    }

    private static string CreateArtworkFingerprint(byte[]? artworkBytes)
    {
        if (artworkBytes is not { Length: > 0 })
        {
            return "fallback";
        }

        return $"{artworkBytes.Length}:{Convert.ToHexString(SHA256.HashData(artworkBytes))}";
    }

    private void AnimateArtworkChange()
    {
        AnimateEntrance(CompactArtworkSurface, 0d, 260d, 0.48d);
        AnimateEntrance(ExpandedArtworkSurface, 0d, 260d, 0.48d);
    }

    private void AnimateInsightTab()
    {
        var target = _viewModel.IsNowPlayingExpanded
            ? ExpandedInsightContent
            : CompactInsightContent;
        AnimateEntrance(target, 6d, 170d, 0.55d);
    }

    private void QueueCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            AnimateEntrance(element, 5d, 150d, 0.68d);
        }
    }

    private void AnimateEntrance(FrameworkElement? element, double verticalOffset, double durationMilliseconds, double startOpacity = 0d)
    {
        if (element is null)
        {
            return;
        }

        if (_viewModel.ReduceMotion)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 1d;
            if (element.RenderTransform is TranslateTransform reducedTransform)
            {
                reducedTransform.BeginAnimation(TranslateTransform.YProperty, null);
                reducedTransform.Y = 0d;
            }
            return;
        }

        var translate = element.RenderTransform as TranslateTransform;
        if (translate is null)
        {
            translate = new TranslateTransform();
            element.RenderTransform = translate;
        }

        var duration = TimeSpan.FromMilliseconds(durationMilliseconds);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.Opacity = startOpacity;
        translate.Y = verticalOffset;

        element.BeginAnimation(OpacityProperty, new DoubleAnimation(startOpacity, 1d, duration)
        {
            EasingFunction = easing
        });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(verticalOffset, 0d, duration)
        {
            EasingFunction = easing
        });
    }

    private void QueueList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox listBox)
        {
            return;
        }

        _queueDragStart = e.GetPosition(listBox);
        _queueDragBlocked = FindVisualAncestor<Button>(e.OriginalSource as DependencyObject) is not null;
        _queueDragTrack = _queueDragBlocked
            ? null
            : FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as Track;
    }

    private void QueueList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ResetQueueDragState();

    private void QueueList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not ListBox listBox ||
            e.LeftButton != MouseButtonState.Pressed ||
            _queueDragBlocked ||
            _queueDragTrack is null)
        {
            return;
        }

        var current = e.GetPosition(listBox);
        var difference = _queueDragStart - current;
        if (Math.Abs(difference.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(difference.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var track = _queueDragTrack;
        ResetQueueDragState();

        var data = new DataObject(typeof(Track), track);
        DragDrop.DoDragDrop(listBox, data, DragDropEffects.Move);
        e.Handled = true;
    }

    private void QueueList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(Track))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void QueueList_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(Track)) || e.Data.GetData(typeof(Track)) is not Track source)
        {
            return;
        }

        var item = FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is Track target)
        {
            _viewModel.MoveQueueTrack(source, target);
        }
        else
        {
            _viewModel.MoveQueueTrackToEnd(source);
        }

        ResetQueueDragState();
        e.Handled = true;
    }

    private void HorizontalQueue_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scrollViewer = FindVisualAncestor<ScrollViewer>(e.OriginalSource as DependencyObject);
        if (scrollViewer is null || scrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        // Translate the normal wheel gesture into horizontal movement for the
        // expanded queue rail. Touchpad horizontal gestures continue to work natively.
        var targetOffset = scrollViewer.HorizontalOffset - (e.Delta * 0.75);
        scrollViewer.ScrollToHorizontalOffset(Math.Clamp(targetOffset, 0, scrollViewer.ScrollableWidth));
        e.Handled = true;
    }

    private void ResetQueueDragState()
    {
        _queueDragTrack = null;
        _queueDragBlocked = false;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        var current = source;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            try
            {
                current = VisualTreeHelper.GetParent(current);
            }
            catch (InvalidOperationException)
            {
                current = LogicalTreeHelper.GetParent(current);
            }
        }

        return null;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ViewModel_PlaylistDestinationRequested(
        object? sender, PlaylistDestinationRequestEventArgs request)
    {
        var dialog = new PlaylistDestinationDialog(
            request.TrackCount,
            _viewModel.Playlists.ToArray(),
            request.PreferredPlaylistId)
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        request.Accepted = true;
        request.TargetPlaylistId = dialog.SelectedPlaylistId;
        request.NewPlaylistName = dialog.NewPlaylistName;
    }
    private async void RenamePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPlaylist is null)
        {
            return;
        }

        var dialog = new PlaylistRenameDialog(_viewModel.SelectedPlaylist.Name)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            await _viewModel.RenameSelectedPlaylistAsync(dialog.PlaylistName);
        }
    }


    private void Next_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ExecuteActiveNext();
        e.Handled = true;
    }

    // Universal v1.5: the normal left-click opens the native WPF context menu.
    // Existing theme selection, persistence and visualizer handling are unchanged.
    private void QuickThemeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is ContextMenu menu)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e) => ShowKeyboardShortcuts();

    private void GlobalSearchTextBox_IsVisibleChanged(
        object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement searchBox &&
            !searchBox.IsVisible &&
            GlobalSearchPopup is not null)
        {
            GlobalSearchPopup.IsOpen = false;
        }
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
            return;

        if (viewModel.NavigateCommand.CanExecute("Settings"))
        {
            GlobalSearchPopup.IsOpen = false;
            viewModel.NavigateCommand.Execute("Settings");
            SettingsWorkspace.ShowAbout();
        }
    }

    private void MetadataWorkshop_Click(object sender, RoutedEventArgs e)
    {
        var track = _viewModel.SelectedQueueTrack ?? _viewModel.CurrentTrack;
        if (track is null)
        {
            MessageBox.Show(this, "Select a queued track or begin playing a track first.", "Metadata Workshop", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var enrichment = _viewModel.LastEnrichment?.TrackPath.Equals(track.FilePath, StringComparison.OrdinalIgnoreCase) == true
            ? _viewModel.LastEnrichment
            : null;
        var dialog = new MetadataWorkshopDialog(
            track,
            enrichment,
            (forceRefresh, cancellationToken) => _viewModel.GetMetadataWorkshopProposalAsync(track, forceRefresh, cancellationToken),
            (currentEnrichment, candidate, forceRefresh, cancellationToken) =>
                _viewModel.SelectMetadataWorkshopReleaseAsync(currentEnrichment, candidate, forceRefresh, cancellationToken))
        {
            Owner = this
        };
        dialog.ShowDialog();
        if (dialog.TagsChanged)
        {
            MessageBox.Show(this, "Tags changed successfully. Rescan the library or reload the track to refresh all displayed metadata.", "Metadata Workshop", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ShowKeyboardShortcuts()
    {
        var dialog = new KeyboardShortcutsDialog
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;

        if (e.Key == Key.F1 || ((modifiers & ModifierKeys.Control) != 0 && e.Key == Key.Oem2))
        {
            ShowKeyboardShortcuts();
            e.Handled = true;
            return;
        }

        // Library input belongs to the tree or its row control, not the transport.
        // Yield without marking handled so native navigation and explicit row actions still run.
        if (LibraryTreeOwnsKey(e.OriginalSource as DependencyObject, e.Key, modifiers))
        {
            return;
        }

        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            ExecuteCommand(_viewModel.ExportSelectedPlaylistCommand);
            e.Handled = true;
            return;
        }

        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.V)
        {
            OpenOrActivateWindowVisualizer();
            e.Handled = true;
            return;
        }

        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.O:
                    ExecuteCommand(_viewModel.OpenAudioFilesCommand);
                    e.Handled = true;
                    return;
                case Key.L:
                    NavigateTo("Library");
                    e.Handled = true;
                    return;
                case Key.P:
                    NavigateTo("Playlists");
                    e.Handled = true;
                    return;
                case Key.Q:
                    NavigateTo("Queue");
                    e.Handled = true;
                    return;
                case Key.OemComma:
                    NavigateTo("Settings");
                    e.Handled = true;
                    return;
                case Key.F:
                    FocusCurrentSearch();
                    e.Handled = true;
                    return;
                case Key.E:
                    ExecuteCommand(_viewModel.ToggleNowPlayingModeCommand);
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        UpdateResponsivePanelWidths();
                        AnimateNowPlayingModeSwitch();
                    }));
                    e.Handled = true;
                    return;
                case Key.S:
                    ExecuteCommand(_viewModel.SaveQueueAsPlaylistCommand);
                    e.Handled = true;
                    return;
                case Key.Left:
                    _viewModel.ExecuteActivePrevious();
                    e.Handled = true;
                    return;
                case Key.Right:
                    _viewModel.ExecuteActiveNext();
                    e.Handled = true;
                    return;
            }
        }

        // Search keys first: this handler tunnels before the results list, and a focused ListBoxItem is not an
        // interactive control below, so Up/Down would otherwise change the volume (TD-13).
        if (_globalSearchKeyboard.OwnsKey(e, modifiers))
        {
            return;
        }

        if (e.Key == Key.Escape && IsTextEntryFocused())
        {
            Keyboard.ClearFocus();
            Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab)
        {
            _keyboardFocusNavigationActive = true;
            return;
        }

        if (modifiers == ModifierKeys.None && e.Key == Key.Space)
        {
            if (ShouldFocusedControlHandleSpace(e.OriginalSource as DependencyObject))
            {
                return;
            }

            if (!e.IsRepeat)
            {
                _viewModel.ExecuteActiveTogglePlayback();
            }

            e.Handled = true;
            return;
        }

        if (modifiers != ModifierKeys.None || IsInteractiveControlFocused())
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                if (!e.IsRepeat)
                {
                    _viewModel.ExecuteActiveTogglePlayback();
                }

                e.Handled = true;
                break;
            case Key.Left:
                if (_viewModel.IsLocalPlaybackSource && _viewModel.CanSeek)
                {
                    _viewModel.PositionSeconds -= 5;
                    e.Handled = true;
                }
                break;
            case Key.Right:
                if (_viewModel.IsLocalPlaybackSource && _viewModel.CanSeek)
                {
                    _viewModel.PositionSeconds += 5;
                    e.Handled = true;
                }
                break;
            case Key.Up:
                if (_viewModel.IsLocalPlaybackSource)
                {
                    _viewModel.Volume += 0.05;
                    e.Handled = true;
                }
                break;
            case Key.Down:
                if (_viewModel.IsLocalPlaybackSource)
                {
                    _viewModel.Volume -= 0.05;
                    e.Handled = true;
                }
                break;
            case Key.M:
                if (_viewModel.IsLocalPlaybackSource)
                {
                    ExecuteCommand(_viewModel.ToggleMuteCommand);
                    e.Handled = true;
                }
                break;
            case Key.S:
                if (_viewModel.IsLocalPlaybackSource)
                {
                    ExecuteCommand(_viewModel.ToggleShuffleCommand);
                    e.Handled = true;
                }
                break;
            case Key.R:
                if (_viewModel.IsLocalPlaybackSource)
                {
                    ExecuteCommand(_viewModel.CycleRepeatCommand);
                    e.Handled = true;
                }
                break;
        }
    }

    private bool LibraryTreeOwnsKey(DependencyObject? source, Key key, ModifierKeys modifiers)
    {
        var navigation = key is Key.Left or Key.Right or Key.Up or Key.Down or
            Key.Home or Key.End or Key.PageUp or Key.PageDown;
        if (!(modifiers is ModifierKeys.None or ModifierKeys.Shift ||
              navigation && (modifiers == ModifierKeys.Control ||
                             modifiers == (ModifierKeys.Control | ModifierKeys.Shift))))
        {
            return false;
        }

        while (source is not null)
        {
            if (ReferenceEquals(source, LibraryFolderTree))
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source) ?? LogicalTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void NavigateTo(string section)
    {
        ExecuteCommand(_viewModel.NavigateCommand, section);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateResponsivePanelWidths();
            Focus();
        }));
    }

    private void FocusCurrentSearch()
    {
        TextBox? target = null;
        if (_viewModel.IsLibraryActive)
        {
            target = LibrarySearchTextBox;
        }
        else if (_viewModel.IsPlaylistsActive)
        {
            target = PlaylistSearchTextBox;
        }
        else if (_viewModel.IsQueueActive)
        {
            target = QueueSearchTextBox;
        }

        if (target is null || target.Visibility != Visibility.Visible)
        {
            return;
        }

        target.Focus();
        target.SelectAll();
    }

    private static void ExecuteCommand(ICommand command, object? parameter = null)
    {
        if (command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }

    private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _keyboardFocusNavigationActive = false;
    }

    private bool ShouldFocusedControlHandleSpace(DependencyObject? source)
    {
        if (IsTextEntryFocused() || IsTextEntryElement(source) ||
            IsMenuOrPopupControlFocused() || IsMenuOrPopupElement(source) ||
            IsInsideAmazonBrowser(source))
        {
            return true;
        }

        // Preserve intentional keyboard accessibility (Tab navigation onto a button/toggle/slider),
        // while routing Space to active playback after incidental mouse-click focus on buttons/tabs.
        return _keyboardFocusNavigationActive &&
               (IsInteractiveControlFocused() || IsInteractiveControl(source));
    }

    private bool IsInsideAmazonBrowser(DependencyObject? source)
    {
        if (!_viewModel.IsAmazonMusicActive || AmazonMusicWorkspace is null)
        {
            return false;
        }

        var browser = AmazonMusicWorkspace.Browser;
        if (browser is null)
        {
            return false;
        }

        return IsDescendantOrSelf(source, browser) ||
               IsDescendantOrSelf(Keyboard.FocusedElement as DependencyObject, browser);
    }

    private static bool IsDescendantOrSelf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }

            node = node is Visual
                ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    private static bool IsMenuOrPopupElement(object? element) => element is MenuBase or MenuItem or ComboBoxItem;

    private static bool IsMenuOrPopupControlFocused() => IsMenuOrPopupElement(Keyboard.FocusedElement);

    private static bool IsTextEntryElement(object? element) => element is TextBoxBase or PasswordBox or ComboBox;

    private static bool IsTextEntryFocused() => IsTextEntryElement(Keyboard.FocusedElement);

    private static bool IsInteractiveControl(object? element) => element is
        TextBoxBase or PasswordBox or ComboBox or ButtonBase or Selector or Slider;

    private static bool IsInteractiveControlFocused() => IsInteractiveControl(Keyboard.FocusedElement);

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private IntPtr WindowProcedure(
        IntPtr windowHandle,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message == WmHotKey)
        {
            handled = HandleMediaHotKey(wParam.ToInt32());
            return IntPtr.Zero;
        }

        if (message == WmGetMinMaxInfo)
        {
            // Handled here, so WPF's own minimum-size handling does not run: WindowWorkArea applies it (TD-14).
            WindowWorkArea.ApplyMinMaxInfo(windowHandle, lParam, MinWidth, MinHeight);
            handled = true;
        }

        if (message == WmWindowPosChanging)
        {
            // Not handled: WPF and DefWindowProc still process the corrected position (TD-15).
            WindowWorkArea.ApplyWindowPosChanging(windowHandle, lParam);
        }

        return IntPtr.Zero;
    }

    private void RegisterMediaHotKeys()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        TryRegisterMediaHotKey(MediaHotKeyPrevious, VkMediaPreviousTrack);
        TryRegisterMediaHotKey(MediaHotKeyPlayPause, VkMediaPlayPause);
        TryRegisterMediaHotKey(MediaHotKeyStop, VkMediaStop);
        TryRegisterMediaHotKey(MediaHotKeyNext, VkMediaNextTrack);
    }

    private void TryRegisterMediaHotKey(int id, uint virtualKey)
    {
        // Registration can legitimately fail when another application has already
        // claimed a particular media key. Leave that key untouched rather than
        // treating the conflict as an application failure.
        if (_registeredMediaHotKeyIds.Contains(id))
            return;

        if (RegisterHotKey(_windowHandle, id, ModNoRepeat, virtualKey))
        {
            _registeredMediaHotKeyIds.Add(id);
        }
    }

    private void UnregisterMediaHotKeys()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            _registeredMediaHotKeyIds.Clear();
            return;
        }

        foreach (var id in _registeredMediaHotKeyIds)
        {
            UnregisterHotKey(_windowHandle, id);
        }

        _registeredMediaHotKeyIds.Clear();
    }

    private bool HandleMediaHotKey(int id)
    {
        if (!_registeredMediaHotKeyIds.Contains(id))
        {
            return false;
        }

        if (_viewModel.AmazonOwnsMediaKeys)
            return true;

        switch (id)
        {
            case MediaHotKeyPrevious:
                ExecuteCommand(_viewModel.PreviousCommand);
                break;
            case MediaHotKeyPlayPause:
                ExecuteCommand(_viewModel.TogglePlaybackCommand);
                break;
            case MediaHotKeyStop:
                ExecuteCommand(_viewModel.StopPlaybackCommand);
                break;
            case MediaHotKeyNext:
                ExecuteCommand(_viewModel.NextCommand);
                break;
            default:
                return false;
        }

        return true;
    }

    private void ClearGlobalSearch_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LibrarySearchText = string.Empty;
        _globalSearchResults.Clear();
        GlobalSearchPopup.IsOpen = false;
        GlobalSearchTextBox.Focus();
    }

    private void GlobalSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _globalSearchResults.Clear();
        foreach (var result in _viewModel.SearchGlobal(GlobalSearchTextBox.Text))
        {
            _globalSearchResults.Add(result);
        }

        GlobalSearchPopup.IsOpen = GlobalSearchTextBox.IsKeyboardFocusWithin && GlobalSearchTextBox.Text.Trim().Length >= 2;
    }

    private void GlobalSearchTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        GlobalSearchTextBox_TextChanged(sender, new TextChangedEventArgs(TextBox.TextChangedEvent, UndoAction.None));
    }

    private void GlobalSearchResult_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GlobalSearchResult result)
        {
            return;
        }

        ActivateGlobalSearchResult(result);
        e.Handled = true;
    }

    private void ActivateGlobalSearchResult(GlobalSearchResult result)
    {
        _viewModel.PlayLibraryTrackCommand.Execute(result.Track);
        GlobalSearchPopup.IsOpen = false;
        Keyboard.ClearFocus();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr windowHandle, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr windowHandle, int id);
}
