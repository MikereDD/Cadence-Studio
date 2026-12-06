using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

// V1.4a design lint ratchet.
//
// Pure source analysis (no WPF, no build output). Each violation is tracked as a *site*: rule + file +
// normalised source line, counted as a multiset. The committed baseline lists every pre-existing site with
// a category. A site that is not in the baseline fails, so an aggregate count can never hide a newly
// introduced literal or duplicate. A baseline entry that no longer matches also fails, forcing the
// baseline to shrink with every fix (ratchet). Zero-tolerance rules are never baselined.
internal static class DesignLint
{
    internal const string BaselineFile = "tests/CadenceStudio.VisualDesign.Tests/design-lint-baseline.json";

    // Rules that may carry documented pre-existing sites in the baseline.
    internal static readonly string[] RatchetRules =
        { "font-size-literal", "hex-color", "named-color", "message-box", "duplicate-key" };

    // Ten managed brushes are deliberately defined twice: CadenceUniversal (v1.2) replaces the original
    // PremiumFoundation/Colors gradients with solid surfaces. ThemeManager.RefreshUniversalSolidBrush
    // recolours the winning solid on every theme change. Any other duplicate of a managed key is a defect.
    internal static readonly IReadOnlyDictionary<string, string> IntentionalManagedOverrides =
        new[]
        {
            "WindowDepthBrush", "PremiumCardBrush", "PremiumCardHoverBrush", "PremiumButtonBrush",
            "PremiumButtonHoverBrush", "PremiumButtonPressedBrush", "PremiumAccentButtonBrush",
            "PremiumAccentButtonHoverBrush", "PremiumMenuBrush", "PremiumSelectionBrush"
        }.ToDictionary(k => k, _ => "CadenceUniversal v1.2 solid surface overrides the earlier gradient; recoloured by ThemeManager.RefreshUniversalSolidBrush");

    internal sealed record Site(string Rule, string File, int Line, string Identity);

    internal sealed class BaselineEntry
    {
        [JsonPropertyName("rule")] public string Rule { get; set; } = "";
        [JsonPropertyName("file")] public string File { get; set; } = "";
        [JsonPropertyName("identity")] public string Identity { get; set; } = "";
        [JsonPropertyName("count")] public int Count { get; set; }
        [JsonPropertyName("category")] public string Category { get; set; } = "";
        [JsonPropertyName("note")] public string? Note { get; set; }
    }

    internal sealed class Baseline
    {
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        [JsonPropertyName("categories")] public Dictionary<string, string> Categories { get; set; } = new();
        [JsonPropertyName("entries")] public List<BaselineEntry> Entries { get; set; } = new();
    }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static readonly Regex CommentRx = new(@"<!--.*?-->", RegexOptions.Singleline);
    static readonly Regex FontSizeAttrRx = new(@"(?<![\w""])(?:\w+\.)?FontSize=""(\d+(?:\.\d+)?)""");
    static readonly Regex FontSizeSetterRx = new(@"<Setter\b[^>]*Property=""(?:\w+\.)?FontSize""[^>]*Value=""(\d+(?:\.\d+)?)""");
    static readonly Regex HexRx = new(@"(?<=[""'>\s])#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{4}|[0-9A-Fa-f]{3})(?=[""'<\s])");
    static readonly Regex NamedColorAttrRx = new(@"(?<![\w.])(?:\w+\.)?(?:Background|Foreground|BorderBrush|Fill|Stroke|Color|CaretBrush|SelectionBrush|OpacityMask)=""([A-Z][A-Za-z]+)""");
    static readonly Regex NamedColorSetterRx = new(@"<Setter\b[^>]*Property=""(?:\w+\.)?(?:Background|Foreground|BorderBrush|Fill|Stroke|Color|CaretBrush|SelectionBrush)""[^>]*Value=""([A-Z][A-Za-z]+)""");
    static readonly Regex ThinWeightXamlRx = new(@"FontWeight""?\s*(?:=|Value=)""(Thin|ExtraLight|UltraLight|Light|SemiLight)""");
    static readonly Regex ThinWeightCsRx = new(@"FontWeights\.(Thin|ExtraLight|UltraLight|Light|SemiLight)\b");
    static readonly Regex StaticRefRx = new(@"\{StaticResource\s+(?:ResourceKey=)?([\w.]+)\s*\}|<StaticResource\s+ResourceKey=""([\w.]+)""");
    static readonly Regex KeyRx = new(@"\bx:Key=""([^""]+)""");
    static readonly HashSet<string> MediaColorNames = typeof(System.Windows.Media.Colors)
        .GetProperties(BindingFlags.Public | BindingFlags.Static).Select(p => p.Name).Where(n => n != "Transparent").ToHashSet();

    internal sealed class Scan
    {
        public List<Site> Ratchet { get; } = new();
        public List<string> ZeroToleranceViolations { get; } = new();
        public Dictionary<string, List<string>> ManagedKeyGlobalDefinitions { get; } = new();
        public List<string> GlobalDictionaries { get; } = new();
        public HashSet<string> ManagedKeys { get; } = new();
    }

    static string Normalise(string line) => Regex.Replace(line.Trim(), @"\s+", " ");

    static string StripComments(string text) =>
        CommentRx.Replace(text, m => Regex.Replace(m.Value, @"[^\n]", " "));

    static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    internal static Scan Run(string root)
    {
        var scan = new Scan();
        var app = Path.Combine(root, "src", "CadenceStudio.App");
        string Rel(string p) => Path.GetRelativePath(root, p).Replace('\\', '/');

        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        foreach (var d in XDocument.Load(Path.Combine(app, "App.xaml")).Descendants(wpf + "ResourceDictionary"))
            if ((string?)d.Attribute("Source") is { } src)
                scan.GlobalDictionaries.Add(Rel(Path.Combine(app, src)));

        var theme = File.ReadAllText(Path.Combine(app, "Services", "ThemeManager.cs"));
        var typography = File.ReadAllText(Path.Combine(app, "Services", "TypographyManager.cs"));
        foreach (Match m in Regex.Matches(theme, @"""([A-Za-z0-9]+(?:Color|Brush))""")) scan.ManagedKeys.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(typography, @"SetResourceValue\(""([A-Za-z0-9]+)""")) scan.ManagedKeys.Add(m.Groups[1].Value);

        var xamlFiles = Directory.GetFiles(app, "*.xaml", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .OrderBy(p => p, StringComparer.Ordinal).ToList();
        var keyFiles = new Dictionary<string, List<string>>();

        foreach (var path in xamlFiles)
        {
            var rel = Rel(path);
            var raw = File.ReadAllText(path);
            var text = StripComments(raw);
            var lines = raw.Split('\n');
            bool isColors = rel.EndsWith("Themes/Colors.xaml", StringComparison.Ordinal);
            bool isTypography = rel.EndsWith("Themes/Typography.xaml", StringComparison.Ordinal);
            bool isGlobal = scan.GlobalDictionaries.Contains(rel);
            void Add(string rule, int index)
            {
                var line = LineOf(text, index);
                scan.Ratchet.Add(new Site(rule, rel, line, Normalise(lines[line - 1])));
            }

            if (!isTypography)
            {
                foreach (Match m in FontSizeAttrRx.Matches(text)) Add("font-size-literal", m.Index);
                foreach (Match m in FontSizeSetterRx.Matches(text)) Add("font-size-literal", m.Index);
            }
            if (!isColors)
            {
                foreach (Match m in HexRx.Matches(text)) Add("hex-color", m.Index);
                foreach (Match m in NamedColorAttrRx.Matches(text))
                    if (MediaColorNames.Contains(m.Groups[1].Value)) Add("named-color", m.Index);
                foreach (Match m in NamedColorSetterRx.Matches(text))
                    if (MediaColorNames.Contains(m.Groups[1].Value)) Add("named-color", m.Index);
            }
            foreach (Match m in ThinWeightXamlRx.Matches(text))
                scan.ZeroToleranceViolations.Add($"thin-weight {rel}:{LineOf(text, m.Index)} {m.Groups[1].Value}");
            if (!isColors)
                foreach (Match m in StaticRefRx.Matches(text))
                {
                    var key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (scan.ManagedKeys.Contains(key))
                        scan.ZeroToleranceViolations.Add($"static-managed-ref {rel}:{LineOf(text, m.Index)} {key} (theme/typography switching requires DynamicResource)");
                }
            foreach (Match m in KeyRx.Matches(text))
            {
                var key = m.Groups[1].Value;
                if (isGlobal)
                {
                    if (!keyFiles.TryGetValue(key, out var files)) keyFiles[key] = files = new List<string>();
                    if (!files.Contains(rel)) files.Add(rel);
                }
                else if (scan.ManagedKeys.Contains(key))
                {
                    scan.ZeroToleranceViolations.Add($"managed-key-local-definition {rel}:{LineOf(text, m.Index)} {key} (a local copy would not follow theme or text-size changes)");
                }
            }
        }

        foreach (var (key, files) in keyFiles.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (scan.ManagedKeys.Contains(key)) scan.ManagedKeyGlobalDefinitions[key] = files;
            if (files.Count > 1)
            {
                var ordered = files.OrderBy(f => scan.GlobalDictionaries.IndexOf(f)).ToList();
                scan.Ratchet.Add(new Site("duplicate-key", "(global dictionaries)", 0, $"{key} | {string.Join(" > ", ordered)}"));
            }
        }
        foreach (var (key, files) in scan.ManagedKeyGlobalDefinitions)
            if (files.Count > 1 && !IntentionalManagedOverrides.ContainsKey(key))
                scan.ZeroToleranceViolations.Add($"managed-key-duplicate {key} defined in {string.Join(", ", files)}");

        foreach (var path in Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                     .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                                 !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Rel(path);
            var text = File.ReadAllText(path);
            var lines = text.Split('\n');
            foreach (Match m in Regex.Matches(text, @"\bMessageBox\.Show\("))
            {
                var line = LineOf(text, m.Index);
                // The call often spans lines: identify it by the call line plus the next non-empty line.
                var next = lines.Skip(line).Select(Normalise).FirstOrDefault(l => l.Length > 0) ?? "";
                scan.Ratchet.Add(new Site("message-box", rel, line, Normalise(lines[line - 1]) + " ⏎ " + next));
            }
            foreach (Match m in ThinWeightCsRx.Matches(text))
                scan.ZeroToleranceViolations.Add($"thin-weight {rel}:{LineOf(text, m.Index)} {m.Groups[1].Value}");
        }
        return scan;
    }

    internal static Baseline LoadBaseline(string root)
    {
        var path = Path.Combine(root, BaselineFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<Baseline>(File.ReadAllText(path), Json)! : new Baseline();
    }

    static (string Rule, string File, string Identity) KeyOf(Site s) => (s.Rule, s.File, s.Identity);
    static (string Rule, string File, string Identity) KeyOf(BaselineEntry e) => (e.Rule, e.File, e.Identity);

    // Compares a scan against the baseline. Returns human-readable failures (empty = pass).
    internal static List<string> Compare(Scan scan, Baseline baseline)
    {
        var failures = new List<string>();
        var found = scan.Ratchet.GroupBy(KeyOf).ToDictionary(g => g.Key, g => g.ToList());
        var expected = baseline.Entries.ToDictionary(KeyOf, e => e);

        foreach (var (key, sites) in found.OrderBy(k => k.Key.File).ThenBy(k => k.Value[0].Line))
        {
            expected.TryGetValue(key, out var entry);
            var allowed = entry?.Count ?? 0;
            if (sites.Count > allowed)
                failures.Add($"NEW {key.Rule} {key.File}:{string.Join(",", sites.Select(s => s.Line))} " +
                             $"({sites.Count} found, {allowed} baselined): {Trim(key.Identity)}");
        }
        foreach (var (key, entry) in expected)
        {
            var count = found.TryGetValue(key, out var sites) ? sites.Count : 0;
            if (count < entry.Count)
                failures.Add($"STALE baseline {key.Rule} {key.File} ({entry.Count} baselined, {count} found; " +
                             $"remove fixed sites from the baseline): {Trim(key.Identity)}");
            if (!baseline.Categories.ContainsKey(entry.Category) || entry.Category == "unreviewed")
                failures.Add($"UNREVIEWED baseline {key.Rule} {key.File}: category '{entry.Category}' must be a documented category with a note: {Trim(key.Identity)}");
            if (!RatchetRules.Contains(entry.Rule))
                failures.Add($"INVALID baseline rule '{entry.Rule}' cannot be baselined: {Trim(key.Identity)}");
        }
        return failures;
    }

    static string Trim(string s) => s.Length <= 160 ? s : s[..157] + "...";

    // Writes the baseline from the current scan. Existing categories and notes are preserved; new sites get
    // "unreviewed", which Compare rejects until a reviewer documents them. Never used by the test run.
    internal static string UpdateBaseline(string root, Scan scan, Func<Site, string, string> categorise)
    {
        var old = LoadBaseline(root);
        var previous = old.Entries.ToDictionary(KeyOf, e => e);
        var entries = new List<BaselineEntry>();
        int added = 0, kept = 0;
        foreach (var g in scan.Ratchet.GroupBy(KeyOf).OrderBy(g => g.Key.Rule).ThenBy(g => g.Key.File).ThenBy(g => g.First().Line))
        {
            if (previous.TryGetValue(g.Key, out var e)) { e.Count = g.Count(); entries.Add(e); kept++; continue; }
            var first = g.First();
            entries.Add(new BaselineEntry
            {
                Rule = g.Key.Rule, File = g.Key.File, Identity = g.Key.Identity, Count = g.Count(),
                Category = categorise(first, root)
            });
            added++;
        }
        old.Entries = entries;
        File.WriteAllText(Path.Combine(root, BaselineFile), JsonSerializer.Serialize(old, Json) + Environment.NewLine);
        return $"baseline written: {entries.Count} entries ({kept} kept, {added} new, {previous.Count - kept} removed)";
    }
}
