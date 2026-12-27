using System.Windows;
using System.Windows.Media;

namespace WitchDrawer.App.Infrastructure;

/// <summary>One physical-pixel alignment space for all desktop boxes and hosted widgets.</summary>
internal sealed class DesktopAlignment
{
    private const double ThresholdDip = 10;
    private const double GapDip = 8;
    private readonly Dictionary<Window, Func<Rect>> _targets = [];
    private readonly List<Rect> _otherBounds = [];
    private GuideLineWindow? _verticalGuide;
    private GuideLineWindow? _horizontalGuide;

    internal void Register(Window window, Func<Rect> visibleBoundsPixels)
    {
        _targets.Add(window, visibleBoundsPixels);
        window.Closed += OnClosed;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        var window = (Window)sender!;
        window.Closed -= OnClosed;
        _targets.Remove(window);
        if (_targets.Count != 0) return;
        _verticalGuide?.Close();
        _horizontalGuide?.Close();
        _verticalGuide = _horizontalGuide = null;
    }

    // DragMove runs a nested message loop. Only observe moves inside that loop,
    // never a resize, restored layout, DPI correction or the final snap itself.
    internal void DragMove(Window source, Action drag, Action<double, double> moveToPixels)
    {
        var bounds = _targets[source];
        var before = bounds();
        SnapAlignment previous = default;
        void Preview(object? sender, EventArgs e)
        {
            previous = Evaluate(source, bounds(), previous);
            ShowGuides(previous);
        }

        source.LocationChanged += Preview;
        try { drag(); }
        finally
        {
            source.LocationChanged -= Preview;
            HideGuides();
        }

        if (!source.IsVisible || before.IsEmpty) return;
        var after = bounds();
        if (after.IsEmpty || after.Location == before.Location) return;
        var snap = Evaluate(source, after, previous);
        if (snap.SnappedVisibleLeft.HasValue || snap.SnappedVisibleTop.HasValue)
            moveToPixels(snap.SnappedVisibleLeft ?? after.Left, snap.SnappedVisibleTop ?? after.Top);
    }

    private SnapAlignment Evaluate(Window source, Rect bounds, SnapAlignment previous)
    {
        if (bounds.IsEmpty) return default;
        var scale = VisualTreeHelper.GetDpi(source).DpiScaleX;
        return SnapGeometry.Evaluate(bounds, OtherBounds(source), ThresholdDip * scale, GapDip * scale, previous);
    }

    internal SnapAlignment PreviewResize(Window source, Rect proposed, Rect limits, SnapAlignment previous)
    {
        var scale = VisualTreeHelper.GetDpi(source).DpiScaleX;
        var snap = SnapGeometry.EvaluateResize(proposed, limits, OtherBounds(source),
            ThresholdDip * scale, GapDip * scale, previous);
        ShowGuides(snap);
        return snap;
    }

    private IReadOnlyList<Rect> OtherBounds(Window source)
    {
        _otherBounds.Clear();
        foreach (var (window, getBounds) in _targets)
        {
            if (window == source || !window.IsVisible || window.WindowState == WindowState.Minimized) continue;
            var other = getBounds();
            if (!other.IsEmpty) _otherBounds.Add(other);
        }

        return _otherBounds;
    }

    internal void HideGuides()
    {
        _verticalGuide?.Hide();
        _horizontalGuide?.Hide();
    }

    private void ShowGuides(SnapAlignment snap)
    {
        if (snap.VerticalGuideX is double x && snap.VerticalGuideYMax > snap.VerticalGuideYMin)
        {
            _verticalGuide ??= new GuideLineWindow(true);
            if (!_verticalGuide.IsVisible) _verticalGuide.Show();
            _verticalGuide.UpdateLine(x, snap.VerticalGuideYMin, x, snap.VerticalGuideYMax);
        }
        else _verticalGuide?.Hide();

        if (snap.HorizontalGuideY is double y && snap.HorizontalGuideXMax > snap.HorizontalGuideXMin)
        {
            _horizontalGuide ??= new GuideLineWindow(false);
            if (!_horizontalGuide.IsVisible) _horizontalGuide.Show();
            _horizontalGuide.UpdateLine(snap.HorizontalGuideXMin, y, snap.HorizontalGuideXMax, y);
        }
        else _horizontalGuide?.Hide();
    }
}
