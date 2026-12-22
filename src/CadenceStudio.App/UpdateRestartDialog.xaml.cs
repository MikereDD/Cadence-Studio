using System.Windows;
using System.Windows.Input;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;

namespace CadenceStudio.App;

/// <summary>
/// Shown instead of the application while an installer update waits for a Windows restart. It informs only:
/// it returns no answer, and the caller ends this start however it is dismissed.
/// </summary>
public partial class UpdateRestartDialog : Window
{
    public UpdateRestartDialog()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Activate();
            OkButton.Focus();
        };
    }

    /// <summary>
    /// Runs before the session is restored and before any other window exists, so the user's theme and text
    /// settings are applied here and the dialog has no owner. Blocks until it is dismissed.
    /// </summary>
    public static void ShowForStartup(AppPaths paths, IAppLogger logger)
    {
        var settings = new JsonSessionService(paths, logger).LoadAsync().GetAwaiter().GetResult();
        ThemeManager.Apply(settings.Theme);
        TypographyManager.Apply(settings.Typography, settings.TextSize);
        new UpdateRestartDialog().ShowDialog();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
}
