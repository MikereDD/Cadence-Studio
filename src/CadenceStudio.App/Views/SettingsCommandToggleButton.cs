using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace CadenceStudio.App.Views;

/// <summary>
/// A command-driven switch whose checked state is supplied
/// exclusively by the bound ViewModel.
/// </summary>
public sealed class SettingsCommandToggleButton : ToggleButton
{
    public static readonly DependencyProperty RequestCommandProperty =
        DependencyProperty.Register(
            nameof(RequestCommand),
            typeof(ICommand),
            typeof(SettingsCommandToggleButton),
            new PropertyMetadata(null));

    public ICommand? RequestCommand
    {
        get => (ICommand?)GetValue(RequestCommandProperty);
        set => SetValue(RequestCommandProperty, value);
    }

    protected override void OnToggle()
    {
        // Both normal WPF interaction and the native toggle
        // automation peer enter through this method.
        //
        // Do not call base.OnToggle(): that would independently
        // mutate the displayed checked state.
        //
        // Do not bind ButtonBase.Command as well: OnClick
        // would execute the command a second time.

        var command = RequestCommand;

        if (IsEnabled && command?.CanExecute(CommandParameter) == true)
        {
            command.Execute(CommandParameter);
        }
    }
}
