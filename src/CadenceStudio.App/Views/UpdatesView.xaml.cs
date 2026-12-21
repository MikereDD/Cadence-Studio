using System.Windows;
using System.Windows.Controls;
using CadenceStudio.Core;
using CadenceStudio.Core.Updates;
using CadenceStudio.Core.Updates.Installer;

namespace CadenceStudio.App.Views;

public partial class UpdatesView : UserControl
{
    // Protocol 4: installer-managed updates from the separate installer feed. The legacy
    // release-manifest/ZIP path is never consulted by this build.
    private readonly IInstallerUpdateFeed _feed = InstallerUpdateFeedConfiguration.Create();
    private CancellationTokenSource? _updateCheckCancellation;
    private InstallerCheckResult? _eligibleUpdate;
    private bool _operationInProgress;

    public UpdatesView()
    {
        InitializeComponent();
        LoadChangelog();

        Loaded += UpdatesView_Loaded;
        Unloaded += UpdatesView_Unloaded;

        UpdatePolicyText.Text =
            $"{ProductInfo.DisplayVersion} • {Capitalize(ProductInfo.UpdateChannel)}" +
            (InstallerUpdateFeedConfiguration.IsQualificationBuild ? " • QUALIFICATION BUILD (test signing key)" : string.Empty);
    }

    private bool IsIsolatedProfile =>
        !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE"));

    private bool HasEligibleUpdate =>
        !IsIsolatedProfile &&
        _eligibleUpdate?.State == InstallerCheckState.UpdateAvailable;

    private void UpdatesView_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshOperationControls();
    }

    private void UpdatesView_Unloaded(object sender, RoutedEventArgs e)
    {
        // Cancel discovery only. The owning operation retains its
        // cancellation source and operation lock until completion.
        _updateCheckCancellation?.Cancel();
    }

    private void RefreshOperationControls()
    {
        UpdateCheckButton.IsEnabled = !_operationInProgress;
        DryRunButton.IsEnabled = !_operationInProgress;

        var eligible = HasEligibleUpdate;

        InstallButton.IsEnabled =
            !_operationInProgress && eligible;

        InstallButton.Visibility =
            eligible ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool TryBeginOperation()
    {
        if (_operationInProgress || !IsLoaded)
            return false;

        _operationInProgress = true;
        RefreshOperationControls();
        return true;
    }

    private void EndOperation()
    {
        _operationInProgress = false;

        // A persistent Settings view may be unloaded and later
        // reused. Do not leave its controls in a stale busy state.
        RefreshOperationControls();
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBeginOperation())
            return;

        using var cancellation = new CancellationTokenSource();
        _updateCheckCancellation = cancellation;

        _eligibleUpdate = null;
        RefreshOperationControls();

        UpdateStatusText.Text = "Checking for updates...";

        try
        {
            var blocked = await Task.Run(Services.InstallerUpdateService.RefreshBlock, cancellation.Token);
            var result = await new InstallerUpdateDiscovery(_feed, new ManifestReplayStateStore())
                .CheckAsync(ProductInfo.InformationalVersion, cancellation.Token);

            cancellation.Token.ThrowIfCancellationRequested();

            if (ReferenceEquals(_updateCheckCancellation, cancellation))
            {
                _eligibleUpdate = blocked is null ? result : null;
                UpdateStatusText.Text = blocked is null
                    ? result.Message
                    : result.Message + " Automatic updates are paused: " + blocked;
            }
        }
        catch (OperationCanceledException)
        {
            _eligibleUpdate = null;
            UpdateStatusText.Text = "Update check canceled.";
        }
        catch (Exception exception)
        {
            _eligibleUpdate = null;
            UpdateStatusText.Text =
                $"Update check failed: {exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(_updateCheckCancellation, cancellation))
                _updateCheckCancellation = null;

            EndOperation();
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || !IsLoaded)
            return;

        if (IsIsolatedProfile)
        {
            UpdateStatusText.Text =
                "Update installation is disabled in an isolated test profile.";
            return;
        }

        var eligible = _eligibleUpdate;

        if (eligible is null || !HasEligibleUpdate)
        {
            UpdateStatusText.Text =
                "Check for an eligible update before installing.";
            RefreshOperationControls();
            return;
        }

        if (!TryBeginOperation())
            return;

        // An installation attempt consumes the displayed eligibility.
        // A failed attempt requires a fresh update check.
        _eligibleUpdate = null;
        RefreshOperationControls();

        try
        {
            UpdateStatusText.Text =
                "Downloading and verifying the signed installer...";

            await Services.InstallerUpdateService.InstallAsync(eligible, _feed);
        }
        catch (Exception exception)
        {
            UpdateStatusText.Text =
                $"Update rejected: {exception.Message}";
        }
        finally
        {
            EndOperation();
        }
    }

    private async void DryRun_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || !IsLoaded)
            return;

        if (IsIsolatedProfile)
        {
            UpdateStatusText.Text =
                "Updater handoff is disabled in an isolated test profile.";
            return;
        }

        if (!TryBeginOperation())
            return;

        try
        {
            UpdateStatusText.Text = "Testing updater handoff...";

            UpdateStatusText.Text =
                await Services.UpdateDryRunService.RunAsync(null);
        }
        catch (Exception exception)
        {
            UpdateStatusText.Text =
                $"Dry run failed: {exception.Message}";
        }
        finally
        {
            EndOperation();
        }
    }

    private void LoadChangelog()
    {
        ChangelogContent.Children.Clear();

        try
        {
            using var stream = typeof(UpdatesView).Assembly
                .GetManifestResourceStream("CadenceStudio.Changelog.md");

            if (stream is null)
            {
                AddChangelogText(
                    "The bundled changelog is unavailable.",
                    heading: false);
                return;
            }

            using var reader = new System.IO.StreamReader(stream);

            string? line;

            while ((line = reader.ReadLine()) is not null)
            {
                var text = line.Trim();

                if (string.IsNullOrWhiteSpace(text) ||
                    text.Equals("# Changelog",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (text.StartsWith("## ", StringComparison.Ordinal))
                {
                    AddChangelogText(text[3..], heading: true);
                    continue;
                }

                if (text.StartsWith("- ", StringComparison.Ordinal))
                {
                    AddChangelogText(
                        "• " + text[2..],
                        heading: false,
                        bullet: true);
                    continue;
                }

                AddChangelogText(text, heading: false);
            }
        }
        catch (Exception)
        {
            ChangelogContent.Children.Clear();

            AddChangelogText(
                "The bundled changelog could not be displayed.",
                heading: false);
        }
    }

    private void AddChangelogText(
        string value,
        bool heading,
        bool bullet = false)
    {
        var text = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = heading
                ? FontWeights.SemiBold
                : FontWeights.Medium,
            Margin = heading
                ? new Thickness(0, 18, 0, 8)
                : new Thickness(bullet ? 12 : 0, 0, 0, 6)
        };

        text.SetResourceReference(
            TextBlock.FontFamilyProperty,
            heading
                ? "AppDisplayFontFamily"
                : "AppBodyFontFamily");

        text.SetResourceReference(
            TextBlock.FontSizeProperty,
            heading
                ? "AppPanelTitleFontSize"
                : "AppBodyFontSize");

        text.SetResourceReference(
            TextBlock.ForegroundProperty,
            heading
                ? "AccentBrush"
                : "TextPrimaryBrush");

        ChangelogContent.Children.Add(text);
    }
    private static string Capitalize(string value) =>
        string.IsNullOrEmpty(value)
            ? value
            : char.ToUpperInvariant(value[0]) + value[1..];
}
