using System.Globalization;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.ViewModels;

public sealed partial class SettingsViewModel
{
    private void SetAppearanceTransparency(ref double field, double value, string propertyName,
        string settingPrefix, Action<AppTheme, double?> apply)
    {
        if (!double.IsFinite(value))
        {
            return;
        }

        var normalized = Math.Clamp(Math.Round(value), 0, 100);
        if (SetProperty(ref field, normalized, propertyName) && !_isSynchronizingThemeTransparency)
        {
            var opacity = 1 - normalized / 100;
            apply(CurrentTheme, opacity);
            QueueThemeOpacitySave(settingPrefix + CurrentTheme, FormatOpacity(opacity));
        }
    }

    private void ResetThemeTransparency()
    {
        var theme = CurrentTheme;
        var opacity = AppThemeManager.GetDefaultBoxOpacity(theme);
        AppThemeManager.SetBoxOpacity(theme, opacity);
        AppThemeManager.SetBoxBorderOpacity(theme, null);
        AppThemeManager.SetIconFrameOpacity(theme, null);
        SynchronizeThemeTransparency(refreshControls: true);
        QueueThemeOpacitySave(GetThemeBoxOpacitySettingKey(theme), FormatOpacity(opacity));
        QueueThemeOpacitySave(BoxBorderOpacitySettingKeyPrefix + theme, null);
        QueueThemeOpacitySave(IconFrameOpacitySettingKeyPrefix + theme, null);
    }

    private bool TryResetThemeTransparencyField(string? field)
    {
        var theme = CurrentTheme;
        switch (field)
        {
            case nameof(ThemeTransparencyPercent):
                var opacity = AppThemeManager.GetDefaultBoxOpacity(theme);
                AppThemeManager.SetBoxOpacity(theme, opacity);
                QueueThemeOpacitySave(GetThemeBoxOpacitySettingKey(theme), FormatOpacity(opacity));
                break;
            case nameof(BoxBorderTransparencyPercent):
                AppThemeManager.SetBoxBorderOpacity(theme, null);
                QueueThemeOpacitySave(BoxBorderOpacitySettingKeyPrefix + theme, null);
                break;
            case nameof(IconFrameTransparencyPercent):
                AppThemeManager.SetIconFrameOpacity(theme, null);
                QueueThemeOpacitySave(IconFrameOpacitySettingKeyPrefix + theme, null);
                break;
            default:
                return false;
        }

        SynchronizeThemeTransparency(refreshControls: true);
        return true;
    }

    private async Task ApplyThemeAsync(AppTheme theme)
    {
        try
        {
            AppThemeManager.Apply(theme);
            SetCurrentTheme(theme);
            await _settings.SetSettingAsync(ThemeSettingKey, theme.ToString());
            StatusText = Strings.Format("SwitchedToTheTheme", ThemeLabel);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to apply theme.");
            StatusText = exception.Message;
        }
    }

    private void SetCurrentTheme(AppTheme theme)
    {
        CurrentTheme = theme;
        SynchronizeThemeTransparency();
        UpdateThemeLabel();
    }

    private void UpdateThemeLabel()
    {
        ThemeLabel = CurrentTheme switch
        {
            AppTheme.Glass => Strings.Get("Obsidian"),
            AppTheme.Crystal => Strings.Get("Crystal"),
            _ => Strings.Get("Light")
        };
    }

    private async Task RestoreThemeBoxOpacitiesAsync(StartupSettingsSnapshot? startupSnapshot = null)
    {
        var migrationVersion =
            await ReadSettingAsync(ThemeBoxOpacityMigrationVersionSettingKey, startupSnapshot);
        if (string.Equals(
                migrationVersion,
                ThemeBoxOpacityMigrationVersion,
                StringComparison.Ordinal))
        {
            foreach (var theme in Enum.GetValues<AppTheme>())
            {
                var savedOpacity = await ReadSettingAsync(GetThemeBoxOpacitySettingKey(theme), startupSnapshot);
                AppThemeManager.SetBoxOpacity(theme, ParseSavedOpacity(savedOpacity, AppThemeManager.GetDefaultBoxOpacity(theme)));
            }

            SynchronizeThemeTransparency();
            return;
        }

        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            var opacity = AppThemeManager.GetDefaultBoxOpacity(theme);
            if (string.Equals(migrationVersion, "1", StringComparison.Ordinal))
            {
                var savedOpacity = ParseSavedOpacity(
                    await ReadSettingAsync(GetThemeBoxOpacitySettingKey(theme), startupSnapshot));
                if (!IsVersionOneGeneratedDefault(savedOpacity))
                {
                    opacity = savedOpacity;
                }
            }

            AppThemeManager.SetBoxOpacity(theme, opacity);
            await _settings.SetSettingAsync(
                GetThemeBoxOpacitySettingKey(theme),
                FormatOpacity(opacity));
        }

        await _settings.SetSettingAsync(
            ThemeBoxOpacityMigrationVersionSettingKey,
            ThemeBoxOpacityMigrationVersion);
        SynchronizeThemeTransparency();
    }

    private async Task ToggleEditorOpacityFollowAsync()
    {
        try
        {
            var enabled = !EditorFollowsBoxOpacity;
            await _settings.SetSettingAsync(
                EditorFollowsBoxOpacitySettingKey,
                enabled.ToString());
            EditorFollowsBoxOpacity = enabled;
            StatusText = enabled
                ? Strings.Get("EditorNowFollowsDesktopBoxOpacity")
                : Strings.Get("EditorNowUsesStandardOpacity");
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to save editor opacity follow setting.");
            OnPropertyChanged(nameof(EditorFollowsBoxOpacity));
            StatusText = exception.Message;
        }
    }

    private async Task RestoreAppearanceOpacitiesAsync(StartupSettingsSnapshot? startupSnapshot = null)
    {
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            AppThemeManager.SetBoxBorderOpacity(theme, ParseAppearanceOpacity(
                await ReadSettingAsync(BoxBorderOpacitySettingKeyPrefix + theme, startupSnapshot)));
            AppThemeManager.SetIconFrameOpacity(theme, ParseAppearanceOpacity(
                await ReadSettingAsync(IconFrameOpacitySettingKeyPrefix + theme, startupSnapshot)));
        }

        SynchronizeThemeTransparency();
    }

    private static bool IsVersionOneGeneratedDefault(double opacity)
    {
        return Math.Abs(opacity - AppThemeManager.DefaultBoxOpacity) < 0.0001
            || Math.Abs(opacity - AppThemeManager.MaximumBoxOpacity) < 0.0001;
    }

    private void SynchronizeThemeTransparency(bool refreshControls = false)
    {
        _isSynchronizingThemeTransparency = true;
        try
        {
            ThemeTransparencyPercent =
                Math.Round((1 - AppThemeManager.GetBoxOpacity(CurrentTheme)) * 100);
            BoxBorderTransparencyPercent =
                Math.Round((1 - AppThemeManager.GetBoxBorderOpacity(CurrentTheme)) * 100);
            IconFrameTransparencyPercent =
                Math.Round((1 - AppThemeManager.GetIconFrameOpacity(CurrentTheme)) * 100);
            if (refreshControls)
            {
                // Explicit resets also refresh controls when the source values
                // already equal the defaults.
                OnPropertyChanged(nameof(ThemeTransparencyPercent));
                OnPropertyChanged(nameof(BoxBorderTransparencyPercent));
                OnPropertyChanged(nameof(IconFrameTransparencyPercent));
            }
        }
        finally
        {
            _isSynchronizingThemeTransparency = false;
        }
        RefreshCustomization();
    }

    private void QueueThemeOpacitySave(string settingKey, string? value)
    {
        CancellationTokenSource delay;
        lock (_themeOpacitySaveLock)
        {
            if (_themeOpacitySaveDelays.TryGetValue(settingKey, out var previousDelay))
            {
                previousDelay.Cancel();
            }

            delay = new CancellationTokenSource();
            _themeOpacitySaveDelays[settingKey] = delay;
            _pendingThemeSettings[settingKey] = value;
        }

        _ = PersistThemeOpacityAfterDelayAsync(settingKey, value, delay);
    }

    private async Task PersistThemeOpacityAfterDelayAsync(
        string settingKey,
        string? value,
        CancellationTokenSource delay)
    {
        var saved = false;
        try
        {
            await Task.Delay(250, delay.Token).ConfigureAwait(false);
            await _themeOpacityWriteGate.WaitAsync(delay.Token).ConfigureAwait(false);
            try
            {
                delay.Token.ThrowIfCancellationRequested();
                if (value is null)
                {
                    await _settings.DeleteSettingAsync(settingKey, delay.Token).ConfigureAwait(false);
                }
                else
                {
                    await _settings.SetSettingAsync(settingKey, value, delay.Token).ConfigureAwait(false);
                }
                saved = true;
            }
            finally
            {
                _themeOpacityWriteGate.Release();
            }
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested)
        {
            // 连续拖动时只保存停止后的最终值。
        }
        catch (Exception exception)
        {
            _logger.Error(exception, $"Failed to persist {settingKey}.");
        }
        finally
        {
            lock (_themeOpacitySaveLock)
            {
                if (_themeOpacitySaveDelays.TryGetValue(settingKey, out var currentDelay)
                    && ReferenceEquals(currentDelay, delay))
                {
                    _themeOpacitySaveDelays.Remove(settingKey);
                    if (saved) _pendingThemeSettings.Remove(settingKey);
                }
            }

            delay.Dispose();
        }
    }

    internal static string GetThemeBoxOpacitySettingKey(AppTheme theme)
    {
        return ThemeBoxOpacitySettingKeyPrefix + theme;
    }

    private static string FormatOpacity(double opacity)
    {
        return opacity.ToString("0.00", CultureInfo.InvariantCulture);
    }

    private static double ParseSavedOpacity(string? value, double fallback = AppThemeManager.DefaultBoxOpacity)
    {
        return double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var opacity)
            ? Math.Clamp(
                opacity,
                AppThemeManager.MinimumBoxOpacity,
                AppThemeManager.MaximumBoxOpacity)
            : fallback;
    }

    private static double? ParseAppearanceOpacity(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var opacity)
        && double.IsFinite(opacity) && opacity >= 0 && opacity <= 1 ? opacity : null;
}
