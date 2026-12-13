using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WitchDrawer.App.Controls;

/// <summary>
/// Draw the shadow of a uniform rounded surface without allocating an effect
/// target for the entire window. The center stretches, the edges and corners
/// keep their falloff in device-independent pixels.
/// </summary>
public sealed class SurfaceBorder : Border
{
    public static readonly DependencyProperty IsControlCenterProperty = DependencyProperty.Register(
        nameof(IsControlCenter), typeof(bool), typeof(SurfaceBorder),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsControlCenter
    {
        get => (bool)GetValue(IsControlCenterProperty);
        set => SetValue(IsControlCenterProperty, value);
    }

    private Shadow? _shadow;

    protected override void OnRender(DrawingContext context)
    {
        var width = RenderSize.Width;
        var height = RenderSize.Height;
        if (width > 0 && height > 0 && Background is SolidColorBrush brush)
        {
            var blur = IsControlCenter ? 18d : 12d;
            var alpha = brush.Color.A * brush.Opacity * (IsControlCenter ? 0.12 : 0.16);
            var radius = Math.Min(Math.Max(CornerRadius.TopLeft, blur), Math.Min(width, height) / 2);
            if (alpha >= 0.5)
            {
                if (_shadow is null || !_shadow.Matches(radius, blur, alpha))
                    _shadow = new Shadow(radius, blur, alpha);

                _shadow.Draw(context, width, height);
            }
        }

        base.OnRender(context);
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) =>
        new Rect(RenderSize).Contains(hitTestParameters.HitPoint) ? base.HitTestCore(hitTestParameters) : null;

    private sealed class Shadow(double radius, double blur, double alpha)
    {
        private readonly Brush[] _brushes = CreateBrushes(radius, blur, alpha);

        internal bool Matches(double r, double b, double a) => r == radius && b == blur && a == alpha;

        internal void Draw(DrawingContext context, double width, double height)
        {
            var offset = blur / 6;
            double[] x = [-blur, radius, width - radius, width + blur];
            double[] y = [offset - blur, offset + radius, offset + height - radius, offset + height + blur];
            // Snap shared edges together at fractional display scales.
            context.PushGuidelineSet(new GuidelineSet(x, y));
            for (var row = 0; row < 3; row++)
            for (var col = 0; col < 3; col++)
            {
                if (x[col + 1] <= x[col] || y[row + 1] <= y[row]) continue;
                context.DrawRectangle(_brushes[row * 3 + col], null,
                    new Rect(new Point(x[col], y[row]), new Point(x[col + 1], y[row + 1])));
            }
            context.Pop();
        }

        private static Brush[] CreateBrushes(double radius, double blur, double alpha)
        {
            Color Black(double strength) => Color.FromArgb((byte)Math.Round(alpha * strength), 0, 0, 0);
            // Sample a Gaussian edge profile at -3 through +3 standard deviations.
            double[] strengths = [1, 0.977, 0.841, 0.5, 0.159, 0.023, 0];
            var stops = new GradientStopCollection();
            for (var i = 0; i < strengths.Length; i++)
            {
                var distance = radius + (i - 3) * blur / 3;
                stops.Add(new GradientStop(Black(strengths[i]), Math.Max(0, distance / (radius + blur))));
            }
            stops.Freeze();

            Brush Edge(double x, double y) => new LinearGradientBrush(stops, new Point(x, y), new Point(1 - x, 1 - y));
            Brush Corner(double x, double y) => new RadialGradientBrush(stops)
            {
                Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = 1, RadiusY = 1
            };
            Brush[] brushes =
            [
                Corner(1, 1), Edge(0.5, 1), Corner(0, 1),
                Edge(1, 0.5), new SolidColorBrush(Black(1)), Edge(0, 0.5),
                Corner(1, 0), Edge(0.5, 0), Corner(0, 0)
            ];
            foreach (var brush in brushes) brush.Freeze();
            return brushes;
        }
    }
}
