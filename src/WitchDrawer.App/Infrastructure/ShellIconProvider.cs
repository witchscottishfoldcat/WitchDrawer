using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WitchDrawer.Native.Files;

namespace WitchDrawer.App.Infrastructure;

public static class ShellIconProvider
{
    private static readonly ShellIconCache Cache = new(GetIcon);

    // Marks an icon drawn from the extension alone, for example while a network drive is offline.
    // Frozen images can be read from any thread, so the mark travels with the shared image.
    private static readonly DependencyProperty IsFallbackProperty = DependencyProperty.RegisterAttached(
        "IsFallback", typeof(bool), typeof(ShellIconProvider), new PropertyMetadata(false));

    internal static bool IsFallback(ImageSource? icon) => icon is not null && (bool)icon.GetValue(IsFallbackProperty);

    internal static void MarkFallback(ImageSource icon) => icon.SetValue(IsFallbackProperty, true);

    public static Task<ImageSource?> GetIconAsync(
        string? path,
        bool isDirectory,
        int size,
        CancellationToken cancellationToken = default)
    {
        return Cache.GetIconAsync(path, isDirectory, size, cancellationToken);
    }

    private static ImageSource? GetIcon(string fullPath, bool isDirectory, int size)
    {
        using var image = ShellIconExtractor.GetIcon(fullPath, isDirectory, size);
        if (image is null || image.IsInvalid) return null;
        var source = image.IsBitmap
            ? Imaging.CreateBitmapSourceFromHBitmap(image.DangerousGetHandle(), nint.Zero,
                Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(size, size))
            : Imaging.CreateBitmapSourceFromHIcon(image.DangerousGetHandle(),
                Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(size, size));
        if (image.IsFallback) MarkFallback(source);
        source.Freeze();
        return source;
    }
}

// A caller owns demand only while it awaits its request. Cancelling one caller
// leaves shared work alive for the others, but abandons work that is still queued.
internal sealed class ShellIconCache
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> _completedEntries = new();
    private readonly long _maxCachedBytes;
    private long _cachedBytes;
    private readonly SemaphoreSlim _loadGate;
    private readonly Func<string, bool, int, ImageSource?> _extractIcon;
    private readonly int _maxCachedEntries;
    private readonly TimeSpan _fallbackLifetime;

    internal ShellIconCache(
        Func<string, bool, int, ImageSource?> extractIcon,
        int maxConcurrentLoads = 4,
        int maxCachedEntries = 512,
        long maxCachedBytes = 16 * 1024 * 1024,
        TimeSpan? fallbackLifetime = null)
    {
        // Probing an offline share can take seconds and holds a load slot, so a fallback
        // is reused briefly instead of being looked up again on every refresh.
        _fallbackLifetime = fallbackLifetime ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCachedEntries);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCachedBytes);
        _maxCachedBytes = maxCachedBytes;
        _extractIcon = extractIcon;
        _loadGate = new SemaphoreSlim(maxConcurrentLoads, maxConcurrentLoads);
        _maxCachedEntries = maxCachedEntries;
    }

    internal async Task<ImageSource?> GetIconAsync(
        string? path,
        bool isDirectory,
        int size,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(path);
        size = Math.Clamp(size, DpiAwareIconSize.MinimumSourcePixelSize, DpiAwareIconSize.MaximumSourcePixelSize);
        var cacheKey = $"{(isDirectory ? "D" : "F")}|{size}|{fullPath}";
        Entry entry;
        bool created;
        lock (_sync)
        {
            created = !_entries.TryGetValue(cacheKey, out entry!);
            if (!created && entry.FallbackCachedAt is { } cachedAt
                && Stopwatch.GetElapsedTime(cachedAt) >= _fallbackLifetime)
            {
                RemoveEntry(entry);
                created = true;
            }
            if (created)
            {
                entry = new Entry(cacheKey, fullPath, isDirectory, size);
                _entries.Add(cacheKey, entry);
            }

            if (entry.CachedNode is { } hit)
            {
                _completedEntries.Remove(hit);
                _completedEntries.AddLast(hit);
                // Cached entries are published under this lock after extraction.
                return entry.Icon;
            }
            entry.Consumers++;
        }

        if (created)
        {
            _ = LoadIconAsync(entry);
        }

        try
        {
            return await entry.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                entry.Consumers--;
                if (entry.Consumers == 0 && !entry.Started && !entry.Completion.Task.IsCompleted)
                {
                    RemoveEntry(entry);
                    entry.QueuedCancellation.Cancel();
                }
            }
        }
    }

    private async Task LoadIconAsync(Entry entry)
    {
        var gateEntered = false;
        try
        {
            await _loadGate.WaitAsync(entry.QueuedCancellation.Token).ConfigureAwait(false);
            gateEntered = true;
            var icon = await Task.Run(() =>
            {
                lock (_sync)
                {
                    // Demand can disappear after admission, before a worker starts.
                    entry.QueuedCancellation.Token.ThrowIfCancellationRequested();
                    entry.Started = true;
                }

                var extracted = _extractIcon(entry.FullPath, entry.IsDirectory, entry.Size);
                extracted?.Freeze();
                return extracted;
            }, entry.QueuedCancellation.Token).ConfigureAwait(false);

            lock (_sync)
            {
                if (icon is null)
                {
                    RemoveEntry(entry);
                }
                else
                {
                    // Count decoded pixels, not compressed file size. The same number
                    // of 256px icons needs 64 times the space of 32px icons.
                    entry.Bytes = icon is BitmapSource bitmap
                        ? (long)bitmap.PixelWidth * bitmap.PixelHeight * Math.Max(4, (bitmap.Format.BitsPerPixel + 7) / 8)
                        : (long)entry.Size * entry.Size * 4;
                    if (entry.Bytes <= _maxCachedBytes && _maxCachedEntries > 0)
                    {
                        entry.Icon = icon;
                        if (ShellIconProvider.IsFallback(icon)) entry.FallbackCachedAt = Stopwatch.GetTimestamp();
                        entry.CachedNode = _completedEntries.AddLast(entry);
                        _cachedBytes += entry.Bytes;
                        while (_completedEntries.Count > _maxCachedEntries || _cachedBytes > _maxCachedBytes)
                            RemoveEntry(_completedEntries.First!.Value);
                    }
                    else RemoveEntry(entry);
                }

                entry.Completion.TrySetResult(icon);
            }
        }
        catch (OperationCanceledException) when (entry.QueuedCancellation.IsCancellationRequested)
        {
            entry.Completion.TrySetCanceled(entry.QueuedCancellation.Token);
        }
        catch (Exception exception)
        {
            lock (_sync)
            {
                RemoveEntry(entry);
                entry.Completion.TrySetException(exception);
            }
        }
        finally
        {
            if (gateEntered)
            {
                _loadGate.Release();
            }

            entry.QueuedCancellation.Dispose();
        }
    }

    private void RemoveEntry(Entry entry)
    {
        if (_entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
        {
            _entries.Remove(entry.Key);
            if (entry.CachedNode is { } node)
            {
                _completedEntries.Remove(node);
                _cachedBytes -= entry.Bytes;
                entry.CachedNode = null;
            }
        }
    }

    private sealed class Entry(string key, string fullPath, bool isDirectory, int size)
    {
        internal string Key { get; } = key;
        internal string FullPath { get; } = fullPath;
        internal bool IsDirectory { get; } = isDirectory;
        internal int Size { get; } = size;
        internal LinkedListNode<Entry>? CachedNode { get; set; }
        internal ImageSource? Icon { get; set; }
        internal long? FallbackCachedAt { get; set; }
        internal long Bytes { get; set; }
        internal int Consumers { get; set; }
        internal bool Started { get; set; }
        internal CancellationTokenSource QueuedCancellation { get; } = new();
        internal TaskCompletionSource<ImageSource?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
