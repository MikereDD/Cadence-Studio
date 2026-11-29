using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CadenceStudio.App.ViewModels;

namespace CadenceStudio.App;

public partial class NowPlayingPopupWindow : Window
{
    private readonly Window _mainWindow;
    private readonly DispatcherTimer _timer;
    private bool _isClosing;
    private bool _isClosed;

    internal bool IsAcceptingCommands =>
        !_isClosing && !_isClosed && IsVisible;

    public NowPlayingPopupWindow(MainWindowViewModel viewModel, Window mainWindow)
        : this(viewModel, viewModel, mainWindow)
    {
    }

    internal NowPlayingPopupWindow(
        object notificationContext,
        MainWindowViewModel viewModel,
        Window mainWindow)
    {
        InitializeComponent();
        DataContext = notificationContext;
        _mainWindow = mainWindow;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(viewModel.SongChangePopupDurationSeconds) };
        _timer.Tick += (_, _) => HideAnimated();
        Closed += (_, _) =>
        {
            _isClosed = true;
            _isClosing = true;
            _timer.Stop();
        };
        Loaded += (_, _) => { PositionPopup(viewModel.SongChangePopupCorner); ShowAnimated(); };
    }

    private void PositionPopup(string corner)
    {
        var area = SystemParameters.WorkArea;
        const double gap = 40;
        Left = corner.EndsWith("Left", StringComparison.Ordinal) ? area.Left + gap : area.Right - Width - gap;
        Top = corner.StartsWith("Top", StringComparison.Ordinal) ? area.Top + gap : area.Bottom - Height - gap;
    }

    private void ShowAnimated()
    {
        _timer.Stop();
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        _timer.Start();
    }

    private void HideAnimated()
    {
        if (_isClosing || _isClosed)
            return;

        _isClosing = true;
        _timer.Stop();

        var animation = new DoubleAnimation(
            Opacity, 0, TimeSpan.FromMilliseconds(260));

        animation.Completed += (_, _) =>
        {
            if (!_isClosed)
                Close();
        };

        BeginAnimation(OpacityProperty, animation);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isClosing || _isClosed)
            return;

        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Show(); _mainWindow.Activate(); _mainWindow.Focus();
        HideAnimated();
    }
}
