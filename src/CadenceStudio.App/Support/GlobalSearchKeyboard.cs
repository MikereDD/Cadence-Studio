using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CadenceStudio.App.ViewModels;

namespace CadenceStudio.App.Support;

/// <summary>
/// Keyboard contract for the header search field and its results popup (TD-13).
/// <para>
/// The window's PreviewKeyDown handler tunnels before the results list receives a key, and its unmodified single-key
/// shortcuts (Up/Down volume, Space, Left/Right, M, S, R) treat a focused result row as "no control focused". The window
/// therefore calls <see cref="OwnsKey"/> after its modifier shortcuts and before its Escape and single-key shortcuts.
/// </para>
/// <list type="bullet">
/// <item>Search field, popup open with results: Down selects the first result and moves focus to it.</item>
/// <item>Results: Down and Up move the selection by one and stop at the last result; Up on the first result returns
/// focus to the field (text kept, caret at the end, no selection).</item>
/// <item>Results: Enter activates the selected result through the caller's activation (the mouse click's semantics).</item>
/// <item>Results, or the field with the popup open: Escape dismisses the popup; focus returns to (stays in) the field.</item>
/// <item>Results: Tab and Shift+Tab dismiss the popup and move focus along the field's tab order (the results are the
/// field's transient extension): Tab to the stop after the field, Shift+Tab to the stop before it. The popup is its own
/// focus scope, so the list alone would cycle Tab among the rows.</item>
/// <item>Field with the popup closed: Escape leaves the field for the window, as the window's Escape does for other text
/// entry, without restoring the field (and so reopening the popup) as the window's focused element.</item>
/// <item>When focus cannot return to the field (hidden or disabled), it is released to the window rather than left on a
/// row of the closing popup.</item>
/// <item>Every other unmodified key inside the results is owned but left to the list, so no window shortcut runs.</item>
/// <item>Modified keys, text-editing keys in the field and keys outside the search interaction stay with the window.</item>
/// </list>
/// Keyboard focus leaving the results for anything other than the field dismisses the popup.
/// </summary>
public sealed class GlobalSearchKeyboard
{
    private readonly TextBox _field;
    private readonly ListBox _results;
    private readonly Func<bool> _isPopupOpen;
    private readonly Action _closePopup;
    private readonly Action<GlobalSearchResult> _activate;
    private readonly Func<IInputElement?> _focusedElement;
    private readonly Func<IInputElement, bool> _focus;
    private readonly Func<FocusNavigationDirection, bool> _moveFocusFromField;
    private readonly Action _releaseFocus;

    /// <param name="field">The header search field.</param>
    /// <param name="results">The results list inside the popup.</param>
    /// <param name="isPopupOpen">Whether the results popup is open.</param>
    /// <param name="closePopup">Dismisses the results popup.</param>
    /// <param name="activate">Activates a result exactly as a mouse click on it does.</param>
    /// <param name="focusedElement">The element with keyboard focus (default <see cref="Keyboard.FocusedElement"/>).</param>
    /// <param name="focus">Moves keyboard focus (default <see cref="IInputElement.Focus"/>).</param>
    /// <param name="moveFocusFromField">Moves focus to the field's next or previous tab stop (default
    /// <see cref="UIElement.MoveFocus"/> from the field).</param>
    /// <param name="releaseFocus">Moves focus to the window with no element to restore (default <see cref="ReleaseFocusToWindow"/>).</param>
    public GlobalSearchKeyboard(
        TextBox field,
        ListBox results,
        Func<bool> isPopupOpen,
        Action closePopup,
        Action<GlobalSearchResult> activate,
        Func<IInputElement?>? focusedElement = null,
        Func<IInputElement, bool>? focus = null,
        Func<FocusNavigationDirection, bool>? moveFocusFromField = null,
        Action? releaseFocus = null)
    {
        _field = field ?? throw new ArgumentNullException(nameof(field));
        _results = results ?? throw new ArgumentNullException(nameof(results));
        _isPopupOpen = isPopupOpen ?? throw new ArgumentNullException(nameof(isPopupOpen));
        _closePopup = closePopup ?? throw new ArgumentNullException(nameof(closePopup));
        _activate = activate ?? throw new ArgumentNullException(nameof(activate));
        _focusedElement = focusedElement ?? (() => Keyboard.FocusedElement);
        _focus = focus ?? (element => element.Focus());
        _moveFocusFromField = moveFocusFromField ?? (direction => _field.MoveFocus(new TraversalRequest(direction)));
        _releaseFocus = releaseFocus ?? ReleaseFocusToWindow;
        _results.IsKeyboardFocusWithinChanged += Results_IsKeyboardFocusWithinChanged;
    }

    /// <summary>
    /// Applies the contract to a key pressed with <paramref name="modifiers"/>; marks the key handled when it acts.
    /// </summary>
    /// <returns>True when the key belongs to the search interaction, so the window must not apply its own shortcuts.</returns>
    public bool OwnsKey(KeyEventArgs e, ModifierKeys modifiers)
    {
        ArgumentNullException.ThrowIfNull(e);
        var focused = _focusedElement();
        if (e.Key == Key.Tab && (modifiers is ModifierKeys.None or ModifierKeys.Shift) && IsInResults(focused))
        {
            LeaveResults(modifiers == ModifierKeys.Shift ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next);
            e.Handled = true;
            return true;
        }

        if (modifiers != ModifierKeys.None)
        {
            return false;
        }

        if (IsInResults(focused))
        {
            if (HandleResultsKey(e.Key))
            {
                e.Handled = true;
            }

            return true;
        }

        if (ReferenceEquals(focused, _field) && HandleFieldKey(e.Key))
        {
            e.Handled = true;
            return true;
        }

        return false;
    }

    private bool HandleFieldKey(Key key)
    {
        if (!_isPopupOpen())
        {
            if (key != Key.Escape)
            {
                return false;
            }

            _releaseFocus();
            return true;
        }

        switch (key)
        {
            case Key.Down when _results.Items.Count > 0:
                Select(0);
                return true;
            case Key.Escape:
                _closePopup();
                return true;
            default:
                return false;
        }
    }

    private bool HandleResultsKey(Key key)
    {
        var index = _results.SelectedIndex;
        switch (key)
        {
            case Key.Down:
                if (_results.Items.Count > 0)
                {
                    Select(Math.Min(index + 1, _results.Items.Count - 1));
                }

                return true;
            case Key.Up:
                if (index > 0)
                {
                    Select(index - 1);
                }
                else
                {
                    _results.SelectedIndex = -1;
                    if (!ReturnToField())
                    {
                        Release();
                    }
                }

                return true;
            case Key.Enter:
                if (_results.SelectedItem is GlobalSearchResult result)
                {
                    _activate(result);
                }

                return true;
            case Key.Escape:
                // Focus first: the field's focus handler reopens the popup for its text, so the popup closes last.
                if (ReturnToField())
                {
                    _closePopup();
                }
                else
                {
                    Release();
                }

                return true;
            default:
                return false;
        }
    }

    private void Select(int index)
    {
        _results.SelectedIndex = index;
        var item = _results.Items[index];
        _results.ScrollIntoView(item);
        _results.UpdateLayout();
        _focus(_results.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem as IInputElement ?? _results);
    }

    private bool ReturnToField()
    {
        if (!_focus(_field))
        {
            return false;
        }

        _field.CaretIndex = _field.Text.Length;
        return true;
    }

    private void LeaveResults(FocusNavigationDirection direction)
    {
        // Navigation from the field lands outside the popup; if there is no other tab stop, or it lands back in the
        // results, focus goes to the window. The focus-leave handler usually dismisses the popup first.
        if (!_moveFocusFromField(direction) || IsInResults(_focusedElement()))
        {
            _releaseFocus();
        }

        if (_isPopupOpen())
        {
            _closePopup();
        }
    }

    private void Release()
    {
        _releaseFocus();
        if (_isPopupOpen())
        {
            _closePopup();
        }
    }

    /// <summary>
    /// Gives keyboard focus to the window with no focused element to restore. Focusing the window alone (the window's own
    /// Escape) makes WPF restore its focused element, the field, whose focus handler reopens the popup.
    /// </summary>
    private void ReleaseFocusToWindow()
    {
        var window = Window.GetWindow(_field);
        Keyboard.ClearFocus();
        if (window is null)
        {
            return;
        }

        FocusManager.SetFocusedElement(window, null);
        window.Focus();
    }

    private bool IsInResults(IInputElement? element)
    {
        for (var node = element as DependencyObject; node is not null; node = Parent(node))
        {
            if (ReferenceEquals(node, _results))
            {
                return true;
            }
        }

        return false;
    }

    private static DependencyObject? Parent(DependencyObject node) =>
        (node is Visual ? VisualTreeHelper.GetParent(node) : null) ?? LogicalTreeHelper.GetParent(node);

    private void Results_IsKeyboardFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && _isPopupOpen() && !ReferenceEquals(_focusedElement(), _field))
        {
            _closePopup();
        }
    }
}
