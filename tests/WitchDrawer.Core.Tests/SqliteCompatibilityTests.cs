using Microsoft.Data.Sqlite;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Tests;

public sealed class SqliteCompatibilityTests
{
    [Fact]
    public async Task Restart_WithOnlyDefaultBoxes_LogsEngineVersionAndPreservesData()
    {
        var root = Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var first = new DrawerService(paths, new DrawerRepository(paths.DatabasePath));
            await first.InitializeAsync();
            var boxIds = (await first.GetBoxesAsync()).Select(box => box.Id).ToArray();
            Assert.NotEmpty(boxIds);
            await first.SetSettingAsync("Theme", "Glass");

            await using var logger = new FileAppLogger(paths.LogsDirectory);
            var repository = new DrawerRepository(paths.DatabasePath, logger);
            var reopened = new DrawerService(paths, repository);
            await reopened.InitializeAsync();
            Assert.Equal(boxIds, (await reopened.GetBoxesAsync()).Select(box => box.Id));
            Assert.Empty(await repository.GetItemsAsync());
            Assert.Equal("Glass", await repository.GetSettingAsync("Theme"));
            await logger.FlushAsync();
            using var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            Assert.Contains(Directory.GetFiles(paths.LogsDirectory, "*.log"),
                path => File.ReadAllText(path).Contains($"SQLite version: {db.ServerVersion}"));
        }
        finally { TempDirectoryCleanup.Delete(root); }
    }

    [Theory]
    [InlineData("3.24.0")]
    [InlineData("3.29.0")]
    [InlineData("3.51.1")]
    public async Task JsonCapableEngine_DoesNotRequireMaterializedHint(string version)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        await DrawerRepository.CheckSqliteCompatibilityAsync(db, version, default);
    }

    [Fact]
    public async Task EngineBeforeUpsert_ExplainsMinimumVersion()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        var error = await Assert.ThrowsAsync<SqliteCompatibilityException>(
            () => DrawerRepository.CheckSqliteCompatibilityAsync(db, "3.23.1", default));
        Assert.Contains("3.23.1", error.Message);
        Assert.Contains("3.24.0", error.Message);
    }

    [Theory]
    [InlineData("no such function: json_extract")]
    [InlineData("no such table: json_each")]
    public async Task MissingJson_ShowsGuidanceAndKeepsOriginalErrorForLogs(string message)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        db.CreateFunction<string, string, int>("json_extract", (_, _) => throw new SqliteException(message, 1));
        var error = await Assert.ThrowsAsync<SqliteCompatibilityException>(
            () => DrawerRepository.CheckSqliteCompatibilityAsync(db, db.ServerVersion, default));
        Assert.Contains(db.ServerVersion, error.Message);
        Assert.Contains("JSON", error.Message);
        Assert.DoesNotContain(message, error.Message);
        Assert.Contains(message, Assert.IsType<SqliteException>(error.InnerException).Message);
    }

    [Fact]
    public async Task UnrelatedDatabaseError_IsNotReportedAsMissingJson()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        db.CreateFunction<string, string, int>("json_extract", (_, _) => throw new SqliteException("other error", 1));
        await Assert.ThrowsAsync<SqliteException>(
            () => DrawerRepository.CheckSqliteCompatibilityAsync(db, db.ServerVersion, default));
    }
}
