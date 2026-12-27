using CommunityToolkit.Mvvm.Messaging;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Messages;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.ViewModels;

public sealed partial class SettingsViewModel
{
    private async Task ToggleAutoHideEnabledAsync()
    {
        try
        {
            var enabled = !AutoHideEnabled;
            AutoHideEnabled = enabled;
            PublishAutoHideSettings();
            await SaveAutoHideSettingsAsync();
            StatusText = enabled ? Strings.Get("AutoHideEnabled") : Strings.Get("AutoHideDisabled");
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to save auto hide enable setting.");
            OnPropertyChanged(nameof(AutoHideEnabled));
            StatusText = exception.Message;
        }
    }

    private async Task ApplyAutoHideRevealScopeAsync(AutoHideRevealScope scope)
    {
        try
        {
            AutoHideRevealScope = scope;
            PublishAutoHideSettings();
            await SaveAutoHideSettingsAsync();
            StatusText = scope == AutoHideRevealScope.AllBoxes
                ? Strings.Get("HoverOverAnyBoxToRevealAllBoxes")
                : Strings.Get("HoverOverABoxToRevealOnlyItsContents");
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to save auto hide reveal scope setting.");
            OnPropertyChanged(nameof(AutoHideRevealScope));
            StatusText = exception.Message;
        }
    }

    private Task SaveAutoHideSettingsAsync()
    {
        return _autoHideSettingsStore.SaveAsync(new AutoHideSettings(
            AutoHideEnabled,
            AutoHideHiddenTransparencyPercent,
            AutoHideRevealScope,
            AutoHideFadeWholeBox,
            AutoHideFadeTitle,
            AutoHideFadeBorder));
    }

    private void PublishAutoHideSettings()
    {
        WeakReferenceMessenger.Default.Send(new AutoHideSettingsChangedMessage(
            AutoHideEnabled,
            AutoHideHiddenTransparencyPercent,
            AutoHideRevealScope,
            AutoHideFadeWholeBox,
            AutoHideFadeTitle,
            AutoHideFadeBorder));
    }

    private void QueueAutoHideSave()
    {
        var next = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _autoHideSaveCts, next);
        // 只取消不立即 Dispose：旧任务可能仍挂在该 token 的 Task.Delay 上，
        // 此时 Dispose 会让其回调注册抛出 ObjectDisposedException（被误记为保存失败）。
        // 已取消且无注册的 CancellationTokenSource 由 GC 回收即可。
        previous?.Cancel();

        _ = PersistAutoHideAfterDelayAsync(next.Token);
    }

    private async Task PersistAutoHideAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(300, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // 应用已在属性 setter 中即时完成，这里只负责持久化。
            await SaveAutoHideSettingsAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to save auto hide settings.");
        }
    }
}
