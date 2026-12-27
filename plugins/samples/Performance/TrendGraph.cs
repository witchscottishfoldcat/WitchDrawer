using System.Windows;
using System.Windows.Media;

namespace WitchDrawer.Performance;

/// <summary>One drawing, bounded history, no per-point controls or frame animation.</summary>
internal sealed class TrendGraph : FrameworkElement
{
    private const int Capacity = 31;
    private readonly (DateTimeOffset Time, double? Value)[] _samples = new (DateTimeOffset, double?)[Capacity];
    private int _count;
    private int _next;

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(TrendGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush? Stroke { get => (Brush?)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    public TrendGraph(string brush)
    {
        Height = 36;
        SetResourceReference(StrokeProperty, brush);
        IsHitTestVisible = false;
    }

    public void Add(double? value, DateTimeOffset capturedAt)
    {
        _samples[_next] = (capturedAt, value is { } number && double.IsFinite(number) ? Math.Clamp(number, 0, 100) : null);
        _next = (_next + 1) % Capacity;
        _count = Math.Min(Capacity, _count + 1);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        const double inset = 3;
        var width = ActualWidth - 2 * inset;
        var height = ActualHeight - 2 * inset;
        if (width <= 0 || height <= 0) return;
        var baseline = inset + height;
        drawing.PushOpacity(0.2);
        drawing.DrawLine(new Pen(Stroke, 1), new Point(inset, baseline), new Point(inset + width, baseline));
        drawing.Pop();
        if (_count == 0) return;

        var geometry = new StreamGeometry();
        Point? last = null;
        var now = DateTimeOffset.UtcNow;
        using (var path = geometry.Open())
        {
            for (var index = 0; index < _count; index++)
            {
                var sample = _samples[(_next - _count + index + Capacity) % Capacity];
                var age = (now - sample.Time).TotalSeconds;
                if (sample.Value is not { } value || age > 60)
                {
                    if (last is { } previous) path.LineTo(new Point(previous.X, baseline), false, false);
                    last = null;
                    continue;
                }
                var point = new Point(inset + width * (1 - Math.Clamp(age / 60, 0, 1)), baseline - height * value / 100);
                if (last is null) path.BeginFigure(new Point(point.X, baseline), true, false);
                path.LineTo(point, last is not null, false);
                last = point;
            }
            if (last is { } tail) path.LineTo(new Point(tail.X, baseline), false, false);
        }
        geometry.Freeze();
        drawing.PushOpacity(0.13);
        drawing.DrawGeometry(Stroke, null, geometry);
        drawing.Pop();
        drawing.DrawGeometry(null, new Pen(Stroke, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, geometry);
        if (last is { } end) drawing.DrawEllipse(Stroke, null, end, 2.5, 2.5);
    }
}
