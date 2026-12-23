using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CadenceStudio.App;
using CadenceStudio.App.Services;
using CadenceStudio.Core;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;
using CadenceStudio.Core.Updates;
using CadenceStudio.Core.Updates.Installer;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;

// v1.8.1 (F-R2-01): the startup notice for an update that waits for a Windows restart. Drives the production
// path (InstallerUpdateService.TryStartRecovery -> UpdateRestartDialog.ShowForStartup) with a real journal in an
// isolated update root. No Setup or updater is ever started.
internal static class UpdateRestartDialogChecks
{
    static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    internal static void Run(Action<string, Action> check)
    {
        UpdateIsolationHarness.BindOrInherit("restart-dialog-tests");
        var work = Directory.CreateTempSubdirectory("CadenceStudio-restart-dialog-").FullName;

        check("Update restart notice: follows the saved theme and text size, with no owner, on the startup thread", () =>
        {
            foreach (var theme in Enum.GetValues<AppTheme>())
                foreach (var scale in Enum.GetValues<TextScale>())
                {
                    var paths = Profile(work, theme, scale);
                    var seen = Show(() => UpdateRestartDialog.ShowForStartup(paths, new FileAppLogger(paths)), dialog =>
                    {
                        var name = $"{theme}/{scale}";
                        Color Of(Brush brush) => ((SolidColorBrush)brush).Color;
                        Require(ThemeManager.CurrentTheme == theme, name + ": saved theme not applied");
                        Require(Of(dialog.Background) == WpfDesignChecks.Expected(theme, "Window"), name + ": window colour");
                        Require(Of(dialog.MessageText.Foreground) == WpfDesignChecks.Expected(theme, "TextPrimary"), name + ": message colour");
                        Require(Of(dialog.DetailText.Foreground) == WpfDesignChecks.Expected(theme, "TextSecondary"), name + ": detail colour");
                        Require(dialog.MessageText.Text == "Restart Windows to finish the Cadence Studio update.", name + ": the warning changed");
                        Require(dialog.Owner is null && dialog.ShowInTaskbar && dialog.IsVisible, name + ": must be findable without an owner");
                        Require(dialog.ActualHeight < SystemParameters.WorkArea.Height, name + ": taller than the screen");
                        foreach (var element in new FrameworkElement[] { dialog.MessageText, dialog.DetailText, dialog.OkButton })
                        {
                            var bounds = element.TransformToAncestor(dialog).TransformBounds(new Rect(element.RenderSize));
                            Require(bounds.Height > 0 && bounds.Left >= 0 && bounds.Right <= dialog.ActualWidth && bounds.Bottom <= dialog.ActualHeight,
                                $"{name}: {element.Name} is clipped ({bounds} in {dialog.ActualWidth}x{dialog.ActualHeight})");
                        }
                        Save(dialog, $"{theme}-{scale}");
                        dialog.Close();
                    });
                    Require(seen == 1, "dialog was not shown exactly once");
                }
        });

        check("Update restart notice: no way of dismissing it, and no failure to show it, lets the start continue", () =>
        {
            var install = Path.Combine(work, "Cadence Studio");
            var journal = RestartPending(install);
            var before = File.ReadAllText(journal);
            var block = File.ReadAllText(InstallerUpdateBlock.PathFor());
            var paths = Profile(work, AppTheme.OledBlack, TextScale.Standard);
            void Starts(string how, Action notice)
            {
                Require(InstallerUpdateService.TryStartRecovery(install, _ => { }, notice), how + ": the application would have started");
                Require(File.ReadAllText(journal) == before, how + ": the journal changed");
                Require(File.ReadAllText(InstallerUpdateBlock.PathFor()) == block, how + ": the block changed");
            }
            void Dismissed(string how, Action<UpdateRestartDialog> dismiss) => Starts(how, () =>
                Require(Show(() => UpdateRestartDialog.ShowForStartup(paths, new FileAppLogger(paths)), dismiss) == 1, how + ": not shown"));

            Dismissed("OK", d => Click(d.OkButton));
            Dismissed("title-bar close", d => Click(d.CloseButton));
            Dismissed("Escape", d => Press(d, Key.Escape));
            Dismissed("Enter", d => Press(d, Key.Enter));
            Dismissed("Alt+F4", d => d.Close());
            foreach (var failure in new Exception[] { new IOException("x"), new InvalidDataException("x"), new UnauthorizedAccessException("x"), new InvalidOperationException("x") })
                Starts("failing with " + failure.GetType().Name, () => throw failure);

            // Control: with no waiting update the same call lets the application start and shows nothing.
            Require(!InstallerUpdateService.TryStartRecovery(Path.Combine(work, "Other"), _ => { }, () => throw new InvalidOperationException("shown")), "control");
            File.Delete(InstallerUpdateBlock.PathFor());
            File.Delete(journal);
        });

        ThemeManager.Apply(AppTheme.DarkMonochrome);
        TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
        try { Directory.Delete(work, recursive: true); } catch (IOException) { }
    }

    static AppPaths Profile(string work, AppTheme theme, TextScale scale)
    {
        var paths = new AppPaths(Path.Combine(work, $"profile-{theme}-{scale}"));
        var settings = new AppSettings { Theme = theme, TextSize = scale };
        new JsonSessionService(paths, new FileAppLogger(paths)).SaveAsync(settings).GetAwaiter().GetResult();
        return paths;
    }

    /// <summary>Runs the blocking call and hands each shown dialog to <paramref name="act"/> inside its modal loop.</summary>
    static int Show(Action blocking, Action<UpdateRestartDialog> act)
    {
        var count = 0;
        Exception? failure = null;
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            if (Application.Current.Windows.OfType<UpdateRestartDialog>().FirstOrDefault(d => d.IsLoaded) is not { } dialog) return;
            timer.Stop();
            count++;
            try { act(dialog); }
            catch (Exception exception) { failure = exception; dialog.Close(); }
        };
        timer.Start();
        try { blocking(); } finally { timer.Stop(); }
        if (failure is not null) throw failure;
        return count;
    }

    static void Click(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    static void Press(Window window, Key key)
    {
        var source = PresentationSource.FromVisual(window)!;
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
    }

    static void Save(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("CADENCE_RESTART_DIALOG_EVIDENCE") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(directory, name + ".png"));
        png.Save(file);
    }

    /// <summary>A small receipt-verified installation with a transaction that waits for a Windows restart.</summary>
    static string RestartPending(string install)
    {
        string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var runner = Encoding.UTF8.GetBytes("not a program");
        Directory.CreateDirectory(Path.Combine(install, "updater"));
        File.WriteAllBytes(Path.Combine(install, "CadenceStudio.exe"), runner);
        File.WriteAllBytes(Path.Combine(install, "updater", InstallerUpdateProtocol.UpdaterExecutableName), runner);
        File.WriteAllText(Path.Combine(install, InstallerUpdateProtocol.ReceiptFileName), JsonSerializer.Serialize(new
        {
            formatVersion = 1, appId = ProductInfo.AppId, innoAppId = InstallerUpdateProtocol.InnoAppId,
            version = ProductInfo.InformationalVersion, architecture = UpdateMaterials.Architecture,
            files = new Dictionary<string, string>
            {
                ["CadenceStudio.exe"] = Hash(runner), ["updater/" + InstallerUpdateProtocol.UpdaterExecutableName] = Hash(runner)
            }
        }));

        var target = string.Equals(ProductInfo.UpdateChannel, "development", StringComparison.Ordinal)
            ? "1.99.0-dev.1"
            : "1.99.0";
        var name = InstallerUpdateProtocol.ExpectedInstallerFileName(target, UpdateMaterials.Architecture);
        var url = InstallerUpdateProtocol.ExpectedDownloadUrl(target, name);
        var manifest = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schemaVersion"] = 4, ["manifestSequence"] = 1, ["appId"] = ProductInfo.AppId, ["displayName"] = "Cadence Studio",
            ["platform"] = "windows", ["architecture"] = UpdateMaterials.Architecture, ["channel"] = ProductInfo.UpdateChannel, ["version"] = target,
            ["publishedAt"] = "2026-12-21T12:00:00Z", ["minimumVersion"] = "1.8.1", ["updaterProtocolVersion"] = 4,
            ["minimumUpdaterProtocolVersion"] = 4, ["mandatory"] = false, ["mandatoryReason"] = null,
            ["releaseNotesUrl"] = "docs/releases/v" + target + ".md", ["changelogUrl"] = "CHANGELOG.md",
            ["installer"] = new JsonObject
            {
                ["packageKind"] = "inno-setup", ["installScope"] = "per-user", ["innoAppId"] = InstallerUpdateProtocol.InnoAppId,
                ["fileName"] = name, ["downloadUrl"] = url, ["size"] = 1, ["sha256"] = new string('a', 64),
                ["signature"] = new JsonObject
                {
                    ["algorithm"] = "ecdsa-sha256", ["fileName"] = name + ".sig", ["downloadUrl"] = url + ".sig", ["size"] = 1,
                    ["sha256"] = new string('b', 64), ["keyId"] = "none", ["publicKeySha256"] = new string('c', 64)
                },
                ["authenticodeSignerThumbprint"] = null
            },
            ["source"] = new JsonObject { ["repositoryUrl"] = "https://github.com/MikereDD/Cadence-Studio", ["tag"] = "v" + target, ["commit"] = new string('a', 40) },
            ["rollback"] = new JsonObject { ["supported"] = true, ["retainVersions"] = 1, ["minimumRollbackVersion"] = "1.8.1" }
        }.ToJsonString());
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var t = InstallerTransactionStore.Prepare(install, manifest, [1], InstallerReleaseManifest.Parse(manifest), self.Id, self.StartTime.ToUniversalTime().Ticks);
        Directory.CreateDirectory(t.RunnerRoot);
        File.WriteAllBytes(Path.Combine(t.RunnerRoot, InstallerUpdateProtocol.UpdaterExecutableName), runner);
        using (InstallerTransactionStore.AcquireLock(t))
            InstallerTransactionStore.Transition(t, InstallerUpdateState.RebootPending, "waiting for a restart", x => x with
            {
                SetupBootIdentity = WindowsBootSession.Identity(),
                RunnerFiles = new() { [InstallerUpdateProtocol.UpdaterExecutableName] = Hash(runner) }
            });
        InstallerUpdateBlock.Write(t.TransactionId, InstallerUpdateBlockKind.RebootPending, "Restart Windows to finish the Cadence Studio update.", install);
        return t.TransactionFile;
    }
}
