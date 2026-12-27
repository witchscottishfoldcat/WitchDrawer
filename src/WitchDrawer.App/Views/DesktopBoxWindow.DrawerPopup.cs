using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;

namespace WitchDrawer.App.Views;

/// <summary>
/// 抽屉二级弹窗的打开/关闭/定位与弹出动画接线。
/// </summary>
public partial class DesktopBoxWindow
{
    private void OnExpandDrawerClick(object sender, RoutedEventArgs e)
    {
        ViewModel.SyncDrawerSecondaryFromItems();
        PrepareDrawerSecondaryPopupForOpen();
        var occupiedBounds = Application.Current.Windows
            .OfType<DesktopBoxWindow>()
            .Where(window => window != this && window.IsVisible)
            .Select(window => window.GetVisibleBoundsPixels())
            .ToArray();
        ConfigureDrawerSecondaryPopupPlacement(
            DrawerSecondaryPopup,
            WindowBorder,
            new Size(ViewModel.DrawerSecondaryPanelWidth, ViewModel.DrawerSecondaryPanelHeight),
            occupiedBounds,
            GetWorkAreaPixels());

        DrawerSecondaryPopup.IsOpen = true;
        ClearItemSelection();
        e.Handled = true;
    }

    private void PrepareDrawerSecondaryPopupForOpen()
    {
        _drawerPopupAnimation.Prepare();
    }

    internal static void PrepareDrawerPopupScaleForPlacement(ScaleTransform scale)
    {
        DrawerPopupAnimation.ResetScale(scale);
    }

    internal static void ConfigureDrawerSecondaryPopupPlacement(
        Popup popup,
        FrameworkElement anchor,
        Size popupSizeDip,
        IReadOnlyCollection<Rect> occupiedBounds,
        Rect workArea)
    {
        var screenOrigin = anchor.PointToScreen(new Point());
        var anchorBounds = new Rect(screenOrigin,
            anchor.PointToScreen(new Point(anchor.RenderSize.Width, anchor.RenderSize.Height)));
        var dpi = VisualTreeHelper.GetDpi(anchor);
        var popupSizePixels = new Size(
            Math.Ceiling(popupSizeDip.Width * dpi.DpiScaleX),
            Math.Ceiling(popupSizeDip.Height * dpi.DpiScaleY));
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            anchorBounds,
            popupSizePixels,
            occupiedBounds,
            Math.Ceiling(DrawerPopupGap * dpi.DpiScaleX),
            Math.Ceiling(DrawerPopupCollisionPadding * dpi.DpiScaleX),
            workArea);

        // WPF adds a custom placement in device pixels to the target's screen origin.
        // Supply one position so WPF keeps the side that cleared the collision checks.
        popup.PlacementTarget = anchor;
        popup.Placement = PlacementMode.Custom;
        var offset = bounds.IsEmpty ? new Point() : (Point)(bounds.Location - screenOrigin);
        popup.CustomPopupPlacementCallback = (_, _, _) => [new CustomPopupPlacement(offset, PopupPrimaryAxis.None)];
    }

    private void OnDrawerSecondaryPopupOpened(object? sender, EventArgs e)
    {
        // 弹窗 HWND 属主是盒子窗口，盒子窗口属主是桌面壳。弹窗打开时 Windows 会把
        // 整条属主链提前。第一时间断开弹窗属主，再把所有盒子压回桌面层。
        PrepareDrawerPopupWindow(DrawerSecondaryPopupRoot);
        QueueSendToBottomAll();
        // 在 ApplicationIdle 的沉底操作之后激活。快速右键已打开菜单时，
        // 不要让延迟激活的抽屉再次盖住菜单。
        Dispatcher.BeginInvoke(DispatcherPriority.SystemIdle, () =>
        {
            if (DrawerSecondaryPopup.IsOpen && _secondaryMenuRequests == 0)
            {
                BringDrawerPopupToFront();
            }
        });

        // Popup has measured its child and placed its HWND. Start before the next
        // render instead of rendering a hidden frame and scheduling at Loaded.
        _drawerPopupAnimation.Start(ViewModel.LayoutSettings.DrawerPrimaryIconFrameSize);
    }

    private void OnDrawerSecondaryPopupClosed(object? sender, EventArgs e) =>
        _drawerPopupAnimation.Stop();

    private void OnCollapseDrawerClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDrawerExpanded = false;
        ClearItemSelection();
        e.Handled = true;
    }
}
