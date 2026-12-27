using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WitchDrawer.Widgets;

/// <summary>Shared by source so each widget still ships as one independent DLL.</summary>
internal static class WidgetLayout
{
    public const double ColumnWidth = 129;
    public const double Gap = 22;

    public static StackPanel Row(FrameworkElement left, FrameworkElement right) => new()
    {
        Orientation = Orientation.Horizontal,
        Width = 2 * ColumnWidth + Gap,
        Margin = new Thickness(4, 19, 4, 17),
        Children = { left, right }
    };

    public static TextBlock Text(double size, FontWeight weight, string brush = "TextPrimaryBrush")
    {
        var text = new TextBlock
        {
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontSize = size, FontWeight = weight, TextAlignment = TextAlignment.Center
        };
        Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        text.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return text;
    }
}

internal sealed class MetricRing : Grid
{
    public const double Diameter = 106;
    private const double ThicknessDip = 9;
    private const double Center = Diameter / 2;
    private const double Radius = (Diameter - ThicknessDip) / 2;
    private readonly System.Windows.Shapes.Path _arc = new()
    {
        StrokeThickness = ThicknessDip, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
    };
    private double _fraction;

    public TextBlock Label { get; } = WidgetLayout.Text(13, FontWeights.SemiBold);
    public TextBlock Value { get; } = WidgetLayout.Text(27, FontWeights.SemiBold);

    public MetricRing(string name, string brush = "AccentBrush")
    {
        Width = Height = Diameter;
        var track = new Ellipse { StrokeThickness = ThicknessDip, Opacity = 0.17 };
        track.SetResourceReference(Shape.StrokeProperty, brush);
        _arc.SetResourceReference(Shape.StrokeProperty, brush);
        Children.Add(track);
        Children.Add(_arc);

        Value.Name = name;
        Label.Opacity = 0.74;
        Value.Margin = new Thickness(0, -2, 0, 0);
        Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Label, Value }
        });
    }

    public void SetProgress(double fraction)
    {
        fraction = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0;
        if (fraction == _fraction) return;
        _fraction = fraction;
        if (fraction == 0) { _arc.Data = null; return; }
        if (fraction == 1) { _arc.Data = new EllipseGeometry(new Point(Center, Center), Radius, Radius); return; }

        var angle = fraction * Math.Tau;
        var end = new Point(Center + Radius * Math.Sin(angle), Center - Radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var path = arc.Open())
        {
            path.BeginFigure(new Point(Center, ThicknessDip / 2), false, false);
            path.ArcTo(end, new Size(Radius, Radius), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        _arc.Data = arc;
    }
}
