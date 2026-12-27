using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using WitchDrawer.Core.Abstractions;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WitchDrawer.Core.Logging;

namespace WitchDrawer.Core.Services;

public sealed class UpdateService
{
    private const string GitHubOwner = "witchscottishfoldcat";
    private const string GitHubRepo = "WitchDrawer";
    private const string GitHubRepoApiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases/latest";
    private const string GitHubReleaseListApiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases?per_page=30";
    private static readonly TimeSpan ReleaseListTimeout = TimeSpan.FromSeconds(10);
    private const string GitHubReleasePageUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases/latest";
    private const string VersionTagPrefix = "v";
    private const string UpdateRootFolderName = "WitchDrawerUpdate";
    private const string StartupSuccessMarkerFileName = "startup-succeeded.marker";
    internal const string StartupSuccessMarkerEnvironmentVariable =
        "WITCHDRAWER_STARTUP_SUCCESS_MARKER";

    private static readonly HttpClient DefaultHttpClient = new(new HttpClientHandler())
    {
        DefaultRequestHeaders =
        {
            { "User-Agent", "WitchDrawer" }
        }
    };

    private static readonly Regex Sha256HexRegex = new("^[a-fA-F0-9]{64}$", RegexOptions.Compiled);

    private readonly IAppLogger _logger;

    private readonly IUpdateInstaller? _installer;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _downloadIdleTimeout;
    private readonly TimeSpan _downloadTimeout;

    public UpdateService(IAppLogger logger, IUpdateInstaller? installer = null, HttpClient? httpClient = null)
        : this(logger, installer, httpClient, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10))
    {
    }

    internal UpdateService(IAppLogger logger, IUpdateInstaller? installer, HttpClient? httpClient,
        TimeSpan downloadIdleTimeout, TimeSpan downloadTimeout)
    {
        _logger = logger;
        _installer = installer;
        _httpClient = httpClient ?? DefaultHttpClient;
        _downloadIdleTimeout = downloadIdleTimeout;
        _downloadTimeout = downloadTimeout;
    }

    public event Action<int>? DownloadProgressChanged;

    public async Task CleanupLegacyUpdaterArtifactsAsync()
    {
        var appDirectory = Path.GetFullPath(AppContext.BaseDirectory);
        var removedCount = await Task.Run(() => CleanupLegacyUpdaterArtifacts(appDirectory));
        if (removedCount > 0)
        {
            _logger.Info($"Removed {removedCount} legacy updater artifact(s).");
        }
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(Version currentVersion, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _httpClient.GetFromJsonAsync<GitHubReleaseResponse>(GitHubRepoApiUrl, cancellationToken).ConfigureAwait(false);

            if (response is null || string.IsNullOrWhiteSpace(response.TagName))
            {
                throw new InvalidDataException("The update response does not contain a release version.");
            }

            if (!TryParseTag(response.TagName, out var remoteVersion))
            {
                throw new InvalidDataException($"The update release version is invalid: {response.TagName}");
            }

            var hasUpdate = IsNewerVersion(remoteVersion, currentVersion);
            var (downloadUrl, expectedSha256) = await ResolveAssetAsync(response.Assets, cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(downloadUrl))
            {
                downloadUrl = string.IsNullOrEmpty(response.HtmlUrl) ? GitHubReleasePageUrl : response.HtmlUrl;
            }

            var releaseNotes = hasUpdate
                ? await GetReleaseNotesAsync(response, remoteVersion, currentVersion, cancellationToken).ConfigureAwait(false)
                : string.Empty;

            return new UpdateCheckResult
            {
                HasUpdate = hasUpdate,
                LatestVersion = remoteVersion,
                ReleaseNotes = releaseNotes,
                DownloadUrl = downloadUrl,
                ExpectedSha256 = expectedSha256
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to check for updates.");
            throw;
        }
    }

    public async Task<bool> DownloadAndApplyUpdateAsync(
        string downloadUrl,
        IProgress<int>? progress = null,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        string? tempRoot = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_installer is null)
            {
                _logger.Info("Cannot apply an update without a platform installer.");
                return false;
            }

            if (!IsAllowedDownloadUrl(downloadUrl))
            {
                _logger.Info($"Rejected update download URL: {downloadUrl}");
                return false;
            }

            if (string.IsNullOrWhiteSpace(expectedSha256))
            {
                _logger.Info("Rejected an update without a published SHA-256.");
                return false;
            }

            var updateId = Guid.NewGuid().ToString("N");
            tempRoot = Path.Combine(
                Path.GetTempPath(),
                UpdateRootFolderName,
                updateId);
            var payloadDir = Path.Combine(tempRoot, "payload");
            await Task.Run(() => Directory.CreateDirectory(payloadDir), cancellationToken).ConfigureAwait(false);
            _logger.Info($"Downloading update into {tempRoot}.");

            var zipPath = Path.Combine(tempRoot, "update.zip");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_downloadTimeout);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            idle.CancelAfter(_downloadIdleTimeout);
            using (var response = await _httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                await using var contentStream = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                await using var fileStream = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

                var buffer = new byte[81920];
                long bytesRead = 0;
                int read;

                while ((read = await contentStream.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(_downloadIdleTimeout);
                    bytesRead += read;

                    if (totalBytes > 0)
                    {
                        var percent = (int)(bytesRead * 100 / totalBytes);
                        progress?.Report(percent);
                        DownloadProgressChanged?.Invoke(percent);
                    }
                }
            }

            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            cancellationToken.ThrowIfCancellationRequested();
            var actualHash = await ComputeSha256HexAsync(zipPath, deadline.Token).ConfigureAwait(false);
            if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Info($"Update hash mismatch. expected={expectedSha256} actual={actualHash}");
                TryDeleteDirectory(tempRoot);
                return false;
            }

            await Task.Run(() =>
                System.IO.Compression.ZipFile.ExtractToDirectory(
                    zipPath,
                    payloadDir,
                    overwriteFiles: true), deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();

            var appExecutablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(appExecutablePath))
            {
                _logger.Info("Cannot apply update because the current executable path is unavailable.");
                TryDeleteDirectory(tempRoot);
                return false;
            }

            appExecutablePath = Path.GetFullPath(appExecutablePath);
            var appDirectory = Path.GetDirectoryName(appExecutablePath);
            var executableName = Path.GetFileName(appExecutablePath);
            if (string.IsNullOrWhiteSpace(appDirectory)
                || string.IsNullOrWhiteSpace(executableName)
                || !Directory.Exists(appDirectory))
            {
                _logger.Info($"Cannot apply update because the application directory is invalid: {appDirectory}");
                TryDeleteDirectory(tempRoot);
                return false;
            }

            var payloadExecutablePath = Path.Combine(payloadDir, executableName);
            if (!File.Exists(payloadExecutablePath))
            {
                _logger.Info($"Downloaded update does not contain {executableName}.");
                TryDeleteDirectory(tempRoot);
                return false;
            }

            var updateLogPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WitchDrawer", "Logs", "updater.log");
            Directory.CreateDirectory(Path.GetDirectoryName(updateLogPath)!);
            using var currentProcess = Process.GetCurrentProcess();
            cancellationToken.ThrowIfCancellationRequested();
            var started = await _installer.StartAsync(new UpdateInstallRequest(
                updateId, tempRoot, payloadDir, appDirectory, appExecutablePath, executableName,
                updateLogPath, currentProcess.Id, currentProcess.StartTime.ToUniversalTime().Ticks)).ConfigureAwait(false);
            if (!started)
            {
                _logger.Info("Failed to start the update helper process.");
                TryDeleteDirectory(tempRoot);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (tempRoot is not null) TryDeleteDirectory(tempRoot);
            throw;
        }
        catch (Exception exception)
        {
            if (!string.IsNullOrWhiteSpace(tempRoot))
            {
                TryDeleteDirectory(tempRoot);
            }

            _logger.Error(exception, "Failed to download and apply update.");
            return false;
        }
    }

    public async Task<bool> ConfirmUpdateStartupAsync()
    {
        var markerPath = Environment.GetEnvironmentVariable(
            StartupSuccessMarkerEnvironmentVariable);
        try
        {
            return await ConfirmUpdateStartupAsync(markerPath);
        }
        finally
        {
            // Do not let later child processes inherit a marker for a completed session.
            Environment.SetEnvironmentVariable(
                StartupSuccessMarkerEnvironmentVariable,
                null);
        }
    }

    internal async Task<bool> ConfirmUpdateStartupAsync(string? markerPath)
    {
        if (string.IsNullOrWhiteSpace(markerPath))
        {
            return false;
        }

        if (!TryResolveStartupSuccessMarkerPath(markerPath, out var resolvedMarkerPath))
        {
            LogInfoWithoutThrowing("Rejected an invalid update startup marker path.");
            return false;
        }

        await File.WriteAllTextAsync(
            resolvedMarkerPath,
            DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Encoding.UTF8);
        LogInfoWithoutThrowing("Confirmed successful startup after update.");
        return true;
    }

    /// <summary>
    /// 比较前先把未指定的分量（-1）补为 0，避免 "1.3" 与 "1.3.0" 这类等值版本被误判为有更新。
    /// </summary>
    internal static bool IsNewerVersion(Version remoteVersion, Version currentVersion)
    {
        return NormalizeForComparison(remoteVersion) > NormalizeForComparison(currentVersion);
    }

    internal static Version NormalizeForComparison(Version version)
    {
        return new Version(
            Math.Max(version.Major, 0),
            Math.Max(version.Minor, 0),
            Math.Max(version.Build, 0),
            Math.Max(version.Revision, 0));
    }

    private static bool TryResolveStartupSuccessMarkerPath(
        string markerPath,
        out string resolvedMarkerPath)
    {
        resolvedMarkerPath = string.Empty;
        try
        {
            var fullMarkerPath = Path.GetFullPath(markerPath);
            if (!string.Equals(
                    Path.GetFileName(fullMarkerPath),
                    StartupSuccessMarkerFileName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var sessionDirectory = Path.GetDirectoryName(fullMarkerPath);
            if (string.IsNullOrWhiteSpace(sessionDirectory)
                || !Guid.TryParseExact(Path.GetFileName(sessionDirectory), "N", out _)
                || !Directory.Exists(sessionDirectory))
            {
                return false;
            }

            var expectedParent = Path.GetFullPath(
                Path.Combine(Path.GetTempPath(), UpdateRootFolderName));
            var actualParent = Path.GetDirectoryName(sessionDirectory);
            if (!string.Equals(actualParent, expectedParent, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            resolvedMarkerPath = fullMarkerPath;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void LogInfoWithoutThrowing(string message)
    {
        try
        {
            _logger.Info(message);
        }
        catch
        {
            // The startup marker is the commit point. Logging at this boundary
            // must not turn a healthy startup into an update rollback.
        }
    }

    internal static int CleanupLegacyUpdaterArtifacts(string appDirectory)
    {
        var removedCount = 0;
        foreach (var fileName in new[] { "update.zip", "updater.bat" })
        {
            if (TryDeleteFile(Path.Combine(appDirectory, fileName)))
            {
                removedCount++;
            }
        }

        return removedCount;
    }

    internal static bool IsAllowedDownloadUrl(string downloadUrl)
    {
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsolutePath.Contains($"/{GitHubOwner}/{GitHubRepo}/", StringComparison.OrdinalIgnoreCase);
        }

        if (host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private async Task<(string? DownloadUrl, string? Sha256)> ResolveAssetAsync(List<GitHubAsset>? assets, CancellationToken cancellationToken)
    {
        if (assets is null || assets.Count == 0)
        {
            return (null, null);
        }

        var arch = RuntimeInformation.ProcessArchitecture;
        var archKeyword = arch == Architecture.Arm64 ? "arm64" : "x64";

        var zipAssets = assets
            .Where(asset => asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var match = zipAssets.FirstOrDefault(asset => asset.Name.Contains(archKeyword, StringComparison.OrdinalIgnoreCase))
            ?? zipAssets.FirstOrDefault()
            ?? assets.FirstOrDefault(asset => asset.Name.Contains(archKeyword, StringComparison.OrdinalIgnoreCase))
            ?? assets[0];

        if (match is null || string.IsNullOrWhiteSpace(match.BrowserDownloadUrl))
        {
            return (null, null);
        }

        if (!IsAllowedDownloadUrl(match.BrowserDownloadUrl))
        {
            _logger.Info($"Rejected release asset URL: {match.BrowserDownloadUrl}");
            return (null, null);
        }

        var sha256 = await TryResolveSha256Async(assets, match, cancellationToken).ConfigureAwait(false);
        return (match.BrowserDownloadUrl, sha256);
    }

    private async Task<string?> TryResolveSha256Async(List<GitHubAsset> assets, GitHubAsset packageAsset, CancellationToken cancellationToken)
    {
        // GitHub computes this digest itself, which also saves a request.
        const string digestPrefix = "sha256:";
        if (packageAsset.Digest is { } digest
            && digest.StartsWith(digestPrefix, StringComparison.OrdinalIgnoreCase)
            && Sha256HexRegex.IsMatch(digest[digestPrefix.Length..]))
        {
            return digest[digestPrefix.Length..].ToLowerInvariant();
        }

        var companion = assets.FirstOrDefault(asset =>
            asset.Name.Equals(packageAsset.Name + ".sha256", StringComparison.OrdinalIgnoreCase)
            || asset.Name.Equals(packageAsset.Name + ".sha256.txt", StringComparison.OrdinalIgnoreCase));

        if (companion is not null && IsAllowedDownloadUrl(companion.BrowserDownloadUrl))
        {
            return await ReadSha256FromAssetAsync(companion.BrowserDownloadUrl, packageAsset.Name, cancellationToken).ConfigureAwait(false);
        }

        var checksums = assets.FirstOrDefault(asset =>
            asset.Name.Equals("SHA256SUMS", StringComparison.OrdinalIgnoreCase)
            || asset.Name.Equals("checksums.txt", StringComparison.OrdinalIgnoreCase)
            || asset.Name.EndsWith(".sha256sums", StringComparison.OrdinalIgnoreCase));

        if (checksums is not null && IsAllowedDownloadUrl(checksums.BrowserDownloadUrl))
        {
            return await ReadSha256FromAssetAsync(checksums.BrowserDownloadUrl, packageAsset.Name, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<string?> ReadSha256FromAssetAsync(string url, string packageFileName, CancellationToken cancellationToken)
    {
        try
        {
            var text = await _httpClient.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
            foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                {
                    continue;
                }

                var candidateHash = parts[0].Trim().TrimStart('*');
                if (!Sha256HexRegex.IsMatch(candidateHash))
                {
                    continue;
                }

                if (parts.Length == 1)
                {
                    return candidateHash.ToLowerInvariant();
                }

                var fileName = parts[^1].Trim().TrimStart('*');
                if (string.Equals(Path.GetFileName(fileName), packageFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileName, packageFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return candidateHash.ToLowerInvariant();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to read update checksum asset.");
        }

        return null;
    }

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    private static bool TryParseTag(string? tag, [NotNullWhen(true)] out Version? version)
    {
        var text = tag ?? string.Empty;
        if (text.StartsWith(VersionTagPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[VersionTagPrefix.Length..];
        }

        return Version.TryParse(text, out version);
    }

    /// <summary>
    /// Collects the notes of every release the user would skip over. The list is optional:
    /// if it cannot be read, the notes of the latest release are still shown.
    /// </summary>
    private async Task<string> GetReleaseNotesAsync(GitHubReleaseResponse latest, Version latestVersion,
        Version currentVersion, CancellationToken cancellationToken)
    {
        var releases = new List<(Version Version, string? Body)> { (latestVersion, latest.Body) };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ReleaseListTimeout);
            var published = await _httpClient.GetFromJsonAsync<List<GitHubReleaseResponse>>(
                GitHubReleaseListApiUrl, timeout.Token).ConfigureAwait(false);
            foreach (var release in published ?? [])
            {
                if (!release.Draft && !release.Prerelease
                    && TryParseTag(release.TagName, out var version)
                    && IsNewerVersion(version, currentVersion)
                    && IsNewerVersion(latestVersion, version))
                {
                    releases.Add((version, release.Body));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to read earlier release notes; showing the latest release only.");
        }

        return ReleaseNotesFormatter.Format(releases.OrderByDescending(release => release.Version).ToList());
    }

    private sealed class GitHubReleaseResponse
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; init; } = string.Empty;

        [JsonPropertyName("body")]
        public string Body { get; init; } = string.Empty;

        [JsonPropertyName("html_url")]
        public string HtmlUrl { get; init; } = string.Empty;

        [JsonPropertyName("draft")]
        public bool Draft { get; init; }

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; init; }

        [JsonPropertyName("assets")]
        public List<GitHubAsset>? Assets { get; init; }
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; init; } = string.Empty;

        [JsonPropertyName("digest")]
        public string? Digest { get; init; }
    }
}
