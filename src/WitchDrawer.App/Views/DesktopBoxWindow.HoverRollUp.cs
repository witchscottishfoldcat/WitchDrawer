using WitchDrawer.App.ViewModels;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;

namespace WitchDrawer.App.Views;

/// <summary>
/// 卷起态悬停展开/收回的计时器状态机（120ms 展开延迟、300ms 收回延迟）。
/// </summary>
public partial class DesktopBoxWindow
{
    internal void ApplyHoverRollUpEnabled(bool isEnabled)
    {
        ViewModel.ApplyHoverRollUpEnabled(isEnabled);
        if (isEnabled)
        {
            return;
        }

        CancelHoverRollUpTimers();
        if (!_hover.IsExpanded)
        {
            return;
        }

        _hover.Reset();
        if (_isRollTransitioning)
        {
            _restoreRolledUpAfterTransition = true;
            return;
        }

        FireAndForget.Run(
            RestoreHoverExpandedBoxAsync(),
            ViewModel.Logger,
            $"Failed to restore rolled-up box {ViewModel.BoxId:N} after disabling hover expansion.");
    }

    private async Task RestoreHoverExpandedBoxAsync()
    {
        while (_isMappingViewTransitioning && !Dispatcher.HasShutdownStarted)
        {
            await Task.Delay(50);
        }

        if (!Dispatcher.HasShutdownStarted)
        {
            await TransitionRollUpStateAsync(rollUp: true, persist: false);
        }
    }

    private void OnRollUpHeaderMouseEnter(object sender, MouseEventArgs e)
    {
        RequestHoverExpand();
    }

    private void RequestHoverExpand() => _hover.RequestExpand();
    private void ScheduleHoverRollUp() => _hover.ScheduleCollapse();
    private void CancelPendingHoverRollUp() => _hover.CancelPendingHoverRollUp();
    private void CancelHoverRollUpTimers() => _hover.CancelHoverRollUpTimers();

    private HoverRollUpController CreateHoverController(DesktopBoxViewModel model) => new(
        model.BoxId, model.Logger, TimeProvider.System,
        canExpand: () => !_isRollTransitioning && !_isMappingViewTransitioning
            && model.IsHoverRollUpEnabled && model.IsRolledUp && model.SupportsRollUp,
        isOverHeader: () => RollUpHeader.IsMouseOver || model.IsDragOver,
        isOverBox: () => IsMouseOver || IsCursorOverOpenDrawerPopup(),
        interactionActive: () => _itemContextMenu.IsMenuActive || _itemDragGate.IsEntered
            || _isSurfaceDragging || Mouse.Captured is Thumb,
        transition: rollUp => TransitionRollUpStateAsync(rollUp, persist: false));
}
