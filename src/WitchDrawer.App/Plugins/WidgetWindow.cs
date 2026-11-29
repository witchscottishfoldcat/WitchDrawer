using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Plugins;
using WitchDrawer.Native.Windows;
using static WitchDrawer.Native.Windows.User32Interop;

namespace WitchDrawer.App.Plugins;

internal sealed partial class WidgetWindow : Window
{
    private bool _forceClosing;
    private HwndSource? _source;
    private DesktopToolWindow? _native;
    private DispatcherOperation? _appearanceRefresh;
    private DispatcherTimer? _displayLayoutTimer;
    private bool _closed;
    private bool _moving;
    private readonly Func<nint, NativePoint?, Rect> _getMonitorWorkArea;
    private readonly Viewbox _scaledView;
    public event Action? CloseRequested;
    public event Action? LayoutChanged;
    public event Action? DesktopChanged;
    public nint NativeHandle => new WindowInteropHelper(this).Handle;
    internal Point PreferredOriginDip { get; private set; }
    internal NativePoint? PreferredOriginPixels { get; private set; }

    public WidgetWindow(InstalledPlugin installed, FrameworkElement view, Func<nint, NativePoint?, Rect>? getMonitorWorkArea = null)
    {
        _getMonitorWorkArea = getMonitorWorkArea ?? GetMonitorWorkArea;
        Title = installed.Manifest.Name;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        MinWidth = 160;
        MinHeight = 92;
        MaxWidth = Math.Min(8192, Math.Max(800, SystemParameters.VirtualScreenWidth));
        MaxHeight = Math.Min(8192, Math.Max(600, SystemParameters.VirtualScreenHeight));
        if (installed.Width is { } width && installed.Height is { } height && double.IsFinite(width) && double.IsFinite(height))
        {
            SizeToContent = SizeToContent.Manual;
            Width = Math.Clamp(width, MinWidth, MaxWidth);
            Height = Math.Clamp(height, MinHeight, MaxHeight);
        }
        WindowStartupLocation = WindowStartupLocation.Manual;
        var area = SystemParameters.WorkArea;
        Left = installed.Left is { } left && left >= SystemParameters.VirtualScreenLeft && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 40 ? left : area.Left + 40;
        Top = installed.Top is { } top && top >= SystemParameters.VirtualScreenTop && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40 ? top : area.Top + 40;
        PreferredOriginDip = new Point(installed.Left is double savedLeft && double.IsFinite(savedLeft) ? savedLeft : Left,
            installed.Top is double savedTop && double.IsFinite(savedTop) ? savedTop : Top);
        if (installed.LeftPixels is int leftPixels && installed.TopPixels is int topPixels)
            PreferredOriginPixels = new NativePoint { X = leftPixels, Y = topPixels };
        var root = new Border { BorderThickness = new Thickness(1) };
        root.SetBinding(Border.CornerRadiusProperty, new Binding(nameof(DesktopBoxCornerSettings.BoxWindowRadius))
        {
            Source = AppThemeManager.DesktopCorners,
            Mode = BindingMode.OneWay
        });
        root.SetResourceReference(Border.BackgroundProperty, "GlassSurfaceBrush");
        root.SetResourceReference(Border.BorderBrushProperty, "DesktopBoxBorderBrush");
        var layout = new Grid();
        _scaledView = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = SizeToContent == SizeToContent.Manual ? StretchDirection.Both : StretchDirection.DownOnly,
            VerticalAlignment = VerticalAlignment.Top, Child = view
        };
        layout.Children.Add(new Border { Padding = new Thickness(18, 10, 18, 12), Child = _scaledView });
        AddResizeHandles(layout);
        // Canvas chrome contributes no desired size: the plugin determines the entire layout.
        var chrome = new Canvas();
        var close = new Button { Content = "×", FontSize = 14, FontWeight = FontWeights.Light, Width = 18, Height = 18, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), Cursor = Cursors.Hand, ToolTip = Strings.Get("PluginDisable"), Visibility = Visibility.Hidden };
        System.Windows.Automation.AutomationProperties.SetName(close, Strings.Get("PluginDisable"));
        close.SetResourceReference(Control.ForegroundProperty, "TextMutedBrush");
        // Quiet chrome keeps the widget content prominent; no shadow or frame animation.
        var closeBorder = new FrameworkElementFactory(typeof(Border));
        closeBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        closeBorder.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        closeBorder.Name = "Chrome";
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        closeBorder.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = closeBorder };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("HoverBrush"), "Chrome"));
        template.Triggers.Add(hover);
        close.Template = template;
        Canvas.SetRight(close, 10);
        Canvas.SetTop(close, 5);
        close.Click += (_, _) => CloseRequested?.Invoke();
        chrome.Children.Add(close);
        var grip = new System.Windows.Shapes.Path
        {
            Width = 8, Height = 8, Data = Geometry.Parse("M0,8 L8,0 M4,8 L8,4"), StrokeThickness = 1,
            Opacity = 0.5, IsHitTestVisible = false, Visibility = Visibility.Hidden
        };
        grip.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextMutedBrush");
        Canvas.SetRight(grip, 7); Canvas.SetBottom(grip, 7);
        chrome.Children.Add(grip);
        layout.Children.Add(chrome);
        root.MouseEnter += (_, _) => close.Visibility = grip.Visibility = Visibility.Visible;
        root.MouseLeave += (_, _) => close.Visibility = grip.Visibility = Visibility.Hidden;
        root.MouseLeftButtonDown += (_, e) =>
        {
            // Leave buttons, editors, links and scrolling inside third-party widgets interactive.
            for (var source = e.OriginalSource as DependencyObject; source is not null && !ReferenceEquals(source, root);)
            {
                if (source is Thumb or ButtonBase or TextBoxBase or PasswordBox or Selector or RangeBase or ScrollViewer or System.Windows.Documents.Hyperlink) return;
                source = source is Visual or System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
            }
            if (e.ButtonState != MouseButtonState.Pressed) return;
            var dragStart = new Point(Left, Top);
            _moving = true;
            try
            {
                DragMove();
                CommitUserLayout(dragStart);
            }
            catch (InvalidOperationException) { }
            finally { _moving = false; }
            e.Handled = true;
        };
        root.Child = layout;
        Content = root;
        AppThemeManager.ApplyDesktopBoxResources(Resources);
        DpiChanged += OnDpiChanged;
        AppThemeManager.ThemeChanged += OnThemeChanged;
        AppThemeManager.BoxOpacityChanged += OnBoxOpacityChanged;
        AppThemeManager.DesktopBoxAppearanceChanged += OnAppearanceChanged;
    }

    private void OnThemeChanged(object? sender, AppTheme theme) => QueueAppearanceRefresh();

    private void OnBoxOpacityChanged(object? sender, ThemeBoxOpacityChangedEventArgs e) => OnAppearanceChanged(sender, e.Theme);

    private void OnAppearanceChanged(object? sender, AppTheme theme)
    {
        if (theme == AppThemeManager.CurrentTheme) QueueAppearanceRefresh();
    }

    private void QueueAppearanceRefresh()
    {
        if (_closed || _appearanceRefresh is { Status: DispatcherOperationStatus.Pending }) return;
        // Coalesce slider edits, with no polling or per-frame work when the theme is idle.
        _appearanceRefresh = Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _appearanceRefresh = null;
            if (!_closed) AppThemeManager.ApplyDesktopBoxResources(Resources);
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _source = HwndSource.FromHwnd(NativeHandle);
        _source?.AddHook(Hook);
        _native = new DesktopToolWindow(NativeHandle);
        RecoverDesktop();
    }

    public void RecoverDesktop()
    {
        if (DesktopWindowLayer.IsEnabled) DesktopWindowLayer.Configure(NativeHandle);
        else { _native?.Configure(); _native?.RefreshDesktopHostForShowDesktop(); }
    }

    protected override void OnContentRendered(EventArgs e)
    {
        ClampToMonitorWorkArea();
        base.OnContentRendered(e);
    }

    private static Rect GetMonitorWorkArea(nint handle, NativePoint? preferredPoint)
    {
        var found = preferredPoint is { } point
            ? TryGetMonitorWorkArea(point, out var area)
            : TryGetWindowMonitorWorkArea(handle, out area);
        return found && area.Right > area.Left && area.Bottom > area.Top
            ? new Rect(new Point(area.Left, area.Top), new Point(area.Right, area.Bottom))
            : Rect.Empty;
    }

    private void CommitUserLayout(Point previousOrigin)
    {
        var currentOrigin = new Point(Left, Top);
        if (currentOrigin != previousOrigin)
        {
            PreferredOriginDip = currentOrigin;
            PreferredOriginPixels = GetWindowRect(NativeHandle, out var bounds)
                ? new NativePoint { X = bounds.Left, Y = bounds.Top }
                : null;
        }
        LayoutChanged?.Invoke();
    }

    private static int ResolveLegacyCoordinate(double savedDip, double currentDip, int currentPixels, double scale)
    {
        var pixels = savedDip * scale;
        return savedDip != currentDip && pixels is >= int.MinValue and <= int.MaxValue
            ? ToNativeCoordinate(pixels)
            : currentPixels;
    }

    private void ClampToMonitorWorkArea()
    {
        var handle = NativeHandle;
        if (_closed || handle == 0 || !GetWindowRect(handle, out var window) ||
            window.Right <= window.Left || window.Bottom <= window.Top) return;

        // Convert legacy DIP coordinates once, before applying any temporary display correction.
        if (PreferredOriginPixels is null)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            PreferredOriginPixels = new NativePoint
            {
                X = ResolveLegacyCoordinate(PreferredOriginDip.X, Left, window.Left, dpi.DpiScaleX),
                Y = ResolveLegacyCoordinate(PreferredOriginDip.Y, Top, window.Top, dpi.DpiScaleY)
            };
        }
        var preferred = PreferredOriginPixels.Value;
        var atPreferred = preferred.X == window.Left && preferred.Y == window.Top;
        var workArea = _getMonitorWorkArea(handle, atPreferred ? null : preferred);
        if (workArea.IsEmpty) return;
        var bounds = new Rect(preferred.X, preferred.Y, window.Right - (double)window.Left, window.Bottom - (double)window.Top);
        var origin = DesktopBoxManager.CalculateClampedVisibleOrigin(bounds, workArea);
        if (origin.X != window.Left || origin.Y != window.Top)
        {
            SetWindowPos(handle, 0, ToNativeCoordinate(origin.X), ToNativeCoordinate(origin.Y), 0, 0,
                SetWindowPosNoSize | SetWindowPosNoZOrder | SetWindowPosNoActivate);
        }
    }

    private void OnDpiChanged(object sender, DpiChangedEventArgs e) => RequestDisplayLayoutUpdate();

    private void RequestDisplayLayoutUpdate()
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        if (_displayLayoutTimer is null)
        {
            // Wait for Windows to finish a burst of display and work-area changes.
            _displayLayoutTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _displayLayoutTimer.Tick += OnDisplayLayoutUpdate;
        }
        _displayLayoutTimer.Stop();
        _displayLayoutTimer.Start();
    }

    private void OnDisplayLayoutUpdate(object? sender, EventArgs e)
    {
        _displayLayoutTimer?.Stop();
        if (_moving || _resizing) RequestDisplayLayoutUpdate();
        else ClampToMonitorWorkArea();
    }

    private nint Hook(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == DesktopToolWindow.TaskbarCreatedMessage) DesktopChanged?.Invoke();
        if (DesktopDisplayMessages.ChangesLayout(message, wParam)) RequestDisplayLayoutUpdate();
        if (message == 0x0021) { handled = true; return 3; } // WM_MOUSEACTIVATE: input without foreground activation.
        return 0;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forceClosing) { e.Cancel = true; CloseRequested?.Invoke(); }
        base.OnClosing(e);
    }
    public void ForceClose() { _forceClosing = true; Close(); }
    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _resizing = false;
        DpiChanged -= OnDpiChanged;
        AppThemeManager.ThemeChanged -= OnThemeChanged;
        AppThemeManager.BoxOpacityChanged -= OnBoxOpacityChanged;
        AppThemeManager.DesktopBoxAppearanceChanged -= OnAppearanceChanged;
        _appearanceRefresh?.Abort();
        _appearanceRefresh = null;
        if (_displayLayoutTimer is not null)
        {
            _displayLayoutTimer.Stop();
            _displayLayoutTimer.Tick -= OnDisplayLayoutUpdate;
            _displayLayoutTimer = null;
        }
        _source?.RemoveHook(Hook);
        Content = null;
        base.OnClosed(e);
    }
}
