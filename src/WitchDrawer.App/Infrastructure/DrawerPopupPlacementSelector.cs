using System.Windows;

namespace WitchDrawer.App.Infrastructure;

internal static class DrawerPopupPlacementSelector
{
    public static Rect SelectBounds(
        Rect anchorBounds,
        Size popupSize,
        IReadOnlyCollection<Rect> occupiedBounds,
        double gap,
        double collisionPadding,
        Rect workArea)
    {
        if (!IsUsable(anchorBounds) || !IsUsable(popupSize))
        {
            return Rect.Empty;
        }

        if (!IsUsable(workArea))
        {
            workArea = Rect.Empty;
        }

        gap = NormalizeNonNegative(gap);
        collisionPadding = NormalizeNonNegative(collisionPadding);
        var obstacles = new List<Rect>(occupiedBounds.Count);
        foreach (var occupied in occupiedBounds)
        {
            if (IsUsable(occupied))
            {
                var padded = occupied;
                padded.Inflate(collisionPadding, collisionPadding);
                obstacles.Add(padded);
            }
        }

        var centeredLeft = anchorBounds.Left + ((anchorBounds.Width - popupSize.Width) / 2);
        var centeredTop = anchorBounds.Top + ((anchorBounds.Height - popupSize.Height) / 2);
        // Try the usual alignment on all four sides before sliding around a neighbor.
        ReadOnlySpan<Rect> sides =
        [
            new Rect(centeredLeft, anchorBounds.Bottom + gap, popupSize.Width, popupSize.Height),
            new Rect(centeredLeft, anchorBounds.Top - popupSize.Height - gap, popupSize.Width, popupSize.Height),
            new Rect(anchorBounds.Right + gap, centeredTop, popupSize.Width, popupSize.Height),
            new Rect(anchorBounds.Left - popupSize.Width - gap, centeredTop, popupSize.Width, popupSize.Height)
        ];

        var nearest = Rect.Empty;
        var nearestShift = double.PositiveInfinity;
        for (var index = 0; index < sides.Length; index++)
        {
            var candidate = FindAlongSide(sides[index], anchorBounds, workArea, obstacles, horizontal: index < 2,
                out var shift);
            if (shift == 0)
            {
                return candidate;
            }

            if (shift < nearestShift)
            {
                nearest = candidate;
                nearestShift = shift;
            }
        }

        if (!nearest.IsEmpty)
        {
            return nearest;
        }

        if (!workArea.IsEmpty)
        {
            centeredLeft = Math.Clamp(centeredLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - popupSize.Width));
            centeredTop = Math.Clamp(centeredTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - popupSize.Height));
        }

        return new Rect(centeredLeft, centeredTop, popupSize.Width, popupSize.Height);
    }

    private static Rect FindAlongSide(
        Rect candidate,
        Rect anchor,
        Rect workArea,
        List<Rect> obstacles,
        bool horizontal,
        out double shift)
    {
        shift = double.PositiveInfinity;
        var length = horizontal ? candidate.Width : candidate.Height;
        // Keep at least one screen pixel aligned with the anchor along this side.
        var alignedLength = Math.Min(1, Math.Min(length, horizontal ? anchor.Width : anchor.Height));
        var min = (horizontal ? anchor.Left : anchor.Top) - length + alignedLength;
        var max = (horizontal ? anchor.Right : anchor.Bottom) - alignedLength;
        if (!workArea.IsEmpty)
        {
            min = Math.Max(min, horizontal ? workArea.Left : workArea.Top);
            max = Math.Min(max, (horizontal ? workArea.Right : workArea.Bottom) - length);
        }

        if (min > max)
        {
            return Rect.Empty;
        }

        var preferred = Math.Clamp(horizontal ? candidate.Left : candidate.Top, min, max);
        candidate = At(preferred);
        if (!workArea.IsEmpty && !workArea.Contains(candidate))
        {
            return Rect.Empty;
        }

        if (!IsBlocked(candidate, obstacles))
        {
            shift = 0;
            return candidate;
        }

        var nearest = Rect.Empty;
        var nearestShift = double.PositiveInfinity;
        // The closest free position starts or ends at a padded obstacle edge.
        foreach (var obstacle in obstacles)
        {
            Consider((horizontal ? obstacle.Left : obstacle.Top) - length);
            Consider(horizontal ? obstacle.Right : obstacle.Bottom);
        }

        shift = nearestShift;
        return nearest;

        Rect At(double origin) => horizontal
            ? new Rect(origin, candidate.Top, candidate.Width, candidate.Height)
            : new Rect(candidate.Left, origin, candidate.Width, candidate.Height);

        void Consider(double origin)
        {
            var distance = Math.Abs(origin - preferred);
            if (origin < min || origin > max || distance >= nearestShift)
            {
                return;
            }

            var shifted = At(origin);
            if (!IsBlocked(shifted, obstacles))
            {
                nearest = shifted;
                nearestShift = distance;
            }
        }
    }

    private static bool IsBlocked(Rect bounds, List<Rect> obstacles)
    {
        foreach (var obstacle in obstacles)
        {
            if (bounds.Left < obstacle.Right && bounds.Right > obstacle.Left
                && bounds.Top < obstacle.Bottom && bounds.Bottom > obstacle.Top)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUsable(Rect bounds) =>
        !bounds.IsEmpty
        && double.IsFinite(bounds.X)
        && double.IsFinite(bounds.Y)
        && double.IsFinite(bounds.Width)
        && double.IsFinite(bounds.Height)
        && bounds.Width > 0
        && bounds.Height > 0;

    private static bool IsUsable(Size size) =>
        double.IsFinite(size.Width)
        && double.IsFinite(size.Height)
        && size.Width > 0
        && size.Height > 0;

    private static double NormalizeNonNegative(double value) =>
        double.IsFinite(value) ? Math.Max(0, value) : 0;
}
