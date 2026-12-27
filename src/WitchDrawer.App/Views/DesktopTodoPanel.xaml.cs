using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Native.Windows;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.App.Views;

/// <summary>
/// 待办面板：覆盖滚动条联动、标题输入激活与回车提交。
/// </summary>
public partial class DesktopTodoPanel : UserControl
{
    private double _todoResizeStartWidth;
    private double _todoResizeStartHeight;
    private NativePoint _todoResizeStartCursor;
    private DesktopBoxViewModel ViewModel => (DesktopBoxViewModel)DataContext;

    public DesktopTodoPanel()
    {
        InitializeComponent();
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
        _todoResizeStartWidth = ViewModel.TodoPanelWidth;
        _todoResizeStartHeight = ViewModel.TodoPanelHeight;
        GetCursorPos(out _todoResizeStartCursor);
        e.Handled = true;
    }

    private void OnTodoResizeDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { Tag: string edge } || !GetCursorPos(out var currentCursor))
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var horizontalDelta = (currentCursor.X - _todoResizeStartCursor.X)
            / Math.Max(0.1, dpi.DpiScaleX);
        var verticalDelta = (currentCursor.Y - _todoResizeStartCursor.Y)
            / Math.Max(0.1, dpi.DpiScaleY);
        var width = edge is "Right" or "Corner"
            ? _todoResizeStartWidth + horizontalDelta
            : _todoResizeStartWidth;
        var height = edge is "Bottom" or "Corner"
            ? _todoResizeStartHeight + verticalDelta
            : _todoResizeStartHeight;
        ViewModel.ResizeTodoPanel(width, height);
        e.Handled = true;
    }

    private async void OnTodoResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled)
        {
            ViewModel.ResizeTodoPanel(_todoResizeStartWidth, _todoResizeStartHeight);
            e.Handled = true;
            return;
        }

        if (!await ViewModel.SaveTodoPanelSizeAsync())
        {
            ViewModel.ResizeTodoPanel(_todoResizeStartWidth, _todoResizeStartHeight);
        }

        e.Handled = true;
    }
}
