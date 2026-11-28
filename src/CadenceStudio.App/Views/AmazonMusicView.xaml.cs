using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace CadenceStudio.App.Views;

public partial class AmazonMusicView : UserControl
{
    private bool _initializing;
    private bool _initialized;
    private bool _wasAudible;

    public event EventHandler? AudioBecameAudible;

    public AmazonMusicView()
    {
        InitializeComponent();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await InitializeIfVisibleAsync();
    }

    private async void OnVisibilityChanged(
        object sender,
        DependencyPropertyChangedEventArgs e)
    {
        await InitializeIfVisibleAsync();
    }

    private async Task InitializeIfVisibleAsync()
    {
        if (_disposed || !IsLoaded || !IsVisible || _initializing || _initialized)
            return;

        _initializing = true;

        try
        {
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

            await Browser.EnsureCoreWebView2Async(environment);

            Browser.CoreWebView2.IsDocumentPlayingAudioChanged +=
                (_, _) => RefreshAudioState();

            Browser.CoreWebView2.IsMutedChanged +=
                (_, _) => RefreshAudioState();

            RefreshAudioState();

            Browser.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (Uri.TryCreate(
                    args.Uri,
                    UriKind.Absolute,
                    out var uri))
                {
                    OriginText.Text = uri.Host;
                }
            };

            Browser.CoreWebView2.Navigate(
                "https://music.amazon.com/");

            _initialized = true;
        }
        catch (Exception ex)
        {
            OriginText.Text = "Amazon Music unavailable";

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
        if (_disposed || Browser.CoreWebView2 is not { } core)
            return;

        // Audible playback, rather than unmuting an idle browser,
        // triggers the handoff to Amazon.        core.IsMuted = false;
        RefreshAudioState();
    }

    public async System.Threading.Tasks.Task<bool?> TryPauseForLocalAudioAsync()
    {
        if (_disposed || Browser.CoreWebView2 is not { } core)
            return null;

        if (!core.IsDocumentPlayingAudio)
            return null;

        if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Host, "music.amazon.com",
                StringComparison.OrdinalIgnoreCase))
            return false;

        const string script = """
            (() => {
                let paused = 0;

                for (const media of document.querySelectorAll('audio, video')) {
                    if (media.paused || media.ended)
                        continue;

                    try {
                        media.pause();
                        if (media.paused)
                            paused++;
                    } catch {
                        // Unsupported media elements are not modified.
                    }
                }

                return paused;
            })()
            """;

        try
        {
            var result = await core.ExecuteScriptAsync(script);
            return int.TryParse(result, out var count) && count > 0;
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
        if (_disposed || Browser.CoreWebView2 is not { } core)
            return;

        // Deliberately user-controlled. No automatic source muting.
        core.IsMuted = !core.IsMuted;
        RefreshAudioState();
    }
    private async void Reload_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (!_initialized)
        {
            await InitializeIfVisibleAsync();
            return;
        }

        Browser.CoreWebView2?.Reload();
    }

    private bool _disposed;

    private void RefreshAudioState()
    {
        if (_disposed)
            return;

        var core = Browser.CoreWebView2;

        AudioStateText.Text = core is null
            ? "Audio: unavailable"
            : !core.IsDocumentPlayingAudio
                ? "Audio: idle"
                : core.IsMuted
                    ? "Audio: active (muted)"
                    : "Audio: active";

        ToggleAmazonSoundButton.IsEnabled = core is not null;
        ToggleAmazonSoundButton.Content =
            core?.IsMuted == true
                ? "Unmute Amazon"
                : "Mute Amazon";
        var audible = core is not null &&
            core.IsDocumentPlayingAudio && !core.IsMuted;

        var justBecameAudible = audible && !_wasAudible;
        _wasAudible = audible;

        if (justBecameAudible)
            AudioBecameAudible?.Invoke(this, EventArgs.Empty);
    }

    public void DisposeBrowser()
    {
        if (_disposed)
            return;

        _disposed = true;
        Browser.Dispose();
    }
}