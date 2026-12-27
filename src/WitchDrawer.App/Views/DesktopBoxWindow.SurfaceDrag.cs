using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;

namespace WitchDrawer.App.Views;

/// <summary>
/// 盒子表面（主表面与抽屉封面）按下拖动移动窗口（DragMove）。
/// </summary>
public partial class DesktopBoxWindow
{
    private DesktopAlignment? _alignment;

    internal void AttachAlignment(DesktopAlignment alignment)
    {
        _alignment = alignment;
        alignment.Register(this, GetVisibleBoundsPixels);
    }

    private void DragWithAlignment()
    {
        if (_alignment is null) DragMove();
        else _alignment.DragMove(this, DragMove, MoveToVisibleOriginPixels);
    }

    private void OnDrawerSurfacePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isPositionLocked
            || e.LeftButton != MouseButtonState.Pressed
            || e.OriginalSource is not DependencyObject source
            || FindVisualAncestor<Button>(source) is not null
            || FindVisualAncestor<Thumb>(source) is not null)
        {
            return;
        }

        e.Handled = true;
        var originBeforeDrag = GetVisibleBoundsPixels();
        _isSurfaceDragging = true;
        try
        {
            DragWithAlignment();
            QueueSendToBottom();
            if (_positionChangedCallback is not null
                && HasPositionChanged(originBeforeDrag, GetVisibleBoundsPixels()))
            {
                FireAndForget.Run(
                    _positionChangedCallback(ViewModel.BoxId),
                    ViewModel.Logger,
                    $"Failed to run position callback for box {ViewModel.BoxId:N}.");
            }
        }
        catch (InvalidOperationException)
        {
        }
        finally
        {
            _isSurfaceDragging = false;
        }
    }

    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && (FindVisualAncestor<Button>(source) is not null
                || FindVisualAncestor<TextBox>(source) is not null
                || FindVisualAncestor<Thumb>(source) is not null))
        {
            return;
        }

        if (TryGetDrawerItem(e.OriginalSource, out _))
        {
            return;
        }

        ClearItemSelection();

        if (_isPositionLocked)
        {
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            var originBeforeDrag = GetVisibleBoundsPixels();
            _isSurfaceDragging = true;
            try
            {
                DragWithAlignment();
                QueueSendToBottom();
                if (_positionChangedCallback is not null
                    && HasPositionChanged(originBeforeDrag, GetVisibleBoundsPixels()))
                {
                    FireAndForget.Run(
                        _positionChangedCallback(ViewModel.BoxId),
                        ViewModel.Logger,
                        $"Failed to run position callback for box {ViewModel.BoxId:N}.");
                }
            }
            catch (InvalidOperationException)
            {
            }
            finally
            {
                _isSurfaceDragging = false;
                if (!IsMouseOver)
                {
                    ScheduleHoverRollUp();
                }
            }
        }
    }

    internal static bool HasPositionChanged(Rect before, Rect after) =>
        !before.IsEmpty && !after.IsEmpty
        && (Math.Abs(before.Left - after.Left) > 0.5 || Math.Abs(before.Top - after.Top) > 0.5);
}
