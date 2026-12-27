using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Views;

namespace WitchDrawer.App.Tests;

public sealed class DrawerPopupPlacementSelectorTests
{
    private static readonly Rect AnchorBounds = new(100, 100, 100, 60);
    private static readonly Size PopupSize = new(80, 50);
    private static readonly Rect WorkArea = new(0, 0, 1000, 1000);

    [Fact]
    public void Select_PrefersBottomWhenNoBoxBlocksIt()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            AnchorBounds,
            PopupSize,
            [],
            gap: 8,
            collisionPadding: 4,
            WorkArea);

        Assert.Equal(new Rect(110, 168, 80, 50), bounds);
    }

    [Fact]
    public void Select_UsesTopWhenBottomIsBlocked()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            AnchorBounds,
            PopupSize,
            [new Rect(105, 164, 90, 60)],
            gap: 8,
            collisionPadding: 4,
            WorkArea);

        Assert.Equal(new Rect(110, 42, 80, 50), bounds);
    }

    [Fact]
    public void Select_UsesRightWhenVerticalSidesAreBlocked()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            AnchorBounds,
            PopupSize,
            [
                new Rect(105, 164, 90, 60),
                new Rect(105, 36, 90, 60)
            ],
            gap: 8,
            collisionPadding: 4,
            WorkArea);

        Assert.Equal(new Rect(208, 105, 80, 50), bounds);
    }

    [Fact]
    public void Select_UsesLeftWhenBottomTopAndRightAreBlocked()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            AnchorBounds,
            PopupSize,
            [
                new Rect(105, 164, 90, 60),
                new Rect(105, 36, 90, 60),
                new Rect(204, 100, 90, 60)
            ],
            gap: 8,
            collisionPadding: 4,
            WorkArea);

        Assert.Equal(new Rect(12, 105, 80, 50), bounds);
    }

    [Fact]
    public void Select_FallsBackToCenterWhenEverySideIsBlocked()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            AnchorBounds,
            PopupSize,
            [
                new Rect(90, 164, 120, 60),
                new Rect(90, 36, 120, 60),
                new Rect(204, 90, 90, 80),
                new Rect(6, 90, 90, 80)
            ],
            gap: 8,
            collisionPadding: 4,
            WorkArea);

        Assert.Equal(new Rect(110, 105, 80, 50), bounds);
    }

    [Fact]
    public void Select_SlidesBottomPlacementInsideTheWorkArea()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            new Rect(2, 100, 44, 60),
            PopupSize,
            [],
            gap: 8,
            collisionPadding: 4,
            WorkArea);

        Assert.Equal(new Rect(0, 168, 80, 50), bounds);
    }

    [Fact]
    public void Select_UsesTopWhenBottomWouldSpillOffWorkArea()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            AnchorBounds,
            PopupSize,
            [],
            gap: 8,
            collisionPadding: 4,
            workArea: new Rect(0, 0, 1000, 200));

        Assert.Equal(new Rect(110, 42, 80, 50), bounds);
    }

    [Fact]
    public void Select_SlidesAroundNeighborWhenNoCenteredSideFits()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            new Rect(100, 40, 100, 60),
            PopupSize,
            [new Rect(0, 0, 95, 100), new Rect(150, 108, 100, 50)],
            gap: 8,
            collisionPadding: 4,
            workArea: new Rect(0, 0, 250, 218));

        Assert.Equal(new Rect(66, 108, 80, 50), bounds);
    }

    [Fact]
    public void Select_UsesSecondaryMonitorWorkAreaAndNeighborsInScreenPixels()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            new Rect(-1800, 300, 100, 60),
            PopupSize,
            [new Rect(-1790, 370, 80, 55)],
            gap: 12,
            collisionPadding: 6,
            workArea: new Rect(-1920, 0, 1920, 1080));

        Assert.Equal(new Rect(-1790, 238, 80, 50), bounds);
    }

    [Fact]
    public void Select_KeepsTheCenterFallbackInsideTheWorkArea()
    {
        var bounds = DrawerPopupPlacementSelector.SelectBounds(
            new Rect(4, 40, 20, 20),
            new Size(96, 80),
            [],
            gap: 8,
            collisionPadding: 4,
            workArea: new Rect(0, 0, 100, 100));

        Assert.Equal(new Rect(0, 10, 96, 80), bounds);
    }

    [Fact]
    public void Popup_ReopensOnTheClearSideAtTheSelectedScreenPosition() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            var anchor = new Border
            {
                Width = 100, Height = 60, Margin = new Thickness(45, 35, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
            };
            var content = new Border { Width = PopupSize.Width, Height = PopupSize.Height };
            var popup = new Popup { Child = content, AllowsTransparency = true };
            var host = new Grid();
            host.Children.Add(anchor);
            host.Children.Add(popup);
            var workArea = DesktopBoxWindow.GetPrimaryWorkAreaPixels();
            using var source = new HwndSource(new HwndSourceParameters("Drawer popup placement test")
            {
                Width = 400, Height = 350, WindowStyle = 0,
                PositionX = (int)workArea.Left + 150, PositionY = (int)workArea.Top + 150
            });
            source.RootVisual = host;
            host.UpdateLayout();

            var topLeft = anchor.PointToScreen(new Point());
            var bottomRight = anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight));
            var dpi = VisualTreeHelper.GetDpi(anchor);
            var gap = Math.Ceiling(8 * dpi.DpiScaleX);
            var height = Math.Ceiling(PopupSize.Height * dpi.DpiScaleY);
            var below = new Rect(new Point(topLeft.X, bottomRight.Y + gap), new Size(100 * dpi.DpiScaleX, height));

            CheckPlacement([], bottomRight.Y + gap);
            CheckPlacement([below], topLeft.Y - height - gap);

            void CheckPlacement(IReadOnlyCollection<Rect> obstacles, double expectedTop)
            {
                DesktopBoxWindow.ConfigureDrawerSecondaryPopupPlacement(popup, anchor, PopupSize, obstacles, workArea);
                popup.IsOpen = true;
                try
                {
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    var actualTopLeft = content.PointToScreen(new Point());
                    var actualRight = content.PointToScreen(new Point(content.ActualWidth, 0)).X;
                    Assert.InRange(Math.Abs(actualTopLeft.Y - expectedTop), 0, 1);
                    Assert.InRange(Math.Abs((actualTopLeft.X + actualRight) - (topLeft.X + bottomRight.X)), 0, 2);
                }
                finally
                {
                    popup.IsOpen = false;
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                }
            }
        });
}
