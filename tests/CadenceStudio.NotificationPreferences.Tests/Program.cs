using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;
using LegacyAppSettings = CadenceStudio.Tests.LegacyV160.AppSettings;
using LegacySessionService = CadenceStudio.Tests.LegacyV160.JsonSessionService;

// Total number of checks this suite must execute. Update deliberately when
// checks are added or removed; a mismatch fails the run.
// 209 model checks + 118 production-path / v1.6.0 compatibility checks.
const int ExpectedChecks = 327;

var passed = 0;

void Check(bool condition, string name)
{
    if (!condition)
        throw new InvalidOperationException($"FAIL: {name}");

    passed++;
    Console.WriteLine($"PASS: {name}");
}

void Verify(
    VisualizerExperienceSettings settings,
    bool local,
    bool amazon,
    string name)
{
    Check(
        settings.LocalSongChangePopupEnabled == local &&
        settings.AmazonSongChangePopupEnabled == amazon &&
        // The stored legacy switch mirrors Local (what v1.6.0 reads).
        settings.SongChangePopupEnabled == local,
        name);
}

// Legacy migration: all eight combinations.
foreach (var master in new[] { false, true })
foreach (var local in new[] { false, true })
foreach (var amazon in new[] { false, true })
{
    var settings = new AppSettings
    {
        SchemaVersion = 12,
        VisualizerExperience = new VisualizerExperienceSettings
        {
            SongChangePopupEnabled = master,
            LocalSongChangePopupEnabled = local,
            AmazonSongChangePopupEnabled = amazon
        }
    };

    settings.Normalize();

    Verify(
        settings.VisualizerExperience,
        master && local,
        master && amazon,
        $"Legacy migration {master}/{local}/{amazon}");

    Check(settings.SchemaVersion == 13, "Schema promoted");

    settings.Normalize();

    Verify(
        settings.VisualizerExperience,
        master && local,
        master && amazon,
        "Repeated normalization is idempotent");
}

// All current states survive save, reload and normalization.
foreach (var local in new[] { false, true })
foreach (var amazon in new[] { false, true })
{
    var settings = new AppSettings();
    settings.Normalize();

    settings.VisualizerExperience.SetNotificationSources(local, amazon);

    Verify(
        settings.VisualizerExperience,
        local,
        amazon,
        $"Current state {local}/{amazon}");

    settings.Normalize();

    var json = JsonSerializer.Serialize(settings);
    var restored = JsonSerializer.Deserialize<AppSettings>(json)!;
    restored.Normalize();

    Verify(
        restored.VisualizerExperience,
        local,
        amazon,
        $"Round trip {local}/{amazon}");
}

// Master transitions from each possible current state.
foreach (var local in new[] { false, true })
foreach (var amazon in new[] { false, true })
{
    var settings = new VisualizerExperienceSettings();
    settings.SetNotificationSources(local, amazon);

    settings.SetAllNotifications(true);
    Verify(settings, true, true, $"Master ON from {local}/{amazon}");

    settings.SetNotificationSources(local, amazon);
    settings.SetAllNotifications(false);
    Verify(settings, false, false, $"Master OFF from {local}/{amazon}");
}

// Independent source transitions.
var preferences = new VisualizerExperienceSettings();

preferences.SetAllNotifications(false);
preferences.SetNotificationSources(true, false);
Verify(preferences, true, false, "Local only");

preferences.SetNotificationSources(true, true);
Verify(preferences, true, true, "Second source enables Master");

preferences.SetNotificationSources(false, true);
Verify(preferences, false, true, "Disabling Local preserves Amazon");

preferences.SetNotificationSources(false, false);
Verify(preferences, false, false, "Both sources disabled");

preferences.SetNotificationSources(false, true);
Verify(preferences, false, true, "Amazon only");

preferences.SetNotificationSources(true, true);
Verify(preferences, true, true, "Enabling Local restores Master");

// Older settings with missing source fields.
var oldDisabled = JsonSerializer.Deserialize<AppSettings>(
    """
    {
      "VisualizerExperience": {
        "SongChangePopupEnabled": false
      }
    }
    """)!;

oldDisabled.Normalize();
Verify(oldDisabled.VisualizerExperience, false, false,
    "Missing schema and source fields: legacy disabled");

var oldEnabled = JsonSerializer.Deserialize<AppSettings>(
    """
    {
      "SchemaVersion": 10,
      "VisualizerExperience": {
        "SongChangePopupEnabled": true
      }
    }
    """)!;

oldEnabled.Normalize();
Verify(oldEnabled.VisualizerExperience, true, true,
    "Legacy enabled defaults");

var fresh = new AppSettings();
fresh.Normalize();
Verify(fresh.VisualizerExperience, true, true,
    "Fresh installation defaults");

// Current inconsistent aggregate must not erase source preferences.
var current = new AppSettings
{
    SchemaVersion = 13,
    VisualizerExperience = new VisualizerExperienceSettings
    {
        SongChangePopupEnabled = false,
        LocalSongChangePopupEnabled = true,
        AmazonSongChangePopupEnabled = true
    }
};

current.Normalize();
Verify(current.VisualizerExperience, true, true,
    "Repair inconsistent aggregate");

// Preserve future schema numbers and independent source choices.
var future = new AppSettings { SchemaVersion = 99 };
future.VisualizerExperience.SetNotificationSources(false, true);
future.Normalize();

Check(future.SchemaVersion == 99, "Future schema preserved");
Verify(future.VisualizerExperience, false, true,
    "Future schema independent source retained");

// Unrelated presentation preferences must survive migration.
var presentation = new AppSettings();

presentation.VisualizerExperience.SongChangePopupDurationSeconds = 8;
presentation.VisualizerExperience.SongChangePopupCorner = "TopLeft";
presentation.VisualizerExperience.SuppressPopupWhileCadenceFocused = true;

presentation.Normalize();

Check(
    presentation.VisualizerExperience.SongChangePopupDurationSeconds == 8 &&
    presentation.VisualizerExperience.SongChangePopupCorner == "TopLeft" &&
    presentation.VisualizerExperience.SuppressPopupWhileCadenceFocused,
    "Duration, corner and focus preference preserved");

// Embedded visualizer mode persistence.
foreach (var mode in new[] { "SpectrumHorizon", "MirroredWaveform" })
{
    var settings = new AppSettings();
    settings.Normalize();
    settings.VisualizerExperience.NowPlayingVisualizerMode = mode;

    var restored = JsonSerializer.Deserialize<AppSettings>(
        JsonSerializer.Serialize(settings))!;

    restored.Normalize();

    Check(
        restored.VisualizerExperience.NowPlayingVisualizerMode == mode,
        $"Embedded visualizer mode round trip: {mode}");
}

var invalidMode = new AppSettings();

invalidMode.VisualizerExperience.NowPlayingVisualizerMode = "Invalid";
invalidMode.Normalize();

Check(
    invalidMode.VisualizerExperience.NowPlayingVisualizerMode == "MirroredWaveform",
    "Invalid embedded visualizer mode normalized");

var legacyMode = JsonSerializer.Deserialize<AppSettings>(
    """{"SchemaVersion":12,"VisualizerExperience":{}}""")!;

legacyMode.Normalize();

Check(
    legacyMode.VisualizerExperience.NowPlayingVisualizerMode == "MirroredWaveform",
    "Legacy embedded visualizer default preserved");

// Amazon Music visualization is opt-in: off by default and off for sessions
// written before the preference existed.
var amazonDefault = new AppSettings();
amazonDefault.Normalize();
Check(!amazonDefault.VisualizerExperience.AmazonMusicVisualizationEnabled,
    "Amazon Music visualization is off by default");
Check(!legacyMode.VisualizerExperience.AmazonMusicVisualizationEnabled,
    "Amazon Music visualization is off for sessions without the preference");

foreach (var enabled in new[] { true, false })
{
    var settings = new AppSettings();
    settings.Normalize();
    settings.VisualizerExperience.AmazonMusicVisualizationEnabled = enabled;

    var restored = JsonSerializer.Deserialize<AppSettings>(
        JsonSerializer.Serialize(settings))!;

    restored.Normalize();

    Check(
        restored.VisualizerExperience.AmazonMusicVisualizationEnabled == enabled,
        $"Amazon Music visualization round trip: {enabled}");
}

// Permanent notification duration normalization regression.
var durationCases = new (double Input, double Expected, string Name)[]
{
    (double.NaN, 4.0, "NaN fallback"),
    (double.PositiveInfinity, 4.0, "Positive infinity fallback"),
    (double.NegativeInfinity, 4.0, "Negative infinity fallback"),
    (double.MinValue, 1.5, "Extreme finite minimum"),
    (double.MaxValue, 12.0, "Extreme finite maximum"),
    (-100.0, 1.5, "Negative duration"),
    (0.0, 1.5, "Zero duration"),
    (1.49, 1.5, "Below minimum"),
    (1.5, 1.5, "Exact minimum"),
    (1.74, 1.5, "Below first midpoint"),
    (1.75, 2.0, "First midpoint"),
    (1.76, 2.0, "Above first midpoint"),
    (2.24, 2.0, "Below second midpoint"),
    (2.25, 2.5, "Second midpoint"),
    (2.26, 2.5, "Above second midpoint"),
    (3.25, 3.5, "Interior midpoint"),
    (4.0, 4.0, "Default duration"),
    (5.49, 5.5, "Interior rounding"),
    (5.75, 6.0, "Interior upward midpoint"),
    (6.0, 6.0, "Exact six seconds"),
    (8.0, 8.0, "Existing eight seconds"),
    (11.74, 11.5, "Below final midpoint"),
    (11.75, 12.0, "Final midpoint"),
    (12.0, 12.0, "Exact maximum"),
    (12.01, 12.0, "Above maximum"),
    (100.0, 12.0, "Large duration")
};

foreach (var testCase in durationCases)
{
    Check(
        VisualizerExperienceSettings.NormalizeNotificationDuration(
            testCase.Input) == testCase.Expected,
        $"Duration helper: {testCase.Name}");

    var durationSettings = new AppSettings();
    durationSettings.VisualizerExperience.SongChangePopupDurationSeconds =
        testCase.Input;

    durationSettings.Normalize();

    Check(
        durationSettings.VisualizerExperience.SongChangePopupDurationSeconds
            == testCase.Expected,
        $"Duration model normalization: {testCase.Name}");

    durationSettings.Normalize();

    Check(
        durationSettings.VisualizerExperience.SongChangePopupDurationSeconds
            == testCase.Expected,
        $"Duration normalization idempotence: {testCase.Name}");

    var durationRestored = JsonSerializer.Deserialize<AppSettings>(
        JsonSerializer.Serialize(durationSettings))!;

    durationRestored.Normalize();

    Check(
        durationRestored.VisualizerExperience.SongChangePopupDurationSeconds
            == testCase.Expected,
        $"Duration JSON round trip: {testCase.Name}");
}

// All 22 legal half-second values must remain unchanged.
for (var halfSeconds = 3; halfSeconds <= 24; halfSeconds++)
{
    var legalDuration = halfSeconds / 2.0;

    Check(
        VisualizerExperienceSettings.NormalizeNotificationDuration(
            legalDuration) == legalDuration,
        $"Legal duration preserved: {legalDuration}");

    var legalSettings = new AppSettings();
    legalSettings.VisualizerExperience.SongChangePopupDurationSeconds =
        legalDuration;

    legalSettings.Normalize();

    Check(
        legalSettings.VisualizerExperience.SongChangePopupDurationSeconds
            == legalDuration,
        $"Legal model duration preserved: {legalDuration}");
}

// ---------------------------------------------------------------------------
// Production session path (JsonSessionService) and real v1.6.0 compatibility.
// LegacyV160/ is derived from the v1.6.0 tag; Fixtures/ were written by the
// v1.6.0 application itself (see Fixtures/README.md).
// ---------------------------------------------------------------------------

var logger = new NullLogger();
var fixtureDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
var fixtures = new (string File, bool Switch)[]
{
    ("v1.6.0-session.enabled.json", true),
    ("v1.6.0-session.disabled.json", false)
};

// Fixture schema provenance: property names must equal the v1.6.0 model's.
var legacyShape = new LegacyAppSettings();
legacyShape.Normalize();
var legacyNames = PropertyPaths(JsonNode.Parse(JsonSerializer.Serialize(
    legacyShape, LegacyOptions()))!);

foreach (var (file, legacySwitch) in fixtures)
{
    var node = JsonNode.Parse(File.ReadAllText(Path.Combine(fixtureDir, file)))!;
    var names = PropertyPaths(node);

    Check(names.SetEquals(legacyNames), $"Fixture matches v1.6.0 schema: {file}");
    Check((int)node["SchemaVersion"]! == 12, $"Fixture schema 12: {file}");
    Check(node["VisualizerExperience"]!["LocalSongChangePopupEnabled"] is null &&
          node["VisualizerExperience"]!["AmazonSongChangePopupEnabled"] is null &&
          node["VisualizerExperience"]!["NowPlayingVisualizerMode"] is null,
        $"Fixture has no v1.7.0 fields: {file}");
    Check((bool)node["VisualizerExperience"]!["SongChangePopupEnabled"]! == legacySwitch,
        $"Fixture legacy switch: {file}");
}

// v1.6.0 -> v1.7.0 upgrade through the production load path.
foreach (var (file, legacySwitch) in fixtures)
{
    await WithRoot(async root =>
    {
        File.Copy(Path.Combine(fixtureDir, file), Path.Combine(root, "session.json"));
        var loaded = await new JsonSessionService(new AppPaths(root), logger).LoadAsync();

        Verify(loaded.VisualizerExperience, legacySwitch, legacySwitch,
            $"Upgrade migrates legacy switch to both sources: {file}");
        Check(loaded.SchemaVersion == 13, $"Upgrade promotes schema: {file}");
        CheckUnrelated(loaded, $"Upgrade preserves unrelated preferences: {file}");
        Check(loaded.VisualizerExperience.NowPlayingVisualizerMode == "MirroredWaveform",
            $"Upgrade defaults visualizer mode: {file}");
    });
}

// Repeated v1.7.0 load/save is byte-stable and writes the v1.7.0 shape.
foreach (var (file, legacySwitch) in fixtures)
{
    await WithRoot(async root =>
    {
        var session = Path.Combine(root, "session.json");
        File.Copy(Path.Combine(fixtureDir, file), session);
        var service = new JsonSessionService(new AppPaths(root), logger);

        await service.SaveAsync(await service.LoadAsync());
        var first = File.ReadAllBytes(session);

        for (var cycle = 1; cycle <= 3; cycle++)
            await service.SaveAsync(await service.LoadAsync());

        Check(first.AsSpan().SequenceEqual(File.ReadAllBytes(session)),
            $"Three load/save cycles are byte-identical: {file}");

        var saved = JsonNode.Parse(File.ReadAllText(session))!;
        var experience = saved["VisualizerExperience"]!;
        Check((int)saved["SchemaVersion"]! == 13 &&
              (bool)experience["LocalSongChangePopupEnabled"]! == legacySwitch &&
              (bool)experience["AmazonSongChangePopupEnabled"]! == legacySwitch &&
              (bool)experience["SongChangePopupEnabled"]! == legacySwitch,
            $"Saved v1.7.0 session carries explicit sources: {file}");
        Check(saved["Theme"]!.GetValue<string>() == "AuroraPulse" &&
              saved["RepeatMode"]!.GetValue<string>() == "All",
            $"Saved enums remain strings: {file}");
        Check(Directory.GetFiles(root, "session.json.*.tmp").Length == 0,
            $"Atomic save leaves no temporary file: {file}");
    });
}

// Independent source preferences, v1.7.0 -> v1.6.0 -> v1.7.0 with real v1.6.0 code.
foreach (var local in new[] { false, true })
foreach (var amazon in new[] { false, true })
{
    var label = $"L={local}/A={amazon}";

    await WithRoot(async root =>
    {
        var session = Path.Combine(root, "session.json");
        File.Copy(Path.Combine(fixtureDir, "v1.6.0-session.enabled.json"), session);
        var current = new JsonSessionService(new AppPaths(root), logger);
        var legacy = new LegacySessionService(new AppPaths(root), logger);

        var settings = await current.LoadAsync();
        settings.VisualizerExperience.SetNotificationSources(local, amazon);
        await current.SaveAsync(settings);

        var reloaded = await current.LoadAsync();
        Verify(reloaded.VisualizerExperience, local, amazon, $"v1.7.0 round trip {label}");

        // Downgrade: v1.6.0 shows local popups exactly as chosen for Local.
        var downgraded = await legacy.LoadAsync();
        Check(downgraded.VisualizerExperience.SongChangePopupEnabled == local,
            $"v1.6.0 local popups follow Local {label}");
        Check(downgraded.Theme == AppTheme.AuroraPulse &&
              downgraded.TextSize == TextScale.Large &&
              downgraded.VisualizerExperience.SongChangePopupDurationSeconds == 6 &&
              downgraded.VisualizerExperience.SongChangePopupCorner == "TopLeft",
            $"v1.6.0 reads unrelated preferences {label}");

        // v1.6.0 saves its own shape and irreversibly drops the source fields.
        await legacy.SaveAsync(downgraded);
        var legacyJson = JsonNode.Parse(File.ReadAllText(session))!;
        Check(legacyJson["VisualizerExperience"]!["LocalSongChangePopupEnabled"] is null &&
              legacyJson["VisualizerExperience"]!["AmazonSongChangePopupEnabled"] is null &&
              (int)legacyJson["SchemaVersion"]! == 13,
            $"v1.6.0 save discards source fields, keeps schema 13 {label}");

        // Re-upgrade: Local restored exactly; Amazon follows the surviving switch.
        var reupgraded = await current.LoadAsync();
        Verify(reupgraded.VisualizerExperience, local, local,
            $"Re-upgrade restores Local; Amazon follows switch {label}");
        Check((reupgraded.VisualizerExperience.AmazonSongChangePopupEnabled == amazon) ==
              (local == amazon),
            $"Amazon recovered only when it matched Local {label}");
        CheckUnrelated(reupgraded, $"Re-upgrade preserves unrelated preferences {label}");
    });
}

// A switch changed while running v1.6.0 is honoured after re-upgrade.
foreach (var start in new[] { false, true })
{
    await WithRoot(async root =>
    {
        File.Copy(Path.Combine(fixtureDir, "v1.6.0-session.enabled.json"),
            Path.Combine(root, "session.json"));
        var current = new JsonSessionService(new AppPaths(root), logger);
        var legacy = new LegacySessionService(new AppPaths(root), logger);

        var settings = await current.LoadAsync();
        settings.VisualizerExperience.SetAllNotifications(start);
        await current.SaveAsync(settings);

        var downgraded = await legacy.LoadAsync();
        downgraded.VisualizerExperience.SongChangePopupEnabled = !start;
        await legacy.SaveAsync(downgraded);

        var reupgraded = await current.LoadAsync();
        Verify(reupgraded.VisualizerExperience, !start, !start,
            $"v1.6.0 switch change {start}->{!start} honoured on re-upgrade");
    });
}

// Missing, legacy and explicit values through the production load path.
var valueCases = new (string Name, string Experience, int? Schema, bool Local, bool Amazon)[]
{
    ("Schema 13, sources missing, switch off", """{"SongChangePopupEnabled":false}""", 13, false, false),
    ("Schema 13, sources missing, switch on", """{"SongChangePopupEnabled":true}""", 13, true, true),
    ("Schema 13, explicit sources override switch", """{"SongChangePopupEnabled":false,"LocalSongChangePopupEnabled":true,"AmazonSongChangePopupEnabled":false}""", 13, true, false),
    ("Schema 13, explicit Local only", """{"SongChangePopupEnabled":true,"LocalSongChangePopupEnabled":false}""", 13, false, true),
    ("Schema 13, explicit Amazon only", """{"SongChangePopupEnabled":true,"AmazonSongChangePopupEnabled":false}""", 13, true, false),
    ("Schema 12, legacy switch off governs explicit sources", """{"SongChangePopupEnabled":false,"LocalSongChangePopupEnabled":true,"AmazonSongChangePopupEnabled":true}""", 12, false, false),
    ("Schema 12, explicit off kept under switch on", """{"SongChangePopupEnabled":true,"LocalSongChangePopupEnabled":true,"AmazonSongChangePopupEnabled":false}""", 12, true, false),
    ("No schema, legacy switch off", """{"SongChangePopupEnabled":false}""", null, false, false),
    ("Future schema, explicit sources kept", """{"SongChangePopupEnabled":true,"LocalSongChangePopupEnabled":false,"AmazonSongChangePopupEnabled":true}""", 99, false, true)
};

foreach (var (name, experience, schema, local, amazon) in valueCases)
{
    await WithRoot(async root =>
    {
        var schemaJson = schema is { } s ? $"\"SchemaVersion\":{s}," : "";
        File.WriteAllText(Path.Combine(root, "session.json"),
            $"{{{schemaJson}\"Theme\":\"Graphite\",\"VisualizerExperience\":{experience}}}");

        var loaded = await new JsonSessionService(new AppPaths(root), logger).LoadAsync();
        Verify(loaded.VisualizerExperience, local, amazon, $"Value case: {name}");
        Check(loaded.Theme == AppTheme.Graphite &&
              loaded.SchemaVersion == Math.Max(13, schema ?? 12),
            $"Value case keeps other values: {name}");
    });
}

// Missing and corrupt session files.
await WithRoot(async root =>
{
    var loaded = await new JsonSessionService(new AppPaths(root), logger).LoadAsync();
    Verify(loaded.VisualizerExperience, true, true, "Missing session: fresh defaults");
    Check(loaded.SchemaVersion == 13, "Missing session: schema 13");
});

await WithRoot(async root =>
{
    File.WriteAllText(Path.Combine(root, "session.json"), "{");
    var loaded = await new JsonSessionService(new AppPaths(root), logger).LoadAsync();
    Verify(loaded.VisualizerExperience, true, true, "Corrupt session: defaults");
    Check(Directory.GetFiles(root, "session.json.corrupt-*").Length == 1 &&
          !File.Exists(Path.Combine(root, "session.json")),
        "Corrupt session preserved aside");
});

Console.WriteLine(
    $"Notification preference regression: {passed}/{ExpectedChecks} passed.");

if (passed != ExpectedChecks)
{
    Console.WriteLine($"FAIL: expected {ExpectedChecks} checks, ran {passed}.");
    return 1;
}

return 0;

// ---------------------------------------------------------------------------

void CheckUnrelated(AppSettings s, string name)
{
    var e = s.VisualizerExperience;
    Check(s.Volume == 0.55 && s.ShuffleEnabled && s.RepeatMode == RepeatMode.All &&
          s.VisualizerPalette == VisualizerPalette.Spectrum, $"{name}: playback");
    Check(s.Theme == AppTheme.AuroraPulse && s.Typography == TypographyProfile.Precision &&
          s.TextSize == TextScale.Large && s.ReduceMotion, $"{name}: appearance");
    Check(!s.CloseToTray && s.MinimizeToTray && !s.StartWithWindows, $"{name}: tray");
    Check(s.Equalizer.Enabled && s.Equalizer.PresetName == "Custom" &&
          s.Equalizer.PreampDb == -2 && !s.Equalizer.AutoHeadroomEnabled &&
          s.Equalizer.BandGainsDb.SequenceEqual(new[] { 1.5, 1, 0.5, 0, 0, 0, 0, 0.5, 1, 1.5 }),
        $"{name}: equalizer");
    Check(s.Visualizer.Sensitivity == 1.2 && s.Visualizer.Decay == 0.8 &&
          s.Visualizer.BarCount == 48, $"{name}: visualizer");
    Check(e.NowPlayingPreset == VisualizerPreset.AuroraCascade &&
          e.WindowPreset == VisualizerPreset.GlassHorizon && e.FrameRateLimit == 30 &&
          !e.AlbumColorIntegration, $"{name}: visualizer experience");
    Check(e.SongChangePopupDurationSeconds == 6 && e.SongChangePopupCorner == "TopLeft" &&
          e.SuppressPopupWhileCadenceFocused, $"{name}: popup presentation");
    Check(s.SelectedSection == "Settings" && s.SelectedNowPlayingTab == "Lyrics" &&
          s.WindowLeft == 100 && s.WindowTop == 80 &&
          s.WindowWidth == 1440 && s.WindowHeight == 900, $"{name}: navigation and window");
}

static async Task WithRoot(Func<string, Task> body)
{
    var root = Path.Combine(Path.GetTempPath(), "cadence-np-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        await body(root);
    }
    finally
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}

static JsonSerializerOptions LegacyOptions() => new(JsonSerializerDefaults.General)
{
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    Converters = { new JsonStringEnumConverter() }
};

static HashSet<string> PropertyPaths(JsonNode node)
{
    var paths = new HashSet<string>(StringComparer.Ordinal);

    void Walk(JsonNode? current, string prefix)
    {
        if (current is not JsonObject obj)
            return;

        foreach (var (key, value) in obj)
        {
            var path = prefix.Length == 0 ? key : prefix + "." + key;
            paths.Add(path);
            Walk(value, path);
        }
    }

    Walk(node, "");
    return paths;
}

sealed class NullLogger : IAppLogger
{
    public void Info(string message) { }
    public void Warning(string message) { }
    public void Error(string message, Exception? exception = null) { }
}
