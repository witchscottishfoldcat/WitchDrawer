using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WitchDrawer.PluginSdk;
using WitchDrawer.Widgets;

namespace WitchDrawer.Clock;

public sealed class ClockPlugin : IWidgetPlugin
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _time = WidgetLayout.Text(46, FontWeights.SemiBold);
    private readonly TextBlock _seconds = WidgetLayout.Text(22, FontWeights.SemiBold);
    private readonly TextBlock _period = WidgetLayout.Text(12, FontWeights.SemiBold, "AccentBrush");
    private readonly TextBlock _weekday = WidgetLayout.Text(14, FontWeights.SemiBold, "AccentBrush");
    private readonly TextBlock _date = WidgetLayout.Text(14, FontWeights.SemiBold);
    private readonly StackPanel _calendar = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 0) };
    private readonly MetricRing _day = new("DayProgress");
    private WidgetContext? _context;
    private bool _showSeconds = true;
    private bool _use24Hours = true;
    private bool _showDate = true;
    private DateTime _lastMinute;
    private CultureInfo? _lastCulture;

    public FrameworkElement CreateView(WidgetContext context)
    {
        _context = context;
        _showSeconds = context.Settings.GetValueOrDefault("showSeconds") != "false";
        _use24Hours = context.Settings.GetValueOrDefault("use24Hours") != "false";
        _showDate = context.Settings.GetValueOrDefault("showDate") != "false";
        // The time can use the gutter. Keep today's ring aligned with the memory ring.
        var face = new StackPanel { Width = WidgetLayout.ColumnWidth + WidgetLayout.Gap, VerticalAlignment = VerticalAlignment.Center };
        _day.Margin = new Thickness((WidgetLayout.ColumnWidth - MetricRing.Diameter) / 2, 0, 0, 0);
        _weekday.Margin = new Thickness(9, 0, 0, 0);
        _calendar.Children.Add(_date);
        _calendar.Children.Add(_weekday);
        face.Children.Add(_calendar);

        var timeRow = new StackPanel { Orientation = Orientation.Horizontal };
        _time.Name = "ClockTime";
        _seconds.Name = "ClockSeconds";
        _seconds.Opacity = 0.7;
        timeRow.Children.Add(_time);
        timeRow.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(3, 0, 0, 7),
            Children = { _period, _seconds }
        });
        face.Children.Add(timeRow);
        var panel = WidgetLayout.Row(face, _day);
        Update();
        _timer.Tick += OnTick;
        _timer.Start();
        return panel;
    }

    private void OnTick(object? sender, EventArgs e) => Update(force: false);

    private void Update(bool force = true)
    {
        var now = DateTime.Now;
        var culture = _context?.Culture ?? CultureInfo.CurrentCulture;
        if (_showSeconds) SetText(_seconds, now.ToString(":ss", culture));
        var minute = now.Date.AddMinutes(Math.Floor(now.TimeOfDay.TotalMinutes));
        if (!force && minute == _lastMinute && culture.Equals(_lastCulture)) return;
        _lastMinute = minute;
        _lastCulture = culture;
        SetText(_time, now.ToString(_use24Hours ? "HH:mm" : "hh:mm", culture));
        _seconds.Visibility = _showSeconds ? Visibility.Visible : Visibility.Collapsed;
        SetText(_period, _use24Hours ? "" : now.ToString("tt", culture));
        _period.Visibility = _use24Hours ? Visibility.Collapsed : Visibility.Visible;
        var chinese = culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        SetText(_date, now.ToString(chinese ? "M月d日" : "MMM d", culture));
        SetText(_weekday, now.ToString(chinese ? "dddd" : "ddd", culture));
        _calendar.Visibility = _showDate ? Visibility.Visible : Visibility.Collapsed;
        _calendar.ToolTip = now.ToString("D", culture);

        var fraction = minute.TimeOfDay.TotalDays;
        _day.SetProgress(fraction);
        SetText(_day.Label, chinese ? "今日" : "Today");
        SetText(_day.Value, fraction.ToString("P0", culture));
    }

    private static void SetText(TextBlock control, string text) { if (control.Text != text) control.Text = text; }

    public FrameworkElement CreateSettingsView()
    {
        var chinese = (_context?.Culture ?? CultureInfo.CurrentUICulture).Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var panel = new StackPanel { Margin = new Thickness(20) };
        var hours = new CheckBox { Content = chinese ? "24 小时制" : "24-hour time", IsChecked = _use24Hours, Margin = new Thickness(0, 0, 0, 12) };
        var seconds = new CheckBox { Content = chinese ? "显示秒数" : "Show seconds", IsChecked = _showSeconds };
        var date = new CheckBox { Content = chinese ? "显示星期和日期" : "Show weekday and date", IsChecked = _showDate, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var control in new[] { hours, seconds, date }) control.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        hours.Click += async (_, _) => { _use24Hours = hours.IsChecked == true; await SaveAsync(); };
        seconds.Click += async (_, _) => { _showSeconds = seconds.IsChecked == true; await SaveAsync(); };
        date.Click += async (_, _) => { _showDate = date.IsChecked == true; await SaveAsync(); };
        panel.Children.Add(hours); panel.Children.Add(seconds); panel.Children.Add(date);
        return panel;
    }

    private async Task SaveAsync()
    {
        Update();
        try
        {
            if (_context is not null) await _context.SaveSettingsAsync(new Dictionary<string, string>
            { ["showSeconds"] = _showSeconds ? "true" : "false", ["use24Hours"] = _use24Hours ? "true" : "false", ["showDate"] = _showDate ? "true" : "false" });
        }
        catch (Exception exception) { _context?.ReportError(exception); }
    }

    public void Dispose() { _timer.Stop(); _timer.Tick -= OnTick; _context = null; }
}
