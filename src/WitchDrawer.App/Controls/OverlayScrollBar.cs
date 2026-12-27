using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WitchDrawer.App.Controls;

/// <summary>Keeps the hit area available while the thumb is transparent.</summary>
public sealed class OverlayScrollBar : ScrollBar
{
    public static readonly DependencyProperty ThumbWidthProperty = DependencyProperty.RegisterAttached(
        "ThumbWidth", typeof(double), typeof(OverlayScrollBar),
        new FrameworkPropertyMetadata(4d, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetThumbWidth(DependencyObject target) => (double)target.GetValue(ThumbWidthProperty);
    public static void SetThumbWidth(DependencyObject target, double value) => target.SetValue(ThumbWidthProperty, value);

    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromMilliseconds(800) };

    public OverlayScrollBar()
    {
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Opacity = 0;
            if (SystemParameters.ClientAreaAnimation)
                BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180))
                {
                    FillBehavior = FillBehavior.Stop
                });
        };
        MouseEnter += (_, _) => Reveal();
        MouseLeave += (_, _) => Reveal();
        IsMouseCaptureWithinChanged += (_, _) => Reveal();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) HideImmediately();
        };
        Unloaded += (_, _) => HideImmediately();
        Opacity = 0;
    }

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        Reveal();
    }

    private void Reveal()
    {
        if (!IsVisible) return;
        _hideTimer.Stop();
        if (HasAnimatedProperties) BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        if (!IsMouseOver && !IsMouseCaptureWithin) _hideTimer.Start();
    }

    private void HideImmediately()
    {
        _hideTimer.Stop();
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
    }
}
