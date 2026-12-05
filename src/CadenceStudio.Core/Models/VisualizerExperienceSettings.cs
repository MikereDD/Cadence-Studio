using System.Text.Json.Serialization;
using CadenceStudio.Core.Enums;

namespace CadenceStudio.Core.Models;

/// <summary>
/// Persistent presentation preferences shared by the embedded Now Playing
/// visualizer and the future detached Window Visualizer. The renderer itself
/// remains isolated from playback so visual failures can never stop audio.
/// </summary>
public sealed class VisualizerExperienceSettings
{
    public bool NowPlayingVisualizerEnabled { get; set; } = true;
    public string NowPlayingVisualizerMode { get; set; } = "MirroredWaveform";
    public VisualizerPreset NowPlayingPreset { get; set; } = VisualizerPreset.CelestialResonance;
    public double NowPlayingMotionIntensity { get; set; } = 0.72;
    public double NowPlayingGlowIntensity { get; set; } = 0.68;

    public bool WindowVisualizerEnabled { get; set; } = true;
    public VisualizerPreset WindowPreset { get; set; } = VisualizerPreset.CelestialResonance;
    public VisualizerWindowMode DefaultWindowMode { get; set; } = VisualizerWindowMode.PopOut;
    public VisualizerRenderQuality RenderQuality { get; set; } = VisualizerRenderQuality.High;
    public int FrameRateLimit { get; set; } = 60;
    public bool HardwareAcceleration { get; set; } = true;
    public bool AlbumColorIntegration { get; set; } = true;
    public bool AlwaysOnTop { get; set; }
    public bool RememberWindowPlacement { get; set; } = true;
    public bool AutoOpenOnPlayback { get; set; }

    /// <summary>
    /// Opt-in: analyse Amazon Music's own browser audio (in memory only) to drive
    /// the visualizers. Off by default and for sessions written before it existed.
    /// The live FFT switch stays authoritative.
    /// </summary>
    public bool AmazonMusicVisualizationEnabled { get; set; }
    public bool ShowPlaybackControls { get; set; } = true;
    public double ControlsAutoHideSeconds { get; set; } = 2.5;
    public double ParticleIntensity { get; set; } = 0.72;
    public double GlowIntensity { get; set; } = 0.78;
    public double ReflectionIntensity { get; set; } = 0.58;
    public double FrequencyResponse { get; set; } = 0.76;

    /// <summary>
    /// Legacy notification switch. v1.6.0 has no Amazon notifications, so it
    /// reads this field as the local track-change popup preference. v1.7.0
    /// writes the Local preference here so a downgraded v1.6.0 behaves as the
    /// user chose, and reads it back only when the source fields are absent.
    /// </summary>
    public bool SongChangePopupEnabled { get; set; } = true;

    // Stored source preferences. Null means the field was absent from the
    // loaded session (v1.6.0 never writes them and discards them on save).
    [JsonPropertyName("LocalSongChangePopupEnabled")]
    public bool? StoredLocalSongChangePopupEnabled { get; set; }

    [JsonPropertyName("AmazonSongChangePopupEnabled")]
    public bool? StoredAmazonSongChangePopupEnabled { get; set; }

    [JsonIgnore]
    public bool LocalSongChangePopupEnabled
    {
        get => StoredLocalSongChangePopupEnabled ?? SongChangePopupEnabled;
        set => StoredLocalSongChangePopupEnabled = value;
    }

    [JsonIgnore]
    public bool AmazonSongChangePopupEnabled
    {
        get => StoredAmazonSongChangePopupEnabled ?? SongChangePopupEnabled;
        set => StoredAmazonSongChangePopupEnabled = value;
    }

    public double SongChangePopupDurationSeconds { get; set; } = 4.0;

    public static double NormalizeNotificationDuration(double value)
    {
        if (!double.IsFinite(value))
            return 4.0;

        var clamped = Math.Clamp(value, 1.5, 12.0);

        return Math.Round(
            clamped * 2.0,
            MidpointRounding.AwayFromZero) / 2.0;
    }
    public string SongChangePopupCorner { get; set; } = "BottomRight";
    public bool SuppressPopupWhileCadenceFocused { get; set; }

    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1180;
    public double WindowHeight { get; set; } = 720;
    public string? WindowMonitorDeviceName { get; set; }
    // Current, All, or Selected; selected device uses WindowMonitorDeviceName.
    public string FullscreenDisplayScope { get; set; } = "Current";

    public void SetNotificationSources(
        bool localEnabled,
        bool amazonEnabled)
    {
        StoredLocalSongChangePopupEnabled = localEnabled;
        StoredAmazonSongChangePopupEnabled = amazonEnabled;
        SongChangePopupEnabled = localEnabled;
    }

    public void SetAllNotifications(bool enabled) =>
        SetNotificationSources(enabled, enabled);

    /// <summary>
    /// Resolves the stored source preferences into explicit values.
    /// Explicit stored values are never overwritten except by a schema below
    /// 13, where the legacy switch governed every notification.
    /// </summary>
    /// <param name="legacySchema">True for sessions written before schema 13.</param>
    public void MigrateNotificationSources(bool legacySchema)
    {
        var legacySwitch = SongChangePopupEnabled;

        if (legacySchema)
        {
            // v1.6.0 and earlier: one switch for all notifications. Pre-release
            // schema 12 builds could also carry source flags; an explicit off
            // stays off.
            SetNotificationSources(
                legacySwitch && (StoredLocalSongChangePopupEnabled ?? true),
                legacySwitch && (StoredAmazonSongChangePopupEnabled ?? true));
            return;
        }

        // Schema 13 or later. A missing field means v1.6.0 rewrote the session
        // and discarded it; the surviving switch carries the Local choice. The
        // Amazon choice cannot be recovered and follows the same switch.
        SetNotificationSources(
            StoredLocalSongChangePopupEnabled ?? legacySwitch,
            StoredAmazonSongChangePopupEnabled ?? legacySwitch);
    }

    public void Normalize()
    {
        NowPlayingVisualizerMode =
            NowPlayingVisualizerMode is "SpectrumHorizon" or "MirroredWaveform"
                ? NowPlayingVisualizerMode
                : "MirroredWaveform";

        NowPlayingPreset = Enum.IsDefined(NowPlayingPreset) ? NowPlayingPreset : VisualizerPreset.CelestialResonance;
        WindowPreset = Enum.IsDefined(WindowPreset) ? WindowPreset : VisualizerPreset.CelestialResonance;
        DefaultWindowMode = Enum.IsDefined(DefaultWindowMode) ? DefaultWindowMode : VisualizerWindowMode.PopOut;
        RenderQuality = Enum.IsDefined(RenderQuality) ? RenderQuality : VisualizerRenderQuality.High;
        FrameRateLimit = FrameRateLimit is 30 or 60 or 120 ? FrameRateLimit : 60;
        ControlsAutoHideSeconds = Normalize(ControlsAutoHideSeconds, 0.5, 10, 2.5);
        NowPlayingMotionIntensity = NormalizeUnit(NowPlayingMotionIntensity, 0.72);
        NowPlayingGlowIntensity = NormalizeUnit(NowPlayingGlowIntensity, 0.68);
        ParticleIntensity = NormalizeUnit(ParticleIntensity, 0.72);
        GlowIntensity = NormalizeUnit(GlowIntensity, 0.78);
        ReflectionIntensity = NormalizeUnit(ReflectionIntensity, 0.58);
        FrequencyResponse = NormalizeUnit(FrequencyResponse, 0.76);
        MigrateNotificationSources(legacySchema: false);
        SongChangePopupDurationSeconds = NormalizeNotificationDuration(SongChangePopupDurationSeconds);
        SongChangePopupCorner = SongChangePopupCorner is "TopLeft" or "TopRight" or "BottomLeft" or "BottomRight" ? SongChangePopupCorner : "BottomRight";
        WindowWidth = Normalize(WindowWidth, 480, 7680, 1180);
        WindowHeight = Normalize(WindowHeight, 320, 4320, 720);
        WindowLeft = NormalizeCoordinate(WindowLeft);
        WindowTop = NormalizeCoordinate(WindowTop);
        FullscreenDisplayScope = FullscreenDisplayScope is "Current" or "All" or "Selected"
            ? FullscreenDisplayScope : "Current";
        WindowMonitorDeviceName = string.IsNullOrWhiteSpace(WindowMonitorDeviceName)
            ? null
            : WindowMonitorDeviceName.Trim();
    }

    private static double NormalizeUnit(double value, double fallback) => Normalize(value, 0, 1, fallback);

    private static double Normalize(double value, double minimum, double maximum, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback;

    private static double? NormalizeCoordinate(double? value) =>
        value is { } coordinate && double.IsFinite(coordinate) ? coordinate : null;
}
