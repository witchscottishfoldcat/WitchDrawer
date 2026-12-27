using System.Windows;

namespace WitchDrawer.App.Infrastructure;

/// <summary>
/// 根据拖动窗口和其他桌面窗口的可视矩形计算吸附位置与辅助线区间，单位为物理像素。
/// </summary>
internal readonly record struct SnapAlignment(
    double? SnappedVisibleLeft,
    double? SnappedVisibleTop,
    double? VerticalGuideX,
    double VerticalGuideYMin,
    double VerticalGuideYMax,
    double? HorizontalGuideY,
    double HorizontalGuideXMin,
    double HorizontalGuideXMax);

internal static class SnapGeometry
{
    internal static SnapAlignment Evaluate(
        Rect draggedBounds,
        IReadOnlyList<Rect> otherBounds,
        double snapThreshold,
        double visualGap,
        SnapAlignment previous = default)
    {
        var x = new AxisMatch(draggedBounds.Left, draggedBounds.Width, snapThreshold, visualGap,
            previous.SnappedVisibleLeft, previous.VerticalGuideX);
        var y = new AxisMatch(draggedBounds.Top, draggedBounds.Height, snapThreshold, visualGap,
            previous.SnappedVisibleTop, previous.HorizontalGuideY);

        for (var index = 0; index < otherBounds.Count; index++)
        {
            var other = otherBounds[index];
            if (other.IsEmpty) continue;
            x.Consider(other.Left, other.Right, other.Top, other.Bottom);
            y.Consider(other.Top, other.Bottom, other.Left, other.Right);
        }

        var left = x.Origin ?? draggedBounds.Left;
        var top = y.Origin ?? draggedBounds.Top;
        return new SnapAlignment(x.Origin, y.Origin,
            x.Guide, Math.Min(top, x.Min), Math.Max(top + draggedBounds.Height, x.Max),
            y.Guide, Math.Min(left, y.Min), Math.Max(left + draggedBounds.Width, y.Max));
    }

    private struct AxisMatch(double start, double size, double threshold, double gap,
        double? previousOrigin, double? previousGuide)
    {
        public double? Origin;
        public double? Guide;
        public double Min;
        public double Max;
        private double _score = double.PositiveInfinity;

        public void Consider(double near, double far, double min, double max)
        {
            Match(near, near, min, max);
            Match(far - size, far, min, max);
            Match(far + gap, far + gap / 2, min, max);
            Match(near - gap - size, near - gap / 2, min, max);
            var center = (near + far) / 2;
            Match(center - size / 2, center, min, max);
        }

        private void Match(double origin, double guide, double min, double max)
        {
            var distance = Math.Abs(start - origin);
            if (distance > threshold) return;
            if (origin == Origin && guide == Guide)
            {
                Min = Math.Min(Min, min);
                Max = Math.Max(Max, max);
                return;
            }

            // Prefer the current line by up to two DIPs, but always honour exact alignment.
            var score = distance == 0 ? -1 :
                origin == previousOrigin && guide == previousGuide ? Math.Max(0, distance - threshold / 5) : distance;
            if (score > _score || (score == _score && (origin > Origin || (origin == Origin && guide > Guide))))
                return;
            _score = score;
            Origin = origin;
            Guide = guide;
            Min = min;
            Max = max;
        }
    }
}
