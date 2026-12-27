using System.Windows;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.Views;

namespace WitchDrawer.App.Tests;

/// <summary>
/// 锁定 <see cref="SnapGeometry.Evaluate"/> 的 10 分支对齐规则：
/// 五种垂直对齐（左对左/右对右/左贴右+间隙/右贴左-间隙/中心对中心）与
/// 镜像的五种水平对齐，含辅助线区间合并与阈值边界。从 PerformSnappingAndAlignment
/// 抽取为纯函数时的行为锚点。
/// </summary>
public sealed class SnapGeometryTests
{
    private const double Threshold = 10;
    private const double Gap = 8;

    private static Rect Dragged => new(100, 100, 200, 150);

    private static SnapAlignment Evaluate(params Rect[] others) =>
        SnapGeometry.Evaluate(Dragged, others, Threshold, Gap);

    [Fact]
    public void Vertical_LeftToLeft_SnapsAndUnionsGuideRange()
    {
        var snap = Evaluate(new Rect(102, 300, 100, 100));

        Assert.Equal(102, snap.SnappedVisibleLeft);
        Assert.Null(snap.SnappedVisibleTop);
        Assert.Equal(102, snap.VerticalGuideX);
        Assert.Equal(100, snap.VerticalGuideYMin);
        Assert.Equal(400, snap.VerticalGuideYMax);
    }

    [Fact]
    public void Vertical_RightToRight_SnapsToRightEdge()
    {
        var snap = Evaluate(new Rect(205, 300, 100, 100));

        Assert.Equal(105, snap.SnappedVisibleLeft);
        Assert.Equal(305, snap.VerticalGuideX);
    }

    [Fact]
    public void Vertical_LeftAdjacentToRightPlusGap_PlacesGuideInGapMiddle()
    {
        var snap = Evaluate(new Rect(60, 300, 40, 100));

        Assert.Equal(108, snap.SnappedVisibleLeft);
        Assert.Equal(104, snap.VerticalGuideX);
    }

    [Fact]
    public void Vertical_RightAdjacentToLeftMinusGap_PlacesGuideInGapMiddle()
    {
        var snap = Evaluate(new Rect(305, 300, 200, 100));

        Assert.Equal(97, snap.SnappedVisibleLeft);
        Assert.Equal(301, snap.VerticalGuideX);
    }

    [Fact]
    public void Vertical_CenterToCenter_SnapsToSharedCenter()
    {
        var snap = Evaluate(new Rect(196, 300, 10, 100));

        Assert.Equal(101, snap.SnappedVisibleLeft);
        Assert.Equal(201, snap.VerticalGuideX);
    }

    [Fact]
    public void Horizontal_TopToTop_SnapsAndUnionsGuideRange()
    {
        var snap = Evaluate(new Rect(500, 102, 100, 100));

        Assert.Equal(102, snap.SnappedVisibleTop);
        Assert.Null(snap.SnappedVisibleLeft);
        Assert.Equal(102, snap.HorizontalGuideY);
        Assert.Equal(100, snap.HorizontalGuideXMin);
        Assert.Equal(600, snap.HorizontalGuideXMax);
    }

    [Fact]
    public void Horizontal_BottomToBottom_SnapsToBottomEdge()
    {
        var snap = Evaluate(new Rect(500, 203, 100, 52));

        Assert.Equal(105, snap.SnappedVisibleTop);
        Assert.Equal(255, snap.HorizontalGuideY);
    }

    [Fact]
    public void Horizontal_TopAdjacentToBottomPlusGap_PlacesGuideInGapMiddle()
    {
        var snap = Evaluate(new Rect(500, 60, 100, 40));

        Assert.Equal(108, snap.SnappedVisibleTop);
        Assert.Equal(104, snap.HorizontalGuideY);
    }

    [Fact]
    public void Horizontal_BottomAdjacentToTopMinusGap_PlacesGuideInGapMiddle()
    {
        var snap = Evaluate(new Rect(500, 255, 100, 100));

        Assert.Equal(97, snap.SnappedVisibleTop);
        Assert.Equal(251, snap.HorizontalGuideY);
    }

    [Fact]
    public void Horizontal_CenterToCenter_SnapsToSharedCenter()
    {
        var snap = Evaluate(new Rect(500, 171, 10, 10));

        Assert.Equal(101, snap.SnappedVisibleTop);
        Assert.Equal(176, snap.HorizontalGuideY);
    }

    [Fact]
    public void NoAlignment_LeavesSnapsAndGuidesUnset()
    {
        var snap = Evaluate(new Rect(500, 500, 100, 100));

        Assert.Null(snap.SnappedVisibleLeft);
        Assert.Null(snap.SnappedVisibleTop);
        Assert.Null(snap.VerticalGuideX);
        Assert.Null(snap.HorizontalGuideY);
    }

    [Fact]
    public void ExactlyAtThreshold_StillSnaps()
    {
        // 阈值判断是 <=：恰好 10 像素偏差也要吸附。
        var snap = Evaluate(new Rect(110, 300, 100, 100));

        Assert.Equal(110, snap.SnappedVisibleLeft);
    }

    [Fact]
    public void NearestWinsAndOnlyMatchingLinesMergeRegardlessOfOrder()
    {
        var near = new Rect(102, 300, 100, 100);
        var same = new Rect(102, 400, 100, 100);
        var far = new Rect(97, 700, 100, 100);
        var snap = Evaluate(near, same, far);
        Assert.Equal(snap, Evaluate(far, same, near));
        Assert.Equal(102, snap.SnappedVisibleLeft);
        Assert.Equal(102, snap.VerticalGuideX);
        Assert.Equal(100, snap.VerticalGuideYMin);
        Assert.Equal(500, snap.VerticalGuideYMax);
        Assert.Equal(Evaluate(near, far with { X = 98 }), Evaluate(far with { X = 98 }, near));
    }

    [Fact]
    public void PreviousLineResistsJitterButReleasesOnExactMatchOrOutsideThreshold()
    {
        var first = new Rect(97, 400, 100, 100);
        var second = new Rect(102, 300, 100, 100);
        var previous = Evaluate(first);
        var snap = SnapGeometry.Evaluate(Dragged, [first, second], Threshold, Gap, previous);
        Assert.Equal(97, snap.SnappedVisibleLeft);
        Assert.Equal(102, SnapGeometry.Evaluate(Dragged with { X = 102 }, [first, second], Threshold, Gap, snap).SnappedVisibleLeft);
        Assert.Null(SnapGeometry.Evaluate(Dragged with { X = 108 }, [first], Threshold, Gap, snap).SnappedVisibleLeft);
    }

    [Theory]
    [InlineData("Right", 350, 300)]
    [InlineData("Bottom", 310, 340)]
    [InlineData("Corner", 350, 340)]
    public void TodoResize_SnapsOnlyMovingEdges(string edge, double width, double height)
    {
        var start = new Rect(100, 100, 328, 348);
        var resize = new TodoResize(edge, new Size(310, 300), start, new DpiScale(1, 1));
        var proposed = resize.Propose(36, 36);
        // 同时有已对齐的左上角和接近的右下角。未拖动的轴附近也有候选线。
        Rect[] targets = [new(100, 100, 368, 388), new(500, 300, 100, 150), new(300, 600, 130, 100)];
        var snap = SnapGeometry.EvaluateResize(proposed, resize.Limits, targets, Threshold, Gap);

        Assert.Equal(start.TopLeft, proposed.TopLeft);
        Assert.Equal(new Size(width, height), resize.Resolve(proposed, snap));
        Assert.Equal(edge != "Bottom", snap.VerticalGuideX.HasValue);
        Assert.Equal(edge != "Right", snap.HorizontalGuideY.HasValue);
        Assert.Null(snap.SnappedVisibleLeft);
        Assert.Null(snap.SnappedVisibleTop);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void TodoCorner_UsesVisibleEdgesAndGapAtDifferentDpi(double scale)
    {
        var bounds = new Rect(-1200, -400, 328 * scale, 348 * scale);
        var resize = new TodoResize("Corner", new Size(310, 300), bounds, new DpiScale(scale, scale));
        var proposed = resize.Propose(50 * scale, 60 * scale);
        var right = bounds.Right + 60 * scale;
        var bottom = bounds.Bottom + 64 * scale;
        Rect[] targets = [new(right + 8 * scale, -500, 160, 100), new(-1400, bottom + 8 * scale, 100, 160)];
        var snap = SnapGeometry.EvaluateResize(proposed, resize.Limits, targets, Threshold * scale, Gap * scale);

        Assert.Equal(new Size(370, 364), resize.Resolve(proposed, snap));
        Assert.Equal(right + 4 * scale, snap.VerticalGuideX);
        Assert.Equal(bottom + 4 * scale, snap.HorizontalGuideY);
        Assert.Equal(bottom, snap.VerticalGuideYMax);
        Assert.Equal(right, snap.HorizontalGuideXMax);
        Assert.Equal(-500, snap.VerticalGuideYMin);
        Assert.Equal(-1400, snap.HorizontalGuideXMin);

        // 横向离开阈值应立即脱开，纵向仍留在原来的吸附线上。
        proposed = resize.Propose(71 * scale, 60 * scale);
        snap = SnapGeometry.EvaluateResize(proposed, resize.Limits, targets, Threshold * scale, Gap * scale, snap);
        Assert.Null(snap.VerticalGuideX);
        Assert.Equal(new Size(381, 364), resize.Resolve(proposed, snap));
    }

    [Fact]
    public void TodoResize_RejectsUnreachableGuidesAndKeepsFreeMovement()
    {
        var resize = new TodoResize("Corner", new Size(310, 300), new Rect(100, 100, 328, 348), new DpiScale(1, 1));
        var proposed = resize.Propose(2000, -2000);
        var outside = new Rect(proposed.Right - 95, proposed.Bottom - 105, 100, 100);
        var snap = SnapGeometry.EvaluateResize(proposed, resize.Limits, [outside], Threshold, Gap);
        Assert.Null(snap.VerticalGuideX);
        Assert.Null(snap.HorizontalGuideY);
        Assert.Equal(new Size(960, 190), resize.Resolve(proposed, snap));

        proposed = resize.Propose(-11, 17);
        Assert.Equal(new Size(299, 317), resize.Resolve(proposed, default));
    }

    [Fact]
    public void TodoResize_ResistsJitterBetweenCloseTargets()
    {
        var resize = new TodoResize("Right", new Size(310, 300), new Rect(0, 0, 328, 348), new DpiScale(1, 1));
        var first = new Rect(250, 500, 100, 100);
        var second = new Rect(255, 600, 100, 100);
        var previous = SnapGeometry.EvaluateResize(resize.Propose(22, 0), resize.Limits, [first], Threshold, Gap);
        var snap = SnapGeometry.EvaluateResize(resize.Propose(25, 0), resize.Limits, [first, second], Threshold, Gap, previous);
        Assert.Equal(350, snap.SnappedVisibleRight);
        snap = SnapGeometry.EvaluateResize(resize.Propose(27, 0), resize.Limits, [first, second], Threshold, Gap, snap);
        Assert.Equal(355, snap.SnappedVisibleRight);
    }

    [Fact]
    public void EmptyOtherBounds_ChangesNothing()
    {
        var snap = Evaluate();

        Assert.Null(snap.SnappedVisibleLeft);
        Assert.Null(snap.SnappedVisibleTop);
    }
}
