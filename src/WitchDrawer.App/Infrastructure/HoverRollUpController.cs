using WitchDrawer.Core.Logging;

namespace WitchDrawer.App.Infrastructure;

/// <summary>Owns delayed hover transitions. Explicit roll-up changes cancel the temporary expansion.</summary>
internal sealed class HoverRollUpController(
    Guid boxId,
    IAppLogger logger,
    TimeProvider clock,
    Func<bool> canExpand,
    Func<bool> isOverHeader,
    Func<bool> isOverBox,
    Func<bool> interactionActive,
    Func<bool, Task<bool>> transition)
{
    private CancellationTokenSource? _hoverExpandCts;
    private CancellationTokenSource? _hoverRollUpCts;
    internal bool IsExpanded { get; private set; }

    internal void Reset() => IsExpanded = false;

    internal void RequestExpand()
    {
        CancelPendingHoverRollUp();
        if (_hoverExpandCts is not null
            || IsExpanded
            || !canExpand())
        {
            return;
        }

        var cts = new CancellationTokenSource();
        ReplaceCancellationTokenSource(ref _hoverExpandCts, cts);
        FireAndForget.Run(
            ExpandRolledUpBoxAfterHoverAsync(cts),
            logger,
            $"Failed to expand rolled-up box {boxId:N} on hover.");
    }

    private async Task ExpandRolledUpBoxAfterHoverAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(120), clock, cts.Token);
            if (cts.IsCancellationRequested
                || !isOverHeader() || !canExpand())
            {
                return;
            }

            IsExpanded = true;
            if (!await transition(false))
            {
                IsExpanded = false;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ClearCancellationTokenSource(ref _hoverExpandCts, cts);
        }
    }

    internal void ScheduleCollapse()
    {
        CancelPendingHoverExpand();
        if (!IsExpanded)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        ReplaceCancellationTokenSource(ref _hoverRollUpCts, cts);
        FireAndForget.Run(
            RollUpHoverExpandedBoxAfterLeaveAsync(cts),
            logger,
            $"Failed to roll up hover-expanded box {boxId:N}.");
    }

    private async Task RollUpHoverExpandedBoxAfterLeaveAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), clock, cts.Token);
            while (!cts.IsCancellationRequested
                   && interactionActive())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), clock, cts.Token);
            }

            if (cts.IsCancellationRequested
                || isOverBox()
                || !IsExpanded)
            {
                return;
            }

            IsExpanded = false;
            if (!await transition(true))
            {
                IsExpanded = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ClearCancellationTokenSource(ref _hoverRollUpCts, cts);
        }
    }

    private void CancelPendingHoverExpand() =>
        CancelCancellationTokenSource(ref _hoverExpandCts);

    internal void CancelPendingHoverRollUp() =>
        CancelCancellationTokenSource(ref _hoverRollUpCts);

    internal void CancelHoverRollUpTimers()
    {
        CancelPendingHoverExpand();
        CancelPendingHoverRollUp();
    }

    private static void ReplaceCancellationTokenSource(
        ref CancellationTokenSource? field,
        CancellationTokenSource replacement)
    {
        var previous = Interlocked.Exchange(ref field, replacement);
        previous?.Cancel();
        previous?.Dispose();
    }

    private static void CancelCancellationTokenSource(ref CancellationTokenSource? field)
    {
        var cts = Interlocked.Exchange(ref field, null);
        cts?.Cancel();
        cts?.Dispose();
    }

    private static void ClearCancellationTokenSource(
        ref CancellationTokenSource? field,
        CancellationTokenSource completed)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref field, null, completed), completed))
        {
            completed.Dispose();
        }
    }
}
