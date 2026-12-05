using System.Windows;
using System.Windows.Threading;
using CadenceStudio.App.Mvvm;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Infrastructure.Services;

namespace CadenceStudio.App.ViewModels;

/// <summary>
/// Feeds the existing visualizers from genuine Amazon Music audio: the WebView2 browser
/// process tree is analysed while Amazon is the audible playback source.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private IProcessAudioAnalyzer? _amazonAudioAnalyzer;
    private int? _amazonBrowserProcessId;
    private bool _amazonAudible;

    public RelayCommand ToggleAmazonMusicVisualizationCommand { get; private set; } = null!;

    /// <summary>Opt-in for Amazon Music visualization; the live FFT switch remains authoritative.</summary>
    public bool IsAmazonMusicVisualizationEnabled => Experience.AmazonMusicVisualizationEnabled;

    private void InitializeAmazonVisualizer(IProcessAudioAnalyzer? analyzer)
    {
        ToggleAmazonMusicVisualizationCommand = new RelayCommand(() =>
        {
            Experience.AmazonMusicVisualizationEnabled = !Experience.AmazonMusicVisualizationEnabled;
            _logger.Info(Experience.AmazonMusicVisualizationEnabled
                ? "Amazon Music visualization enabled."
                : "Amazon Music visualization disabled.");
            OnPropertyChanged(nameof(IsAmazonMusicVisualizationEnabled));
            ReevaluateAmazonVisualizer();
        });

        _amazonAudioAnalyzer = analyzer ?? new ProcessAudioAnalyzer(_logger);
        _amazonAudioAnalyzer.FrameReady += OnAmazonVisualizerFrameReady;
        _amazonAudioAnalyzer.StateChanged += OnAmazonAnalyzerStateChanged;
        InitializeAmazonVisualizerDiagnostics();
    }

    /// <summary>Reports Amazon's browser process and whether its audio is currently audible.</summary>
    public void UpdateAmazonAudio(int? browserProcessId, bool audible)
    {
        _amazonBrowserProcessId = browserProcessId;
        _amazonAudible = audible;
        ReevaluateAmazonVisualizer();
        ReevaluateWindowVisualizerAutoOpen();
    }

    private bool IsAmazonVisualizerRunning =>
        _amazonAudioAnalyzer?.State == ProcessAudioAnalyzerState.Running;

    private void ReevaluateAmazonVisualizer()
    {
        if (_disposed || _amazonAudioAnalyzer is not { } analyzer)
        {
            return;
        }

        var target = AmazonVisualizerPolicy.TargetProcess(
            _amazonOwnsMediaKeys,
            _amazonAudible,
            IsVisualizerEnabled,
            Experience.AmazonMusicVisualizationEnabled,
            _amazonBrowserProcessId);

        if (target is { } processId)
        {
            analyzer.Start(processId, BuildVisualizerSettings());
        }
        else if (analyzer.State == ProcessAudioAnalyzerState.Running)
        {
            analyzer.Stop();
            if (_amazonOwnsMediaKeys)
            {
                // Amazon paused, muted, opted out or its browser stopped: clear the bars like a local pause.
                ResetVisualizerBars();
            }
        }

        OnPropertyChanged(nameof(VisualizerActivityText));
    }

    private void OnAmazonVisualizerFrameReady(object? sender, VisualizerFrame frame)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = dispatcher.BeginInvoke(
            DispatcherPriority.Render,
            new Action(() => ApplyVisualizerFrame(frame, fromAmazon: true)));
    }

    private void OnAmazonAnalyzerStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = dispatcher.BeginInvoke(new Action(() => OnPropertyChanged(nameof(VisualizerActivityText))));
    }

    private string? AmazonVisualizerUnavailableText =>
        AmazonVisualizerPolicy.DisabledNotice(_amazonOwnsMediaKeys, Experience.AmazonMusicVisualizationEnabled) is { } notice
            ? notice
        : !_amazonOwnsMediaKeys
            ? null
            : _amazonAudioAnalyzer?.State switch
            {
                ProcessAudioAnalyzerState.Unsupported => "Amazon Music spectrum needs Windows 10 build 20348 or later",
                ProcessAudioAnalyzerState.Failed => "Amazon Music spectrum unavailable",
                _ => null
            };

    private void DisposeAmazonVisualizer()
    {
        DisposeAmazonVisualizerDiagnostics();
        if (_amazonAudioAnalyzer is not { } analyzer)
        {
            return;
        }

        analyzer.FrameReady -= OnAmazonVisualizerFrameReady;
        analyzer.StateChanged -= OnAmazonAnalyzerStateChanged;
        analyzer.Dispose();
        _amazonAudioAnalyzer = null;
    }
}
