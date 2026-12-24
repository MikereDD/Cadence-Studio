using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using CadenceStudio.App.Services;

namespace CadenceStudio.App.Views;

public partial class AmazonMusicView : UserControl
{
    private bool _initializing;
    private bool _initialized;
    private bool _wasAudible;
    private bool _browserFailed;

    public event EventHandler? BrowserUnavailable;

    public event EventHandler? AudioBecameAudible;

    /// <summary>Raised whenever Amazon audio becomes audible or inaudible (pause, mute, stop).</summary>
    public event EventHandler<bool>? AudibleStateChanged;

    /// <summary>
    /// V1.8 B-11B: true when the latest inaudible state was deliberate (Amazon muted or its browser unavailable),
    /// as opposed to the "playing audio" signal simply dropping.
    /// </summary>
    public bool LastSilenceWasDeliberate { get; private set; }

    /// <summary>V1.8 B-11B: raised just before Cadence's own transport toggles audible Amazon playback (a pause).</summary>
    public event EventHandler? ExplicitPauseRequested;

    /// <summary>Raised when the user clicks Listen to Amazon to enter Cadence's native Now Playing view.</summary>
    public event EventHandler? ListenInNativeViewRequested;

    /// <summary>The WebView2 browser process hosting Amazon Music, when available.</summary>
    public int? BrowserProcessId
    {
        get
        {
            try
            {
                return !_disposed && !_browserFailed && Browser.CoreWebView2 is { } core
                    ? (int)core.BrowserProcessId
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private void OnBrowserAudioStateChanged(object? sender, object e)
    {
        RefreshAudioState();
        RequestImmediateNowPlayingObservation();
    }


    private void OnBrowserNavigationStarting(
        object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (_disposed || _browserFailed || !AmazonBrowserPolicy.IsAllowedNavigation(args.Uri))
        {
            args.Cancel = true;

            if (!_disposed && !_browserFailed)
            {
                System.Diagnostics.Debug.WriteLine(
                    "Amazon Music blocked an unapproved navigation.");

                ShowStatus("Navigation blocked", "Only approved Amazon pages can open here.");
            }

            return;
        }

        InvalidateNowPlayingObservation(args.NavigationId);

        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri))
        {
            OriginText.Text = uri.Host;
            ShowStatus("Loading…", "Sign in on Amazon if prompted.");
        }
    }

    private void OnBrowserNewWindowRequested(
        object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        // Never allow an unmanaged browser popup.
        args.Handled = true;

        if (!_disposed)
            System.Diagnostics.Debug.WriteLine(
                "Amazon Music blocked a popup request.");
    }

    private void OnBrowserLaunchingExternalUriScheme(
        object? sender,
        CoreWebView2LaunchingExternalUriSchemeEventArgs args)
    {
        args.Cancel = true;
    }

    private void OnBrowserPermissionRequested(
        object? sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        args.State = CoreWebView2PermissionState.Deny;
        args.Handled = true;
    }

    private void OnBrowserDownloadStarting(
        object? sender, CoreWebView2DownloadStartingEventArgs args)
    {
        args.Cancel = true;
        args.Handled = true;
    }

    private void OnBrowserProcessFailed(
        object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (_disposed || _browserFailed)
            return;

        System.Diagnostics.Debug.WriteLine(
            $"Amazon browser process failure: {args.ProcessFailedKind}");

        switch (args.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                MarkBrowserUnavailable();
                break;

            case CoreWebView2ProcessFailedKind.RenderProcessExited:
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                InvalidateNowPlayingObservation();
                ShowStatus("Playback interrupted", "Use Reload to recover the browser.");
                break;
        }
    }

    private void MarkBrowserUnavailable()
    {
        if (_disposed || _browserFailed)
            return;

        _browserFailed = true;
        StopNowPlayingObservation();
        _initialized = false;
        _wasAudible = false;

        ShowBrowserFailurePanel();

        try
        {
            Browser.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon browser visibility: {ex.GetType().Name}");
        }

        BrowserUnavailable?.Invoke(this, EventArgs.Empty);
    }

    private void ShowBrowserFailurePanel()
    {
        ToggleAmazonSoundButton.IsEnabled = false;
        ReloadAmazonButton.IsEnabled = false;

        MissingWebView2Panel.Visibility = Visibility.Collapsed;
        BrowserFailurePanel.Visibility = Visibility.Visible;

        ShowStatus("Browser stopped", "Restart Cadence to reconnect.");
        AudioStateText.Text = "Audio: unavailable";
    }

    public AmazonMusicView()
    {
        InitializeComponent();
        ShowStatus("Opening Amazon Music…", "Sign in on Amazon if prompted.");
        NowPlayingObserved += (track, _) =>
        {
            if (_disposed) return;
            if (track is null)
            {
                PresentationTitle.Text = _statusTitle;
                PresentationDetail.Text = _statusDetail;
                return;
            }

            PresentationTitle.Text = track.Title;
            PresentationDetail.Text = string.IsNullOrWhiteSpace(track.Artist) ? track.Album :
                string.IsNullOrWhiteSpace(track.Album) ? track.Artist : $"{track.Artist}  ·  {track.Album}";
        };
    }

    private string _statusTitle = "";
    private string _statusDetail = "";

    // Keep navigation and recovery independent of the browser's audio callbacks.
    private void ShowStatus(string title, string detail)
    {
        PresentationTitle.Text = _statusTitle = title;
        PresentationDetail.Text = _statusDetail = detail;
    }

    private void ShowNavigationResult(bool success)
    {
        if (!success)
            ShowStatus("Page unavailable", "Check your connection and choose Reload.");
        else if (OriginText.Text == "www.amazon.com")
            ShowStatus("Amazon account", "Complete any sign-in steps on Amazon.");
        else
            ShowStatus("Browse music", "Sign in on Amazon if prompted.");
    }

    private void HeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 960;
        Grid.SetColumnSpan(Summary, compact ? 2 : 1);
        Grid.SetRow(Actions, compact ? 1 : 0);
        Grid.SetColumn(Actions, compact ? 0 : 1);
        Grid.SetColumnSpan(Actions, compact ? 2 : 1);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await InitializeIfVisibleAsync();
    }

    private async void OnVisibilityChanged(
        object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (_disposed)
            return;

        if (_browserFailed)
        {
            if (IsVisible)
                ShowBrowserFailurePanel();

            return;
        }

        await InitializeIfVisibleAsync();
    }

    private const string RuntimeDownloadUrl =
        "https://developer.microsoft.com/en-us/microsoft-edge/webview2/";

    private void ShowMissingRuntime()
    {
        if (_disposed || _browserFailed)
            return;

        BrowserFailurePanel.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Collapsed;
        MissingWebView2Panel.Visibility = Visibility.Visible;

        ShowStatus("WebView2 unavailable", "Install the runtime, then choose Retry.");
        AudioStateText.Text = "Audio: unavailable";
        ToggleAmazonSoundButton.IsEnabled = false;
    }

    private void OpenRuntimeDownload_Click(
        object sender, RoutedEventArgs e)
    {
        if (_disposed)
            return;

        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(RuntimeDownloadUrl)
                {
                    UseShellExecute = true
                });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Runtime download link unavailable: {ex.GetType().Name}");

            MessageBox.Show(
                Window.GetWindow(this),
                "Open Microsoft's official WebView2 download page:" +
                Environment.NewLine + RuntimeDownloadUrl,
                "WebView2 Runtime",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async void RetryRuntime_Click(
        object sender, RoutedEventArgs e)
    {
        if (!_disposed)
            await InitializeIfVisibleAsync();
    }

    private async Task InitializeIfVisibleAsync()
    {
        if (_disposed || _browserFailed || !IsLoaded || !IsVisible || _initializing || _initialized)
            return;

        _initializing = true;
        ShowStatus("Opening Amazon Music…", "Sign in on Amazon if prompted.");

        try
        {
            // The embedded browser is optional.
            // Local music playback must remain available without it.
            var runtimeVersion =
                CoreWebView2Environment.GetAvailableBrowserVersionString();

            if (string.IsNullOrWhiteSpace(runtimeVersion))
            {
                ShowMissingRuntime();
                return;
            }

            var profileRoot =
                Environment.GetEnvironmentVariable(
                    "CADENCE_V2_TEST_PROFILE");

            if (string.IsNullOrWhiteSpace(profileRoot))
            {
                profileRoot = Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                    "CadenceStudio");
            }

            var browserProfile = Path.Combine(
                Path.GetFullPath(profileRoot),
                "browser",
                "amazon-music");

            Directory.CreateDirectory(browserProfile);

            var environment =
                await CoreWebView2Environment.CreateAsync(
                    userDataFolder: browserProfile);

            if (_disposed)
                return;

            await Browser.EnsureCoreWebView2Async(environment);

            if (_disposed)
                return;

            var core = Browser.CoreWebView2;

            // Amazon Music does not require native application bridges.
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;

            core.ProcessFailed += OnBrowserProcessFailed;
            core.PermissionRequested += OnBrowserPermissionRequested;
            core.DownloadStarting += OnBrowserDownloadStarting;
            core.NewWindowRequested += OnBrowserNewWindowRequested;
            core.LaunchingExternalUriScheme +=
                OnBrowserLaunchingExternalUriScheme;

            BrowserFailurePanel.Visibility = Visibility.Collapsed;
            MissingWebView2Panel.Visibility = Visibility.Collapsed;
            Browser.Visibility = Visibility.Visible;

            Browser.CoreWebView2.IsDocumentPlayingAudioChanged +=
                OnBrowserAudioStateChanged;

            Browser.CoreWebView2.IsMutedChanged +=
                OnBrowserAudioStateChanged;

            RefreshAudioState();

            if (_disposed || _browserFailed)
                return;

            Browser.CoreWebView2.NavigationStarting +=
                OnBrowserNavigationStarting;

            StartNowPlayingObservation();

            Browser.CoreWebView2.Navigate(
                "https://music.amazon.com/");

            _initialized = true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowMissingRuntime();
        }
        catch (Exception ex)
        {
            if (_disposed || _browserFailed)
                return;

            ShowStatus("Could not open Amazon Music", "Choose Reload to try again.");

            MessageBox.Show(
                Window.GetWindow(this),
                ex.Message,
                "Amazon Music initialization",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _initializing = false;
        }
    }



    private void ListenToAmazon_Click(
        object sender, RoutedEventArgs e)
    {
        ChangeAmazonMute(false);
        ListenInNativeViewRequested?.Invoke(this, EventArgs.Empty);
    }

    public async System.Threading.Tasks.Task<bool?> TryPauseForLocalAudioAsync()
    {
        if (_disposed || _browserFailed)
            return null;

        CoreWebView2? core;

        try
        {
            core = Browser.CoreWebView2;

            if (core is null || !core.IsDocumentPlayingAudio)
                return null;

            if (!AmazonBrowserPolicy.IsAllowedPlaybackOrigin(core.Source))
                return false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon pause preflight failed: {ex.GetType().Name}");
            return false;
        }

        const string script = """
            (() => {
                if (window.location.origin !== 'https://music.amazon.com')
                    return false;

                let attempted = 0;
                let failed = 0;

                for (const media of document.querySelectorAll('audio, video')) {
                    if (media.paused || media.ended)
                        continue;

                    attempted++;

                    try {
                        media.pause();

                        if (!media.paused && !media.ended)
                            failed++;
                    } catch {
                        failed++;
                    }
                }

                const remaining = Array.from(
                    document.querySelectorAll('audio, video')
                ).some(media => !media.paused && !media.ended);

                return attempted > 0 && failed === 0 && !remaining;
            })()
            """;

        try
        {
            var result = await core.ExecuteScriptAsync(script);
            return string.Equals(result, "true", StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon pause bridge unavailable: {ex.GetType().Name}");
            return false;
        }
    }
    private void ToggleAmazonSound_Click(
        object sender, RoutedEventArgs e)
    {
        ChangeAmazonMute(null);
    }

    private void ChangeAmazonMute(bool? muted)
    {
        if (_disposed || _browserFailed)
            return;

        try
        {
            if (Browser.CoreWebView2 is not { } core)
                return;

            // Deliberately user-controlled. No automatic muting.
            core.IsMuted = muted ?? !core.IsMuted;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon mute operation failed: {ex.GetType().Name}");

            MarkBrowserUnavailable();
            return;
        }

        RefreshAudioState();
        RequestImmediateNowPlayingObservation();
    }
    private async void Reload_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (_disposed || _browserFailed)
            return;

        if (!_initialized)
        {
            await InitializeIfVisibleAsync();
            return;
        }

        try
        {
            Browser.CoreWebView2?.Reload();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon reload failed: {ex.GetType().Name}");

            ShowStatus("Reload failed", "Restart Cadence to reconnect.");
        }
    }

    private bool _disposed;

    private void RefreshAudioState()
    {
        if (_disposed || _browserFailed)
            return;

        bool available;
        bool playing;
        bool muted;

        try
        {
            var core = Browser.CoreWebView2;
            available = core is not null;
            playing = core?.IsDocumentPlayingAudio == true;
            muted = core?.IsMuted == true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon audio observation failed: {ex.GetType().Name}");

            MarkBrowserUnavailable();
            return;
        }

        AudioStateText.Text = !available
            ? "Audio: unavailable"
            : !playing
                ? "Audio: idle"
                : muted
                    ? "Audio: active (muted)"
                    : "Audio: active";

        ToggleAmazonSoundButton.IsEnabled = available;
        ToggleAmazonSoundButton.Content =
            muted ? "Unmute Amazon" : "Mute Amazon";

        PublishAudioState(available, playing, muted);
    }

    private void PublishAudioState(bool available, bool playing, bool muted)
    {
        var audible = available && playing && !muted;
        var deliberate = !available || muted;
        // During a signal dropout the audible bit is already false. Mute must still end capture.
        var deliberateStop = deliberate && !LastSilenceWasDeliberate;
        LastSilenceWasDeliberate = deliberate;

        var justBecameAudible = audible && !_wasAudible;
        var audibilityChanged = audible != _wasAudible;
        _wasAudible = audible;

        if (justBecameAudible)
            AudioBecameAudible?.Invoke(this, EventArgs.Empty);

        if (audibilityChanged || deliberateStop)
            AudibleStateChanged?.Invoke(this, audible);
    }

    public void DisposeBrowser()
    {
        if (_disposed)
            return;

        _disposed = true;
        StopNowPlayingObservation();

        try
        {
            if (Browser.CoreWebView2 is { } core)
            {
                core.IsDocumentPlayingAudioChanged -=
                    OnBrowserAudioStateChanged;

                core.IsMutedChanged -=
                    OnBrowserAudioStateChanged;

                core.NavigationStarting -=
                    OnBrowserNavigationStarting;

                core.ProcessFailed -= OnBrowserProcessFailed;

                core.PermissionRequested -=
                    OnBrowserPermissionRequested;

                core.DownloadStarting -=
                    OnBrowserDownloadStarting;

                core.NewWindowRequested -=
                    OnBrowserNewWindowRequested;

                core.LaunchingExternalUriScheme -=
                    OnBrowserLaunchingExternalUriScheme;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon browser detach: {ex.GetType().Name}");
        }

        _wasAudible = false;

        try
        {
            Browser.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon browser disposal: {ex.GetType().Name}");
        }
    }
}
