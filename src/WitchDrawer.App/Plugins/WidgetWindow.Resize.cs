using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.App.Plugins;

[Flags]
internal enum WidgetResizeEdges { Left = 1, Top = 2, Right = 4, Bottom = 8 }

internal sealed partial class WidgetWindow
{
    private Rect _resizeStart;
    private NativePoint _resizeStartCursor;
    private SizeToContent _resizeStartMode;
    private bool _resizing;
    private DpiScale _resizeStartDpi;

    private Size DefaultSize()
    {
        var root = (Border)Content;
        root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size(Math.Clamp(root.DesiredSize.Width, MinWidth, MaxWidth),
            Math.Clamp(root.DesiredSize.Height, MinHeight, MaxHeight));
    }

    private Size FitSize(Size natural, Size saved)
    {
        // The OS rounds a window to physical pixels. Don't let this shrink it on every restart.
        var scale = saved.Width / natural.Width;
        if (natural.Height * scale > saved.Height + 1)
            scale = saved.Height / natural.Height;
        return ScaleSize(natural, scale, new Size(MinWidth, MinHeight), new Size(MaxWidth, MaxHeight));
    }

    internal void ResetSize()
    {
        _resizing = false;
        _scaledView.StretchDirection = StretchDirection.DownOnly;
        Width = Height = double.NaN;
        SizeToContent = SizeToContent.WidthAndHeight;
        RequestDisplayLayoutUpdate();
    }

    private void AddResizeHandles(Grid layout)
    {
        Add(WidgetResizeEdges.Left, Cursors.SizeWE, HorizontalAlignment.Left, VerticalAlignment.Stretch, 6, double.NaN, new Thickness(0, 12, 0, 12));
        Add(WidgetResizeEdges.Right, Cursors.SizeWE, HorizontalAlignment.Right, VerticalAlignment.Stretch, 6, double.NaN, new Thickness(0, 26, 0, 12));
        Add(WidgetResizeEdges.Top, Cursors.SizeNS, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 6, new Thickness(12, 0, 28, 0));
        Add(WidgetResizeEdges.Bottom, Cursors.SizeNS, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 6, new Thickness(12, 0, 12, 0));
        Add(WidgetResizeEdges.Left | WidgetResizeEdges.Top, Cursors.SizeNWSE, HorizontalAlignment.Left, VerticalAlignment.Top, 12, 12);
        Add(WidgetResizeEdges.Right | WidgetResizeEdges.Top, Cursors.SizeNESW, HorizontalAlignment.Right, VerticalAlignment.Top, 14, 14);
        Add(WidgetResizeEdges.Left | WidgetResizeEdges.Bottom, Cursors.SizeNESW, HorizontalAlignment.Left, VerticalAlignment.Bottom, 12, 12);
        Add(WidgetResizeEdges.Right | WidgetResizeEdges.Bottom, Cursors.SizeNWSE, HorizontalAlignment.Right, VerticalAlignment.Bottom, 14, 14);

        void Add(WidgetResizeEdges edges, Cursor cursor, HorizontalAlignment horizontal, VerticalAlignment vertical,
            double width, double height, Thickness margin = default)
        {
            var surface = new FrameworkElementFactory(typeof(Border));
            surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var thumb = new Thumb
            {
                Name = "Resize" + edges.ToString().Replace(", ", ""),
                Cursor = cursor, Width = width, Height = height, Margin = margin,
                HorizontalAlignment = horizontal, VerticalAlignment = vertical,
                MinWidth = 0, MinHeight = 0,
                Focusable = false, Template = new ControlTemplate(typeof(Thumb)) { VisualTree = surface }
            };
            thumb.DragStarted += (_, e) =>
            {
                if (!GetCursorPos(out _resizeStartCursor)) return;
                _resizeStartMode = SizeToContent;
                // Avoid accumulating per-monitor pixel rounding over successive drags.
                var natural = DefaultSize();
                _resizeStart = new Rect(new Point(Left, Top), _resizeStartMode == SizeToContent.Manual
                    ? FitSize(natural, new Size(Width, Height)) : natural);
                _resizeStartDpi = VisualTreeHelper.GetDpi(this);
                _resizing = true;
                SizeToContent = SizeToContent.Manual;
                _scaledView.StretchDirection = StretchDirection.Both;
                Width = _resizeStart.Width;
                Height = _resizeStart.Height;
                e.Handled = true;
            };
            thumb.DragDelta += (_, e) =>
            {
                if (!_resizing || !GetCursorPos(out var cursorPosition)) return;
                var bounds = ResizeBounds(_resizeStart, edges,
                    (cursorPosition.X - _resizeStartCursor.X) / _resizeStartDpi.DpiScaleX,
                    (cursorPosition.Y - _resizeStartCursor.Y) / _resizeStartDpi.DpiScaleY,
                    new Size(MinWidth, MinHeight), new Size(MaxWidth, MaxHeight));
                Width = bounds.Width; Height = bounds.Height;
                Left = bounds.Left; Top = bounds.Top;
                e.Handled = true;
            };
            thumb.DragCompleted += (_, e) =>
            {
                if (!_resizing) return;
                _resizing = false;
                if (e.Canceled)
                {
                    Left = _resizeStart.Left; Top = _resizeStart.Top;
                    if (_resizeStartMode == SizeToContent.Manual)
                    {
                        Width = _resizeStart.Width; Height = _resizeStart.Height;
                    }
                    else ResetSize();
                }
                else CommitUserLayout(_resizeStart.Location); // Persist once, never on each drag frame.
                e.Handled = true;
            };
            layout.Children.Add(thumb);
        }
    }

    internal static Rect ResizeBounds(Rect start, WidgetResizeEdges edges, double dx, double dy, Size minimum, Size maximum)
    {
        var left = edges.HasFlag(WidgetResizeEdges.Left);
        var top = edges.HasFlag(WidgetResizeEdges.Top);
        var horizontal = left || edges.HasFlag(WidgetResizeEdges.Right);
        var vertical = top || edges.HasFlag(WidgetResizeEdges.Bottom);
        if (!horizontal && !vertical) return start;

        // Project a corner drag onto its diagonal. An edge follows only its own axis.
        var x = horizontal ? (left ? -start.Width : start.Width) : 0;
        var y = vertical ? (top ? -start.Height : start.Height) : 0;
        var scale = 1 + (x * dx + y * dy) / (x * x + y * y);
        var size = ScaleSize(start.Size, scale, minimum, maximum);
        var originX = start.Left + (start.Width - size.Width) * (horizontal ? left ? 1 : 0 : 0.5);
        var originY = start.Top + (start.Height - size.Height) * (vertical ? top ? 1 : 0 : 0.5);
        return new Rect(new Point(originX, originY), size);
    }

    private static Size ScaleSize(Size size, double scale, Size minimum, Size maximum)
    {
        var lower = Math.Max(minimum.Width / size.Width, minimum.Height / size.Height);
        var upper = Math.Min(maximum.Width / size.Width, maximum.Height / size.Height);
        scale = Math.Clamp(scale, lower, upper);
        return new Size(size.Width * scale, size.Height * scale);
    }
}
