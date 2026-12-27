using System.Net;
using System.Text;
using System.Text.Json;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Services;

namespace WitchDrawer.Core.Tests;

public sealed class UpdateCheckTests
{
    private static readonly Version CurrentVersion = new(1, 3, 15);

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task CheckForUpdateAsync_HttpFailureDoesNotReturnNoUpdate(HttpStatusCode statusCode)
    {
        using var client = CreateClient(statusCode, "{}");
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.CheckForUpdateAsync(CurrentVersion));

        Assert.Equal(statusCode, exception.StatusCode);
    }

    [Fact]
    public async Task CheckForUpdateAsync_ConnectionFailurePropagatesOriginalException()
    {
        var failure = new HttpRequestException("The network is unavailable.");
        using var client = new HttpClient(new ResponseHandler((_, _) => throw failure));
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.CheckForUpdateAsync(CurrentVersion));

        Assert.Same(failure, exception);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    public async Task CheckForUpdateAsync_InvalidJsonDoesNotReturnNoUpdate(string body)
    {
        using var client = CreateClient(HttpStatusCode.OK, body);
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        await Assert.ThrowsAsync<JsonException>(() => service.CheckForUpdateAsync(CurrentVersion));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"tag_name\":\"\"}")]
    [InlineData("{\"tag_name\":\"   \"}")]
    [InlineData("{\"tag_name\":\"latest\"}")]
    public async Task CheckForUpdateAsync_MissingOrInvalidVersionDoesNotReturnNoUpdate(string body)
    {
        using var client = CreateClient(HttpStatusCode.OK, body);
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckForUpdateAsync(CurrentVersion));
    }

    [Theory]
    [InlineData("v1.3.15", false)]
    [InlineData("v1.3.14", false)]
    [InlineData("v1.3.16", true)]
    public async Task CheckForUpdateAsync_ValidReleaseReturnsVersionComparison(string tag, bool hasUpdate)
    {
        using var client = CreateClient(HttpStatusCode.OK,
            JsonSerializer.Serialize(new { tag_name = tag, body = "Release notes", assets = Array.Empty<object>() }));
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        var result = await service.CheckForUpdateAsync(CurrentVersion);

        Assert.Equal(hasUpdate, result.HasUpdate);
        Assert.Equal(Version.Parse(tag[1..]), result.LatestVersion);
        Assert.Equal(hasUpdate ? "Release notes" : string.Empty, result.ReleaseNotes);
        Assert.Equal("https://github.com/witchscottishfoldcat/WitchDrawer/releases/latest", result.DownloadUrl);
    }

    [Fact]
    public async Task CheckForUpdateAsync_IncludesNotesOfEverySkippedStableRelease()
    {
        var list = JsonSerializer.Serialize(new object[]
        {
            new { tag_name = "v1.4.0", body = "- newest" },
            new { tag_name = "v1.3.18-beta", body = "- unparsable" },
            new { tag_name = "v1.3.18", body = "- preview", prerelease = true },
            new { tag_name = "v1.3.17", body = "- draft", draft = true },
            new { tag_name = "v1.3.16", body = "- skipped" },
            new { tag_name = "v1.3.15", body = "- installed" }
        });
        using var client = CreateReleaseClient("v1.4.0", "- newest", HttpStatusCode.OK, list);
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        var result = await service.CheckForUpdateAsync(CurrentVersion);

        Assert.Equal("v1.4.0\n• newest\n\nv1.3.16\n• skipped", result.ReleaseNotes);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{}")]
    [InlineData(HttpStatusCode.OK, "not-json")]
    public async Task CheckForUpdateAsync_ReleaseListFailureStillReportsUpdateWithLatestNotes(
        HttpStatusCode statusCode, string list)
    {
        using var client = CreateReleaseClient("v1.4.0", "- newest", statusCode, list);
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        var result = await service.CheckForUpdateAsync(CurrentVersion);

        Assert.True(result.HasUpdate);
        Assert.Equal("• newest", result.ReleaseNotes);
    }

    [Fact]
    public void ReleaseNotesFormatter_KeepsChangesAndDropsMarkupAndDownloads()
    {
        const string body = "# WitchDrawer v1.5.6\r\n\r\n修复 `near` 问题，感谢 [@user](https://example.com)。\r\n\r\n"
            + "## 兼容性\r\n\r\n- **启动**　已修复。\r\n\r\n## 下载\r\n\r\n### 安装版\r\n\r\n| 版本 | 文件 |\r\n| --- | --- |\r\n\r\n"
            + "## 其他\r\n\r\n1. 保留";

        Assert.Equal("修复 near 问题，感谢 @user。\n\n兼容性\n\n• 启动　已修复。\n\n其他\n\n1. 保留",
            ReleaseNotesFormatter.ToPlainText(body));
        Assert.Equal(string.Empty, ReleaseNotesFormatter.ToPlainText(null));
        Assert.Equal(ReleaseNotesFormatter.MaxLength + 3,
            ReleaseNotesFormatter.Format([(new Version(1, 0), new string('a', 9000))]).Length);
    }

    [Theory]
    [InlineData("sha256:", true)]
    [InlineData("md5:", false)]
    public async Task CheckForUpdateAsync_UsesValidGitHubDigestWithoutDownloadingTheSidecar(string prefix, bool accepted)
    {
        var digest = new string('A', 64);
        const string url = "https://github.com/witchscottishfoldcat/WitchDrawer/releases/download/v1.4.0/WitchDrawer-win-x64.zip";
        var body = JsonSerializer.Serialize(new
        {
            tag_name = "v1.4.0",
            assets = new object[]
            {
                new { name = "WitchDrawer-win-x64.zip", browser_download_url = url, digest = prefix + digest },
                new { name = "WitchDrawer-win-x64.zip.sha256", browser_download_url = url + ".sha256" }
            }
        });
        var sidecarRequests = 0;
        using var client = new HttpClient(new ResponseHandler((request, _) =>
        {
            var isSidecar = request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal);
            if (isSidecar) sidecarRequests++;
            return Task.FromResult(new HttpResponseMessage(isSidecar ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal) ? body : "[]")
            });
        }));
        var service = new UpdateService(NullAppLogger.Instance, httpClient: client);

        var result = await service.CheckForUpdateAsync(CurrentVersion);

        Assert.True(result.HasUpdate);
        Assert.Equal(accepted ? digest.ToLowerInvariant() : null, result.ExpectedSha256);
        Assert.Equal(accepted ? 0 : 1, sidecarRequests);
    }

    private static HttpClient CreateReleaseClient(string latestTag, string latestBody,
        HttpStatusCode listStatus, string list) =>
        new(new ResponseHandler((request, _) =>
        {
            var isLatest = request.RequestUri!.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(isLatest ? HttpStatusCode.OK : listStatus)
            {
                Content = new StringContent(isLatest
                    ? JsonSerializer.Serialize(new { tag_name = latestTag, body = latestBody })
                    : list, Encoding.UTF8, "application/json")
            });
        }));

    private static HttpClient CreateClient(HttpStatusCode statusCode, string body) =>
        new(new ResponseHandler((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        })));

    private sealed class ResponseHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
