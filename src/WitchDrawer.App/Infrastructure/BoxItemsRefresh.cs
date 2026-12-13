namespace WitchDrawer.App.Infrastructure;

/// <summary>Serializes reads for one desktop box. A command and its notification
/// can arrive in either order and share the first successful read.</summary>
internal sealed class BoxItemsRefresh(Func<long> currentRevision)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _loaded = -1;

    public async Task RunAsync(long? requested, Func<Task> load)
    {
        await _gate.WaitAsync();
        try
        {
            if (requested.HasValue && requested <= _loaded) return;
            // A commit during the read needs a follow-up, even if the read finished later.
            var snapshot = currentRevision();
            await load();
            _loaded = snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }
}
