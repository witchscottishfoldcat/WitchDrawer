using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WitchDrawer.Native.Metrics;
using WitchDrawer.PluginSdk;
using WitchDrawer.Widgets;

namespace WitchDrawer.Performance;

public sealed class PerformancePlugin : IWidgetPlugin
{
    private readonly MetricRing _cpu = new("CpuValue");
    private readonly MetricRing _memory = new("MemoryValue", "PositiveBrush");
    private readonly TextBlock _cpuDetail = WidgetLayout.Text(12, FontWeights.Medium);
    private readonly TextBlock _memoryDetail = WidgetLayout.Text(12, FontWeights.Medium);
    private readonly TrendGraph _cpuTrend = new("AccentBrush");
    private readonly TrendGraph _memoryTrend = new("PositiveBrush");
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _worker;
    private int _disposed;

    public FrameworkElement CreateView(WidgetContext context)
    {
        var cpu = Metric(_cpu, _cpuDetail, _cpuTrend);
        cpu.Margin = new Thickness(0, 0, WidgetLayout.Gap, 0);
        var panel = WidgetLayout.Row(cpu, Metric(_memory, _memoryDetail, _memoryTrend));
        _cpu.Label.Text = "CPU";
        _cpu.Value.Text = _memory.Value.Text = "—";
        Localize(context.Culture);
        var token = _lifetime.Token;
        // Construction, native calls and waiting all stay off the UI thread. Awaited dispatch
        // permits at most one queued update, even when the host UI is busy.
        _worker = Task.Run(() => CollectAsync(panel.Dispatcher, context, token));
        return panel;
    }

    private static StackPanel Metric(MetricRing ring, TextBlock detail, TrendGraph trend)
    {
        trend.Margin = new Thickness(4, 9, 4, 5);
        detail.Opacity = 0.74;
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        return new StackPanel { Width = WidgetLayout.ColumnWidth, Children = { ring, trend, detail } };
    }

    private async Task CollectAsync(Dispatcher dispatcher, WidgetContext context, CancellationToken token)
    {
        try
        {
            using var reader = new WindowsSystemMetricsReader();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            var initial = true;
            do
            {
                token.ThrowIfCancellationRequested();
                var snapshot = reader.Read();
                var warmingUp = initial;
                await dispatcher.InvokeAsync(() =>
                {
                    if (Volatile.Read(ref _disposed) == 0) ApplySample(snapshot, context.Culture, warmingUp);
                }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
                initial = false;
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested && !dispatcher.HasShutdownStarted)
            {
                try
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (Volatile.Read(ref _disposed) == 0) context.ReportError(exception);
                    }, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        // Dispose cancels promptly; the worker owns native handle and CTS cleanup.
        finally { _lifetime.Dispose(); }
    }

    private void ApplySample(SystemMetricsSnapshot sample, CultureInfo culture, bool warmingUp)
    {
        _cpu.Value.Text = sample.CpuPercent is { } cpu ? cpu.ToString("0", culture) + "%" : "—";
        _memory.Value.Text = sample.MemoryPercent.ToString("0", culture) + "%";
        _cpu.SetProgress(sample.CpuPercent / 100 ?? 0);
        _memory.SetProgress(sample.MemoryPercent / 100);
        _cpuTrend.Add(sample.CpuPercent, sample.CapturedAtUtc);
        _memoryTrend.Add(sample.MemoryPercent, sample.CapturedAtUtc);
        var chinese = Localize(culture);
        _cpuDetail.Text = sample.CpuPercent is null
            ? warmingUp ? (chinese ? "正在采样…" : "Sampling…") : (chinese ? "CPU 数据不可用" : "CPU unavailable")
            : chinese ? "最近 60 秒" : "Last 60s";
        _memoryDetail.Text = $"{(sample.UsedMemoryBytes / 1073741824.0).ToString("0.0", culture)} / {(sample.TotalMemoryBytes / 1073741824.0).ToString("0.0", culture)} GiB";
    }

    private bool Localize(CultureInfo culture)
    {
        var chinese = culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        _memory.Label.Text = chinese ? "内存" : "Memory";
        _cpu.ToolTip = chinese ? "总处理器占用 · 每 2 秒更新" : "Total processor load · Updates every 2s";
        _memory.ToolTip = chinese ? "已用 / 总物理内存 · 最近 60 秒" : "Used / total physical memory · Last 60s";
        return chinese;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_worker is null) _lifetime.Dispose();
        else
        {
            try { _lifetime.Cancel(); }
            catch (ObjectDisposedException) { } // Collection may already have ended after a reported fault.
        }
    }
}
