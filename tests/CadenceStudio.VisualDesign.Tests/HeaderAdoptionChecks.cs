using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Shapes;
using Path = System.IO.Path;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

// V1.2b responsive header and global search (TD-05).
// Loads the real MainWindow header source into an unshown generic Window: no App startup, no HWND, no open popup,
// no profile and no playback. Offscreen geometry is layout evidence only; it is not native interaction or
// accessibility acceptance.
//
//   dotnet run -c Release --project tests/CadenceStudio.VisualDesign.Tests -- --header-adoption
//   CADENCE_HEADER_EVIDENCE  directory for geometry JSON and review renders (required by layout/popup/render cases)
//   CADENCE_HEADER_SOURCE    source root to load XAML from (default: this checkout; mutation runs use a copy)
//   CADENCE_HEADER_BASELINE  exact export of the qualified baseline (required by the identity case)
//   CADENCE_HEADER_CASE      run a single case
// The interaction case (c4) hit-tests the real results popup content; it is the offline reproduction of the c3 native
// mouse defect (empty-state overlay), not native acceptance. The keyboard case (c5, TD-13) drives the production search
// keyboard contract with the real results list and real key events; real focus and the open popup remain native.
internal static class HeaderAdoptionChecks
{
    static readonly XNamespace W = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    // Owner-approved V1.2b design targets.
    internal const double SearchMinimum = 320, SearchMaximum = 560, LeadingGap = 34, TrailingGap = 18;
    // A result title or detail line narrower than this cannot show a meaningful phrase at any supported text size.
    internal const double ReadableResultText = 120;
    // Minimum space between the popup heading and its keyboard hint.
    internal const double HeadingGap = 8;
    const double Tolerance = 0.5;

    internal static readonly Size[] Sizes = [new(1260, 720), new(1366, 768), new(1440, 900), new(1920, 1080), new(2560, 1440)];
    internal static readonly string[] Sections = ["Library", "Playlists", "Queue", "Amazon Music", "Settings"];

    // Fixtures copied from MainWindowViewModel; the status-source case proves they equal the source.
    internal static readonly Dictionary<string, string> Subtitles = new()
    {
        ["Library"] = "Browse the indexed library by its real folder hierarchy",
        ["Playlists"] = "Create, import, organize, and export reusable listening paths",
        ["Queue"] = "Search, reorder, remove, save, and control the active playback path",
        ["Settings"] = "Playback, appearance, library, and restore preferences",
        ["Amazon Music"] = "Stream from your Amazon Music account inside Cadence",
    };
    // Synthetic stress subtitle, longer than any real one.
    internal const string LongSubtitle =
        "Browse, filter, compare and organise every indexed album, artist, track and genre across all connected library folders and sources";
    internal static readonly (PlaybackState State, string Text)[] States =
        [(PlaybackState.Stopped, "Ready"), (PlaybackState.Playing, "Playing"), (PlaybackState.Paused, "Paused"), (PlaybackState.Faulted, "Playback error")];

    // Theme-aware semantic indicator resources (ThemeManager). No theme defines an idle or warning state colour,
    // so the idle states use the status pill's own secondary text colour rather than success green.
    internal static readonly Dictionary<PlaybackState, string> IndicatorColor = new()
    {
        [PlaybackState.Playing] = "SuccessColor",
        [PlaybackState.Faulted] = "DangerColor",
        [PlaybackState.Paused] = "TextSecondaryColor",
        [PlaybackState.Stopped] = "TextSecondaryColor",
    };

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    internal static void Run(Action<string, Action> check, string defaultRoot)
    {
        var root = Environment.GetEnvironmentVariable("CADENCE_HEADER_SOURCE") is { Length: > 0 } s ? s : defaultRoot;
        var filter = Environment.GetEnvironmentVariable("CADENCE_HEADER_CASE");
        string[] ids = ["status-source", "panel", "layout", "popup", "indicator", "icon", "type", "focus", "transitions", "behaviour", "identity", "render", "interaction", "keyboard", "window"];
        Require(string.IsNullOrEmpty(filter) || ids.Contains(filter), "Unknown header case selector");
        void Case(string id, string name, Action test) { if (string.IsNullOrEmpty(filter) || filter == id) check("Header " + id + ": " + name, test); }

        Case("status-source", "pill text and section subtitles are the view model's source values; no 'Ready.' status exists", () => StatusSource(defaultRoot));
        Case("panel", "HeaderBarPanel unit: allocation priority, unconstrained measure, stability and validation", Panel);
        Case("layout", "every theme, profile, text size, window size and section keeps a whole, usable, centred search", () => Layout(root));
        Case("popup", "results popup aligns with and matches the search field; results stay readable", () => PopupLayout(root));
        Case("indicator", "status dot follows the playback state, not its text, with theme semantic colours", () => Indicator(root));
        Case("icon", "magnifier is the shared vector search icon inside the field in every theme", () => Icon(root));
        Case("type", "pill and result badge use the typography resources; no thin weights in the header or popup", () => Type(root));
        Case("focus", "keyboard focus shows the theme focus border in every text and focus state; placeholder and Settings behaviour kept", () => Focus(root));
        Case("transitions", "live resize, theme and typography switching reproduce fresh-load geometry", () => Transitions(root));
        Case("behaviour", "search bindings, handlers, commands, result template and theme switcher are preserved", () => Behaviour(root, defaultRoot));
        Case("identity", "only the approved header, icon, view-model, panel, search-keyboard and window-bounds sources differ from the baseline", () => Identity(root));
        Case("render", "review renders of the header and popup in every theme", () => Render(root));
        Case("interaction", "results list receives mouse hit testing, wheel and scroll-bar input", () => Interaction(root));
        Case("keyboard", "search keyboard contract: Down entry, Up/Down navigation, Enter activation, Escape dismissal, Tab/Shift+Tab departure, no window shortcut inside the results", () => SearchKeyboard(root, defaultRoot));
        Case("window", "window minimum size (DPI, work area) and maximised bounds equal the monitor work area on every arrangement", () => WindowBoundsChecks.Run(defaultRoot));
        ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
    }

    // ---------- loading ----------

    static XDocument Source(string root) => XDocument.Load(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml"));

    internal static XElement HeaderElement(XDocument doc)
    {
        var shell = doc.Root!.Elements(W + "Border").Single().Descendants(W + "Grid").Single(e => (string?)e.Attribute("Margin") == "22,18,22,18");
        return shell.Elements(W + "Border").First();
    }

    static readonly Assembly[] WpfAssemblies = [typeof(FrameworkElement).Assembly, typeof(UIElement).Assembly];
    static readonly Dictionary<string, Type?> TypeCache = new();
    static Type? WpfType(string localName)
    {
        if (TypeCache.TryGetValue(localName, out var cached)) return cached;
        string[] spaces = ["System.Windows", "System.Windows.Controls", "System.Windows.Controls.Primitives", "System.Windows.Shapes", "System.Windows.Documents"];
        var type = spaces.SelectMany(ns => WpfAssemblies.Select(a => a.GetType(ns + "." + localName))).FirstOrDefault(t => t is not null);
        return TypeCache[localName] = type;
    }

    // Event handlers belong to MainWindow code-behind, which is never instantiated here.
    static void StripHandlers(XElement root)
    {
        foreach (var el in root.DescendantsAndSelf().Where(e => e.Name.Namespace == W && !e.Name.LocalName.Contains('.')))
        {
            var type = WpfType(el.Name.LocalName);
            if (type is null) continue;
            foreach (var a in el.Attributes().Where(a => a.Name.Namespace == XNamespace.None && !a.Value.StartsWith('{')).ToArray())
                if (type.GetEvent(a.Name.LocalName) is not null) a.Remove();
        }
    }

    static Border Load(XDocument doc, XElement element)
    {
        var copy = new XElement(element);
        foreach (var a in doc.Root!.Attributes().Where(a => a.IsNamespaceDeclaration)) copy.SetAttributeValue(a.Name, a.Value);
        // Compiled XAML names same-assembly CLR namespaces without an assembly; loose XAML needs it (harness only).
        var markup = Regex.Replace(copy.ToString(), @"""clr-namespace:(CadenceStudio\.App[\w.]*)""", @"""clr-namespace:$1;assembly=CadenceStudio""");
        using var text = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(markup));
        return (Border)XamlReader.Load(text, new ParserContext { BaseUri = new Uri("pack://application:,,,/CadenceStudio;component/") });
    }

    // The real window frame: title bar, navigation rail and content shell with only the header row populated.
    static Border LoadFrame(string root)
    {
        var doc = Source(root);
        var frame = new XElement(doc.Root!.Elements(W + "Border").Single());
        var shell = frame.Descendants(W + "Grid").Single(e => (string?)e.Attribute("Margin") == "22,18,22,18");
        var header = shell.Elements(W + "Border").First();
        foreach (var el in shell.Elements().Where(e => e.Name != W + "Grid.RowDefinitions" && e != header).ToArray()) el.Remove();
        StripHandlers(frame);
        return Load(doc, frame);
    }

    static Window Host(FrameworkElement content, object model)
    {
        var host = new Window { Content = content, DataContext = model, FontWeight = FontWeights.Medium };
        host.SetResourceReference(Control.FontFamilyProperty, "AppBodyFontFamily");
        host.SetResourceReference(Control.FontSizeProperty, "AppBodyFontSize");
        return host;
    }

    static void Pump() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    static void Arrange(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height)); element.Arrange(new Rect(0, 0, width, height)); element.UpdateLayout(); Pump(); element.UpdateLayout();
    }

    static void Close(Window host) { host.Content = null; host.Close(); }

    static IEnumerable<T> Descendants<T>(DependencyObject obj) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
        {
            var child = VisualTreeHelper.GetChild(obj, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    static T Ancestor<T>(DependencyObject start, Func<T, bool> accept) where T : DependencyObject
    {
        for (var p = VisualTreeHelper.GetParent(start); p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is T t && accept(t)) return t;
        throw new InvalidOperationException($"No {typeof(T).Name} ancestor");
    }

    static string? BindingPath(DependencyObject d, DependencyProperty p) => BindingOperations.GetBinding(d, p)?.Path?.Path;

    static Rect In(FrameworkElement e, Visual ancestor) => e.TransformToAncestor(ancestor).TransformBounds(new Rect(e.RenderSize));

    static bool Clipped(FrameworkElement e) =>
        LayoutInformation.GetLayoutClip(e) is { } clip && (clip.Bounds.Width + Tolerance < e.ActualWidth || clip.Bounds.Height + Tolerance < e.ActualHeight);

    // Natural width from real TextBlock layout (same formatting mode, rounding and typography) rather than FormattedText,
    // which differs from TextBlock by up to a few DIP and produced false clipping in the first RED run.
    internal static double Natural(TextBlock t)
    {
        var probe = new TextBlock
        {
            Text = t.Text, FontFamily = t.FontFamily, FontSize = t.FontSize, FontWeight = t.FontWeight, FontStyle = t.FontStyle,
            FontStretch = t.FontStretch, Padding = t.Padding, UseLayoutRounding = t.UseLayoutRounding, FlowDirection = t.FlowDirection,
        };
        TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(t));
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    static bool Overlap(Rect a, Rect b) { var i = Rect.Intersect(a, b); return !i.IsEmpty && i.Width > Tolerance && i.Height > Tolerance; }

    static bool Whole(TextBlock t) => t.ActualWidth + Tolerance >= Natural(t) && !Clipped(t);
    static bool Trimmed(TextBlock t) => t.TextTrimming != TextTrimming.None && t.ActualWidth + Tolerance < Natural(t) && !Clipped(t);

    static bool Contains(Rect outer, Rect inner) =>
        inner.Left >= outer.Left - Tolerance && inner.Top >= outer.Top - Tolerance && inner.Right <= outer.Right + Tolerance && inner.Bottom <= outer.Bottom + Tolerance;

    static Rect Inner(Border b, Rect bounds) =>
        new(bounds.Left + b.BorderThickness.Left + b.Padding.Left, bounds.Top + b.BorderThickness.Top + b.Padding.Top,
            Math.Max(0, bounds.Width - b.BorderThickness.Left - b.BorderThickness.Right - b.Padding.Left - b.Padding.Right),
            Math.Max(0, bounds.Height - b.BorderThickness.Top - b.BorderThickness.Bottom - b.Padding.Top - b.Padding.Bottom));

    static Color ColorResource(string key) => (Color)Application.Current.FindResource(key);
    static Color ColorOf(Brush? brush) => brush is SolidColorBrush s ? s.Color : throw new InvalidOperationException("Expected a solid brush, found " + (brush?.GetType().Name ?? "null"));
    static double R(double v) => Math.Round(v, 2);
    static object Box(Rect r) => new { x = R(r.X), y = R(r.Y), w = R(r.Width), h = R(r.Height) };

    static string Evidence(string sub)
    {
        var output = Environment.GetEnvironmentVariable("CADENCE_HEADER_EVIDENCE");
        Require(!string.IsNullOrEmpty(output), "Set CADENCE_HEADER_EVIDENCE for durable geometry/render evidence");
        var dir = Path.Combine(output!, sub); Directory.CreateDirectory(dir); return dir;
    }

    static void Save(FrameworkElement element, string path)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream);
    }

    // ---------- parts ----------

    internal sealed class Parts
    {
        public required Border Frame, Header, Search, Pill;
        public required FrameworkElement Bar, TitleBlock, Magnifier, Trailing;
        public required TextBlock Heading, Subtitle, Placeholder, PillText;
        public required TextBox Input;
        public required Button Clear, Theme;
        public required Ellipse Dot;
        public required Popup Popup;
        public required ListBox Results;
    }

    static Parts Find(Border frame)
    {
        var input = (TextBox)LogicalTreeHelper.FindLogicalNode(frame, "GlobalSearchTextBox");
        var search = Ancestor<Border>(input, b => b.TemplatedParent is null);
        // V1.4: the page header card adopted CadenceCardCornerRadius (12, was 16); located by that token value.
        var header = Ancestor<Border>(search, b => b.TemplatedParent is null && b.CornerRadius.TopLeft == 12);
        var texts = Descendants<TextBlock>(header).Where(t => t.TemplatedParent is null).ToList();
        var heading = texts.Single(t => BindingPath(t, TextBlock.TextProperty) == "ActiveSection");
        var pillText = texts.Single(t => BindingPath(t, TextBlock.TextProperty) == "PlaybackStatusText");
        var pill = Ancestor<Border>(pillText, b => b.TemplatedParent is null);
        var theme = (Button)LogicalTreeHelper.FindLogicalNode(frame, "QuickThemeButton");
        return new Parts
        {
            Frame = frame, Header = header, Search = search, Pill = pill, Input = input,
            Bar = (FrameworkElement)header.Child,
            TitleBlock = (FrameworkElement)VisualTreeHelper.GetParent(heading),
            Magnifier = (FrameworkElement)((Panel)search.Child).Children[0],
            Trailing = (FrameworkElement)VisualTreeHelper.GetParent(theme),
            Heading = heading,
            Subtitle = texts.Single(t => BindingPath(t, TextBlock.TextProperty) == "SectionSubtitle"),
            Placeholder = texts.Single(t => t.Text.StartsWith("Search albums", StringComparison.Ordinal)),
            PillText = pillText,
            Clear = Descendants<Button>(search).Single(b => b.TemplatedParent is null && (string?)b.ToolTip == "Clear global search"),
            Theme = theme,
            Dot = Descendants<Ellipse>(pill).Single(),
            Popup = (Popup)LogicalTreeHelper.FindLogicalNode(frame, "GlobalSearchPopup"),
            Results = (ListBox)LogicalTreeHelper.FindLogicalNode(frame, "GlobalSearchResultsList"),
        };
    }

    // ---------- fixture model ----------

    public sealed class HeaderModel : INotifyPropertyChanged
    {
        string _section = "Library", _subtitle = Subtitles["Library"], _search = "", _status = "Ready";
        PlaybackState _state = PlaybackState.Stopped;
        public event PropertyChangedEventHandler? PropertyChanged;
        void Raise(params string[] names) { foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n)); }
        public string ActiveSection
        {
            get => _section;
            set { _section = value; Raise(nameof(ActiveSection), nameof(IsSettingsActive), nameof(IsLibraryActive), nameof(IsPlaylistsActive), nameof(IsQueueActive), nameof(IsAmazonMusicActive)); }
        }
        public string SectionSubtitle { get => _subtitle; set { _subtitle = value; Raise(nameof(SectionSubtitle)); } }
        public bool IsSettingsActive => _section == "Settings";
        public bool IsLibraryActive => _section == "Library";
        public bool IsPlaylistsActive => _section == "Playlists";
        public bool IsQueueActive => _section == "Queue";
        public bool IsAmazonMusicActive => _section == "Amazon Music";
        public string LibrarySearchText { get => _search; set { _search = value; Raise(nameof(LibrarySearchText)); } }
        public string PlaybackStatusText { get => _status; set { _status = value; Raise(nameof(PlaybackStatusText)); } }
        public PlaybackState CurrentPlaybackState { get => _state; set { _state = value; Raise(nameof(CurrentPlaybackState)); } }
        public string ThemeName => "Dark Monochrome";
        public bool IsDarkMonochromeTheme => true;

        public void Set(string section, string? subtitle, PlaybackState state, string search)
        {
            ActiveSection = section; SectionSubtitle = subtitle ?? Subtitles[section];
            CurrentPlaybackState = state; PlaybackStatusText = States.Single(s => s.State == state).Text; LibrarySearchText = search;
        }
    }

    // Realistic result shapes (MainWindowViewModel.SearchGlobal), lengthened to exercise trimming.
    internal static readonly object[] ResultFixtures =
    [
        new { Kind = "Artist", Title = "Godspeed You! Black Emperor and the Silver Mt. Zion Memorial Orchestra", Subtitle = "Artist match • 214 tracks" },
        new { Kind = "Album", Title = "Lift Your Skinny Fists Like Antennas to Heaven (Remastered Deluxe Edition)", Subtitle = "Album match • Godspeed You! Black Emperor • 4 tracks" },
        new { Kind = "Track", Title = "Storm: Lift Yr. Skinny Fists, Like Antennas to Heaven… / Gathering Storm", Subtitle = "Track match • Godspeed You! Black Emperor • Lift Your Skinny Fists" },
        new { Kind = "Genre", Title = "Post-rock and experimental instrumental crescendo", Subtitle = "Genre match • 1,204 tracks" },
    ];

    // ---------- geometry ----------

    internal sealed record Geometry(
        string Section, double Width, double Search, double SearchVisible, bool SearchShown, bool SearchClipped, double LeftGap, double RightGap,
        double ColumnSlack, bool SubtitleTrimmed, bool SubtitleWhole, double SubtitleNatural, double SubtitleActual, bool HeadingWhole,
        Rect Bar, Rect TitleBlock, Rect SearchBox, Rect Trailing, Rect Magnifier, Rect InputBox, List<string> Errors);

    static Geometry Measure(Parts p, string section, double width, bool textPresent)
    {
        var errors = new List<string>();
        var bar = In(p.Bar, p.Header); var title = In(p.TitleBlock, p.Header); var trailing = In(p.Trailing, p.Header);
        var headerBox = new Rect(0, 0, p.Header.ActualWidth, p.Header.ActualHeight);
        if (Clipped(p.Bar) || !Contains(headerBox, bar)) errors.Add("Header content is clipped or outside the header");

        var headingWhole = Whole(p.Heading) && Contains(bar, In(p.Heading, p.Header));
        if (!headingWhole) errors.Add($"Section title clipped ({R(p.Heading.ActualWidth)} of {R(Natural(p.Heading))})");
        var natural = Natural(p.Subtitle); var subtitleWhole = Whole(p.Subtitle); var trimmed = Trimmed(p.Subtitle);
        if (!subtitleWhole && !trimmed) errors.Add($"Subtitle hard-clipped ({R(p.Subtitle.ActualWidth)} of {R(natural)})");
        if (trimmed && p.Subtitle.TextTrimming != TextTrimming.CharacterEllipsis) errors.Add("Trimmed subtitle has no character ellipsis");
        if (trimmed && !Equals(p.Subtitle.ToolTip, p.Subtitle.Text)) errors.Add("Trimmed subtitle does not expose the complete text as its tooltip");
        if (p.Subtitle.TextWrapping != TextWrapping.NoWrap || p.Subtitle.Visibility != Visibility.Visible) errors.Add("Subtitle wraps or is hidden");
        if (!Contains(bar, In(p.Subtitle, p.Header))) errors.Add("Subtitle outside the header content");

        foreach (var (name, e) in new (string, FrameworkElement)[] { ("theme switcher", p.Theme), ("status pill", p.Pill) })
            if (Clipped(e) || !Contains(bar, In(e, p.Header))) errors.Add($"Essential {name} is clipped or outside the header");
        if (!Whole(p.PillText)) errors.Add("Status text clipped");

        var shown = p.Search.Visibility == Visibility.Visible && section != "Settings";
        if (section == "Settings" && p.Search.Visibility == Visibility.Visible) errors.Add("Search is not collapsed on Settings");
        var box = shown ? In(p.Search, p.Header) : Rect.Empty;
        double visible = 0, leftGap = double.NaN, rightGap = double.NaN, slack = double.NaN;
        var clipped = shown && Clipped(p.Search);
        Rect magnifier = Rect.Empty, input = Rect.Empty;
        if (shown)
        {
            visible = LayoutInformation.GetLayoutClip(p.Search) is { } clip ? Math.Min(clip.Bounds.Width, p.Search.ActualWidth) : p.Search.ActualWidth;
            if (clipped) errors.Add($"Search field clipped to {R(visible)} of {R(p.Search.ActualWidth)} DIP (borders, corners or magnifier cut)");
            if (!Contains(bar, box)) errors.Add("Search field outside the header content");
            if (visible + Tolerance < SearchMinimum) errors.Add($"Search narrower than the {SearchMinimum}-DIP usable minimum: {R(visible)}");
            if (p.Search.ActualWidth > SearchMaximum + Tolerance) errors.Add($"Search wider than {SearchMaximum}: {R(p.Search.ActualWidth)}");
            leftGap = box.Left - title.Right; rightGap = trailing.Left - box.Right;
            if (leftGap + Tolerance < LeadingGap) errors.Add($"Search overlaps or crowds the title (gap {R(leftGap)} < {LeadingGap})");
            if (rightGap + Tolerance < TrailingGap) errors.Add($"Search overlaps or crowds the actions (gap {R(rightGap)} < {TrailingGap})");
            // The column is the space between the title (plus gap) and the actions (minus gap).
            slack = (trailing.Left - TrailingGap) - (title.Right + LeadingGap) - p.Search.ActualWidth;
            if (p.Search.ActualWidth + Tolerance < SearchMaximum && slack > 1) errors.Add($"Search contracted to {R(p.Search.ActualWidth)} while {R(slack)} DIP of its column is unused");
            if (Math.Abs(leftGap - LeadingGap - (rightGap - TrailingGap)) > 1) errors.Add($"Search not centred in its column (left {R(leftGap - LeadingGap)}, right {R(rightGap - TrailingGap)})");
            // Priority: the subtitle trims only when the search would otherwise drop below its usable minimum.
            if (trimmed && p.Search.ActualWidth > SearchMinimum + Tolerance) errors.Add($"Subtitle trimmed while the search is {R(p.Search.ActualWidth)} (> {SearchMinimum})");

            var inner = Inner(p.Search, box);
            magnifier = In(p.Magnifier, p.Header); input = In(p.Input, p.Header);
            if (Clipped(p.Magnifier) || !Contains(inner, magnifier) || magnifier.Width <= 0) errors.Add("Magnifier clipped or outside the field padding");
            if (Clipped(p.Input) || !Contains(inner, input)) errors.Add("Text input clipped or outside the field padding");
            if (!textPresent && !(Whole(p.Placeholder) || Trimmed(p.Placeholder))) errors.Add("Placeholder hard-clipped");
            if (textPresent && (Clipped(p.Clear) || !Contains(inner, In(p.Clear, p.Header)))) errors.Add("Clear button clipped or outside the field");
        }
        return new Geometry(section, width, shown ? p.Search.ActualWidth : 0, visible, shown, clipped, leftGap, rightGap, slack, trimmed, subtitleWhole,
            natural, p.Subtitle.ActualWidth, headingWhole, bar, title, box, trailing, magnifier, input, errors);
    }

    static object Json(Geometry g) => new
    {
        section = g.Section, width = g.Width, search = R(g.Search), searchVisible = R(g.SearchVisible), searchShown = g.SearchShown, searchClipped = g.SearchClipped,
        leftGap = double.IsNaN(g.LeftGap) ? (double?)null : R(g.LeftGap), rightGap = double.IsNaN(g.RightGap) ? (double?)null : R(g.RightGap),
        columnSlack = double.IsNaN(g.ColumnSlack) ? (double?)null : R(g.ColumnSlack),
        subtitleTrimmed = g.SubtitleTrimmed, subtitleWhole = g.SubtitleWhole, subtitleNatural = R(g.SubtitleNatural), subtitleActual = R(g.SubtitleActual),
        headingWhole = g.HeadingWhole, bar = Box(g.Bar), titleBlock = Box(g.TitleBlock), searchBox = g.SearchShown ? Box(g.SearchBox) : null,
        trailing = Box(g.Trailing), magnifier = g.SearchShown ? Box(g.Magnifier) : null, input = g.SearchShown ? Box(g.InputBox) : null, errors = g.Errors
    };

    static IEnumerable<(AppTheme Theme, TypographyProfile Profile, TextScale Scale)> Combinations() =>
        from t in Enum.GetValues<AppTheme>() from p in Enum.GetValues<TypographyProfile>() from s in Enum.GetValues<TextScale>() select (t, p, s);

    static void Layout(string root)
    {
        var dir = Evidence("layout"); var results = new List<object>(); var failures = new List<string>();
        foreach (var (theme, profile, scale) in Combinations())
        {
            ThemeManager.Apply(theme); TypographyManager.Apply(profile, scale);
            foreach (var section in Sections.Append("Long"))
            foreach (var size in Sizes)
            foreach (var textPresent in section == "Library" ? new[] { false, true } : new[] { false })
            {
                var model = new HeaderModel(); var real = section == "Long" ? "Library" : section;
                model.Set(real, section == "Long" ? LongSubtitle : null, PlaybackState.Faulted, textPresent ? "godspeed" : "");
                var frame = LoadFrame(root); var host = Host(frame, model); Arrange(frame, size.Width, size.Height);
                var g = Measure(Find(frame), real, size.Width, textPresent);
                var id = $"{theme}/{profile}/{scale}/{section}/{size.Width}x{size.Height}/{(textPresent ? "text" : "empty")}";
                results.Add(new { id, theme = theme.ToString(), profile = profile.ToString(), scale = scale.ToString(), fixture = section, height = size.Height, textPresent, geometry = Json(g) });
                failures.AddRange(g.Errors.Select(e => id + ": " + e));
                Close(host);
            }
        }
        File.WriteAllText(Path.Combine(dir, "header-geometry.json"), JsonSerializer.Serialize(new { cases = results.Count, failures = failures.Count, results }, JsonOptions));
        Require(failures.Count == 0, $"{failures.Count} header layout violations in {results.Count} cases; first: " + Environment.NewLine + string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- popup ----------

    internal sealed record PopupGeometry(double Width, double SearchWidth, double LeftOffset, double TopGap, double RightInWindow, List<string> Errors, object Detail);

    static PopupGeometry MeasurePopup(Parts p, double windowWidth)
    {
        var errors = new List<string>();
        p.Results.ItemsSource = ResultFixtures;
        var child = (FrameworkElement)p.Popup.Child;
        child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout(); Pump(); child.UpdateLayout();
        var search = In(p.Search, p.Frame);
        var target = (FrameworkElement)p.Popup.PlacementTarget;
        Require(p.Popup.Placement == PlacementMode.Bottom, "Popup placement is no longer Bottom");
        var anchor = In(target, p.Frame);
        var left = anchor.Left + p.Popup.HorizontalOffset; var top = anchor.Bottom + p.Popup.VerticalOffset;
        var width = child.ActualWidth;
        if (Math.Abs(width - search.Width) > Tolerance) errors.Add($"Popup width {R(width)} does not match the search field {R(search.Width)}");
        if (Math.Abs(left - search.Left) > Tolerance) errors.Add($"Popup left edge {R(left - search.Left)} DIP from the search field");
        if (top + Tolerance < search.Bottom) errors.Add("Popup covers the search field");
        if (left + width > windowWidth + Tolerance) errors.Add("Popup extends past the window");

        var box = new Rect(0, 0, child.ActualWidth, child.ActualHeight);
        // Proxy validity: the detached popup child must inherit the window typography as PopupRoot does natively.
        if (!Equals(p.Results.FontFamily, Application.Current.FindResource("AppBodyFontFamily")) || p.Results.FontSize != (double)Application.Current.FindResource("AppBodyFontSize"))
            throw new InvalidOperationException("Popup content did not inherit the window typography; offscreen popup geometry would be invalid");
        var viewer = Descendants<ScrollViewer>(p.Results).First();
        var viewport = In(Descendants<ScrollContentPresenter>(viewer).First(), child);
        if (viewer.ExtentWidth > viewer.ViewportWidth + Tolerance) errors.Add($"Results scroll horizontally ({R(viewer.ExtentWidth)} > {R(viewer.ViewportWidth)}); text does not trim");
        var texts = Descendants<TextBlock>(child).Where(t => t.Visibility == Visibility.Visible && IsShown(t, child)).ToList();
        var label = texts.Single(t => t.Text == "SEARCH RESULTS"); var hint = texts.Single(t => t.Text.StartsWith("↑↓", StringComparison.Ordinal));
        foreach (var t in new[] { label, hint })
            if (!(Whole(t) || Trimmed(t)) || !Contains(box, In(t, child))) errors.Add($"Popup heading text '{t.Text}' clipped");
        if (Overlap(In(label, child), In(hint, child))) errors.Add("Popup heading texts overlap");
        // The hint's text starts at its box edge (left-aligned TextBlock): require a visible gap after the heading.
        var headingGap = In(hint, child).Left - In(label, child).Right;
        if (headingGap + Tolerance < HeadingGap) errors.Add($"Popup heading and hint touch (gap {R(headingGap)} < {HeadingGap})");
        var rows = new List<object>();
        for (var i = 0; i < ResultFixtures.Length; i++)
        {
            var item = (ListBoxItem?)p.Results.ItemContainerGenerator.ContainerFromIndex(i);
            if (item is null || item.ActualHeight <= 0) { errors.Add($"Result {i} not realised"); continue; }
            // DataTemplate content has the ContentPresenter as its TemplatedParent.
            var row = Descendants<Border>(item).First(b => b.TemplatedParent is ContentPresenter);
            var rowBox = In(row, child);
            // Rows below the 370-DIP list height are scrolled, not clipped: judge horizontal fit only for those.
            if (rowBox.Top >= viewport.Bottom - Tolerance) continue;
            if (rowBox.Left < viewport.Left - Tolerance || rowBox.Right > viewport.Right + Tolerance) errors.Add($"Result {i} wider than the visible list ({R(rowBox.Right - viewport.Left)} > {R(viewport.Width)})");
            var rowTexts = Descendants<TextBlock>(row).ToList();
            var badgeText = rowTexts.Single(t => BindingPath(t, TextBlock.TextProperty) == "Kind");
            var badge = Ancestor<Border>(badgeText, b => b.TemplatedParent is ContentPresenter);
            var titleText = rowTexts.Single(t => BindingPath(t, TextBlock.TextProperty) == "Title");
            var detail = rowTexts.Single(t => BindingPath(t, TextBlock.TextProperty) == "Subtitle");
            var play = rowTexts.Single(t => t.Text == "▶");
            if (!Whole(badgeText) || !Contains(Inner(badge, In(badge, child)), In(badgeText, child))) errors.Add($"Result badge '{badgeText.Text}' clipped ({R(badgeText.ActualWidth)} of {R(Natural(badgeText))})");
            foreach (var t in new[] { titleText, detail })
            {
                if (!(Whole(t) || Trimmed(t))) errors.Add($"Result text hard-clipped: {t.Text}");
                if (t.ActualWidth + Tolerance < Math.Min(ReadableResultText, Natural(t))) errors.Add($"Result text narrower than {ReadableResultText} DIP: {R(t.ActualWidth)}");
            }
            var playBox = In(play, child);
            if (!Contains(rowBox, playBox) || !Whole(play) || playBox.Right > viewport.Right + Tolerance) errors.Add("Result play mark clipped");
            rows.Add(new { row = Box(rowBox), viewport = Box(viewport), kind = badgeText.Text, badge = Box(In(badge, child)), title = R(titleText.ActualWidth), titleNatural = R(Natural(titleText)), detail = R(detail.ActualWidth) });
        }
        // Empty state (no results) must stay readable at the same width.
        p.Results.ItemsSource = Array.Empty<object>(); child.UpdateLayout(); Pump(); child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout();
        var empty = Descendants<TextBlock>(child).Single(t => t.Text.StartsWith("No matching", StringComparison.Ordinal));
        var emptyBox = In(empty, child);
        if (empty.Visibility != Visibility.Visible) errors.Add("Empty-results text not shown");
        else if (Clipped(empty) || !Contains(new Rect(0, 0, child.ActualWidth, child.ActualHeight), emptyBox) || (empty.TextWrapping == TextWrapping.NoWrap && !Whole(empty)))
            errors.Add($"Empty-results text clipped ({R(empty.ActualWidth)} of {R(Natural(empty))})");
        p.Results.ItemsSource = ResultFixtures;
        return new PopupGeometry(width, search.Width, left - search.Left, top - search.Bottom, left + width, errors,
            new { width = R(width), searchWidth = R(search.Width), leftOffset = R(left - search.Left), topGap = R(top - search.Bottom), right = R(left + width), rows, emptyText = Box(emptyBox) });
    }

    static bool IsShown(DependencyObject d, DependencyObject stop)
    {
        for (var x = d; x is not null && x != stop; x = VisualTreeHelper.GetParent(x))
            if (x is UIElement u && u.Visibility != Visibility.Visible) return false;
        return true;
    }

    static void PopupLayout(string root)
    {
        var dir = Evidence("popup"); var results = new List<object>(); var failures = new List<string>();
        foreach (var (theme, profile, scale) in Combinations())
        foreach (var size in Sizes)
        foreach (var section in new[] { "Library", "Queue", "Long" })
        {
            ThemeManager.Apply(theme); TypographyManager.Apply(profile, scale);
            var model = new HeaderModel(); var real = section == "Long" ? "Library" : section;
            model.Set(real, section == "Long" ? LongSubtitle : null, PlaybackState.Playing, "godspeed");
            var frame = LoadFrame(root); var host = Host(frame, model); Arrange(frame, size.Width, size.Height);
            var g = MeasurePopup(Find(frame), size.Width);
            var id = $"{theme}/{profile}/{scale}/{section}/{size.Width}x{size.Height}";
            results.Add(new { id, geometry = g.Detail, errors = g.Errors });
            failures.AddRange(g.Errors.Select(e => id + ": " + e));
            Close(host);
        }
        File.WriteAllText(Path.Combine(dir, "popup-geometry.json"), JsonSerializer.Serialize(new { cases = results.Count, failures = failures.Count, results }, JsonOptions));
        Require(failures.Count == 0, $"{failures.Count} popup violations in {results.Count} cases; first: " + Environment.NewLine + string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- results interaction ----------
    // c3 native acceptance: real wheel, hover and click never reached the results list. Reproduced here with real WPF
    // hit testing; no MainWindow, no HWND, no open popup and no focus change: the empty-state Border shares the list's
    // grid cell, is declared after it (on top) and has a Transparent background, which is hit-testable even when its text
    // is collapsed, so it received every mouse event meant for the rows. (The c4 TextBox Down-routing check moved to the
    // keyboard case in c5, when the field's own key handler was replaced by GlobalSearchKeyboard.)

    sealed class ProbeSource : PresentationSource
    {
        Visual? root;
        public override Visual? RootVisual { get => root; set => root = value; }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    // Mouse input targets UIElement.InputHitTest, which is VisualTreeHelper.HitTest with a filter that skips elements
    // (and their children) that are not hit-test visible or not visible. InputHitTest itself needs a shown
    // PresentationSource (IsVisible), which this harness never creates, so the same filter is applied with Visibility.
    // Raw VisualTreeHelper.HitTest ignores IsHitTestVisible and would misreport an overlay that real input passes through.
    static DependencyObject? InputHit(Visual root, Point pt)
    {
        DependencyObject? hit = null;
        VisualTreeHelper.HitTest(root,
            d => d is UIElement u && (!u.IsHitTestVisible || u.Visibility != Visibility.Visible)
                ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
            r => { hit = r.VisualHit; return HitTestResultBehavior.Stop; },
            new PointHitTestParameters(pt));
        return hit;
    }

    static bool OnRoute(DependencyObject? hit, DependencyObject target)
    {
        for (var x = hit; x is not null; x = x is Visual ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x == target) return true;
        return false;
    }

    static void Interaction(string root)
    {
        var doc = Source(root); var failures = new List<string>(); var rows = new List<object>();
        var popup = doc.Descendants(W + "Popup").Single(e => (string?)e.Attribute(X + "Name") == "GlobalSearchPopup");
        var content = new XElement(popup.Elements().Single(e => !e.Name.LocalName.Contains('.')));
        StripHandlers(content);
        object[] fixtures = [.. Enumerable.Range(0, 3).SelectMany(_ => ResultFixtures)];
        foreach (var scale in new[] { TextScale.Standard, TextScale.ExtraLarge })
        {
            ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(TypographyProfile.Cadence, scale);
            var child = Load(doc, content); var host = Host(child, new object());
            child.Width = 404; // the minimum-window field width (the Width binding targets the absent search field)
            var list = Descendants<ListBox>(child).Single(l => l.Name == "GlobalSearchResultsList");
            list.ItemsSource = fixtures;
            child.Measure(new Size(404, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout(); Pump(); child.UpdateLayout();
            var viewer = Descendants<ScrollViewer>(list).First();
            var viewport = In(Descendants<ScrollContentPresenter>(viewer).First(), child);
            Require(viewer.ScrollableHeight > 0, "Fixture does not overflow the results list; wheel routing would be untestable");
            DependencyObject? HitAt(Point pt) => InputHit(child, pt);
            string Name(DependencyObject? d) => d switch
            {
                null => "nothing",
                Border { Child: TextBlock t } when t.Text.StartsWith("No matching", StringComparison.Ordinal) => "the empty-state Border",
                FrameworkElement { Name.Length: > 0 } f => f.GetType().Name + "#" + f.Name,
                _ => d.GetType().Name,
            };
            for (var i = 0; i < fixtures.Length; i++)
            {
                var item = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(i);
                if (item is null || item.ActualHeight <= 0) continue;
                var row = Descendants<Border>(item).First(b => b.TemplatedParent is ContentPresenter);
                var box = In(row, child);
                if (box.Bottom > viewport.Bottom - Tolerance) continue; // judge only rows wholly inside the visible list
                var centre = new Point(box.Left + box.Width / 2, box.Top + box.Height / 2);
                var title = Descendants<TextBlock>(row).Single(t => BindingPath(t, TextBlock.TextProperty) == "Title");
                var titleBox = In(title, child); var onTitle = new Point(titleBox.Left + Math.Min(20, titleBox.Width / 2), titleBox.Top + titleBox.Height / 2);
                foreach (var (where, pt) in new[] { ("centre", centre), ("title", onTitle) })
                {
                    var hit = HitAt(pt);
                    // Click activation is the row Border's MouseLeftButtonUp; selection is the ListBoxItem's; both must be on the route.
                    if (!OnRoute(hit, row) || !OnRoute(hit, item)) failures.Add($"{scale} row {i} {where}: mouse input reaches {Name(hit)}, not the result row");
                }
                rows.Add(new { scale = scale.ToString(), index = i, row = Box(box), hit = Name(HitAt(centre)) });
            }
            if (rows.Count == 0) failures.Add($"{scale}: no visible rows to test");
            // Wheel: routed from the element under the pointer; it scrolls only if the list's ScrollViewer is on that route.
            var wheelAt = new Point(viewport.Left + viewport.Width / 2, viewport.Top + viewport.Height / 2);
            var wheelHit = HitAt(wheelAt);
            var target = wheelHit is null ? null : (UIElement?)(wheelHit as UIElement ?? Ancestor<UIElement>(wheelHit, _ => true));
            var before = viewer.VerticalOffset;
            target?.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.MouseWheelEvent });
            child.UpdateLayout(); Pump(); child.UpdateLayout();
            if (!(viewer.VerticalOffset > before)) failures.Add($"{scale}: wheel over the list reaches {Name(wheelHit)} and does not scroll it (offset {R(before)} -> {R(viewer.VerticalOffset)})");
            // The scroll bar itself must be reachable as well.
            var bar = Descendants<ScrollBar>(viewer).FirstOrDefault(b => b.Orientation == Orientation.Vertical && b.Visibility == Visibility.Visible);
            if (bar is null) failures.Add($"{scale}: vertical scroll bar not shown although the list overflows");
            else
            {
                var bb = In(bar, child); var barHit = HitAt(new Point(bb.Left + bb.Width / 2, bb.Top + bb.Height / 2));
                if (!OnRoute(barHit, bar)) failures.Add($"{scale}: scroll bar input reaches {Name(barHit)}");
            }
            // Empty state stays shown with no results (layout evidence is the popup case); its cell must not swallow input either way.
            list.ItemsSource = Array.Empty<object>(); child.UpdateLayout(); Pump();
            child.Measure(new Size(404, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout();
            var empty = Descendants<TextBlock>(child).Single(t => t.Text.StartsWith("No matching", StringComparison.Ordinal));
            if (empty.Visibility != Visibility.Visible) failures.Add($"{scale}: empty-results text not shown without results");
            Close(host);
        }

        var dir = Evidence("interaction");
        File.WriteAllText(Path.Combine(dir, "interaction.json"), JsonSerializer.Serialize(new { source = root, rows, failures }, JsonOptions));
        Require(failures.Count == 0, $"{failures.Count} interaction violations; first: " + Environment.NewLine + string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- search keyboard contract (c5, TD-13) ----------
    // c4 native acceptance: with keyboard focus on a result ListBoxItem, Up and Down changed the volume by 0.05 and never
    // navigated; Enter and Escape did nothing in the list. Cause: MainWindow_PreviewKeyDown tunnels before the popup's
    // list receives the key, and a ListBoxItem is none of its "interactive controls" (TextBoxBase, PasswordBox, ComboBox,
    // ButtonBase, Selector, Slider), so its single-key shortcuts (Up/Down volume, Space, Left/Right, M, S, R) ran and
    // marked the key handled. The window handler now asks GlobalSearchKeyboard first (ApprovedCodeBehindEdits).
    // This case drives the production GlobalSearchKeyboard with the real results ListBox (popup XAML, handlers stripped),
    // a real TextBox and real KeyEventArgs. Keyboard focus and the popup's open state are modelled (no HWND is created);
    // real focus, the open Popup HwndSource and the end-to-end window wiring remain native acceptance (N5b/N5c).

    internal const string SearchKeyboardType = "CadenceStudio.App.Support.GlobalSearchKeyboard";
    // MainWindow_PreviewKeyDown's unmodified single-key shortcuts; none may run while focus is inside the results.
    static readonly Key[] WindowSingleKeys = [Key.Space, Key.Left, Key.Right, Key.Up, Key.Down, Key.M, Key.S, Key.R];

    static void SearchKeyboard(string root, string defaultRoot)
    {
        var failures = new List<string>(); var steps = new List<object>();
        void Expect(bool ok, string message) { if (!ok) failures.Add(message); }
        var doc = Source(root);

        // 1. Routing: a key pressed on a result row reaches the window's PreviewKeyDown before the list or the row, so the
        //    window handler is the interception point (and, unguarded, the cause). Real WPF routing through the Popup.
        ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
        var popupElement = doc.Descendants(W + "Popup").Single(e => (string?)e.Attribute(X + "Name") == "GlobalSearchPopup");
        XElement PopupContent() { var c = new XElement(popupElement.Elements().Single(e => !e.Name.LocalName.Contains('.'))); StripHandlers(c); return c; }
        {
            var child = Load(doc, PopupContent());
            var list = Descendants<ListBox>(child).Single(l => l.Name == "GlobalSearchResultsList");
            var popup = new Popup { Child = child };
            var probeHost = new Window { Content = new Grid { Children = { popup } } };
            list.ItemsSource = SearchFixtures(3);
            child.Width = 404; child.Measure(new Size(404, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout(); Pump();
            var item = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(0) ?? throw new InvalidOperationException("Routing probe: result row not realised");
            var order = new List<string>();
            probeHost.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, _) => order.Add("window")), true);
            list.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, _) => order.Add("list")), true);
            item.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, _) => order.Add("row")), true);
            item.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new ProbeSource { RootVisual = child }, 0, Key.Down) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Expect(order.SequenceEqual(["window", "list", "row"]), $"Routing probe: PreviewKeyDown order from a result row is [{string.Join(", ", order)}], not [window, list, row]");
            steps.Add(new { step = "routing", order });
            popup.Child = null; probeHost.Content = null; probeHost.Close();
        }

        // 2. Contract behaviour with the production type.
        var type = typeof(CadenceStudio.App.App).Assembly.GetType(SearchKeyboardType);
        if (type is null)
        {
            failures.Add($"{SearchKeyboardType} does not exist: there is no search-popup keyboard contract, so MainWindow_PreviewKeyDown's single-key shortcuts own Up/Down/Space/Left/Right/M/S/R while a result row has focus");
        }
        else
        {
            var owns = type.GetMethod("OwnsKey", [typeof(KeyEventArgs), typeof(ModifierKeys)]) ?? throw new InvalidOperationException("GlobalSearchKeyboard.OwnsKey(KeyEventArgs, ModifierKeys) not found");
            var boxElement = new XElement(doc.Descendants(W + "TextBox").Single(e => (string?)e.Attribute(X + "Name") == "GlobalSearchTextBox")); StripHandlers(boxElement);
            foreach (var count in new[] { 12, 1, 0 })
                ContractScenario(type, owns, doc, PopupContent(), boxElement, count, Expect, steps);
        }

        // 3. Wiring (source): the window handler consults the contract after its modifier shortcuts and before its Escape
        //    and single-key shortcuts; the exact text is bound by the behaviour case (ApprovedCodeBehindEdits).
        var code = File.ReadAllText(Path.Combine(defaultRoot, "src/CadenceStudio.App/MainWindow.xaml.cs")).Replace("\r\n", "\n");
        var start = code.IndexOf("    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)\n", StringComparison.Ordinal);
        var end = start < 0 ? -1 : code.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        if (start < 0 || end < 0) failures.Add("MainWindow_PreviewKeyDown not found");
        else
        {
            var body = code[start..end];
            // Whole lines at method-body indentation (the Ctrl block's nested "switch (e.Key)" is indented further).
            int At(string lines) => body.IndexOf("\n" + lines, StringComparison.Ordinal);
            var call = At("        if (_globalSearchKeyboard.OwnsKey(e, modifiers))\n        {\n            return;\n        }\n");
            var ctrl = At("        if (modifiers == ModifierKeys.Control)\n");
            var escape = At("        if (e.Key == Key.Escape && IsTextEntryFocused())\n");
            var single = At("        switch (e.Key)\n");
            Expect(call >= 0, "MainWindow_PreviewKeyDown does not consult GlobalSearchKeyboard.OwnsKey before its own shortcuts");
            if (call >= 0) Expect(ctrl >= 0 && call > ctrl && call < escape && call < single,
                $"GlobalSearchKeyboard.OwnsKey is consulted out of order (ctrl {ctrl}, contract {call}, escape {escape}, single-key {single})");
            Expect(code.Contains("            ActivateGlobalSearchResult);\n", StringComparison.Ordinal) && code.Contains("        ActivateGlobalSearchResult(result);\n", StringComparison.Ordinal),
                "Enter and mouse click do not share ActivateGlobalSearchResult");
        }

        if (Environment.GetEnvironmentVariable("CADENCE_HEADER_EVIDENCE") is { Length: > 0 })
            File.WriteAllText(Path.Combine(Evidence("keyboard"), "keyboard.json"), JsonSerializer.Serialize(new { source = root, steps, failures }, JsonOptions));
        Require(failures.Count == 0, $"{failures.Count} keyboard violations; first: " + Environment.NewLine + string.Join(Environment.NewLine, failures.Take(12)));
    }

    static CadenceStudio.App.ViewModels.GlobalSearchResult[] SearchFixtures(int count) =>
        [.. Enumerable.Range(0, count).Select(i =>
        {
            var shape = ResultFixtures[i % ResultFixtures.Length];
            string Prop(string name) => (string)shape.GetType().GetProperty(name)!.GetValue(shape)!;
            return new CadenceStudio.App.ViewModels.GlobalSearchResult(Prop("Kind"), $"{Prop("Title")} {i}", Prop("Subtitle"),
                new CadenceStudio.Core.Models.Track { FilePath = $@"C:\fixture\result-{i:00}.flac", Title = $"Fixture {i}" });
        })];

    static void ContractScenario(Type type, MethodInfo owns, XDocument doc, XElement popupContent, XElement boxElement, int count,
        Action<bool, string> expect, List<object> steps)
    {
        var child = Load(doc, popupContent); var host = Host(child, new object());
        var list = Descendants<ListBox>(child).Single(l => l.Name == "GlobalSearchResultsList");
        var fixtures = SearchFixtures(count); list.ItemsSource = fixtures;
        child.Width = 404; child.Measure(new Size(404, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout(); Pump();
        var wrapper = Load(doc, new XElement(W + "Border", boxElement)); var fieldHost = Host(wrapper, new object()); Arrange(wrapper, 404, 40);
        var field = Descendants<TextBox>(wrapper).Single(); field.Text = "ze"; field.CaretIndex = 1;
        var other = new Button(); // any control outside the search interaction (for example the transport)

        IInputElement? focused = field; var open = true; var closes = 0; var activated = new List<CadenceStudio.App.ViewModels.GlobalSearchResult>();
        // c6 (TD-13) focus-departure model. The tab stops before and after the field, and the window itself (focus released
        // with no element restored), stand for MainWindow's elements; native acceptance verifies the real tab order.
        var before = new Button(); var after = new Button(); var window = new Grid();
        var fieldAvailable = true;        // false: the field cannot take focus (hidden, e.g. Settings; review-c5 O-4)
        var moveResult = true;            // false: no tab stop outside the field in that direction
        var moveLandsInResults = false;   // true: tab navigation from the field lands on a result row
        var moves = new List<FocusNavigationDirection>(); var released = 0;
        IInputElement Row0() => list.ItemContainerGenerator.ContainerFromIndex(0) as IInputElement ?? list;
        var focusModel = (Func<IInputElement, bool>)(e =>
        {
            // Models MainWindow's GlobalSearchTextBox_GotKeyboardFocus -> TextChanged: focus arriving at the field reopens
            // the popup whenever the field holds 2+ characters (review-c5 F-01), so a dismissal ordered before the
            // focus return is observed as a popup left open, as it would be natively. An unavailable field refuses focus
            // (UIElement.Focus returns false and keyboard focus stays where it was).
            if (ReferenceEquals(e, field) && !fieldAvailable) return false;
            var gained = ReferenceEquals(e, field) && !ReferenceEquals(focused, field);
            focused = e;
            if (gained) open = field.Text.Trim().Length >= 2;
            return true;
        });
        var moveModel = (Func<FocusNavigationDirection, bool>)(direction =>
        {
            moves.Add(direction);
            if (!moveResult) return false;
            focused = moveLandsInResults ? Row0() : direction == FocusNavigationDirection.Previous ? before : after;
            return true;
        });
        var releaseModel = (Action)(() => { released++; focused = window; });
        var ctor = type.GetConstructors().SingleOrDefault(c => c.GetParameters().Length == 9);
        if (ctor is null)
            expect(false, $"{count} results: GlobalSearchKeyboard has no focus-departure collaborators (move focus from the field, release focus to the window): Tab/Shift+Tab cannot leave the results and Escape cannot leave the field");
        object[] common = [field, list, (Func<bool>)(() => open), (Action)(() => { open = false; closes++; }),
            (Action<CadenceStudio.App.ViewModels.GlobalSearchResult>)activated.Add, (Func<IInputElement?>)(() => focused), focusModel];
        var keyboard = ctor is not null ? ctor.Invoke([.. common, moveModel, releaseModel]) : Activator.CreateInstance(type, common)!;
        var source = new ProbeSource { RootVisual = child };
        string Where() => focused == field ? "field" : focused == list ? "list" : focused == other ? "other" : focused == before ? "before" : focused == after ? "after"
            : focused == window ? "window" : focused is ListBoxItem item ? "row " + list.ItemContainerGenerator.IndexFromContainer(item) : "nothing";
        (bool Owned, bool Handled) Press(Key key, ModifierKeys modifiers = ModifierKeys.None)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            var owned = (bool)owns.Invoke(keyboard, [e, modifiers])!;
            Pump();
            steps.Add(new { results = count, key = key.ToString(), modifiers = modifiers.ToString(), owned, handled = e.Handled, focus = Where(), selected = list.SelectedIndex, open, closes, activated = activated.Count });
            return (owned, e.Handled);
        }
        void Step(Key key, string context, bool owned, bool handled, string focus, int selected, bool isOpen, ModifierKeys modifiers = ModifierKeys.None)
        {
            var start = (closes, activated.Count, field.Text, open);
            var r = Press(key, modifiers);
            var id = $"{count} results, {context}, {(modifiers == ModifierKeys.None ? "" : modifiers + "+")}{key}";
            expect(r.Owned == owned, $"{id}: owned {r.Owned}, expected {owned}");
            expect(r.Handled == handled, $"{id}: handled {r.Handled}, expected {handled}");
            expect(Where() == focus, $"{id}: focus on {Where()}, expected {focus}");
            expect(list.SelectedIndex == selected, $"{id}: selected {list.SelectedIndex}, expected {selected}");
            expect(open == isOpen, $"{id}: popup open {open}, expected {isOpen}");
            expect(field.Text == start.Text, $"{id}: search text changed to '{field.Text}'");
            if (key != Key.Enter) expect(activated.Count == start.Count, $"{id}: a result was activated (unintended playback)");
            // A step that ends with the popup closed after it was open dismissed it exactly once; any other step not at all.
            var dismissals = start.open && !isOpen ? 1 : 0;
            expect(closes == start.closes + dismissals, $"{id}: popup dismissed {closes - start.closes} times, expected {dismissals}");
        }
        string Row(int i) => "row " + i;
        var last = count - 1;

        // Outside the search interaction every key stays with the window (global shortcuts, including Up/Down volume).
        focused = other;
        foreach (var key in WindowSingleKeys.Append(Key.Enter).Append(Key.Escape).Append(Key.Tab)) Step(key, "focus elsewhere", false, false, "other", -1, true);
        Step(Key.Tab, "focus elsewhere", false, false, "other", -1, true, ModifierKeys.Shift);
        focused = field;

        if (count == 0)
        {
            // Empty results: Down stays in the field (TextBox caret), Escape still dismisses the popup.
            Step(Key.Down, "field, empty", false, false, "field", -1, true);
            Step(Key.Escape, "field, empty", true, true, "field", -1, false);
            released = 0;
            Step(Key.Escape, "field, empty, popup closed", true, true, "window", -1, false);
            expect(released == 1, "0 results: Escape in the field with the popup closed did not release focus");
        }
        else
        {
            // Text editing keys in the field remain the TextBox's (and the window's existing text-entry guard).
            foreach (var key in new[] { Key.Left, Key.Right, Key.Home, Key.End, Key.Up, Key.Space, Key.Back, Key.A, Key.Enter })
                Step(key, "field", false, false, "field", -1, true);
            // Tab and Shift+Tab in the field are WPF's own navigation (not the search contract's).
            Step(Key.Tab, "field", false, false, "field", -1, true);
            Step(Key.Tab, "field", false, false, "field", -1, true, ModifierKeys.Shift);
            // Down from the field enters the list at the first result; the popup stays open and the text is kept.
            Step(Key.Down, "field", true, true, Row(0), 0, true);
            // Down walks to the last result, then stays (no wrap).
            for (var i = 1; i <= last; i++) Step(Key.Down, "list", true, true, Row(i), i, true);
            Step(Key.Down, "list at the last result", true, true, Row(last), last, true);
            // Up walks back; Up on the first result returns to the field with no selection (Down re-enters at the first).
            for (var i = last - 1; i >= 0; i--) Step(Key.Up, "list", true, true, Row(i), i, true);
            Step(Key.Up, "list at the first result", true, true, "field", -1, true);
            expect(field.CaretIndex == field.Text.Length, $"{count} results: caret not at the end after returning to the field ({field.CaretIndex})");
            Step(Key.Down, "field again", true, true, Row(0), 0, true);
            // No window single-key shortcut may run inside the results: every one is owned. Up/Down navigate (handled);
            // the others are left to the list (selection keys) and never reach the window's play/seek/mute/shuffle/repeat.
            foreach (var key in WindowSingleKeys.Where(k => k is not (Key.Up or Key.Down)))
            {
                var r = Press(key);
                expect(r.Owned, $"{count} results, list, {key}: not owned, so the window's {key} shortcut would run inside the results");
                expect(activated.Count == 0 && closes == 0, $"{count} results, list, {key}: activated or dismissed");
                focused = list.ItemContainerGenerator.ContainerFromIndex(0) as IInputElement ?? list; list.SelectedIndex = 0;
            }
            // Modifier shortcuts (navigation, transport, page search) stay global.
            foreach (var (key, modifiers) in new[] { (Key.F, ModifierKeys.Control), (Key.L, ModifierKeys.Control), (Key.Right, ModifierKeys.Control), (Key.Down, ModifierKeys.Shift) })
            {
                var r = Press(key, modifiers);
                expect(!r.Owned && !r.Handled, $"{count} results, list, {modifiers}+{key}: taken by the search contract instead of the window");
                focused = list.ItemContainerGenerator.ContainerFromIndex(0) as IInputElement ?? list; list.SelectedIndex = 0;
            }
            // Enter activates the selected result once, with the existing activation (the caller closes and clears focus).
            if (count > 1) { Step(Key.Down, "list", true, true, Row(1), 1, true); }
            var chosen = list.SelectedIndex;
            Step(Key.Enter, "list", true, true, Row(chosen), chosen, true);
            expect(activated.Count == 1 && ReferenceEquals(activated[0], fixtures[chosen]), $"{count} results: Enter activated [{string.Join(", ", activated.Select(a => a.Title))}], expected '{fixtures[chosen].Title}'");
            // Enter with focus in the list but no selection activates nothing.
            activated.Clear(); focused = list; list.SelectedIndex = -1;
            Step(Key.Enter, "list without a selection", true, true, "list", -1, true);
            // c6 (TD-13): Tab and Shift+Tab leave the results. The results are the field's transient extension, so focus
            // follows the field's tab order: Tab to the stop after the field, Shift+Tab to the stop before it. The popup is
            // dismissed once, nothing is activated, and focus is not left on a row. (c5b: owned but left to the list, whose
            // Popup focus scope cycled Tab among the rows: k1e/k1f KH.)
            foreach (var (mods, target, direction) in new[] { (ModifierKeys.None, "after", FocusNavigationDirection.Next), (ModifierKeys.Shift, "before", FocusNavigationDirection.Previous) })
            {
                open = true; focused = Row0(); list.SelectedIndex = 0; moves.Clear();
                Step(Key.Tab, "list", true, true, target, 0, false, mods);
                expect(moves.SequenceEqual([direction]), $"{count} results, list, {mods}+Tab: focus moved [{string.Join(", ", moves)}] from the field, expected [{direction}]");
            }
            // No tab stop outside the field, or navigation landing back on a result: focus is released to the window.
            open = true; focused = Row0(); list.SelectedIndex = 0; moveResult = false; released = 0;
            Step(Key.Tab, "list, no tab stop outside the field", true, true, "window", 0, false);
            expect(released == 1, $"{count} results: Tab with no other tab stop released focus {released} times");
            open = true; focused = Row0(); list.SelectedIndex = 0; moveResult = true; moveLandsInResults = true; released = 0;
            Step(Key.Tab, "list, navigation lands in the results", true, true, "window", 0, false);
            expect(released == 1, $"{count} results: Tab landing in the results released focus {released} times");
            moveLandsInResults = false;
            // Tab with Ctrl or Alt (window switching, Ctrl+Tab) is never the search contract's.
            foreach (var mods in new[] { ModifierKeys.Control, ModifierKeys.Alt, ModifierKeys.Control | ModifierKeys.Shift })
            {
                open = true; focused = Row0(); list.SelectedIndex = 0;
                var r = Press(Key.Tab, mods);
                expect(!r.Owned && !r.Handled, $"{count} results, list, {mods}+Tab: taken by the search contract");
            }
            // O-4 (review-c5): the field cannot take focus (hidden) while a row has focus. Escape, and Up on the first
            // row, must not leave keyboard focus on a row of the closing popup: focus is released to the window.
            fieldAvailable = false;
            open = true; focused = Row0(); list.SelectedIndex = 0; released = 0;
            Step(Key.Escape, "list, field unavailable", true, true, "window", 0, false);
            open = true; focused = Row0(); list.SelectedIndex = 0;
            Step(Key.Up, "list at the first result, field unavailable", true, true, "window", -1, false);
            expect(released == 2, $"{count} results: an unavailable field released focus {released} times, expected 2");
            fieldAvailable = true;

            // Escape in the list dismisses the popup and returns focus to the field, keeping the text.
            open = true; closes = 0;
            focused = list.ItemContainerGenerator.ContainerFromIndex(0) as IInputElement ?? list; list.SelectedIndex = 0;
            Step(Key.Escape, "list", true, true, "field", 0, false);
            expect(closes == 1, $"{count} results: Escape in the list closed the popup {closes} times");
            // Escape in the field with the popup open dismisses it and keeps focus and text.
            open = true;
            Step(Key.Escape, "field, popup open", true, true, "field", 0, false);
            // Down with the popup closed is the TextBox's.
            Step(Key.Down, "field, popup closed", false, false, "field", 0, false);
            // c6: a further Escape (popup closed) leaves the field for the window without reopening the popup, the window's
            // own Escape intent for text entry. c5b left this key to the window's branch, whose Window.Focus() restored the
            // field as the window's focused element, so the popup reopened (k1f KF; pre-existing since the baseline).
            released = 0;
            Step(Key.Escape, "field, popup closed", true, true, "window", 0, false);
            expect(released == 1, $"{count} results: Escape in the field with the popup closed released focus {released} times");

            // Focus leaving the results dismisses the popup unless it returns to the field. This drives the handler's own
            // logic; the WPF IsKeyboardFocusWithinChanged subscription that calls it needs real focus (native N5c).
            var leave = type.GetMethod("Results_IsKeyboardFocusWithinChanged", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("GlobalSearchKeyboard focus-leave handler not found");
            void Leave(IInputElement? to, bool wasOpen)
            {
                focused = to; open = wasOpen; closes = 0;
                leave.Invoke(keyboard, [list, new DependencyPropertyChangedEventArgs(UIElement.IsKeyboardFocusWithinProperty, true, false)]);
                steps.Add(new { results = count, focusLeft = to == field ? "field" : to == other ? "other" : "nothing", wasOpen, open, closes });
            }
            Leave(other, true); expect(!open && closes == 1, $"{count} results: focus moving from the results to another control left the popup open");
            Leave(null, true); expect(!open && closes == 1, $"{count} results: focus lost from the results left the popup open");
            Leave(field, true); expect(open && closes == 0, $"{count} results: focus returning from the results to the field dismissed the popup");
            Leave(other, false); expect(closes == 0, $"{count} results: an already closed popup was dismissed again");
            expect(activated.Count == 0, $"{count} results: focus leaving the results activated a result");
        }
        Close(host); Close(fieldHost);
    }

    // ---------- status indicator ----------

    static void Indicator(string root)
    {
        var failures = new List<string>(); var rows = new List<object>();
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            ThemeManager.Apply(theme); TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
            var model = new HeaderModel(); var frame = LoadFrame(root); var host = Host(frame, model); Arrange(frame, 1440, 900);
            var p = Find(frame);
            var pill = ColorOf(p.Pill.Background);
            foreach (var (state, text) in States)
            {
                model.CurrentPlaybackState = state; model.PlaybackStatusText = text; frame.UpdateLayout(); Pump();
                var expected = ColorResource(IndicatorColor[state]); var actual = ColorOf(p.Dot.Fill);
                if (actual != expected) failures.Add($"{theme} {state}: dot {actual} is not {IndicatorColor[state]} {expected}");
                var contrast = WpfDesignChecks.Contrast(actual, pill);
                if (contrast < 3) failures.Add($"{theme} {state}: dot contrast {contrast:0.00} < 3:1 on the pill");
                if (p.PillText.Text != text) failures.Add($"{theme} {state}: pill shows '{p.PillText.Text}'");
                rows.Add(new { theme = theme.ToString(), state = state.ToString(), text, dot = actual.ToString(CultureInfo.InvariantCulture), key = IndicatorColor[state], contrast = Math.Round(contrast, 2) });
            }
            // The state, not the display text, drives the colour: contradicting text must not change the dot.
            model.CurrentPlaybackState = PlaybackState.Faulted; model.PlaybackStatusText = "Playing"; frame.UpdateLayout(); Pump();
            if (ColorOf(p.Dot.Fill) != ColorResource("DangerColor")) failures.Add($"{theme}: dot follows display text instead of playback state");
            model.CurrentPlaybackState = PlaybackState.Playing; model.PlaybackStatusText = "Playback error"; frame.UpdateLayout(); Pump();
            if (ColorOf(p.Dot.Fill) != ColorResource("SuccessColor")) failures.Add($"{theme}: dot follows display text instead of playback state");
            Close(host);
        }
        if (Environment.GetEnvironmentVariable("CADENCE_HEADER_EVIDENCE") is { Length: > 0 })
            File.WriteAllText(Path.Combine(Evidence("indicator"), "indicator.json"), JsonSerializer.Serialize(new { failures, rows }, JsonOptions));
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- icon ----------

    static void Icon(string root)
    {
        var failures = new List<string>();
        Require(Application.Current.TryFindResource("CadenceSearchIconGeometry") is System.Windows.Media.Geometry, "No CadenceSearchIconGeometry vector resource");
        foreach (var theme in Enum.GetValues<AppTheme>())
        foreach (var scale in Enum.GetValues<TextScale>())
        {
            ThemeManager.Apply(theme); TypographyManager.Apply(TypographyProfile.Cadence, scale);
            var model = new HeaderModel(); var frame = LoadFrame(root); var host = Host(frame, model); Arrange(frame, 1260, 720);
            var p = Find(frame);
            if (p.Magnifier is TextBlock t) { failures.Add($"{theme}/{scale}: magnifier is the text glyph '{t.Text}'"); Close(host); continue; }
            if (p.Magnifier is not ContentControl icon || icon.Tag != Application.Current.FindResource("CadenceSearchIconGeometry"))
            { failures.Add($"{theme}/{scale}: magnifier is not a CadenceIcons search geometry"); Close(host); continue; }
            var path = Descendants<System.Windows.Shapes.Path>(icon).ToList();
            if (path.Count == 0 || path.Any(x => x.Data is null)) failures.Add($"{theme}/{scale}: icon template did not render vector paths");
            var color = ColorOf(icon.Foreground);
            if (color != ColorResource("AccentColor")) failures.Add($"{theme}/{scale}: icon colour {color} is not the theme accent");
            var contrast = WpfDesignChecks.Contrast(color, ColorOf(p.Search.Background));
            if (contrast < 3) failures.Add($"{theme}/{scale}: icon contrast {contrast:0.00} < 3:1 on the field");
            var box = In(p.Magnifier, p.Search);
            if (box.Width < 12 || box.Height < 12) failures.Add($"{theme}/{scale}: icon smaller than 12 DIP ({R(box.Width)}x{R(box.Height)})");
            Close(host);
        }
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- typography ----------

    static void Type(string root)
    {
        var failures = new List<string>();
        foreach (var profile in Enum.GetValues<TypographyProfile>())
        foreach (var scale in Enum.GetValues<TextScale>())
        {
            ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(profile, scale);
            var small = (double)Application.Current.FindResource("AppSmallFontSize");
            var model = new HeaderModel(); model.Set("Library", null, PlaybackState.Playing, "godspeed");
            var frame = LoadFrame(root); var host = Host(frame, model); Arrange(frame, 1440, 900);
            var p = Find(frame);
            if (p.PillText.FontSize != small) failures.Add($"{profile}/{scale}: status text {p.PillText.FontSize} is not AppSmallFontSize {small}");
            p.Results.ItemsSource = ResultFixtures;
            var child = (FrameworkElement)p.Popup.Child; child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout(); Pump();
            foreach (var badge in Descendants<TextBlock>(child).Where(t => BindingPath(t, TextBlock.TextProperty) == "Kind"))
                if (badge.FontSize != small) failures.Add($"{profile}/{scale}: result badge {badge.FontSize} is not AppSmallFontSize {small}");
            foreach (var t in Descendants<TextBlock>(p.Header).Concat(Descendants<TextBlock>(child)))
                if (t.FontWeight.ToOpenTypeWeight() < FontWeights.Medium.ToOpenTypeWeight()) failures.Add($"{profile}/{scale}: thin weight {t.FontWeight} on '{t.Text}'");
            Close(host);
        }
        // Source: the two identified literals are gone and the replacements are dynamic (theme/text-size switching).
        var header = HeaderElement(Source(Environment.GetEnvironmentVariable("CADENCE_HEADER_SOURCE") is { Length: > 0 } s ? s : root));
        var pillText = header.Descendants(W + "TextBlock").Single(e => (string?)e.Attribute("Text") == "{Binding PlaybackStatusText}");
        var badgeText = header.Descendants(W + "TextBlock").Single(e => (string?)e.Attribute("Text") == "{Binding Kind}");
        foreach (var (name, e) in new[] { ("status text", pillText), ("result badge", badgeText) })
            if ((string?)e.Attribute("FontSize") != "{DynamicResource AppSmallFontSize}") failures.Add($"{name} FontSize is '{(string?)e.Attribute("FontSize")}'");
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- focus ----------

    // Real keyboard focus needs a focused HWND (native acceptance). Offline, the field's real effective style chain
    // (local style and SearchBoxStyle) is rebuilt with every IsKeyboardFocusWithin condition rebound to a settable
    // stand-in, then evaluated in each state. WPF semantics are unchanged: later applicable triggers still win.
    public static readonly DependencyProperty SimulatedFocusProperty =
        DependencyProperty.RegisterAttached("SimulatedFocus", typeof(bool), typeof(HeaderAdoptionChecks), new PropertyMetadata(false));

    static Style Simulated(Style style)
    {
        var copy = new Style(style.TargetType, style.BasedOn is null ? null : Simulated(style.BasedOn));
        foreach (var setter in style.Setters.OfType<Setter>()) copy.Setters.Add(new Setter(setter.Property, setter.Value));
        foreach (var trigger in style.Triggers) copy.Triggers.Add(Simulated(trigger));
        return copy;
    }

    static DependencyProperty Stand(DependencyProperty p) => p == UIElement.IsKeyboardFocusWithinProperty ? SimulatedFocusProperty : p;

    static TriggerBase Simulated(TriggerBase trigger)
    {
        TriggerBase result = trigger switch
        {
            Trigger t => new Trigger { Property = Stand(t.Property), Value = t.Value },
            DataTrigger d => new DataTrigger { Binding = d.Binding, Value = d.Value },
            MultiTrigger m => Fill(new MultiTrigger(), m.Conditions.Select(c => new Condition(Stand(c.Property), c.Value))),
            MultiDataTrigger m => Fill(new MultiDataTrigger(), m.Conditions.Select(c => new Condition(c.Binding, c.Value))),
            _ => throw new InvalidOperationException("Unsupported trigger " + trigger.GetType().Name),
        };
        var target = SettersOf(result);
        foreach (var setter in SettersOf(trigger).OfType<Setter>()) target.Add(new Setter(setter.Property, setter.Value));
        return result;
    }

    static SetterBaseCollection SettersOf(TriggerBase trigger) => trigger switch
    {
        Trigger t => t.Setters, DataTrigger d => d.Setters, MultiTrigger m => m.Setters, MultiDataTrigger m => m.Setters,
        _ => throw new InvalidOperationException("Unsupported trigger " + trigger.GetType().Name),
    };

    static T Fill<T>(T trigger, IEnumerable<Condition> conditions) where T : TriggerBase
    {
        var list = trigger switch { MultiTrigger m => m.Conditions, MultiDataTrigger m => m.Conditions, _ => throw new InvalidOperationException() };
        foreach (var c in conditions) list.Add(c);
        return trigger;
    }

    static void Focus(string root)
    {
        var failures = new List<string>(); var rows = new List<object>();
        foreach (var theme in Enum.GetValues<AppTheme>())
        foreach (var scale in Enum.GetValues<TextScale>())
        {
            ThemeManager.Apply(theme); TypographyManager.Apply(TypographyProfile.Cadence, scale);
            var model = new HeaderModel();
            var frame = LoadFrame(root); var host = Host(frame, model); Arrange(frame, 1260, 720);
            var p = Find(frame);
            var field = new Border { Style = Simulated(p.Search.Style) };
            var probeHost = new Window { Content = field, DataContext = model }; Arrange(field, 400, 40);
            var focusColor = ColorResource("FocusRingColor");
            foreach (var text in new[] { "", "godspeed", "", "x" })
            foreach (var focused in new[] { false, true, false })
            {
                model.LibrarySearchText = text; field.SetValue(SimulatedFocusProperty, focused); field.UpdateLayout(); Pump();
                frame.UpdateLayout(); Pump();
                var expected = focused ? focusColor : text.Length == 0 ? ColorResource("BorderColor") : ColorResource("AccentColor");
                var actual = ColorOf(field.BorderBrush);
                if (actual != expected) failures.Add($"{theme}/{scale} text='{text}' focused={focused}: border {actual}, expected {expected}");
                var placeholderShown = p.Placeholder.Visibility == Visibility.Visible;
                if (placeholderShown != (text.Length == 0)) failures.Add($"{theme}/{scale} text='{text}': placeholder visibility {p.Placeholder.Visibility}");
                if (focused) rows.Add(new { theme = theme.ToString(), scale = scale.ToString(), text, border = actual.ToString(CultureInfo.InvariantCulture) });
            }
            var ring = WpfDesignChecks.Contrast(focusColor, ColorOf(p.Search.Background));
            if (ring < 3) failures.Add($"{theme}: focus border contrast {ring:0.00} < 3:1 on the field");
            var change = WpfDesignChecks.Contrast(focusColor, ColorResource("BorderColor"));
            if (change < 3) failures.Add($"{theme}: focused border not distinguishable from the resting border ({change:0.00}:1)");
            if (p.Search.BorderThickness != new Thickness(1) || Clipped(p.Search)) failures.Add($"{theme}/{scale}: field border clipped or not 1 DIP");
            model.ActiveSection = "Settings"; field.UpdateLayout(); Pump();
            if (field.Visibility != Visibility.Collapsed) failures.Add($"{theme}: Settings no longer collapses the field");
            probeHost.Content = null; probeHost.Close(); Close(host);
        }
        if (Environment.GetEnvironmentVariable("CADENCE_HEADER_EVIDENCE") is { Length: > 0 })
            File.WriteAllText(Path.Combine(Evidence("focus"), "focus.json"), JsonSerializer.Serialize(new { failures, rows }, JsonOptions));
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- transitions ----------

    static string Signature(Geometry g) =>
        string.Join("|", R(g.Search), R(g.LeftGap), R(g.RightGap), g.SubtitleTrimmed, R(g.SubtitleActual), Box(g.SearchBox), Box(g.TitleBlock), Box(g.Trailing));

    static void Transitions(string root)
    {
        var failures = new List<string>();
        Geometry Fresh(AppTheme t, TypographyProfile pr, TextScale s, Size size, string section)
        {
            ThemeManager.Apply(t); TypographyManager.Apply(pr, s);
            var m = new HeaderModel(); m.Set(section, null, PlaybackState.Faulted, "");
            var f = LoadFrame(root); var h = Host(f, m); Arrange(f, size.Width, size.Height);
            var g = Measure(Find(f), section, size.Width, false); Close(h); return g;
        }
        // Resize: one instance driven through shrinking and growing widths.
        ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(TypographyProfile.Cadence, TextScale.ExtraLarge);
        var model = new HeaderModel(); model.Set("Queue", null, PlaybackState.Faulted, "");
        var frame = LoadFrame(root); var host = Host(frame, model); var p = Find(frame);
        foreach (var w in new double[] { 2560, 1260, 1920, 1366, 1440, 1260, 2560 })
        {
            Arrange(frame, w, 900); var live = Measure(p, "Queue", w, false);
            var fresh = Fresh(AppTheme.DarkMonochrome, TypographyProfile.Cadence, TextScale.ExtraLarge, new Size(w, 900), "Queue");
            failures.AddRange(live.Errors.Select(e => $"resize {w}: {e}"));
            if (Signature(live) != Signature(fresh)) failures.Add($"resize {w}: live geometry differs from a fresh load");
            ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(TypographyProfile.Cadence, TextScale.ExtraLarge);
        }
        // Theme, typography and section switching on the same live instance at the minimum size.
        foreach (var (t, pr, s, section) in new[] {
            (AppTheme.OledBlack, TypographyProfile.Cadence, TextScale.Standard, "Library"), (AppTheme.AuroraPulse, TypographyProfile.Precision, TextScale.ExtraLarge, "Queue"),
            (AppTheme.ObsidianGold, TypographyProfile.Clear, TextScale.Large, "Settings"), (AppTheme.Graphite, TypographyProfile.Precision, TextScale.ExtraLarge, "Playlists"),
            (AppTheme.MidnightIndigo, TypographyProfile.Cadence, TextScale.ExtraLarge, "Amazon Music"), (AppTheme.DarkMonochrome, TypographyProfile.Clear, TextScale.Standard, "Library") })
        {
            ThemeManager.Apply(t); TypographyManager.Apply(pr, s); model.Set(section, null, PlaybackState.Faulted, "");
            Arrange(frame, 1260, 720); var live = Measure(p, section, 1260, false);
            var fresh = Fresh(t, pr, s, new Size(1260, 720), section);
            failures.AddRange(live.Errors.Select(e => $"switch {t}/{pr}/{s}/{section}: {e}"));
            if (Signature(live) != Signature(fresh)) failures.Add($"switch {t}/{pr}/{s}/{section}: live geometry differs from a fresh load");
            if (ColorOf(p.Search.Background) != ColorResource("SurfaceRaisedColor")) failures.Add($"switch {t}: search background did not follow the theme");
        }
        Close(host);
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(12)));
    }

    // ---------- behaviour preservation (source) ----------

    static XElement Element(XElement header, string name, Func<XElement, bool> select) => header.Descendants(W + name).Single(select);

    static void Behaviour(string root, string defaultRoot)
    {
        var baselineRoot = Environment.GetEnvironmentVariable("CADENCE_HEADER_BASELINE");
        Require(!string.IsNullOrEmpty(baselineRoot), "Set CADENCE_HEADER_BASELINE to the exact qualified baseline export");
        var a = HeaderElement(Source(baselineRoot!)); var b = HeaderElement(Source(root));
        void Same(string what, Func<XElement, XElement> pick, params string[] allowed)
        {
            XElement Strip(XElement e)
            {
                var c = new XElement(pick(e)); foreach (var n in allowed) c.Attribute(n)?.Remove();
                c.DescendantNodes().OfType<XComment>().ToList().ForEach(x => x.Remove()); // comments carry no behaviour
                return c;
            }
            Require(XNode.DeepEquals(Strip(a), Strip(b)), what + " changed");
        }
        // Approved (c5, TD-13): the field's own Down/Escape handler (baseline KeyDown, c4 PreviewKeyDown) is removed. The
        // window's PreviewKeyDown tunnels first and now hands every search key to GlobalSearchKeyboard (keyboard case), so
        // a second handler on the field would duplicate the routing. Every other field attribute and handler is unchanged.
        static XElement SearchBox(XElement h) => Element(h, "TextBox", e => (string?)e.Attribute(X + "Name") == "GlobalSearchTextBox");
        Require(SearchBox(b).Attributes().All(a => a.Name.LocalName is not ("KeyDown" or "PreviewKeyDown")),
            "The search field declares its own key handler again; GlobalSearchKeyboard is the single owner of search keys");
        Same("Search TextBox (name, binding, style, tooltip, handlers)", h =>
        {
            var box = new XElement(SearchBox(h));
            box.Attributes().Where(a => a.Name.LocalName is "KeyDown" or "PreviewKeyDown" && a.Value == "GlobalSearchTextBox_KeyDown").Remove();
            return box;
        });
        Same("Clear button", h => Element(h, "Button", e => (string?)e.Attribute("ToolTip") == "Clear global search"));
        Same("Placeholder", h => Element(h, "TextBlock", e => ((string?)e.Attribute("Text") ?? "").StartsWith("Search albums", StringComparison.Ordinal)), "TextTrimming");
        Same("Quick theme switcher", h => Element(h, "Button", e => (string?)e.Attribute(X + "Name") == "QuickThemeButton"));
        Same("Popup behaviour", h => { var p = new XElement(Element(h, "Popup", _ => true)); p.RemoveNodes(); return p; }, "PlacementTarget", "HorizontalOffset", "VerticalOffset", "Grid.Column");
        Same("Results list", h =>
        {
            var list = new XElement(Element(h, "ListBox", _ => true));
            // Approved: badge typography; nothing else in the list or its template.
            foreach (var t in list.Descendants(W + "TextBlock").Where(t => (string?)t.Attribute("Text") == "{Binding Kind}")) t.Attribute("FontSize")?.Remove();
            // Approved: disabling horizontal scrolling so the template's existing TextTrimming takes effect.
            list.Attribute("ScrollViewer.HorizontalScrollBarVisibility")?.Remove();
            // Approved: badges size to their text (minimum 46 DIP) in a shared kind column, so no badge clips at any text size.
            list.Attribute("Grid.IsSharedSizeScope")?.Remove();
            var kind = list.Descendants(W + "ColumnDefinition").First();
            kind.Attribute("Width")?.Remove(); kind.Attribute("SharedSizeGroup")?.Remove();
            foreach (var badge in list.Descendants(W + "Border").Where(b => b.Elements(W + "TextBlock").Any(t => (string?)t.Attribute("Text") == "{Binding Kind}")))
                foreach (var name in new[] { "Width", "MinWidth", "Padding", "Margin", "HorizontalAlignment" }) badge.Attribute(name)?.Remove();
            return list;
        });
        Same("Section title", h => Element(h, "TextBlock", e => (string?)e.Attribute("Text") == "{Binding ActiveSection}"));
        Same("Subtitle binding and style", h => Element(h, "TextBlock", e => (string?)e.Attribute("Text") == "{Binding SectionSubtitle}"), "TextTrimming", "ToolTip");
        // Search field state triggers (Settings collapse, empty-text border) are retained in order.
        string Triggers(XElement h) => string.Join("\n", Element(h, "TextBox", e => (string?)e.Attribute(X + "Name") == "GlobalSearchTextBox").Ancestors(W + "Border").First()
            .Element(W + "Border.Style")!.Element(W + "Style")!.Element(W + "Style.Triggers")!.Elements(W + "DataTrigger").Select(t => t.ToString(SaveOptions.DisableFormatting)));
        Require(Triggers(a) == Triggers(b), "Search field data triggers changed");
        // Code-behind must equal the baseline plus exactly the approved c5 search-keyboard edits (after line endings).
        static string Text(string r, string rel) => File.ReadAllText(Path.Combine(r, rel)).Replace("\r\n", "\n");
        var expected = Text(baselineRoot!, "src/CadenceStudio.App/MainWindow.xaml.cs");
        foreach (var (purpose, old, replacement) in ApprovedCodeBehindEdits)
        {
            var count = (expected.Length - expected.Replace(old, "").Length) / old.Length;
            Require(count == 1, $"Approved code-behind edit '{purpose}' matches the baseline {count} times");
            expected = expected.Replace(old, replacement);
        }
        Require(expected == Text(defaultRoot, "src/CadenceStudio.App/MainWindow.xaml.cs"), "MainWindow code-behind differs from the baseline plus the approved c5 search-keyboard and c6 window-bounds edits");
    }

    // ---------- protected identity (source) ----------

    internal const string ViewModelAddedProperty = "    public PlaybackState CurrentPlaybackState => _playbackService.Snapshot.State;";
    internal const string ViewModelAddedNotification = "        OnPropertyChanged(nameof(CurrentPlaybackState));";
    internal static readonly string[] AllowedChangedSources =
    [
        "src/CadenceStudio.App/MainWindow.xaml",
        "src/CadenceStudio.App/Themes/CadenceIcons.xaml",
        "src/CadenceStudio.App/ViewModels/MainWindowViewModel.cs",
        "src/CadenceStudio.App/Support/HeaderBarPanel.cs",
        // c5 (TD-13): the search keyboard contract and its window wiring (exact edits: ApprovedCodeBehindEdits).
        "src/CadenceStudio.App/MainWindow.xaml.cs",
        "src/CadenceStudio.App/Support/GlobalSearchKeyboard.cs",
        // c6 (TD-14, TD-15): window minimum and maximised bounds (window case).
        "src/CadenceStudio.App/Support/WindowWorkArea.cs",
    ];

    // The only approved MainWindow code-behind changes (c5 TD-13; c6 TD-14/TD-15), as exact baseline -> candidate edits ("\n" line ends).
    internal static readonly (string Purpose, string Old, string New)[] ApprovedCodeBehindEdits =
    [
        ("contract namespace",
            "using CadenceStudio.App.ViewModels;\n",
            "using CadenceStudio.App.Support;\n" +
            "using CadenceStudio.App.ViewModels;\n"),
        ("contract field",
            "    private readonly ObservableCollection<GlobalSearchResult> _globalSearchResults = [];\n",
            "    private readonly ObservableCollection<GlobalSearchResult> _globalSearchResults = [];\n" +
            "    private readonly GlobalSearchKeyboard _globalSearchKeyboard;\n"),
        ("contract construction",
            "        GlobalSearchResultsList.ItemsSource = _globalSearchResults;\n",
            "        GlobalSearchResultsList.ItemsSource = _globalSearchResults;\n" +
            "        _globalSearchKeyboard = new GlobalSearchKeyboard(\n" +
            "            GlobalSearchTextBox,\n" +
            "            GlobalSearchResultsList,\n" +
            "            () => GlobalSearchPopup.IsOpen,\n" +
            "            () => GlobalSearchPopup.IsOpen = false,\n" +
            "            ActivateGlobalSearchResult);\n"),
        ("window keys defer to the search contract after the modifier shortcuts",
            "        if (e.Key == Key.Escape && IsTextEntryFocused())\n",
            "        // Search keys first: this handler tunnels before the results list, and a focused ListBoxItem is not an\n" +
            "        // interactive control below, so Up/Down would otherwise change the volume (TD-13).\n" +
            "        if (_globalSearchKeyboard.OwnsKey(e, modifiers))\n" +
            "        {\n" +
            "            return;\n" +
            "        }\n" +
            "\n" +
            "        if (e.Key == Key.Escape && IsTextEntryFocused())\n"),
        ("mouse and Enter share one activation",
            "        _viewModel.PlayLibraryTrackCommand.Execute(result.Track);\n" +
            "        GlobalSearchPopup.IsOpen = false;\n" +
            "        Keyboard.ClearFocus();\n" +
            "        e.Handled = true;\n" +
            "    }\n",
            "        ActivateGlobalSearchResult(result);\n" +
            "        e.Handled = true;\n" +
            "    }\n" +
            "\n" +
            "    private void ActivateGlobalSearchResult(GlobalSearchResult result)\n" +
            "    {\n" +
            "        _viewModel.PlayLibraryTrackCommand.Execute(result.Track);\n" +
            "        GlobalSearchPopup.IsOpen = false;\n" +
            "        Keyboard.ClearFocus();\n" +
            "    }\n"),
        ("field key handler removed (GlobalSearchKeyboard owns Down and Escape)",
            "    private void GlobalSearchTextBox_KeyDown(object sender, KeyEventArgs e)\n" +
            "    {\n" +
            "        if (e.Key == Key.Down && GlobalSearchPopup.IsOpen && GlobalSearchResultsList.Items.Count > 0)\n" +
            "        {\n" +
            "            GlobalSearchResultsList.SelectedIndex = Math.Max(0, GlobalSearchResultsList.SelectedIndex);\n" +
            "            GlobalSearchResultsList.Focus();\n" +
            "            e.Handled = true;\n" +
            "            return;\n" +
            "        }\n" +
            "\n" +
            "        if (e.Key != Key.Escape)\n" +
            "        {\n" +
            "            return;\n" +
            "        }\n" +
            "\n" +
            "        if (!string.IsNullOrEmpty(_viewModel.LibrarySearchText))\n" +
            "        {\n" +
            "            _viewModel.LibrarySearchText = string.Empty;\n" +
            "            _globalSearchResults.Clear();\n" +
            "            GlobalSearchPopup.IsOpen = false;\n" +
            "        }\n" +
            "        else\n" +
            "        {\n" +
            "            Keyboard.ClearFocus();\n" +
            "        }\n" +
            "\n" +
            "        e.Handled = true;\n" +
            "    }\n" +
            "\n",
            ""),
        // c6 (TD-14, TD-15): window bounds move to Support/WindowWorkArea (minimum track size with DPI and work area;
        // maximised bounds corrected in WM_WINDOWPOSCHANGING); the replaced handler and its interop are removed.
        ("window-position message constant replaces the monitor flag (moved to WindowWorkArea)",
            "    private const int WmGetMinMaxInfo = 0x0024;\n" +
            "    private const int WmHotKey = 0x0312;\n" +
            "    private const uint MonitorDefaultToNearest = 0x00000002;\n",
            "    private const int WmGetMinMaxInfo = 0x0024;\n" +
            "    private const int WmWindowPosChanging = 0x0046;\n" +
            "    private const int WmHotKey = 0x0312;\n"),
        ("window bounds delegated to WindowWorkArea",
            "        if (message == WmGetMinMaxInfo)\n" +
            "        {\n" +
            "            ApplyMonitorWorkArea(windowHandle, lParam);\n" +
            "            handled = true;\n" +
            "        }\n",
            "        if (message == WmGetMinMaxInfo)\n" +
            "        {\n" +
            "            // Handled here, so WPF's own minimum-size handling does not run: WindowWorkArea applies it (TD-14).\n" +
            "            WindowWorkArea.ApplyMinMaxInfo(windowHandle, lParam, MinWidth, MinHeight);\n" +
            "            handled = true;\n" +
            "        }\n" +
            "\n" +
            "        if (message == WmWindowPosChanging)\n" +
            "        {\n" +
            "            // Not handled: WPF and DefWindowProc still process the corrected position (TD-15).\n" +
            "            WindowWorkArea.ApplyWindowPosChanging(windowHandle, lParam);\n" +
            "        }\n"),
        ("monitor work-area handler removed (replaced by WindowWorkArea.ApplyMinMaxInfo)",
            "    private static void ApplyMonitorWorkArea(IntPtr windowHandle, IntPtr minMaxInfoPointer)\n" +
            "    {\n" +
            "        var monitor = MonitorFromWindow(windowHandle, MonitorDefaultToNearest);\n" +
            "        if (monitor == IntPtr.Zero)\n" +
            "        {\n" +
            "            return;\n" +
            "        }\n" +
            "\n" +
            "        var monitorInfo = new MonitorInfo\n" +
            "        {\n" +
            "            Size = Marshal.SizeOf<MonitorInfo>()\n" +
            "        };\n" +
            "\n" +
            "        if (!GetMonitorInfo(monitor, ref monitorInfo))\n" +
            "        {\n" +
            "            return;\n" +
            "        }\n" +
            "\n" +
            "        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(minMaxInfoPointer);\n" +
            "        var workArea = monitorInfo.WorkArea;\n" +
            "        var monitorArea = monitorInfo.MonitorArea;\n" +
            "\n" +
            "        minMaxInfo.MaxPosition.X = workArea.Left - monitorArea.Left;\n" +
            "        minMaxInfo.MaxPosition.Y = workArea.Top - monitorArea.Top;\n" +
            "        minMaxInfo.MaxSize.X = workArea.Right - workArea.Left;\n" +
            "        minMaxInfo.MaxSize.Y = workArea.Bottom - workArea.Top;\n" +
            "\n" +
            "        Marshal.StructureToPtr(minMaxInfo, minMaxInfoPointer, false);\n" +
            "    }\n" +
            "\n",
            ""),
        ("monitor interop and structures removed (moved to WindowWorkArea)",
            "    private static extern bool UnregisterHotKey(IntPtr windowHandle, int id);\n" +
            "\n" +
            "    [DllImport(\"user32.dll\")]\n" +
            "    [return: MarshalAs(UnmanagedType.Bool)]\n" +
            "    private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);\n" +
            "\n" +
            "    [DllImport(\"user32.dll\")]\n" +
            "    private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);\n" +
            "\n" +
            "    [StructLayout(LayoutKind.Sequential)]\n" +
            "    private struct Point\n" +
            "    {\n" +
            "        public int X;\n" +
            "        public int Y;\n" +
            "    }\n" +
            "\n" +
            "    [StructLayout(LayoutKind.Sequential)]\n" +
            "    private struct MinMaxInfo\n" +
            "    {\n" +
            "        public Point Reserved;\n" +
            "        public Point MaxSize;\n" +
            "        public Point MaxPosition;\n" +
            "        public Point MinTrackSize;\n" +
            "        public Point MaxTrackSize;\n" +
            "    }\n" +
            "\n" +
            "    [StructLayout(LayoutKind.Sequential)]\n" +
            "    private struct Rectangle\n" +
            "    {\n" +
            "        public int Left;\n" +
            "        public int Top;\n" +
            "        public int Right;\n" +
            "        public int Bottom;\n" +
            "    }\n" +
            "\n" +
            "    [StructLayout(LayoutKind.Sequential)]\n" +
            "    private struct MonitorInfo\n" +
            "    {\n" +
            "        public int Size;\n" +
            "        public Rectangle MonitorArea;\n" +
            "        public Rectangle WorkArea;\n" +
            "        public uint Flags;\n" +
            "    }\n" +
            "}\n",
            "    private static extern bool UnregisterHotKey(IntPtr windowHandle, int id);\n" +
            "}\n"),
    ];

    static void Identity(string root)
    {
        var baselineRoot = Environment.GetEnvironmentVariable("CADENCE_HEADER_BASELINE");
        Require(!string.IsNullOrEmpty(baselineRoot), "Set CADENCE_HEADER_BASELINE to the exact qualified baseline export");
        static IEnumerable<string> Files(string dir) => Directory.EnumerateFiles(Path.Combine(dir, "src"), "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
            .Where(f => !f.Contains("/bin/") && !f.Contains("/obj/"));
        var before = Files(baselineRoot!).ToHashSet(); var after = Files(root).ToHashSet();
        var added = after.Except(before).ToList(); var removed = before.Except(after).ToList();
        Require(removed.Count == 0, "Source files removed: " + string.Join(", ", removed));
        Require(added.All(AllowedChangedSources.Contains), "Unapproved new source files: " + string.Join(", ", added.Where(f => !AllowedChangedSources.Contains(f))));
        static string Text(string r, string rel) => File.ReadAllText(Path.Combine(r, rel)).Replace("\r\n", "\n");
        var changed = before.Where(f => Text(baselineRoot!, f) != Text(root, f)).ToList();
        Require(changed.All(AllowedChangedSources.Contains), "Unapproved source changes: " + string.Join(", ", changed.Where(f => !AllowedChangedSources.Contains(f))));

        // MainWindow: everything outside the header Border is identical, including root namespaces.
        XDocument Without(string r) { var d = Source(r); HeaderElement(d).ReplaceWith(new XElement(W + "HeaderPlaceholder")); return d; }
        Require(XNode.DeepEquals(Without(baselineRoot!), Without(root)), "MainWindow.xaml changed outside the header bar");
        // Icons: exactly one added resource, the search geometry.
        var iconsA = XDocument.Load(Path.Combine(baselineRoot!, "src/CadenceStudio.App/Themes/CadenceIcons.xaml"));
        var iconsB = XDocument.Load(Path.Combine(root, "src/CadenceStudio.App/Themes/CadenceIcons.xaml"));
        var search = iconsB.Root!.Elements().Where(e => (string?)e.Attribute(X + "Key") == "CadenceSearchIconGeometry").ToList();
        Require(search.Count == 1 && search[0].Name == W + "Geometry", "CadenceIcons must add exactly one CadenceSearchIconGeometry Geometry");
        search[0].Remove();
        Require(XNode.DeepEquals(iconsA, iconsB), "CadenceIcons.xaml changed beyond the added search geometry");
        // View model: only the state property and its notification are added.
        var vmA = Text(baselineRoot!, "src/CadenceStudio.App/ViewModels/MainWindowViewModel.cs").Split('\n');
        var vmB = Text(root, "src/CadenceStudio.App/ViewModels/MainWindowViewModel.cs").Split('\n').ToList();
        Require(vmB.Count(l => l == ViewModelAddedProperty) == 1 && vmB.Count(l => l == ViewModelAddedNotification) == 1, "View-model state property or notification missing");
        var notify = vmB.IndexOf(ViewModelAddedNotification);
        Require(notify > 0 && vmB[notify - 1].Trim() == "OnPropertyChanged(nameof(PlaybackStatusText));", "CurrentPlaybackState is not raised with PlaybackStatusText");
        vmB.Remove(ViewModelAddedProperty); vmB.Remove(ViewModelAddedNotification);
        Require(vmA.SequenceEqual(vmB), "MainWindowViewModel.cs changed beyond the added state property and notification");
    }

    // ---------- source facts ----------

    static void StatusSource(string root)
    {
        var vm = File.ReadAllText(Path.Combine(root, "src/CadenceStudio.App/ViewModels/MainWindowViewModel.cs"));
        var block = Regex.Match(vm, @"public string PlaybackStatusText => _playbackService\.Snapshot\.State switch\s*\{(?<arms>.*?)\};", RegexOptions.Singleline);
        Require(block.Success, "PlaybackStatusText switch not found");
        var arms = Regex.Matches(block.Groups["arms"].Value, @"(?<pattern>[^,\r\n]+?)\s*=>\s*""(?<text>[^""]*)""").Select(m => (Pattern: m.Groups["pattern"].Value.Trim(), Text: m.Groups["text"].Value)).ToList();
        var expected = new Dictionary<string, string> { ["PlaybackState.Playing"] = "Playing", ["PlaybackState.Paused"] = "Paused", ["PlaybackState.Faulted"] = "Playback error" };
        foreach (var (pattern, text) in expected) Require(arms.Any(a => a.Pattern == pattern && a.Text == text), $"{pattern} no longer shows '{text}'");
        var defaults = arms.Where(a => a.Pattern.StartsWith('_')).ToList();
        Require(defaults.Count > 0 && defaults.All(a => a.Text == "Ready"), "Stopped/default arms are not all 'Ready': " + string.Join(", ", defaults.Select(d => d.Text)));
        Require(arms.All(a => !a.Text.EndsWith('.')), "A status-pill arm ends with a period");
        foreach (var (state, text) in States.Where(s => s.State != PlaybackState.Stopped))
            Require(expected["PlaybackState." + state] == text, "Fixture status text differs from source for " + state);
        var subtitleBlock = Regex.Match(vm, @"GetSectionSubtitle\(string section\) => section switch\s*\{(?<arms>.*?)\};", RegexOptions.Singleline);
        Require(subtitleBlock.Success, "GetSectionSubtitle not found");
        foreach (Match m in Regex.Matches(subtitleBlock.Groups["arms"].Value, @"(?:""(?<key>[^""]+)""|_)\s*=>\s*""(?<text>[^""]*)"""))
        {
            var key = m.Groups["key"].Success ? m.Groups["key"].Value : "Library";
            Require(Subtitles.TryGetValue(key, out var fixture) && fixture == m.Groups["text"].Value, $"Subtitle fixture for {key} differs from source");
        }
    }

    // ---------- layout panel unit (synthetic children; independent of fonts, themes, DPI and sections) ----------

    // A child with a fixed natural width that narrows to its constraint, counting layout passes.
    sealed class Probe : FrameworkElement
    {
        public double Natural, Tall = 20;
        // Word trimming: a constrained text reports the trimmed text width, which is narrower than its slot.
        public bool WordTrims;
        public int Measures, Arranges;
        protected override Size MeasureOverride(Size constraint)
        {
            Measures++;
            var width = Math.Min(Natural, constraint.Width);
            return new Size(WordTrims && constraint.Width < Natural ? Math.Max(0, Math.Floor(width / 10) * 10 - 3) : width, Tall);
        }
        protected override Size ArrangeOverride(Size size) { Arranges++; return size; }
    }

    // A parent that measures its child at one width and arranges it at another (layout rounding, custom parents).
    sealed class SkewedParent : Decorator
    {
        public double MeasureWidth, ArrangeWidth;
        protected override Size MeasureOverride(Size constraint)
        {
            Child?.Measure(new Size(MeasureWidth, constraint.Height));
            return new Size(ArrangeWidth, Child?.DesiredSize.Height ?? 0);
        }
        protected override Size ArrangeOverride(Size size)
        {
            Child?.Arrange(new Rect(0, 0, ArrangeWidth, size.Height));
            return size;
        }
    }

    static void Panel()
    {
        var type = typeof(CadenceStudio.App.App).Assembly.GetType("CadenceStudio.App.Support.HeaderBarPanel")
            ?? throw new InvalidOperationException("CadenceStudio.App.Support.HeaderBarPanel does not exist");
        DependencyProperty Dp(string name) => (DependencyProperty)type.GetField(name + "Property", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var slot = Dp("Slot"); object Slot(string name) => Enum.Parse(slot.PropertyType, name);

        (Panel Panel, Probe Lead, Probe Center, Probe Trail, Window Host) Build(double lead, double trail = 120, bool centerShown = true)
        {
            var panel = (Panel)Activator.CreateInstance(type)!;
            panel.SetValue(Dp("CenterMinWidth"), 320d); panel.SetValue(Dp("LeadingGap"), 34d); panel.SetValue(Dp("TrailingGap"), 18d);
            var l = new Probe { Natural = lead }; var c = new Probe { Natural = 0, Tall = 40, MaxWidth = 560, Visibility = centerShown ? Visibility.Visible : Visibility.Collapsed };
            var t = new Probe { Natural = trail, Tall = 30 };
            l.SetValue(slot, Slot("Leading")); c.SetValue(slot, Slot("Center")); t.SetValue(slot, Slot("Trailing"));
            // An unslotted child (the results Popup in the header) takes no space.
            panel.Children.Add(l); panel.Children.Add(c); panel.Children.Add(new Popup()); panel.Children.Add(t);
            return (panel, l, c, t, new Window { Content = panel });
        }
        Rect At(FrameworkElement e, Visual panel) => e.TransformToAncestor(panel).TransformBounds(new Rect(e.RenderSize));
        void Expect(string name, double width, double lead, double leadWidth, double centerX, double centerWidth, double trail = 120, bool centerShown = true)
        {
            var b = Build(lead, trail, centerShown); Arrange(b.Panel, width, 60);
            var c = At(b.Center, b.Panel); var t = At(b.Trail, b.Panel);
            var got = $"{name}: lead {R(b.Lead.ActualWidth)}, center {R(c.X)}+{R(c.Width)}, trail {R(t.X)}+{R(t.Width)}";
            Require(Math.Abs(b.Lead.ActualWidth - leadWidth) < .01, "Leading width " + got);
            Require(Math.Abs(t.Width - trail) < .01 && Math.Abs(t.X - Math.Max(0, width - trail)) < .01, "Trailing " + got);
            if (centerShown) Require(Math.Abs(c.X - centerX) < .01 && Math.Abs(c.Width - centerWidth) < .01, "Center " + got);
            b.Host.Content = null; b.Host.Close();
        }
        // A = width - trailing - 34 - 18 is the space shared by the leading child and the centre.
        Expect("wide: maximum centre, centred in its 728-DIP column", 1200, 300, 300, 300 + 34 + (728 - 560) / 2d, 560);
        Expect("contracting: centre fills its column", 900, 300, 300, 334, 428);
        Expect("just above the minimum", 800, 300, 300, 334, 328);
        Expect("below the minimum: leading trims, centre keeps 320", 700, 300, 208, 242, 320);
        Expect("long title: leading trims, centre keeps 320", 1200, 2000, 708, 742, 320);
        Expect("below supported sizes: centre takes the whole space", 400, 300, 0, 34, 228);
        Expect("zero width: deterministic, nothing negative", 0, 300, 0, 34, 0);
        Expect("action growth narrows the centre", 900, 300, 300, 334, 348, trail: 200);
        Expect("collapsed centre: leading keeps its natural width", 700, 300, 300, 0, 0, centerShown: false);
        Expect("collapsed centre: leading trims before the actions", 400, 300, 262, 0, 0, centerShown: false);

        // Regression (first GREEN run): a trimmed leading child reporting less than its slot must not shift the allocation.
        foreach (var (width, lead) in new[] { (700d, 300d), (703d, 300d), (1200d, 2000d) })
        {
            var w = Build(lead); w.Lead.WordTrims = true; Arrange(w.Panel, width, 60);
            var expectedLead = width - 172 - 320;
            Require(Math.Abs(At(w.Center, w.Panel).Width - 320) < .01 && Math.Abs(w.Lead.ActualWidth - expectedLead) < .01,
                $"Trimming leading child shifted the allocation at {width}: lead {R(w.Lead.ActualWidth)}, center {R(At(w.Center, w.Panel).Width)}");
            w.Host.Content = null; w.Host.Close();
        }

        // Unconstrained measure reports the uncompressed layout so an Auto parent can grant it.
        var u = Build(300); u.Panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Require(Math.Abs(u.Panel.DesiredSize.Width - (300 + 34 + 560 + 18 + 120)) < .01 && Math.Abs(u.Panel.DesiredSize.Height - 40) < .01, $"Unconstrained desired {u.Panel.DesiredSize}");
        u.Host.Content = null; u.Host.Close();

        // Stability: a settled layout is not invalidated again (no oscillation), repeated identical passes do no work,
        // and resizing back and forth reproduces the same allocation (no hysteresis).
        var s = Build(300); Arrange(s.Panel, 700, 60);
        var counts = (s.Lead.Measures, s.Lead.Arranges, s.Center.Measures, s.Trail.Measures);
        for (var i = 0; i < 3; i++) { s.Panel.UpdateLayout(); Pump(); }
        s.Panel.Measure(new Size(700, 60)); s.Panel.Arrange(new Rect(0, 0, 700, 60)); s.Panel.UpdateLayout();
        Require(counts == (s.Lead.Measures, s.Lead.Arranges, s.Center.Measures, s.Trail.Measures) && s.Panel.IsMeasureValid && s.Panel.IsArrangeValid,
            $"Settled layout did more work: {counts} -> {(s.Lead.Measures, s.Lead.Arranges, s.Center.Measures, s.Trail.Measures)}");
        foreach (var w in new double[] { 1200, 700, 1200, 400, 700 }) Arrange(s.Panel, w, 60);
        Require(Math.Abs(s.Lead.ActualWidth - 208) < .01 && Math.Abs(At(s.Center, s.Panel).Width - 320) < .01, "Resizing back to 700 did not reproduce the allocation");
        // Content change (a longer then shorter title) re-allocates without stale state.
        s.Lead.Natural = 2000; s.Lead.InvalidateMeasure(); Arrange(s.Panel, 1200, 60);
        Require(Math.Abs(At(s.Center, s.Panel).Width - 320) < .01, "Longer title did not trim the leading child");
        s.Lead.Natural = 300; s.Lead.InvalidateMeasure(); Arrange(s.Panel, 1200, 60);
        Require(Math.Abs(At(s.Center, s.Panel).Width - 560) < .01 && Math.Abs(s.Lead.ActualWidth - 300) < .01, "Shorter title did not restore the wide layout");
        s.Host.Content = null; s.Host.Close();

        // Regression (independent review F-1): a parent that measures at one width and arranges at another must still
        // settle, with each child laid out at its arranged allocation. Arranging narrower than measured: WPF's ArrangeCore
        // never arranges an element below its desired size (it arranges at the desired 1200 and clips), so the panel
        // receives 1200 and lays out for it.
        foreach (var (measured, arranged, leadWidth, centerWidth) in new[] { (700d, 1200d, 300d, 560d), (1200d, 700d, 300d, 560d) })
        {
            var k = Build(300); k.Lead.WordTrims = true; k.Center.Natural = 2000; k.Host.Content = null;
            var skew = new SkewedParent { MeasureWidth = measured, ArrangeWidth = arranged, Child = k.Panel };
            k.Host.Content = skew;
            // Bounded: UpdateLayout returns even when layout never settles (no idle pump, which a layout loop starves).
            skew.Measure(new Size(arranged, 60)); skew.Arrange(new Rect(0, 0, arranged, 60)); skew.UpdateLayout();
            var leadMeasures = k.Lead.Measures;
            for (var i = 0; i < 3; i++) skew.UpdateLayout();
            Require(k.Panel.IsMeasureValid && k.Panel.IsArrangeValid && skew.IsMeasureValid && k.Lead.Measures == leadMeasures && leadMeasures <= 8,
                $"Measured at {measured} and arranged at {arranged}: layout did not settle (panel measure valid {k.Panel.IsMeasureValid}, leading measures {leadMeasures} -> {k.Lead.Measures})");
            Require(Math.Abs(k.Lead.ActualWidth - leadWidth) < .01 && Math.Abs(At(k.Center, k.Panel).Width - centerWidth) < .01,
                $"Measured at {measured} and arranged at {arranged}: lead {R(k.Lead.ActualWidth)}, center {R(At(k.Center, k.Panel).Width)}; expected {leadWidth}, {centerWidth}");
            Require(Math.Abs(k.Panel.RenderSize.Width - Math.Max(measured, arranged)) < .01, $"Panel arranged at {R(k.Panel.RenderSize.Width)}");
            Require(Math.Abs(k.Lead.DesiredSize.Width - leadWidth) < .01,
                $"Leading child was not re-measured for its arranged width {leadWidth} (desired {R(k.Lead.DesiredSize.Width)})");
            Require(Math.Abs(k.Center.DesiredSize.Width - centerWidth) < .01,
                $"Centre was not re-measured for its arranged width {centerWidth} (desired {R(k.Center.DesiredSize.Width)})");
            k.Host.Content = null; k.Host.Close();
        }

        // Fail clearly on invalid configuration.
        var d = Build(300); var extra = new Probe(); extra.SetValue(slot, Slot("Center")); d.Panel.Children.Add(extra);
        var threw = false; try { d.Panel.Measure(new Size(700, 60)); } catch (InvalidOperationException) { threw = true; }
        Require(threw, "Two Center children were accepted"); d.Host.Content = null; d.Host.Close();
        var rejected = false; try { Build(1).Panel.SetValue(Dp("LeadingGap"), -1d); } catch (ArgumentException) { rejected = true; }
        Require(rejected, "A negative gap was accepted");
    }

    // ---------- renders ----------

    static void Render(string root)
    {
        var dir = Evidence("renders");
        foreach (var theme in Enum.GetValues<AppTheme>())
        foreach (var scale in new[] { TextScale.Standard, TextScale.ExtraLarge })
        foreach (var size in new[] { Sizes[0], Sizes[2], Sizes[3] })
        foreach (var section in new[] { "Library", "Queue" })
        {
            ThemeManager.Apply(theme); TypographyManager.Apply(TypographyProfile.Cadence, scale);
            var model = new HeaderModel(); model.Set(section, null, PlaybackState.Faulted, section == "Library" ? "godspeed" : "");
            var frame = LoadFrame(root); var host = Host(frame, model); Arrange(frame, size.Width, size.Height);
            var p = Find(frame);
            var name = $"{theme}-{scale}-{size.Width}x{size.Height}-{section}";
            Save(p.Header, Path.Combine(dir, $"header-{name}.png"));
            if (section == "Library")
            {
                p.Results.ItemsSource = ResultFixtures;
                var child = (FrameworkElement)p.Popup.Child; child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); child.Arrange(new Rect(child.DesiredSize)); child.UpdateLayout(); Pump();
                Save(child, Path.Combine(dir, $"popup-{name}.png"));
            }
            Close(host);
        }
    }
}
