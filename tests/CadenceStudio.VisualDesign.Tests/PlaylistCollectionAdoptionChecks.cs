using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;

// Real source fragments, unshown generic Windows: no App startup, HWND, profile or playback.
internal static class PlaylistCollectionAdoptionChecks
{
    static readonly XNamespace W = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    const string SupportNamespace = "clr-namespace:CadenceStudio.App.Support";
    static readonly XNamespace S = SupportNamespace;
    const string HelperSource = "src/CadenceStudio.App/Support/BringIntoViewPadding.cs";
    const double RingOutset = 3d;      // Cadence action styles draw the focus ring 3 DIP outside the control.
    const double ListMinimum = 72d;    // One Extra Large row (60) plus list chrome.
    static readonly string[] Labels = ["Import", "New playlist", "Save queue", "Duplicate", "Delete"];
    static readonly string[] Roles = ["CadenceSecondaryButtonStyle", "CadencePrimaryButtonStyle", "CadenceSecondaryButtonStyle", "CadenceSecondaryButtonStyle", "CadenceDestructiveButtonStyle"];
    static readonly string[] Commands = ["ImportPlaylistCommand", "CreatePlaylistCommand", "SaveQueueAsPlaylistCommand", "DuplicatePlaylistCommand", "DeletePlaylistCommand"];
    static readonly string[] ZoneControls = ["Import", "Name for a new playlist or rename the selected playlist", "New playlist", "Save queue"];
    static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    static XDocument Source(string root) => XDocument.Load(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml"));
    static XElement Card(XDocument doc) => doc.Descendants(W + "TextBlock").Single(e => (string?)e.Attribute("Text") == "Saved playlists").Ancestors(W + "Border").First();
    static XElement Button(XElement card, string label) => card.Descendants(W + "Button").Single(e => (string?)e.Attribute("Content") == label);
    static IEnumerable<T> Descendants<T>(DependencyObject obj) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
        {
            var child = VisualTreeHelper.GetChild(obj, i);
            if (child is T t) yield return t;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    static void Pump() => System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    static Border Load(XDocument doc, XElement element)
    {
        var copy = new XElement(element);
        foreach (var a in doc.Root!.Attributes().Where(a => a.IsNamespaceDeclaration)) copy.SetAttributeValue(a.Name, a.Value);
        // Compiled XAML names same-assembly CLR namespaces without an assembly; loose XAML needs it (harness only).
        var markup = System.Text.RegularExpressions.Regex.Replace(copy.ToString(), @"""clr-namespace:(CadenceStudio\.App[\w.]*)""", @"""clr-namespace:$1;assembly=CadenceStudio""");
        using var text = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(markup));
        return (Border)XamlReader.Load(text, new ParserContext { BaseUri = new Uri("pack://application:,,,/CadenceStudio;component/") });
    }
    static Window Host(FrameworkElement content, object model)
    {
        var host = new Window { Content = content, DataContext = model, FontWeight = FontWeights.Medium };
        host.SetResourceReference(Control.FontFamilyProperty, "AppBodyFontFamily");
        host.SetResourceReference(Control.FontSizeProperty, "AppBodyFontSize");
        return host;
    }
    static void Arrange(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height)); element.Arrange(new Rect(0, 0, width, height)); element.UpdateLayout(); Pump(); element.UpdateLayout();
    }

    // The single approved structural change (owner decision, V1.2 responsive layout direction).
    // Applied to the baseline card, it must reproduce the candidate card exactly (after the attribute allowlist).
    const string ApprovedRows = """
        <Grid.RowDefinitions xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <RowDefinition Height="1000*" MaxHeight="{Binding ActualHeight, ElementName=PlaylistManagementPanel}" />
            <RowDefinition Height="Auto" />
            <RowDefinition Height="*">
                <RowDefinition.Style>
                    <Style TargetType="RowDefinition">
                        <Setter Property="MinHeight" Value="72" />
                        <Style.Triggers>
                            <DataTrigger Binding="{Binding Playlists.Count}" Value="0">
                                <Setter Property="MinHeight" Value="{Binding ActualHeight, ElementName=PlaylistEmptyState}" />
                            </DataTrigger>
                        </Style.Triggers>
                    </Style>
                </RowDefinition.Style>
            </RowDefinition>
            <RowDefinition Height="Auto" />
        </Grid.RowDefinitions>
        """;
    // P12-L02 (owner-approved gutter refinement): while the zone's scrollbar is visible the zone extends 14 DIP
    // (10-DIP bar + 4-DIP bar margin) into the card's right padding, so the content keeps its full 292-DIP width.
    // Margin lives in the style because a local value would override the trigger.
    const string ApprovedZoneStyle = """
        <ScrollViewer.Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
            <Style TargetType="ScrollViewer">
                <Setter Property="Margin" Value="-4" />
                <Style.Triggers>
                    <Trigger Property="ComputedVerticalScrollBarVisibility" Value="Visible">
                        <Setter Property="Margin" Value="-4,-4,-18,-4" />
                    </Trigger>
                </Style.Triggers>
            </Style>
        </ScrollViewer.Style>
        """;
    static void ApplyApprovedStructure(XElement card)
    {
        var grid = card.Element(W + "Grid") ?? throw new InvalidOperationException("Baseline card has no root Grid");
        var rows = grid.Element(W + "Grid.RowDefinitions")!;
        Require(rows.Elements().Select(r => (string?)r.Attribute("Height")).SequenceEqual(["Auto", "Auto", "Auto", "*", "Auto"]), "Baseline card rows are not the approved starting structure");
        var children = grid.Elements().Where(e => e.Name != W + "Grid.RowDefinitions").ToList();
        Require(children.Count == 5, "Baseline card does not have exactly five row elements");
        var approved = XElement.Parse(ApprovedRows);
        foreach (var e in approved.DescendantsAndSelf()) e.Attributes().Where(a => a.IsNamespaceDeclaration).Remove();
        rows.ReplaceWith(approved);
        var heading = children[0]; var inputs = children[1];
        heading.Remove(); inputs.Remove();
        Require((string?)heading.Attribute("Grid.Row") is null && (string?)inputs.Attribute("Grid.Row") == "1", "Baseline heading/input rows differ");
        inputs.Attribute("Grid.Row")!.Remove();
        var panel = new XElement(W + "StackPanel",
            new XAttribute(X + "Name", "PlaylistManagementPanel"), new XAttribute("Margin", "4"), new XAttribute("VerticalAlignment", "Top"),
            new XAttribute(XNamespace.Xmlns + "cadenceSupport", SupportNamespace), new XAttribute(S + "BringIntoViewPadding.Padding", "4"),
            heading, inputs);
        var gutter = XElement.Parse(ApprovedZoneStyle);
        foreach (var e in gutter.DescendantsAndSelf()) e.Attributes().Where(a => a.IsNamespaceDeclaration).Remove();
        var zone = new XElement(W + "ScrollViewer",
            new XAttribute("VerticalScrollBarVisibility", "Auto"), new XAttribute("HorizontalScrollBarVisibility", "Disabled"), new XAttribute("Focusable", "False"),
            gutter, panel);
        grid.Element(W + "Grid.RowDefinitions")!.AddAfterSelf(zone);
        for (int i = 2; i < 5; i++)
        {
            Require((string?)children[i].Attribute("Grid.Row") == i.ToString(), "Baseline row index differs");
            children[i].SetAttributeValue("Grid.Row", (i - 1).ToString());
        }
        var empty = children[3].Elements(W + "StackPanel").Single();
        var attributes = empty.Attributes().ToList();
        empty.ReplaceAttributes(new object[] { new XAttribute(X + "Name", "PlaylistEmptyState") }.Concat(attributes));
    }

    // The helper is resolved by name so these checks report a clean failure against sources without it.
    static DependencyProperty HelperPadding()
    {
        var type = Type.GetType("CadenceStudio.App.Support.BringIntoViewPadding, CadenceStudio");
        Require(type is not null, "BringIntoViewPadding helper is missing");
        return (DependencyProperty)type!.GetField("PaddingProperty", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
    }

    internal static void Run(Action<string, Action> check, string root)
    {
        var filter = Environment.GetEnvironmentVariable("CADENCE_PILOT_CASE");
        Require(string.IsNullOrEmpty(filter) || new[] { "card", "type", "actions", "scope", "helper", "layout", "commands" }.Contains(filter), "Unknown pilot case selector");
        void Case(string id, string name, Action test) { if (string.IsNullOrEmpty(filter) || filter == id) check("Playlist pilot " + id + ": " + name, test); }
        Case("card", "shared card metrics at the actual collection Border", () =>
        {
            var doc = Source(root); var el = Card(doc);
            Require((string?)el.Attribute("Style") == "{StaticResource CadenceCardStyle}", "Collection card has not adopted CadenceCardStyle");
            var border = Load(doc, el); var host = Host(border, new PilotModel()); Arrange(border, 330, 600);
            Require(border.Padding == new Thickness(18) && border.Margin == new Thickness(0) && border.CornerRadius == new CornerRadius(12), "Shared card metrics/local zero margin differ");
            host.Content = null;
        });
        Case("type", "shared section and count roles preserve count binding/margin", () =>
        {
            var el = Card(Source(root)); var title = el.Descendants(W + "TextBlock").Single(e => (string?)e.Attribute("Text") == "Saved playlists");
            var count = el.Descendants(W + "TextBlock").Single(e => (string?)e.Attribute("Text") == "{Binding PlaylistVisibleCountText}");
            Require((string?)title.Attribute("Style") == "{StaticResource CadenceSectionTitleStyle}", "Title has not adopted shared section role");
            Require((string?)count.Attribute("Style") == "{StaticResource CadenceDescriptionStyle}" && (string?)count.Attribute("Margin") == "0,4,0,0", "Count role or retained margin differs");
        });
        Case("actions", "five action roles retain labels, commands and actual string typography", () =>
        {
            var doc = Source(root); var el = Card(doc);
            for (int i = 0; i < Labels.Length; i++)
            {
                var button = Button(el, Labels[i]);
                Require((string?)button.Attribute("Style") == "{StaticResource " + Roles[i] + "}", Labels[i] + " role not adopted");
                Require((string?)button.Attribute("Command") == "{Binding " + Commands[i] + "}", Labels[i] + " command binding changed");
            }
            foreach (var profile in Enum.GetValues<TypographyProfile>()) foreach (var scale in Enum.GetValues<TextScale>())
            {
                TypographyManager.Apply(profile, scale);
                var model = new PilotModel(); var border = Load(doc, el); var host = Host(border, model); Arrange(border, 330, 600);
                foreach (var button in Descendants<Button>(border))
                {
                    var label = Descendants<TextBlock>(button).First(t => t.Text == (string)button.Content);
                    Require(label.FontWeight == FontWeights.Medium && label.FontSize == (double)Application.Current.FindResource("AppBodyFontSize"), "String-label typography changed: " + button.Content);
                    Require(button.Command == model.Commands[(string)button.Content], "Realized command not bound to the model: " + button.Content);
                    Require(button.MinHeight == 40 && button.Padding == new Thickness(16, 10, 16, 10), "Standard action metrics changed");
                }
                host.Content = null;
            }
        });
        // History: the original attribute-only scope oracle (V1.2 pilot) failed as expected against this structure;
        // its failing log is retained in the layout-investigation evidence. This oracle keeps every original
        // check and permits exactly one additional, fully specified card-local structure plus one helper file.
        Case("scope", "all product content except allowed card attributes and the approved responsive structure is unchanged", () =>
        {
            var baseline = Environment.GetEnvironmentVariable("CADENCE_PILOT_BASELINE");
            Require(!string.IsNullOrEmpty(baseline), "Set CADENCE_PILOT_BASELINE to the exact qualified baseline export");
            var before = Source(baseline!); var after = Source(root); var b = Card(before); var a = Card(after);
            void Reset(XElement target, XElement original, params string[] attrs) { foreach (var key in attrs) target.SetAttributeValue(key, original.Attribute(key)?.Value); }
            Reset(a, b, "Style", "Padding", "Margin");
            foreach (var text in new[] { "Saved playlists", "{Binding PlaylistVisibleCountText}" }) Reset(a.Descendants(W + "TextBlock").Single(e => (string?)e.Attribute("Text") == text), b.Descendants(W + "TextBlock").Single(e => (string?)e.Attribute("Text") == text), "Style");
            foreach (var label in Labels) Reset(Button(a, label), Button(b, label), "Style");
            ApplyApprovedStructure(b);
            Require(XNode.DeepEquals(before, after), "A nonallowlisted MainWindow element, binding, label, attribute or structure changed");
            static IEnumerable<string> Files(string dir) => Directory.EnumerateFiles(Path.Combine(dir, "src"), "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/'));
            var baseFiles = Files(baseline!).ToHashSet(); var rootFiles = Files(root).ToHashSet();
            var added = rootFiles.Except(baseFiles).OrderBy(p => p).ToList(); var removed = baseFiles.Except(rootFiles).OrderBy(p => p).ToList();
            Require(removed.Count == 0, "Product files removed: " + string.Join(", ", removed));
            Require(added.SequenceEqual([HelperSource]), "Product files added beyond the approved helper: " + string.Join(", ", added));
            foreach (var rel in baseFiles)
            {
                if (rel == "src/CadenceStudio.App/MainWindow.xaml") continue;
                Require(File.ReadAllBytes(Path.Combine(baseline!, rel)).SequenceEqual(File.ReadAllBytes(Path.Combine(root, rel))), "Protected product bytes changed: " + rel);
            }
        });
        Case("helper", "BringIntoViewPadding widens only whole-element requests in its own subtree, once, without global hooks", () => Helper(root));
        Case("commands", "real view model and JSON store preserve the five commands' guards, immediate delete and persistence", PlaylistCommandCharacterisationChecks.Run);
        Case("layout", "real MainWindow layout shell preserves a complete collection row, reachable actions and whole focus rings", () => Layout(root));
        ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
    }

    // Synthetic trees: viewport 100, spacer 150, target 40, spacer 50. Expected offsets are exact arithmetic.
    static void Helper(string root)
    {
        var padding = HelperPadding();
        var text = File.ReadAllText(Path.Combine(root, HelperSource));
        foreach (var token in new[] { "EventManager", "RegisterClassHandler", "static event", "AddHandler(" })
            Require(!text.Contains(token), "Helper uses a global or class-level subscription: " + token);
        var statics = padding.OwnerType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Select(f => f.Name).ToList();
        Require(statics.SequenceEqual(["PaddingProperty"]), "Helper holds static state beyond its property: " + string.Join(", ", statics));

        (ScrollViewer viewer, StackPanel panel, Button target, Window host, List<Rect> seen) Build(double? pad)
        {
            var target = new Button { Height = 40, Content = "Target" };
            var panel = new StackPanel(); panel.Children.Add(new Border { Height = 150 }); panel.Children.Add(target); panel.Children.Add(new Border { Height = 50 });
            if (pad is not null) panel.SetValue(padding, pad.Value);
            var viewer = new ScrollViewer { Height = 100, Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var seen = new List<Rect>();
            panel.AddHandler(FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler((_, e) => seen.Add(e.TargetRect)), handledEventsToo: true);
            var host = new Window { Content = viewer }; Arrange(viewer, 200, 100);
            return (viewer, panel, target, host, seen);
        }
        double Offset(ScrollViewer v) { v.UpdateLayout(); Pump(); v.UpdateLayout(); return v.VerticalOffset; }

        var plain = Build(null); plain.target.BringIntoView();
        Require(Math.Abs(Offset(plain.viewer) - 90) < .01, $"Control: unpadded scroll offset {plain.viewer.VerticalOffset}, expected 90");
        Require(plain.seen.Count == 1, "Control: unpadded request count " + plain.seen.Count);

        var padded = Build(4); padded.target.BringIntoView();
        Require(Math.Abs(Offset(padded.viewer) - 94) < .01, $"Padded scroll offset {padded.viewer.VerticalOffset}, expected 94 (target + 4 DIP)");
        // The widened request is raised synchronously from inside the original's handler, so it may be observed first.
        Require(padded.seen.Count == 2 && padded.seen.Count(x => x.IsEmpty) == 1 && padded.seen.Count(x => x == new Rect(-4, -4, padded.target.ActualWidth + 8, 48)) == 1, "Expected the original plus exactly one widened re-raise; saw " + string.Join(" | ", padded.seen));

        var explicitRect = Build(4); explicitRect.target.BringIntoView(new Rect(0, 0, 10, 10));
        Require(Math.Abs(Offset(explicitRect.viewer) - 60) < .01 && explicitRect.seen.Count == 1, $"Explicit-rectangle request changed: offset {explicitRect.viewer.VerticalOffset}, count {explicitRect.seen.Count}");

        var self = Build(4); self.panel.BringIntoView();
        Require(self.seen.Count == 1 && self.seen[0].IsEmpty, "Request for the host panel itself was altered");

        var toggled = Build(4); toggled.panel.SetValue(padding, 6d); toggled.panel.SetValue(padding, 4d); toggled.target.BringIntoView();
        Require(Math.Abs(Offset(toggled.viewer) - 94) < .01 && toggled.seen.Count == 2, $"Re-setting the padding double-subscribed: count {toggled.seen.Count}");
        var cleared = Build(4); cleared.panel.SetValue(padding, 0d); cleared.target.BringIntoView();
        Require(Math.Abs(Offset(cleared.viewer) - 90) < .01 && cleared.seen.Count == 1, "Clearing the padding did not unsubscribe");

        // Requests that arrive with a rectangle (a nested viewer's re-raise, a caret) or for a non-FrameworkElement
        // target pass through: the outer offset equals that of an identical unpadded tree.
        double Nested(double? pad)
        {
            var inner = new StackPanel(); inner.Children.Add(new Border { Height = 120 }); var deep = new Button { Height = 30 }; inner.Children.Add(deep); inner.Children.Add(new Border { Height = 40 });
            var innerViewer = new ScrollViewer { Height = 60, Content = inner };
            var panel = new StackPanel(); panel.Children.Add(new Border { Height = 150 }); panel.Children.Add(innerViewer); panel.Children.Add(new Border { Height = 50 });
            if (pad is not null) panel.SetValue(padding, pad.Value);
            var viewer = new ScrollViewer { Height = 100, Content = panel }; var host = new Window { Content = viewer }; Arrange(viewer, 200, 100);
            deep.BringIntoView(); var offset = Offset(viewer); host.Content = null; return offset;
        }
        double Inline(double? pad)
        {
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("link"));
            var text = new TextBlock(); text.Inlines.Add(link);
            var panel = new StackPanel(); panel.Children.Add(new Border { Height = 150 }); panel.Children.Add(text); panel.Children.Add(new Border { Height = 50 });
            if (pad is not null) panel.SetValue(padding, pad.Value);
            var viewer = new ScrollViewer { Height = 100, Content = panel }; var host = new Window { Content = viewer }; Arrange(viewer, 200, 100);
            link.BringIntoView(); var offset = Offset(viewer); host.Content = null; return offset;
        }
        var (nestedPlain, nestedPadded, inlinePlain, inlinePadded) = (Nested(null), Nested(4), Inline(null), Inline(4));
        Require(nestedPlain > 0 && Math.Abs(nestedPadded - nestedPlain) < .01, $"Nested-viewer request altered: padded {nestedPadded} vs unpadded {nestedPlain}");
        Require(inlinePlain > 0 && Math.Abs(inlinePadded - inlinePlain) < .01, $"Non-FrameworkElement request altered: padded {inlinePadded} vs unpadded {inlinePlain}");

        // An unrelated viewer in the same window as a padded one is unaffected.
        var unrelatedTarget = new Button { Height = 40 }; var unrelatedPanel = new StackPanel(); unrelatedPanel.Children.Add(new Border { Height = 150 }); unrelatedPanel.Children.Add(unrelatedTarget); unrelatedPanel.Children.Add(new Border { Height = 50 });
        var unrelated = new ScrollViewer { Height = 100, Content = unrelatedPanel };
        var paddedTarget = new Button { Height = 40 }; var paddedPanel = new StackPanel(); paddedPanel.SetValue(padding, 4d); paddedPanel.Children.Add(new Border { Height = 150 }); paddedPanel.Children.Add(paddedTarget); paddedPanel.Children.Add(new Border { Height = 50 });
        var both = new StackPanel(); both.Children.Add(new ScrollViewer { Height = 100, Content = paddedPanel }); both.Children.Add(unrelated);
        var bothHost = new Window { Content = both }; Arrange(both, 200, 200);
        unrelatedTarget.BringIntoView();
        Require(Math.Abs(Offset(unrelated) - 90) < .01, $"Unrelated viewer scrolled to {unrelated.VerticalOffset}, expected 90");
        foreach (var w in new[] { plain.host, padded.host, explicitRect.host, self.host, toggled.host, cleared.host, bothHost }) w.Content = null;
    }

    static Border LoadShell(string root)
    {
        var doc = Source(root); var frame = new XElement(doc.Root!.Elements(W + "Border").Single());
        var shell = frame.Descendants(W + "Grid").Single(e => (string?)e.Attribute("Margin") == "22,18,22,18");
        // Keep the real layout shell, header, playlist workspace and fixed154 dock row.
        // Never instantiate Settings/Amazon or source MainWindow/code-behind; this is not native acceptance.
        foreach (var el in shell.Elements().Where(e => e.Name.LocalName != "Grid.RowDefinitions" && e != shell.Elements().First(x => x.Name == W + "Border") && !((string?)e.Attribute("Visibility") ?? "").Contains("IsPlaylistsActive") && !((string?)e.Attribute("Grid.Row") == "2" && e.Name == W + "Border")).ToArray()) el.Remove();
        foreach (var el in frame.DescendantsAndSelf())
        foreach (var attr in el.Attributes().Where(a => a.Name.NamespaceName.Length == 0 && (a.Name.LocalName is "Click" or "MouseLeftButtonDown" or "SizeChanged" or "IsVisibleChanged" or "TextChanged" or "GotKeyboardFocus" or "KeyDown" or "PreviewMouseLeftButtonDown" or "PreviewMouseLeftButtonUp" or "PreviewMouseMove" or "DragOver" or "Drop" || a.Name.LocalName.StartsWith("PreviewKey"))).ToArray()) attr.Remove();
        return Load(doc, frame);
    }
    // The card is the source-declared Border around the title (template parts have a TemplatedParent).
    static Border CardOf(FrameworkElement shell)
    {
        var title = Descendants<TextBlock>(shell).Single(t => t.Text == "Saved playlists");
        for (var p = VisualTreeHelper.GetParent(title); p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is Border b && b.TemplatedParent is null) return b;
        throw new InvalidOperationException("Collection card not found");
    }
    static Rect In(FrameworkElement e, Visual ancestor) => e.TransformToAncestor(ancestor).TransformBounds(new Rect(e.RenderSize));
    static string Name(Control c) => c is Button b ? (string)b.Content : c is TextBox t ? (t.ToolTip as string ?? "search box") : c.GetType().Name;

    static void Layout(string root)
    {
        var output = Environment.GetEnvironmentVariable("CADENCE_PILOT_EVIDENCE");
        Require(!string.IsNullOrEmpty(output), "Set CADENCE_PILOT_EVIDENCE for durable geometry/render evidence"); Directory.CreateDirectory(output!);
        var results = new List<object>(); var failures = new List<string>();
        var sizeFilter = Environment.GetEnvironmentVariable("CADENCE_PILOT_LAYOUT_SIZE");
        Require(string.IsNullOrEmpty(sizeFilter) || sizeFilter == "1440x900", "Unknown layout size selector");
        var sizes = sizeFilter == "1440x900" ? new[] { new Size(1440, 900) } : new[] { new Size(1260, 720), new Size(1440, 900) };
        // Populated (2), empty (0) and long (40) fixtures in every theme, profile, text size and window.
        foreach (var fixture in new[] { 2, 0, 40 })
        foreach (var theme in Enum.GetValues<AppTheme>()) foreach (var profile in Enum.GetValues<TypographyProfile>()) foreach (var scale in Enum.GetValues<TextScale>())
        foreach (var size in sizes)
        {
            ThemeManager.Apply(theme); TypographyManager.Apply(profile, scale);
            var border = LoadShell(root); var model = new PilotModel(fixture); var host = Host(border, model); Arrange(border, size.Width, size.Height);
            var card = CardOf(border); var list = Descendants<ListBox>(card).Single();
            var item = fixture > 0 ? (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(0) : null;
            var viewport = Descendants<ScrollContentPresenter>(list).FirstOrDefault();
            var listScroll = Descendants<ScrollViewer>(list).FirstOrDefault();
            var errors = new List<string>();
            Require(Math.Abs(card.ActualWidth - 330) < .1, "Test did not exercise actual330-DIP column");
            var cardBox = new Rect(0, 0, card.ActualWidth, card.ActualHeight);

            // Protected list viewport: one complete row (populated) or the whole empty state inside the list (empty).
            if (fixture > 0 && (item is null || viewport is null || item.ActualHeight <= 0 || viewport.ActualHeight + .5 < item.ActualHeight)) errors.Add("No complete first playlist row");
            if (fixture == 40 && (listScroll is null || listScroll.ExtentHeight <= listScroll.ViewportHeight + .5)) errors.Add("Long list is not scrollable");
            if (fixture == 0)
            {
                // IsVisible is always false in an unshown Window; use the element's own Visibility and arranged size.
                var empty = Descendants<StackPanel>(list.Parent as Visual ?? card).FirstOrDefault(p => !p.IsHitTestVisible && p.TemplatedParent is null && p.Visibility == Visibility.Visible);
                if (empty is null || empty.ActualHeight <= 0) errors.Add("Empty state not shown");
                else { var r = In(empty, card); var l = In(list, card); if (r.Top < l.Top - .5 || r.Bottom > l.Bottom + .5) errors.Add($"Empty state outside list ({r.Top:0.#}-{r.Bottom:0.#} vs {l.Top:0.#}-{l.Bottom:0.#})"); }
            }

            // Scroll regions: the management zone is the only ScrollViewer declared in the card source.
            var zone = LogicalTreeHelper.GetChildren(card).OfType<Grid>().SelectMany(g => LogicalTreeHelper.GetChildren(g).OfType<ScrollViewer>()).SingleOrDefault();
            if (zone is null) errors.Add("No management scroll zone");
            bool InZone(DependencyObject e) { for (var q = VisualTreeHelper.GetParent(e); q is not null; q = VisualTreeHelper.GetParent(q)) if (q == zone) return true; return false; }
            var zoneExtent = zone?.ExtentHeight; var zoneViewport = zone?.ViewportHeight;
            if (zone is not null && size.Width == 1440 && zone.ExtentHeight > zone.ViewportHeight + .5) errors.Add($"Default size does not present the top section at natural height ({zone.ViewportHeight:0.##}/{zone.ExtentHeight:0.##})");

            // At rest: everything outside the zone is fully visible inside the card; labels are never clipped.
            var buttonBounds = new List<object>();
            foreach (var button in Descendants<Button>(card).Where(b => b.TemplatedParent is null))
            {
                var bounds = In(button, card);
                if (!InZone(button) && !cardBox.Contains(bounds)) errors.Add("Action outside card: " + button.Content);
                var label = Descendants<TextBlock>(button).FirstOrDefault(t => t.Text == (string)button.Content);
                if (label is not null && (label.ActualWidth + .5 < label.DesiredSize.Width || label.ActualHeight + .5 < label.DesiredSize.Height)) errors.Add("Clipped action text: " + button.Content);
                buttonBounds.Add(new { label = button.Content, bounds = bounds.ToString(), width = label?.ActualWidth, desiredWidth = label?.DesiredSize.Width, inZone = InZone(button) });
            }
            var search = Descendants<TextBox>(card).Single(t => t.Name == "PlaylistSearchTextBox");
            if (InZone(search) || !cardBox.Contains(In(search, card))) errors.Add("Search is not fixed and fully visible");

            // Reachability: each zone control, brought into view as keyboard focus does, is whole with its 3-DIP ring.
            var reach = new List<object>();
            if (zone is not null)
            {
                var zoneBox = In(Descendants<ScrollContentPresenter>(zone).First(), card);
                foreach (var control in Descendants<Control>(zone).Where(c => c.TemplatedParent is null && (c is Button || c is TextBox)))
                {
                    var name = Name(control); zone.ScrollToVerticalOffset(0); border.UpdateLayout();
                    control.BringIntoView(); border.UpdateLayout(); Pump(); border.UpdateLayout();
                    var r = In(control, card); var ring = Rect.Inflate(r, RingOutset, RingOutset);
                    var whole = zoneBox.Top <= ring.Top + .5 && ring.Bottom <= zoneBox.Bottom + .5 && zoneBox.Left <= ring.Left + .5 && ring.Right <= zoneBox.Right + .5;
                    if (!whole) errors.Add($"{name}: control or focus ring not whole after bring-into-view (ring {ring.Top:0.##}-{ring.Bottom:0.##}, zone {zoneBox.Top:0.##}-{zoneBox.Bottom:0.##})");
                    reach.Add(new { name, offset = Math.Round(zone.VerticalOffset, 3), whole });
                }
                zone.ScrollToVerticalOffset(0); border.UpdateLayout();
                var names = reach.Select(r => (string)r.GetType().GetProperty("name")!.GetValue(r)!).ToList();
                if (!names.SequenceEqual(ZoneControls)) errors.Add("Zone controls differ: " + string.Join(", ", names));
            }

            // Geometry preservation (P12-L02): zone controls keep the fixed rows' widths and the full content width,
            // whether or not the zone scrollbar is visible; the scrollbar lies in the right padding, clear of content and border.
            Rect B(string label) => In(Descendants<Button>(card).Single(b => (string)b.Content == label), card);
            if (zone is not null)
            {
                zone.ScrollToVerticalOffset(0); border.UpdateLayout();
                var (np, sq, du, de, im) = (B("New playlist"), B("Save queue"), B("Duplicate"), B("Delete"), B("Import"));
                if (Math.Abs(np.Left - du.Left) > .01 || Math.Abs(np.Width - du.Width) > .01) errors.Add($"New playlist geometry {np.Left:0.##}/{np.Width:0.##} differs from Duplicate {du.Left:0.##}/{du.Width:0.##}");
                if (Math.Abs(sq.Left - de.Left) > .01 || Math.Abs(sq.Width - de.Width) > .01) errors.Add($"Save queue geometry {sq.Left:0.##}/{sq.Width:0.##} differs from Delete {de.Left:0.##}/{de.Width:0.##}");
                if (Math.Abs(im.Right - de.Right) > .01) errors.Add($"Import right edge {im.Right:0.##} differs from content edge {de.Right:0.##}");
                var nameBox = In((FrameworkElement)Descendants<TextBox>(zone).Single(t => t.TemplatedParent is null).Parent, card);
                var searchBorder = In((FrameworkElement)((FrameworkElement)search.Parent).Parent, card);
                if (Math.Abs(nameBox.Left - searchBorder.Left) > .01 || Math.Abs(nameBox.Right - searchBorder.Right) > .01) errors.Add($"Name field {nameBox.Left:0.##}-{nameBox.Right:0.##} differs from search field {searchBorder.Left:0.##}-{searchBorder.Right:0.##}");
                var bar = Descendants<System.Windows.Controls.Primitives.ScrollBar>(zone).FirstOrDefault(b => b.Orientation == Orientation.Vertical && b.Visibility == Visibility.Visible && b.ActualWidth > 0);
                if (bar is not null)
                {
                    var r = In(bar, card); var inner = card.ActualWidth - card.BorderThickness.Right;
                    if (r.Left + .01 < de.Right + RingOutset || r.Right > inner + .01) errors.Add($"Zone scrollbar {r.Left:0.##}-{r.Right:0.##} not within the gutter {de.Right + RingOutset:0.##}-{inner:0.##}");
                }
                if (size.Width == 1260 && (zone.ComputedVerticalScrollBarVisibility != Visibility.Visible || bar is null)) errors.Add("Minimum size did not exercise a visible zone scrollbar");
            }

            var id = $"{(fixture == 2 ? "" : fixture == 0 ? "empty-" : "long-")}{theme}-{profile}-{scale}-{size.Width}x{size.Height}";
            results.Add(new { id, fixture, windowContent = size.ToString(), cardWidth = card.ActualWidth, cardHeight = card.ActualHeight, listHeight = list.ActualHeight, viewportHeight = viewport?.ActualHeight, firstRowHeight = item?.ActualHeight, zoneViewport, zoneExtent, reach, errors, buttonBounds });
            if (errors.Count > 0) failures.Add(id + ": " + string.Join("; ", errors));
            if (theme == AppTheme.DarkMonochrome && (scale == TextScale.ExtraLarge || profile == TypographyProfile.Cadence))
            {
                Save(card, Path.Combine(output!, id + "-card.png"));
                if (fixture == 2) Save(border, Path.Combine(output!, id + "-shell.png"));
            }
            host.Content = null;
        }

        // Resizing and typography changes without reload must allocate exactly as a fresh load.
        var history = new List<object>();
        if (string.IsNullOrEmpty(sizeFilter))
        {
            ThemeManager.Apply(AppTheme.DarkMonochrome); TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
            var live = LoadShell(root); var liveHost = Host(live, new PilotModel());
            var steps = new (TypographyProfile p, TextScale s, Size size)[]
            {
                (TypographyProfile.Cadence, TextScale.Standard, new Size(1440, 900)), (TypographyProfile.Cadence, TextScale.Standard, new Size(1260, 720)),
                (TypographyProfile.Cadence, TextScale.ExtraLarge, new Size(1260, 720)), (TypographyProfile.Cadence, TextScale.ExtraLarge, new Size(1440, 900)),
                (TypographyProfile.Cadence, TextScale.Standard, new Size(1440, 900)), (TypographyProfile.Clear, TextScale.ExtraLarge, new Size(1260, 720)),
                (TypographyProfile.Precision, TextScale.Standard, new Size(1260, 720)), (TypographyProfile.Precision, TextScale.Standard, new Size(1440, 900)),
                (TypographyProfile.Cadence, TextScale.Large, new Size(1260, 720)),
            };
            foreach (var (p, s, size) in steps)
            {
                TypographyManager.Apply(p, s); Arrange(live, size.Width, size.Height);
                var liveCard = CardOf(live);
                var liveList = Descendants<ListBox>(liveCard).Single().ActualHeight;
                var liveZone = LogicalTreeHelper.GetChildren(liveCard).OfType<Grid>().SelectMany(g => LogicalTreeHelper.GetChildren(g).OfType<ScrollViewer>()).Single();
                var freshRow = results.Select(r => JsonSerializer.SerializeToElement(r)).Single(r => r.GetProperty("id").GetString() == $"DarkMonochrome-{p}-{s}-{size.Width}x{size.Height}");
                var fresh = freshRow.GetProperty("listHeight").GetDouble();
                var (freshZoneViewport, freshZoneExtent) = (freshRow.GetProperty("zoneViewport").GetDouble(), freshRow.GetProperty("zoneExtent").GetDouble());
                var liveNew = In(Descendants<Button>(liveCard).Single(b => (string)b.Content == "New playlist"), liveCard).Width;
                history.Add(new { profile = p.ToString(), scale = s.ToString(), window = $"{size.Width}x{size.Height}", liveList, fresh, liveZoneViewport = liveZone.ViewportHeight, freshZoneViewport, liveZoneExtent = liveZone.ExtentHeight, freshZoneExtent, liveNewPlaylistWidth = liveNew });
                if (Math.Abs(liveList - fresh) > .5) failures.Add($"history {p}/{s}/{size.Width}x{size.Height}: live list {liveList:0.###} vs fresh {fresh:0.###}");
                if (Math.Abs(liveZone.ViewportHeight - freshZoneViewport) > .5 || Math.Abs(liveZone.ExtentHeight - freshZoneExtent) > .5) failures.Add($"history {p}/{s}/{size.Width}x{size.Height}: live zone {liveZone.ViewportHeight:0.###}/{liveZone.ExtentHeight:0.###} vs fresh {freshZoneViewport:0.###}/{freshZoneExtent:0.###}");
                if (Math.Abs(liveNew - 142) > .01) failures.Add($"history {p}/{s}/{size.Width}x{size.Height}: live New playlist width {liveNew:0.##}");
            }
            liveHost.Content = null;
        }

        File.WriteAllText(Path.Combine(output!, "geometry.json"), JsonSerializer.Serialize(new { method = "Actual source content shell at requested DIP bounds; no HWND, code-behind/responsive callbacks, native chrome or live behavior. Hidden workspaces removed; excluded Settings/Amazon not instantiated. Bring-into-view is invoked directly (the call keyboard focus makes); real keyboard focus needs a native run.", scenarios = results, history, failures }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Playlist shell layout scenarios: {results.Count}; history steps: {history.Count}; failures: {failures.Count}");
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(12)));
    }
    static void Save(FrameworkElement element, string path)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(element);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(path); encoder.Save(stream);
    }
    public sealed class ProbeCommand : ICommand
    {
        public int Calls { get; private set; }
        public bool CanExecute(object? p) => true;
        public void Execute(object? p) => Calls++;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
    public sealed class PilotModel
    {
        public Dictionary<string, ProbeCommand> Commands { get; } = Labels.ToDictionary(s => s, _ => new ProbeCommand());
        public ICommand ImportPlaylistCommand => Commands["Import"];
        public ICommand CreatePlaylistCommand => Commands["New playlist"];
        public ICommand SaveQueueAsPlaylistCommand => Commands["Save queue"];
        public ICommand DuplicatePlaylistCommand => Commands["Duplicate"];
        public ICommand DeletePlaylistCommand => Commands["Delete"];
        public ObservableCollection<SavedPlaylist> Playlists { get; } = [];
        public ICollectionView PlaylistsView { get; }
        public SavedPlaylist? SelectedPlaylist { get; set; }
        public string PlaylistNameText { get; set; } = "Generated collection";
        public string PlaylistSearchText { get; set; } = "";
        public string PlaylistVisibleCountText => Playlists.Count == 1 ? "1 playlist" : $"{Playlists.Count} playlists";
        public string SelectedPlaylistName => SelectedPlaylist?.Name ?? "";
        public string SelectedPlaylistCountText => "No tracks";
        public ObservableCollection<Track> SelectedPlaylistTracks { get; } = [];
        public string ActiveSection => "Playlists";
        public string SectionSubtitle => "Saved collections and playlist management";
        public string PlaybackStatusText => "Idle";
        public string LibrarySearchText { get; set; } = "";
        public bool IsPlaylistsActive => true;
        public bool IsSettingsActive => false;
        public bool IsAmazonMusicActive => false;
        public bool IsLibraryActive => false;
        public bool IsQueueActive => false;
        public bool IsNowPlayingExpanded => false;
        public string NowPlayingTitle => "Nothing playing";
        public string NowPlayingArtist => "Generated fixture";
        public string VersionText => "1.7.0";
        public PilotModel(int count = 2)
        {
            string[] names = ["A generated playlist", "A second generated playlist"];
            for (int i = 0; i < count; i++) Playlists.Add(new SavedPlaylist { Name = i < 2 ? names[i] : $"Generated playlist {i + 1}" });
            PlaylistsView = CollectionViewSource.GetDefaultView(Playlists); SelectedPlaylist = Playlists.FirstOrDefault();
        }
    }
}
