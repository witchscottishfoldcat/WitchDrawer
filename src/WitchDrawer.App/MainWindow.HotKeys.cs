using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Localization;
using WitchDrawer.Native.HotKeys;

namespace WitchDrawer.App;

public partial class MainWindow
{
    private void RegisterInitialHotKey()
    {
        if (_hotKey is null)
        {
            return;
        }

        try
        {
            _hotKey.Register(_quickPanelHotKey.RegistrationModifiers, _quickPanelHotKey.VirtualKey);
            _isHotKeyRegistered = true;
            UpdateHotKeyUi(Strings.Get("EnabledClickToChange"));
        }
        catch (Exception exception)
        {
            _isHotKeyRegistered = false;
            _logger.Error(exception, "Failed to register configured quick panel hotkey.");
            UpdateHotKeyUi(GetHotKeyErrorText(exception));
        }
    }

    private void OnQuickPanelHotKeyButtonClick(object sender, RoutedEventArgs e)
    {
        if (_settingsPage is not { } page) return;
        if (_isApplyingHotKey)
        {
            return;
        }

        _isCapturingHotKey = true;
        page.QuickPanelHotKeyButton.Content = Strings.Get("PressANewShortcut");
        page.QuickPanelHotKeyStatusText.Text = Strings.Get("IncludeCtrlAltOrWinEscToCancel");
        page.QuickPanelHotKeyButton.Focus();
        Keyboard.Focus(page.QuickPanelHotKeyButton);
    }

    private async void OnQuickPanelHotKeyPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_settingsPage is not { } page) return;
        if (!_isCapturingHotKey)
        {
            return;
        }

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            CancelHotKeyCapture(Strings.Get("ChangeCanceled"));
            return;
        }

        if (IsModifierKey(key))
        {
            page.QuickPanelHotKeyStatusText.Text = Strings.Get("PressANonModifierKey");
            return;
        }

        var modifiers = GetHotKeyModifiers(Keyboard.Modifiers);
        if ((modifiers & (HotKeyModifiers.Control | HotKeyModifiers.Alt | HotKeyModifiers.Win)) == 0)
        {
            page.QuickPanelHotKeyStatusText.Text = Strings.Get("HoldAtLeastCtrlAltOrWin");
            return;
        }

        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        var candidate = new QuickPanelHotKey(modifiers, virtualKey);
        if (!candidate.IsValid)
        {
            page.QuickPanelHotKeyStatusText.Text = Strings.Get("ThisKeyCannotBeUsedForAGlobalShortcut");
            return;
        }

        _isCapturingHotKey = false;
        _isApplyingHotKey = true;
        page.QuickPanelHotKeyButton.IsEnabled = false;
        try
        {
            await ApplyQuickPanelHotKeyAsync(candidate);
        }
        finally
        {
            _isApplyingHotKey = false;
            page.QuickPanelHotKeyButton.IsEnabled = true;
        }
    }

    private void OnQuickPanelHotKeyLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isCapturingHotKey)
        {
            CancelHotKeyCapture(Strings.Get("ChangeCanceled"));
        }
    }

    private async Task ApplyQuickPanelHotKeyAsync(QuickPanelHotKey candidate)
    {
        if (_hotKey is null)
        {
            UpdateHotKeyUi(Strings.Get("TheShortcutServiceIsNotReady"));
            return;
        }

        if (candidate == _quickPanelHotKey && _isHotKeyRegistered)
        {
            UpdateHotKeyUi(Strings.Get("ShortcutUnchanged"));
            return;
        }

        var previous = _quickPanelHotKey;
        var previousWasRegistered = _isHotKeyRegistered;
        try
        {
            _hotKey.Register(candidate.RegistrationModifiers, candidate.VirtualKey);
            _isHotKeyRegistered = true;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to register the requested quick panel hotkey.");
            RestorePreviousHotKey(previous, previousWasRegistered);
            UpdateHotKeyUi(GetHotKeyErrorText(exception));
            return;
        }

        try
        {
            await _hotKeySettings.SaveAsync(candidate);
            _quickPanelHotKey = candidate;
            UpdateHotKeyUi(Strings.Get("SavedAndApplied"));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to save quick panel hotkey.");
            RestorePreviousHotKey(previous, previousWasRegistered);
            UpdateHotKeyUi(Strings.Get("CouldNotSaveRestoredThePreviousShortcut"));
        }
    }

    private void RestorePreviousHotKey(QuickPanelHotKey previous, bool previousWasRegistered)
    {
        if (_hotKey is null)
        {
            _isHotKeyRegistered = false;
            return;
        }

        if (!previousWasRegistered)
        {
            _hotKey.Unregister();
            _isHotKeyRegistered = false;
            return;
        }

        try
        {
            _hotKey.Register(previous.RegistrationModifiers, previous.VirtualKey);
            _isHotKeyRegistered = true;
        }
        catch (Exception restoreException)
        {
            _isHotKeyRegistered = false;
            _logger.Error(restoreException, "Failed to restore previous quick panel hotkey.");
        }
    }

    private void CancelHotKeyCapture(string statusText)
    {
        _isCapturingHotKey = false;
        UpdateHotKeyUi(statusText);
    }

    private void UpdateHotKeyUi(string statusText)
    {
        _hotKeyStatus = statusText;
        // Silent startup registers the hotkey before the control center has any XAML.
        if (TitleHotKeyHint is null) return;
        TitleHotKeyText.Text = _quickPanelHotKey.DisplayText;
        // Do not advertise a shortcut that another app holds.
        TitleHotKeyHint.Visibility = _isHotKeyRegistered ? Visibility.Visible : Visibility.Collapsed;
        if (_settingsPage is not { } page) return;
        page.QuickPanelHotKeyButton.Content = _quickPanelHotKey.DisplayText;
        page.QuickPanelHotKeyStatusText.Text = statusText;
    }

    private static HotKeyModifiers GetHotKeyModifiers(ModifierKeys modifiers)
    {
        var result = HotKeyModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            result |= HotKeyModifiers.Control;
        }

        if (modifiers.HasFlag(ModifierKeys.Alt))
        {
            result |= HotKeyModifiers.Alt;
        }

        if (modifiers.HasFlag(ModifierKeys.Shift))
        {
            result |= HotKeyModifiers.Shift;
        }

        if (modifiers.HasFlag(ModifierKeys.Windows))
        {
            result |= HotKeyModifiers.Win;
        }

        return result;
    }

    private static bool IsModifierKey(Key key)
    {
        return key is Key.LeftCtrl
            or Key.RightCtrl
            or Key.LeftAlt
            or Key.RightAlt
            or Key.LeftShift
            or Key.RightShift
            or Key.LWin
            or Key.RWin;
    }

    private static string GetHotKeyErrorText(Exception exception)
    {
        return exception is Win32Exception { NativeErrorCode: 1409 }
            ? Strings.Get("ThisShortcutIsUsedByAnotherAppChooseAnother")
            : Strings.Get("CouldNotRegisterTheShortcutTryAnotherCombination");
    }
}
