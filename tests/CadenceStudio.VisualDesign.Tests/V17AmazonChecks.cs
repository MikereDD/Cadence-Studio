using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CadenceStudio.App.Services;
using CadenceStudio.App.Views;
using CadenceStudio.Core.Enums;

// Exercise the actual unloaded control, never a live browser or account.
internal static class V17AmazonChecks
{
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    static void Invoke(AmazonMusicView view, string name, params object[] args)
    {
        var method = typeof(AmazonMusicView).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Require(method != null, "Missing presentation transition: " + name);
        method!.Invoke(view, args);
    }

    static void Layout(AmazonMusicView view, int width, string name)
    {
        view.Measure(new Size(width, 540));
        view.Arrange(new Rect(0, 0, width, 540));
        view.UpdateLayout();
        Require(!view.IsLoaded && view.BrowserProcessId == null, "Browser started in offline fixture");
        if (Environment.GetEnvironmentVariable("CADENCE_AMAZON_EVIDENCE") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var image = new RenderTargetBitmap(width, 540, 96, 96, PixelFormats.Pbgra32);
        image.Render(view);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(dir, name + ".png"));
        png.Save(file);
    }

    internal static void Run(Action<string, Action> check)
    {
        void Test(string name, Action<AmazonMusicView> test) => check("V17 Amazon: " + name, () =>
        {
            ThemeManager.Apply(AppTheme.DarkMonochrome);
            TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
            var view = new AmazonMusicView();
            var host = new Window { Content = view }; // Receive live resource invalidation without Show.
            try { test(view); }
            finally { view.DisposeBrowser(); host.Close(); }
        });
        string Text(AmazonMusicView v, string name) => (v.FindName(name) as TextBlock)?.Text ?? "";
        Test("immersive source never falls back to paused local metadata or transport during Amazon ownership", view =>
        {
            // Isolate the source selector without constructing playback, browser or profile services.
            var t = typeof(CadenceStudio.App.ViewModels.MainWindowViewModel);
            var vm = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            object Source() => t.GetProperty("ImmersiveSource")?.GetValue(vm) ?? vm;
            void Own(bool amazon) => t.GetField("_amazonOwnsMediaKeys", flags)!.SetValue(vm, amazon);
            object? Read(string name) => Source().GetType().GetProperty(name)!.GetValue(Source());
            var observe = t.GetMethod("ObserveImmersiveAmazon", flags)!;
            var transport = typeof(AmazonMusicView).GetMethod("TryAmazonTransportAsync", flags)!
                .CreateDelegate(observe.GetParameters()[1].ParameterType, view);
            void Observe(object? snapshot) => observe.Invoke(vm, new object?[] { snapshot, transport, (Func<bool>)(() => true) });
            var type = t.Assembly.GetType("CadenceStudio.App.Models.AmazonNowPlayingSnapshot", true)!;
            object Track(string title, double seconds, bool playing = true) =>
                Activator.CreateInstance(type, title, "North", "Horizon", null, playing, false, seconds, 90d)!;
            Require(ReferenceEquals(vm, Source()), "Local source not restored");
            Own(true);
            Require(!ReferenceEquals(vm, Source()), "Local context leaked while waiting for Amazon");
            Observe(Track("Night Flight", 12));
            Require(Equals(Read("NowPlayingTitle"), "Night Flight") && Equals(Read("NowPlayingArtist"), "North") &&
                Equals(Read("NowPlayingAlbum"), "Horizon"), "Amazon metadata absent");
            var old = Source();
            var toggle = (System.Windows.Input.ICommand)Read("TogglePlaybackCommand")!;
            Require(toggle.CanExecute(null), "Active Amazon snapshot must authorize transport");
            var clockChanges = 0;
            ((System.ComponentModel.INotifyPropertyChanged)old).PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == "PositionText") clockChanges++;
            };
            old.GetType().GetMethod("SetArtwork")!.Invoke(old, new object[] { new byte[] { 1 } });
            Observe(Track("Night Flight", 14, false));
            Require(clockChanges == 1 && Equals(Read("PositionText"), "0:14") && Equals(Read("DurationText"), "1:30") &&
                Equals(Read("IsPlaybackPlaying"), false), "Amazon clock or pause state stale");
            Observe(Track("Dawn", 1));
            Require(!toggle.CanExecute(null), "Old transport still authorized");
            old.GetType().GetMethod("SetArtwork")!.Invoke(old, new object[] { new byte[] { 2 } });
            Require(Equals(Read("NowPlayingTitle"), "Dawn") && Read("NowPlayingArtwork") == null, "Late artwork leaked");
            Observe(null);
            Require(Equals(Read("NowPlayingTitle"), "Amazon Music") && Equals(Read("PositionText"), "—"), "Interruption retained metadata");
            foreach (var command in (ReadOnlySpan<string>)["PreviousCommand", "TogglePlaybackCommand", "NextCommand"])
                Require(!((System.Windows.Input.ICommand)Read(command)!).CanExecute(null), "Transport active without a valid snapshot");
            Own(false);
            Observe(Track("Delayed", 5));
            Require(ReferenceEquals(vm, Source()), "Delayed observation replaced local source");
        });
        Test("loading guidance and source", v =>
        {
            Layout(v, 1000, "loading");
            Require(Text(v, "PresentationTitle").Contains("Opening") && Text(v, "OriginText") == "music.amazon.com", "No opening state");
        });
        Test("missing runtime keeps recovery accessible at XL", v =>
        {
            TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge);
            Invoke(v, "ShowMissingRuntime");
            Layout(v, 580, "missing-xl");
            Require(v.FindName("MissingWebView2Panel") is Border { Child: ScrollViewer, Visibility: Visibility.Visible } &&
                ((FrameworkElement)v.FindName("Browser")).Visibility == Visibility.Collapsed, "Missing scrollable recovery");
        });
        Test("fatal disconnect disables reload and directs restart", v =>
        {
            Invoke(v, "MarkBrowserUnavailable");
            Layout(v, 1000, "disconnected");
            Require(!((Button)v.FindName("ReloadAmazonButton")).IsEnabled && Text(v, "PresentationDetail").Contains("Restart"), "Missing restart guidance");
        });
        Test("navigation failure survives audio refresh; successful retry clears it", v =>
        {
            Invoke(v, "ShowNavigationResult", false);
            Invoke(v, "RefreshAudioState");
            Layout(v, 940, "connection");
            Require(Text(v, "PresentationDetail").Contains("Reload"), "Lost recovery");
            Invoke(v, "ShowNavigationResult", true);
            Require(Text(v, "PresentationDetail").Contains("Sign in") && !Text(v, "PresentationDetail").Contains("Reload"), "Stale recovery");
        });
        Test("account guidance does not infer sign-in", v =>
        {
            ((TextBlock)v.FindName("OriginText")).Text = "www.amazon.com";
            Invoke(v, "ShowNavigationResult", true);
            Layout(v, 1000, "account");
            Require(Text(v, "PresentationTitle") == "Amazon account" &&
                Text(v, "PresentationDetail").Contains("sign-in"), "Missing account guidance");
        });
        Test("owned track and artist clear on ownership loss", v =>
        {
            Invoke(v, "SetNowPlayingOwnership", true);
            var type = typeof(AmazonMusicView).Assembly.GetType("CadenceStudio.App.Models.AmazonNowPlayingSnapshot", true)!;
            var track = Activator.CreateInstance(type, "Night Flight", "North", "Horizon", null, true, false, 12d, 90d)!;
            Invoke(v, "PublishNowPlaying", track);
            Layout(v, 1100, "track");
            Require(Text(v, "PresentationTitle") == "Night Flight" && Text(v, "PresentationDetail").Contains("North") && Text(v, "PresentationDetail").Contains("Horizon"), "Track not presented");
            Invoke(v, "SetNowPlayingOwnership", false);
            Require(Text(v, "PresentationTitle") != "Night Flight" && !Text(v, "PresentationDetail").Contains("North"), "Stale Amazon metadata");
        });
        Test("scaled type and narrow actions fit", v =>
        {
            var origin = (TextBlock)v.FindName("OriginText");
            var size = origin.FontSize;
            TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge);
            Layout(v, 560, "narrow-xl");
            var reload = (Button)v.FindName("ReloadAmazonButton");
            Require(origin.FontSize > size && origin.FontSize == (double)v.FindResource("AppBodyFontSize"),
                $"Scale {size}->{origin.FontSize} expected {v.FindResource("AppBodyFontSize")}");
            Require(reload.TranslatePoint(new Point(reload.ActualWidth, 0), v).X <= 560 &&
                reload.TranslatePoint(new Point(), v).Y >= origin.TranslatePoint(new Point(0, origin.ActualHeight), v).Y,
                "Narrow action row does not fit");
        });
        TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
    }
}
