using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Native.Windows;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.App.Views;

/// <summary>
/// 待办面板：覆盖滚动条联动、标题输入激活与回车提交。
/// </summary>
public partial class DesktopTodoPanel : UserControl
{
    private DesktopBoxWindow? _resizeOwner;
    private TodoResize? _resize;
    private SnapAlignment _snap;
    private NativePoint _todoResizeStartCursor;
    private DesktopBoxViewModel ViewModel => (DesktopBoxViewModel)DataContext;

    public DesktopTodoPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) => FinishResize(canceled: true);
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is DesktopBoxViewModel { NewTodoTitle.Length: > 0 }) EnsureComposer();
        };
    }

    private void OnTodoOverlayScroll(object sender, ScrollEventArgs e)
    {
        if (sender is not ScrollBar)
        {
            return;
        }

        var scrollViewer = TodoList.Template.FindName("PART_TodoScrollViewer", TodoList) as ScrollViewer;
        if (scrollViewer is null)
        {
            return;
        }

        scrollViewer.ScrollToVerticalOffset(e.NewValue);
        e.Handled = true;
    }

    private void OnTodoScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer)
        {
            return;
        }

        var listBox = TodoList;
        if (listBox?.Template.FindName("TodoOverlayScrollBar", listBox) is not ScrollBar scrollBar)
        {
            return;
        }

        var maximum = Math.Max(0, e.ExtentHeight - e.ViewportHeight);
        scrollBar.SetCurrentValue(RangeBase.MaximumProperty, maximum);
        scrollBar.SetCurrentValue(ScrollBar.ViewportSizeProperty, Math.Max(0, e.ViewportHeight));
        scrollBar.SetCurrentValue(
            RangeBase.ValueProperty,
            Math.Clamp(e.VerticalOffset, 0, maximum));

        if (Math.Abs(e.VerticalChange) > double.Epsilon)
        {
            RevealTodoScrollBarForScroll(scrollBar);
        }
    }

    private static void RevealTodoScrollBarForScroll(ScrollBar scrollBar)
    {
        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(900),
            FillBehavior = FillBehavior.Stop,
        };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(650))));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(900))));
        scrollBar.BeginAnimation(OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    // A WPF TextBox starts the text services framework on first layout. Keep
    // the empty composer as a hit target until mouse or keyboard input needs it.
    internal TextBox EnsureComposer()
    {
        if (Composer.Children.Count != 0) return (TextBox)Composer.Children[0];
        var template = (DataTemplate)Composer.Resources["ComposerTemplate"];
        var input = (TextBox)template.LoadContent();
        Composer.Children.Add(input);
        Composer.Focusable = false;
        KeyboardNavigation.SetIsTabStop(Composer, false);
        return input;
    }

    private void OnComposerMouseDown(object sender, MouseButtonEventArgs e)
    {
        Window.GetWindow(this)?.Activate();
        var input = EnsureComposer();
        Keyboard.Focus(input);
    }

    private void OnComposerFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.NewFocus, Composer)) Keyboard.Focus(EnsureComposer());
    }

    private async void OnTodoTitleKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !ViewModel.AddTodoCommand.CanExecute(null))
        {
            return;
        }

        e.Handled = true;
        await ViewModel.AddTodoCommand.ExecuteAsync(null);
    }

    private void OnTodoResizeStarted(object sender, DragStartedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Thumb { Tag: string edge } || !GetCursorPos(out _todoResizeStartCursor)) return;

        _resizeOwner = Window.GetWindow(this) as DesktopBoxWindow;
        var bounds = _resizeOwner?.BeginTodoResize() ?? Rect.Empty;
        if (bounds.IsEmpty) _resizeOwner = null;
        _resize = new TodoResize(edge, new Size(ViewModel.TodoPanelWidth, ViewModel.TodoPanelHeight),
            bounds, VisualTreeHelper.GetDpi(this));
        _snap = default;
    }

    private void OnTodoResizeDelta(object sender, DragDeltaEventArgs e)
    {
        e.Handled = true;
        if (_resize is not { } resize || !GetCursorPos(out var cursor)) return;

        var proposed = resize.Propose(cursor.X - _todoResizeStartCursor.X, cursor.Y - _todoResizeStartCursor.Y);
        _snap = _resizeOwner?.PreviewTodoResize(proposed, resize.Limits, _snap) ?? default;
        var size = resize.Resolve(proposed, _snap);
        ViewModel.ResizeTodoPanel(size.Width, size.Height);
    }

    private async void OnTodoResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        e.Handled = true;
        if (FinishResize(e.Canceled) is not { } original || e.Canceled
            || DataContext is not DesktopBoxViewModel model) return;

        var current = new Size(model.TodoPanelWidth, model.TodoPanelHeight);
        if (current == original || await model.SaveTodoPanelSizeAsync()) return;

        if (model.TodoPanelWidth == current.Width && model.TodoPanelHeight == current.Height)
        {
            model.ResizeTodoPanel(original.Width, original.Height);
        }
    }

    private Size? FinishResize(bool canceled)
    {
        if (_resize is not { } resize) return null;
        _resize = null;
        _resizeOwner?.EndTodoResize();
        _resizeOwner = null;
        if (canceled && DataContext is DesktopBoxViewModel model)
            model.ResizeTodoPanel(resize.Original.Width, resize.Original.Height);
        return resize.Original;
    }
}

// 手柄移动的是窗口可见边缘，持久化的是内部面板的 DIP 尺寸。
// 以按下时的外框为基准，不把上一帧的吸附偏差累加到下一帧。
internal readonly struct TodoResize
{
    private readonly Rect _bounds;
    private readonly DpiScale _dpi;
    public Size Original { get; }
    public Rect Limits { get; }

    internal TodoResize(string edge, Size original, Rect bounds, DpiScale dpi)
    {
        Original = original;
        _dpi = dpi;
        if (bounds.IsEmpty) bounds = new Rect(0, 0, original.Width * dpi.DpiScaleX, original.Height * dpi.DpiScaleY);
        _bounds = bounds;
        var horizontal = edge is "Right" or "Corner";
        var vertical = edge is "Bottom" or "Corner";
        double Right(double width) => bounds.Right + (width - original.Width) * dpi.DpiScaleX;
        double Bottom(double height) => bounds.Bottom + (height - original.Height) * dpi.DpiScaleY;
        Limits = new Rect(
            new Point(horizontal ? Right(DesktopBoxViewModel.MinimumTodoPanelWidth) : _bounds.Right,
                vertical ? Bottom(DesktopBoxViewModel.MinimumTodoPanelHeight) : _bounds.Bottom),
            new Point(horizontal ? Right(DesktopBoxViewModel.MaximumTodoPanelWidth) : _bounds.Right,
                vertical ? Bottom(DesktopBoxViewModel.MaximumTodoPanelHeight) : _bounds.Bottom));
    }

    internal Rect Propose(double dx, double dy) => new(_bounds.TopLeft, new Point(
        Math.Clamp(_bounds.Right + dx, Limits.Left, Limits.Right),
        Math.Clamp(_bounds.Bottom + dy, Limits.Top, Limits.Bottom)));

    internal Size Resolve(Rect proposed, SnapAlignment snap) => new(
        Original.Width + ((snap.SnappedVisibleRight ?? proposed.Right) - _bounds.Right) / _dpi.DpiScaleX,
        Original.Height + ((snap.SnappedVisibleBottom ?? proposed.Bottom) - _bounds.Bottom) / _dpi.DpiScaleY);
}
