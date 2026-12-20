using System.IO;
using System.Security.Cryptography;
using System.Reflection;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using CadenceStudio.App;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;
using CadenceStudio.Library.M3.Tests;

internal static partial class LibraryKeyboardRoutingChecks
{
    static readonly string[] OutsideTreeFieldNames = ["LibrarySearchTextBox", "GlobalSearchTextBox", "GlobalSearchResultsList", "QueueSearchTextBox"];
    internal static void Run(Action<string, Action> check, string sourceRoot)
    {
        CheckCapture(check);
        check("V1.5 queue status: the empty-queue status does not outlive the empty queue", () =>
        {
            // Root cause: OnQueueChanged writes "Queue is empty" at count 0; when the queue is repopulated with tracks
            // that already have artwork, no artwork pass is scheduled, so nothing replaced the stale status.
            using var fixture = new RoutingFixture();
            var vm = fixture.ViewModel;
            var onQueueChanged = typeof(MainWindowViewModel).GetMethod("OnQueueChanged", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("OnQueueChanged not found");
            vm.Queue.Clear();
            onQueueChanged.Invoke(vm, null);
            Require(vm.QueueArtworkStatus == "Queue is empty", "empty queue status: " + vm.QueueArtworkStatus);
            vm.Queue.Add(new Track { FilePath = Path.Combine(Path.GetTempPath(), "v15-queue-status.mp3"), Title = "Artwork track", ArtworkBytes = [1, 2, 3] });
            onQueueChanged.Invoke(vm, null);
            Require(vm.Queue.Count == 1 && vm.QueueArtworkStatus != "Queue is empty",
                "populated queue still reports: " + vm.QueueArtworkStatus);
            Require(vm.QueueArtworkStatus == "Every queued track already has artwork", "status: " + vm.QueueArtworkStatus);
        });
        check("Transport dock blocks directional traversal but keeps Tab navigation", () =>
        {
            using var fixture = new RoutingFixture();
            var dock = (Grid)fixture.Window.FindName("PlayerDockLayoutGrid");
            Require(KeyboardNavigation.GetDirectionalNavigation(dock) == KeyboardNavigationMode.None,
                "Arrows can walk the transport dock into the sliders");
            Require(KeyboardNavigation.GetTabNavigation(dock) == KeyboardNavigationMode.Continue,
                "Transport controls must stay in the normal Tab order");
        });
        check("Library selection distinguishes active and inactive tree focus", () =>
        {
            var design = System.Xml.Linq.XDocument.Load(Path.Combine(sourceRoot, "src/CadenceStudio.App/Themes/CadenceDesignSystem.xaml"));
            System.Xml.Linq.XNamespace w = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var style = design.Descendants(w + "Style").Single(s => (string?)s.Attribute(x + "Key") == "CadenceTreeItemStyle");
            var triggers = style.Descendants(w + "ControlTemplate.Triggers").Single(t => t.Elements(w + "Trigger")
                .Any(e => (string?)e.Attribute("Property") == "IsKeyboardFocusWithin"));
            bool HasSelection(string active, string brush) => triggers.Elements(w + "MultiTrigger").Any(t =>
            {
                var conditions = t.Descendants(w + "Condition").ToDictionary(e => e.Attribute("Property")!.Value, e => e.Attribute("Value")!.Value);
                return conditions.Count == 2 && conditions.GetValueOrDefault("IsSelected") == "True"
                    && conditions.GetValueOrDefault("Selector.IsSelectionActive") == active
                    && t.Elements(w + "Setter").Any(s => (string?)s.Attribute("TargetName") == "RowShell"
                        && (string?)s.Attribute("Property") == "Background" && (string?)s.Attribute("Value") == "{DynamicResource " + brush + "}");
            });
            Require(HasSelection("True", "AccentSoftBrush") && HasSelection("False", "SurfaceHoverBrush"),
                "Selected Library row must use separate active and inactive backgrounds");
        });
        check("Library Right navigation reaches tree without seeking playback", () =>
        {
            using var fixture = new RoutingFixture();
            var before = fixture.ViewModel.PositionSeconds;
            var e = fixture.Press(fixture.Tree, Key.Right);
            Require(fixture.Player.Seeks == 0 && fixture.ViewModel.PositionSeconds == before,
                $"Right navigation sought playback: {before} -> {fixture.ViewModel.PositionSeconds}; seek calls {fixture.Player.Seeks}");
            Require(!e.Handled && fixture.TreePreviewCount == 1, "Window consumed Right before the tree received it");
        });
        check("Library Left navigation does not seek playback", () =>
        {
            using var f = new RoutingFixture();
            var before = f.ViewModel.PositionSeconds;
            var e = f.Press(f.Tree, Key.Left);
            Require(f.Player.Seeks == 0 && f.ViewModel.PositionSeconds == before && !e.Handled,
                "Left folder navigation was intercepted for playback seeking");
        });
        check("Library Up and Down navigation cannot change volume", () =>
        {
            using var f = new RoutingFixture();
            foreach (var key in new[] { Key.Up, Key.Down })
            {
                var before = f.ViewModel.Volume;
                var e = f.Press(f.Tree, key);
                Require(f.ViewModel.Volume == before && !e.Handled, $"{key} navigation changed volume {before} -> {f.ViewModel.Volume}");
            }
        });
        check("Library Space does not unexpectedly activate playback", () =>
        {
            using var f = new RoutingFixture();
            var before = f.Player.Activations;
            var e = f.Press(f.Tree, Key.Space);
            Require(f.Player.Activations == before && !e.Handled, "Tree Space unexpectedly activated the global playback command");
        });
        check("Library bare letters do not change mute shuffle or repeat", () =>
        {
            using var f = new RoutingFixture();
            var before = (f.ViewModel.IsMuted, f.ViewModel.IsShuffleEnabled, f.ViewModel.RepeatMode);
            foreach (var key in new[] { Key.M, Key.S, Key.R })
            {
                var e = f.Press(f.Tree, key);
                Require(!e.Handled, $"Global shortcut consumed Library type-to-select key {key}");
                Require(before == (f.ViewModel.IsMuted, f.ViewModel.IsShuffleEnabled, f.ViewModel.RepeatMode),
                    "Library type-to-select changed playback options");
            }
        });
        check("Library remaining navigation and context keys stay unconsumed", () =>
        {
            using var f = new RoutingFixture();
            foreach (var key in new[] { Key.Home, Key.End, Key.PageUp, Key.PageDown, Key.Enter, Key.Tab, Key.Apps, Key.Escape, Key.F10 })
            {
                var e = f.Press(f.Tree, key);
                Require(!e.Handled && f.Player.Seeks == 0 && f.Player.Activations == 0,
                    $"Window intercepted Library {key} or activated playback");
            }
        });
        check("Tree item and descendant row action retain input ownership", () =>
        {
            using var f = new RoutingFixture();
            f.Tree.ItemsSource = null;
            var row = new TreeViewItem();
            var button = new Button { Content = "Explicit row action" };
            row.Header = button;
            f.Tree.Items.Add(row);
            f.Tree.Measure(new Size(300, 300)); f.Tree.Arrange(new Rect(0, 0, 300, 300)); f.Tree.UpdateLayout();
            Require(Descendants<Button>(f.Tree).Contains(button), "Row action was not realised inside the real Library tree");
            foreach (var source in new UIElement[] { row, button })
                foreach (var key in new[] { Key.Right, Key.Up, Key.Space, Key.Enter, Key.M, Key.S, Key.R })
                {
                    var e = f.Press(source, key);
                    Require(!e.Handled && f.Player.Seeks == 0 && f.Player.Activations == 0 && f.ViewModel.Volume == 0.5,
                        $"{source.GetType().Name} {key} was intercepted before its own handler");
                }
        });
        check("Focus departure restores legitimate global seek volume and playback shortcuts", () =>
        {
            using var f = new RoutingFixture();
            // Event provenance models focus departure; real focus/Tab movement is tested natively.
            var outside = (UIElement)f.Window.Content;
            var position = f.ViewModel.PositionSeconds;
            Require(f.Press(outside, Key.Right).Handled && f.Player.Seeks == 1 && f.ViewModel.PositionSeconds == position + 5,
                "Global Right seek was disabled outside Library");
            var volume = f.ViewModel.Volume;
            Require(f.Press(outside, Key.Up).Handled && Math.Abs(f.ViewModel.Volume - volume - 0.05) < 0.000001,
                "Global Up volume was disabled outside Library");
            Require(f.Press(outside, Key.Space).Handled && f.Player.Activations == 1,
                "Global playback was disabled outside Library");
            var options = (f.ViewModel.IsMuted, f.ViewModel.IsShuffleEnabled, f.ViewModel.RepeatMode);
            foreach (var key in new[] { Key.M, Key.S, Key.R }) Require(f.Press(outside, key).Handled, $"Outside {key} lost its shortcut");
            Require(options.IsMuted != f.ViewModel.IsMuted && options.IsShuffleEnabled != f.ViewModel.IsShuffleEnabled && options.RepeatMode != f.ViewModel.RepeatMode,
                "Outside playback-option shortcuts no longer work");
        });
        check("Library ownership modifier matrix respects actual tree identity and ancestry", () =>
        {
            using var f = new RoutingFixture();
            var method = typeof(MainWindow).GetMethod("LibraryTreeOwnsKey", BindingFlags.NonPublic | BindingFlags.Instance);
            Require(method is not null, "Library has no keyboard-ownership predicate for the modified navigation conflicts");
            bool Own(DependencyObject? source, Key key, ModifierKeys modifiers) => (bool)method!.Invoke(f.Window, [source, key, modifiers])!;
            var navigation = new[] { Key.Left, Key.Right, Key.Up, Key.Down, Key.Home, Key.End, Key.PageUp, Key.PageDown };
            for (var bits = 0; bits < 16; bits++)
            {
                var modifiers = (ModifierKeys)bits;
                foreach (var key in navigation.Concat(new[] { Key.Enter, Key.Space, Key.Tab, Key.Apps, Key.Escape, Key.F10, Key.M, Key.S, Key.R, Key.F, Key.L, Key.O, Key.V }))
                {
                    var expected = modifiers is ModifierKeys.None or ModifierKeys.Shift ||
                        (modifiers == ModifierKeys.Control || modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) && navigation.Contains(key);
                    Require(Own(f.Tree, key, modifiers) == expected, $"Library {modifiers}+{key} ownership differs from the bounded contract");
                    Require(!Own((DependencyObject)f.Window.Content, key, modifiers), "Ownership leaked outside Library");
                    Require(!Own(new TreeView(), key, modifiers), "Ownership leaked to an unrelated TreeView");
                    Require(!Own(null, key, modifiers), "Ownership acquired missing event provenance");
                }
            }
            f.Tree.ItemsSource = null;
            var header = new TextBlock(); var run = new System.Windows.Documents.Run("Folder"); header.Inlines.Add(run);
            var item = new TreeViewItem { Header = header }; f.Tree.Items.Add(item);
            f.Tree.Measure(new Size(300, 300)); f.Tree.Arrange(new Rect(0, 0, 300, 300)); f.Tree.UpdateLayout();
            foreach (var source in new DependencyObject[] { item, header, run })
                Require(Own(source, Key.Right, ModifierKeys.Control), $"{source.GetType().Name} lost modified tree-navigation ownership");
            foreach (var name in OutsideTreeFieldNames)
                Require(!Own((DependencyObject)f.Window.FindName(name), Key.Up, ModifierKeys.None), $"Library ownership leaked into {name}");
        });
        check("Library ownership runs after Help before modified transport without replacing global search", () =>
        {
            var code = File.ReadAllText(Path.Combine(sourceRoot, "src/CadenceStudio.App/MainWindow.xaml.cs")).Replace("\r\n", "\n");
            var start = code.IndexOf("private void MainWindow_PreviewKeyDown(", StringComparison.Ordinal);
            Require(start >= 0, "Production window keyboard handler is missing");
            var body = code[start..code.IndexOf("\n    private ", start + 1, StringComparison.Ordinal)];
            var guard = body.IndexOf("if (LibraryTreeOwnsKey(e.OriginalSource as DependencyObject, e.Key, modifiers))", StringComparison.Ordinal);
            Require(guard > body.IndexOf("ShowKeyboardShortcuts();", StringComparison.Ordinal) &&
                guard < body.IndexOf("if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift)", StringComparison.Ordinal),
                "Library ownership guard is absent or runs after modified playback shortcuts / before Help");
            Require(body.Contains("if (_globalSearchKeyboard.OwnsKey(e, modifiers))\n        {\n            return;\n        }", StringComparison.Ordinal),
                "Protected global-search owner call changed");
        });
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    sealed class ProbeSource : PresentationSource
    {
        public override Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    // Real production Window and event wiring, but no HWND, audio engine, browser startup,
    // profile lookup or network service. Real OS focus/default navigation is a native gate.
    sealed class RoutingFixture : IDisposable
    {
        readonly string? previousGuard = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
        readonly Fixture services;
        readonly string hostBefore = HostTripwire();
        readonly MainWindow window;
        public MainWindowViewModel ViewModel { get; }
        public SpyPlayback Player { get; } = new();
        public MainWindow Window => window;
        public TreeView Tree { get; }
        public int TreePreviewCount { get; private set; }

        public RoutingFixture(IProcessAudioAnalyzer? analyzer = null)
        {
            services = new Fixture();
            Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", services.DirectoryPath);
            try
            {
                var app = Application.Current;
                app.Resources["AlbumArtConverter"] = new CadenceStudio.App.Converters.ByteArrayToImageSourceConverter();
                app.Resources["VisualizerStageHeightConverter"] = new CadenceStudio.App.Converters.VisualizerStageHeightConverter();
                ViewModel = new MainWindowViewModel(Player, services.Metadata, new TestEnrichment(), services.Library,
                    new TestPlaylists(), new MemorySession(),
                    services.Picker, services.Picker, services.Logger,
                    new AppSettings { SelectedSection = "Library", CloseToTray = false, Volume = 0.5 }, analyzer);
                Player.Publish();
                window = new MainWindow(ViewModel);
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1600, 900));
                content.Arrange(new Rect(0, 0, 1600, 900));
                content.UpdateLayout();
                Tree = Descendants<TreeView>(content).Single();
                Tree.PreviewKeyDown += (_, _) => TreePreviewCount++;
                Require(new WindowInteropHelper(window).Handle == IntPtr.Zero, "Offline routing fixture unexpectedly created an HWND");
            }
            catch
            {
                window?.Close();
                ViewModel?.Dispose();
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", previousGuard);
                Require(hostBefore == HostTripwire(), "Host tripwire changed during failed routing fixture setup");
                throw;
            }
        }

        public KeyEventArgs Press(UIElement source, Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, new ProbeSource { RootVisual = window }, 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            source.RaiseEvent(e);
            Require(ReferenceEquals(e.OriginalSource, source), "Routing probe changed the original input source");
            return e;
        }

        public void Dispose()
        {
            try
            {
                window.Close();
                ViewModel.Dispose();
                Require(new WindowInteropHelper(window).Handle == IntPtr.Zero, "Offline fixture acquired a native window");
            }
            finally
            {
                try { services.Dispose(); }
                finally
                {
                    Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", previousGuard);
                    Require(hostBefore == HostTripwire(), "Production profile or Startup Run value changed");
                }
            }
        }
    }

    // Fast in-test tripwire supplements (does not replace) the runner's complete
    // production inventory/watcher. No junction is traversed, including cache links.
    static string HostTripwire()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
        var values = new List<string> { key?.GetValue("Cadence Studio")?.ToString() ?? "<absent>" };
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadenceStudio");
        foreach (var relative in new[] { "session.json", "playlists.json", "cache/library-index.json", "cache/library-v2.sqlite" })
        {
            var path = root;
            var blocked = false;
            foreach (var part in relative.Split('/').Prepend(""))
            {
                path = Path.Combine(path, part);
                if (!Path.Exists(path)) { values.Add(relative + "|absent"); blocked = true; break; }
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                { values.Add(relative + "|link|" + new FileInfo(path).LinkTarget); blocked = true; break; }
            }
            if (!blocked) values.Add(relative + "|" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        }
        return string.Join("\n", values);
    }

    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var item in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return item;
    }

    sealed class MemorySession : ISessionService
    {
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppSettings());
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    sealed class SpyPlayback : IPlaybackService
    {
        public bool IsPlaybackAvailable => true;
        public PlaybackSnapshot Snapshot { get; private set; } = new(PlaybackState.Paused,
            Track.FromPath(Path.Combine(Path.GetTempPath(), "generated-routing-fixture.wav")),
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120), 0.5);
        public int Seeks { get; private set; }
        public int Activations { get; private set; }
        public event EventHandler<PlaybackSnapshot>? SnapshotChanged;
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<VisualizerFrame>? VisualizerFrameReady { add { } remove { } }
        public void Publish() => SnapshotChanged?.Invoke(this, Snapshot);
        public Task OpenAsync(Track track, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Play() { Activations++; Snapshot = Snapshot with { State = PlaybackState.Playing }; Publish(); }
        public void Pause() { Activations++; Snapshot = Snapshot with { State = PlaybackState.Paused }; Publish(); }
        public void Stop() { }
        public void Seek(TimeSpan position) { Seeks++; Snapshot = Snapshot with { Position = position }; Publish(); }
        public void PreparePaused(TimeSpan position) { }
        public void SetVolume(double volume) { Snapshot = Snapshot with { Volume = volume }; }
        public void SetEqualizer(EqualizerSettings settings) { }
        public void SetVisualizer(VisualizerSettings settings) { }
        public void Dispose() { }
    }
}
