using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Native.Windows;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.App.Views;

/// <summary>
/// 桌面盒缩放手势：按屏幕光标位移预览，松开后只保存一次。
/// </summary>
public partial class DesktopBoxWindow
{
    private NativePoint _resizeStartCursor;
    private double _resizeStartWidth;
    private double _resizeStartHeight;
    private double _originalListHeight;
    private BoxSizeModeState _originalGridMode = BoxSizeModeState.Adaptive;

    private void OnBoxResizeStarted(object sender, DragStartedEventArgs e)
    {
        e.Handled = true;
        if (!GetCursorPos(out _resizeStartCursor)) return;

        _isBoxResizing = true;
        if (sender == FixedGridResizeThumb)
        {
            _originalGridMode = ViewModel.SizeMode;
            _resizeStartWidth = ViewModel.GridCanvasWidth;
            _resizeStartHeight = ViewModel.GridCanvasHeight;
            if (!_originalGridMode.IsFixed && IconList.Parent is Grid host)
            {
                // 小盒子可能被窗口最小尺寸撑开。以可见边缘为起点，避免首帧跳回一格。
                var margin = IconList.Margin;
                const double inset = DesktopBoxLayoutSettings.GridViewportFixedChromeInset;
                _resizeStartWidth = Math.Max(_resizeStartWidth,
                    host.ActualWidth - margin.Left - margin.Right - inset);
                _resizeStartHeight = Math.Max(_resizeStartHeight,
                    host.RowDefinitions[1].ActualHeight - margin.Top - margin.Bottom - inset);
            }
        }
        else
        {
            _originalListHeight = ViewModel.MappingListHeight;
            _resizeStartHeight = FileList.ActualHeight;
        }
    }

    private void OnBoxResizeDelta(object sender, DragDeltaEventArgs e)
    {
        e.Handled = true;
        if (!_isBoxResizing || !GetCursorPos(out var cursor)) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var height = _resizeStartHeight + (cursor.Y - _resizeStartCursor.Y) / dpi.DpiScaleY;
        if (sender == FixedGridResizeThumb)
        {
            var width = _resizeStartWidth + (cursor.X - _resizeStartCursor.X) / dpi.DpiScaleX;
            ViewModel.ResizeFixedGrid(width, height);
        }
        else
        {
            ViewModel.ResizeMappingListHeight(height);
        }
    }

    private async void OnBoxResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        e.Handled = true;
        if (!_isBoxResizing) return;

        _isBoxResizing = false;
        QueueVisibleBoundsClamp();
        if (sender == FixedGridResizeThumb)
            await ViewModel.CompleteGridResizeAsync(_originalGridMode, e.Canceled);
        else
            await ViewModel.CompleteListHeightResizeAsync(_originalListHeight, e.Canceled);
    }

    private async void OnListHeightPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;

        e.Handled = true;
        var originalHeight = ViewModel.MappingListHeight;
        ViewModel.ResizeMappingListHeight(double.NaN);
        await ViewModel.CompleteListHeightResizeAsync(originalHeight, canceled: false);
    }

    internal Rect BeginTodoResize()
    {
        var bounds = GetVisibleBoundsPixels();
        _isBoxResizing = !bounds.IsEmpty;
        return bounds;
    }

    internal SnapAlignment PreviewTodoResize(Rect proposed, Rect limits, SnapAlignment previous) =>
        _alignment?.PreviewResize(this, proposed, limits, previous) ?? default;

    internal void EndTodoResize()
    {
        _isBoxResizing = false;
        _alignment?.HideGuides();
        QueueVisibleBoundsClamp();
    }

    private void OnDrawerResizeStarted(object sender, DragStartedEventArgs e)
    {
        _isBoxResizing = true;
        _drawerResizeStartWidth = ViewModel.DrawerCoverWidth;
        _drawerResizeStartHeight = ViewModel.DrawerCoverHeight;
        ViewModel.BeginDrawerCoverResize();
        GetCursorPos(out _drawerResizeStartCursor);
        e.Handled = true;
    }

    private void OnDrawerResizeDelta(object sender, DragDeltaEventArgs e)
    {
        if (!GetCursorPos(out var currentCursor))
        {
            return;
        }

        var horizontalDelta = currentCursor.X - _drawerResizeStartCursor.X;
        var verticalDelta = currentCursor.Y - _drawerResizeStartCursor.Y;
        var dpi = VisualTreeHelper.GetDpi(this);
        ViewModel.PreviewDrawerCoverResize(
            _drawerResizeStartWidth + (horizontalDelta / Math.Max(0.1, dpi.DpiScaleX)),
            _drawerResizeStartHeight + (verticalDelta / Math.Max(0.1, dpi.DpiScaleY)));
        e.Handled = true;
    }

    private async void OnDrawerResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        _isBoxResizing = false;
        if (e.Canceled)
        {
            // 拖拽被取消（如捕获丢失/Alt+Tab 切走）：回滚到拖拽前的尺寸，不保存。
            ViewModel.EndDrawerCoverResize(commit: false);
            QueueVisibleBoundsClamp();
            e.Handled = true;
            return;
        }

        ViewModel.EndDrawerCoverResize(commit: true);
        QueueVisibleBoundsClamp();
        try
        {
            await ViewModel.SaveDrawerCoverSizeAsync();
        }
        catch (Exception exception)
        {
            ViewModel.ResizeDrawerCover(
                _drawerResizeStartWidth,
                _drawerResizeStartHeight);
            _ = exception;
        }

        e.Handled = true;
    }

    private void OnMappingListResizeStarted(object sender, DragStartedEventArgs e)
    {
        _mappingListResizeStartWidth = ViewModel.MappingListWidth;
        GetCursorPos(out _mappingListResizeStartCursor);
        e.Handled = true;
    }

    private void OnMappingListResizeDelta(object sender, DragDeltaEventArgs e)
    {
        if (!GetCursorPos(out var currentCursor))
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var horizontalDelta = currentCursor.X - _mappingListResizeStartCursor.X;
        ViewModel.ResizeMappingListWidth(
            _mappingListResizeStartWidth
            + (horizontalDelta / Math.Max(0.1, dpi.DpiScaleX)));
        e.Handled = true;
    }

    private async void OnMappingListResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled)
        {
            ViewModel.ResizeMappingListWidth(_mappingListResizeStartWidth);
            e.Handled = true;
            return;
        }

        await ViewModel.SaveMappingListWidthAsync();
        e.Handled = true;
    }
}
