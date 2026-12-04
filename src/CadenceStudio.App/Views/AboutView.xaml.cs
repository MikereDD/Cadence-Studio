using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CadenceStudio.App.Support;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;

namespace CadenceStudio.App.Views;

public partial class AboutView : UserControl
{
    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;
    private readonly AppPaths _paths;


    public AboutView()
    {
        var testProfile = Environment.GetEnvironmentVariable(
            "CADENCE_V2_TEST_PROFILE");

        _paths = new AppPaths(
            string.IsNullOrWhiteSpace(testProfile)
                ? null
                : testProfile);

        InitializeComponent();



        ReleaseStageText.Text = string.Equals(
            ProductInfo.UpdateChannel,
            "development",
            StringComparison.Ordinal)
            ? "DEVELOPMENT BUILD"
            : "STABLE RELEASE";


    }


    private void OpenLogs_Click(object sender, RoutedEventArgs e) => OpenPath(_paths.Logs);
    private void OpenCache_Click(object sender, RoutedEventArgs e) => OpenPath(_paths.Cache);
    private void OpenData_Click(object sender, RoutedEventArgs e) => OpenPath(_paths.Root);

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel is not { } viewModel)
            {
                DiagnosticsStatusText.Text =
                    "Application diagnostics are not available.";
                return;
            }

            Clipboard.SetText(
                DiagnosticsReportBuilder.Build(viewModel, _paths));
            DiagnosticsStatusText.Text = "Diagnostics copied to the clipboard.";
        }
        catch (Exception exception)
        {
            DiagnosticsStatusText.Text = $"Could not copy diagnostics: {exception.Message}";
        }
    }

    private void ViewNotices_Click(object sender, RoutedEventArgs e)
    {
        var noticesPath = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
        if (!File.Exists(noticesPath))
        {
            const string message =
                "The third-party notices file was not found beside the application executable.";

            if (Window.GetWindow(this) is { } owner)
            {
                MessageBox.Show(owner, message, "Cadence Studio",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(message, "Cadence Studio",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        OpenPath(noticesPath);
    }

    private void OpenPath(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            DiagnosticsStatusText.Text = $"Opened {path}";
        }
        catch (Exception exception)
        {
            DiagnosticsStatusText.Text = $"Could not open path: {exception.Message}";
        }
    }


}
