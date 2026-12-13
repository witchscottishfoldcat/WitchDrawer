using System.Net;
using System.Text.Json;

namespace WitchDrawer.Core.Plugins;

public sealed partial class PluginService
{
    public async Task<PluginCatalogResult> RefreshCatalogAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var bytes = await DownloadAsync(new Uri(CatalogUrl), PluginValidation.MaxCatalogBytes, false, cancellationToken).ConfigureAwait(false);
            using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
            var catalog = await Task.Run(() =>
            {
                var parsed = Deserialize<PluginCatalog>(bytes);
                PluginValidation.Validate(parsed);
                WriteAtomic(CachePath, bytes);
                return parsed;
            }, cancellationToken).ConfigureAwait(false);
            return new(catalog, false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or JsonException or TaskCanceledException or TimeoutException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.Error(exception, "Plugin catalog unavailable; using offline catalog.");
            return new(await GetCachedCatalogAsync(cancellationToken).ConfigureAwait(false), true);
        }
    }

    public async Task<PluginCatalog> GetCachedCatalogAsync(CancellationToken cancellationToken = default)
    {
        using var storage = await _storage.EnterAsync(cancellationToken).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            foreach (var path in new[] { CachePath, _bundledCatalog })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    if (new FileInfo(path).Length > PluginValidation.MaxCatalogBytes) throw new InvalidDataException("Oversized catalog.");
                    var catalog = Deserialize<PluginCatalog>(File.ReadAllBytes(path));
                    PluginValidation.Validate(catalog);
                    return catalog;
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ArgumentException)
                { _logger.Error(exception, "Invalid cached plugin catalog."); }
            }
            return new PluginCatalog();
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> DownloadAsync(Uri url, long maxBytes, bool assetRedirects, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_downloadTimeout);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        idle.CancelAfter(_downloadIdleTimeout);
        try
        {
            for (var redirects = 0; redirects <= 5; redirects++)
            {
                var allowed = assetRedirects
                    ? url.Host is "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com"
                    : url.AbsoluteUri == CatalogUrl;
                if (!allowed || url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0)
                    throw new InvalidDataException("Unexpected plugin download redirect.");
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.SeeOther)
                {
                    var location = response.Headers.Location ?? throw new HttpRequestException("Missing redirect URL.");
                    url = location.IsAbsoluteUri ? location : new Uri(url, location);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("Oversized plugin download.");
                await using var stream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                using var result = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false)) != 0)
                {
                    if (result.Length + read > maxBytes) throw new InvalidDataException("Oversized plugin download.");
                    await result.WriteAsync(buffer.AsMemory(0, read), idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(_downloadIdleTimeout);
                }
                return result.ToArray();
            }
            throw new HttpRequestException("Too many plugin download redirects.");
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Plugin download timed out.", exception);
        }
    }
}
