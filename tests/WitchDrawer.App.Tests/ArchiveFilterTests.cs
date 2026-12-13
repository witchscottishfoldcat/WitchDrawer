using System.IO;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.App.Tests;

[Collection("AppThemeManager")]
public sealed class ArchiveFilterTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));
    private ArchiveViewModel _archive = null!;
    private Guid _work;

    public async Task InitializeAsync()
    {
        var paths = new AppPaths(_root);
        var repository = new DrawerRepository(paths.DatabasePath);
        var drawer = new DrawerService(paths, repository);
        await drawer.InitializeAsync();
        _work = (await drawer.CreateBoxAsync("Work", BoxType.Todo)).Id;
        var home = (await drawer.CreateBoxAsync("Home", BoxType.Todo)).Id;
        await AddAsync(_work, "April", new DateTime(2024, 4, 1, 0, 1, 0));
        await AddAsync(_work, "Plan A", new DateTime(2024, 2, 29, 23, 59, 0));
        await AddAsync(home, "Plan B", new DateTime(2024, 2, 29, 11, 0, 0), legacy: true);
        await AddAsync(_work, "Notes", new DateTime(2024, 2, 28, 16, 0, 0));
        await AddAsync(home, "Plan C", new DateTime(2023, 2, 28, 9, 0, 0));
        var logger = NullAppLogger.Instance;
        _archive = new ArchiveViewModel(drawer, new TodoService(repository), logger, new UiOperationState(logger));
        await _archive.LoadAsync();

        Task AddAsync(Guid box, string title, DateTime local, bool legacy = false)
        {
            var time = new DateTimeOffset(local).ToUniversalTime();
            return repository.AddTodoAsync(new TodoItem(Guid.NewGuid(), box, title, true, 0,
                time.AddDays(-4), time, time.AddDays(-1), true, legacy ? null : time));
        }
    }

    public Task DisposeAsync() => TestDirectoryCleanup.DeleteAsync(_root);

    [Fact]
    public void LocalDates_GroupLegacyRowsAndCountOnlyVisibleDays()
    {
        var results = _archive.Results;
        Assert.Equal(new[] { 0, 2024, 2023 }, results.Years.Select(x => x.Value));
        Assert.Equal(new[] { 5, 4, 1 }, results.Years.Select(x => x.Count));
        Assert.Equal(new[] { 1, 2, 0, 1, 1 }, results.Rows.Select(x => x.DayCount));
        Assert.Equal(4, results.ActiveDays);
        Assert.Equal(2, results.BoxCount);
        Assert.Equal(2, results.DailyPeak);
        Assert.Contains("2024", results.Rows[1].Heading);
        Assert.Null(results.Rows[2].Heading);

        _archive.Year = results.Years[1];
        Assert.Equal(new[] { 0, 4, 2 }, _archive.Results.Months.Select(x => x.Value));
        _archive.Month = _archive.Results.Months[2];
        Assert.Equal(new[] { 3, 2, 1 }, _archive.Results.Days.Select(x => x.Count));
        _archive.Day = _archive.Results.Days[1];
        Assert.Equal(new[] { "Plan A", "Plan B" }, _archive.Rows.Select(x => x.Item.Title));
        Assert.Equal(1, _archive.Results.ActiveDays);
        _archive.Month = _archive.Results.Months[1];
        Assert.Equal(0, _archive.Day!.Value);
        Assert.Equal("April", Assert.Single(_archive.Rows).Item.Title);
        _archive.Year = _archive.Results.Years[2];
        Assert.Equal(0, _archive.Month!.Value);
        Assert.False(_archive.CanSelectDay);
        Assert.Equal("Plan C", Assert.Single(_archive.Rows).Item.Title);
    }

    [Fact]
    public void SearchAndSource_UpdateSiblingCountsAndPreserveEmptySelectionUntilCleared()
    {
        _archive.Year = _archive.Results.Years[1];
        _archive.Month = _archive.Results.Months[2];
        _archive.Day = _archive.Results.Days[1];
        _archive.Query = "  pLaN  ";
        Assert.Equal(new[] { 3, 2, 1 }, _archive.Results.Years.Select(x => x.Count));
        _archive.SourceId = _work;
        Assert.True(_archive.HasDateOrSourceFilter);
        Assert.Equal("2024/02/29 · Work", _archive.FilterLabel);
        Assert.Equal(Strings.Format("ArchiveSummary", 1, 1, 1, 1), _archive.Results.Summary);
        Assert.Equal(1, _archive.Results.BoxCount);
        Assert.Equal(1, _archive.Results.DailyPeak);
        Assert.Equal(1, Assert.Single(_archive.Rows).DayCount);
        _archive.Query = "notes";
        Assert.Empty(_archive.Rows);
        Assert.Equal(0, _archive.Results.ActiveDays);
        Assert.Equal(0, _archive.Results.BoxCount);
        Assert.Equal(0, _archive.Results.DailyPeak);
        Assert.Equal(29, _archive.Day!.Value);
        Assert.Equal(0, _archive.Day.Count);
        Assert.Equal(1, _archive.Results.Days[0].Count);
        _archive.ClearFiltersCommand.Execute(null);
        Assert.False(_archive.HasFilters);
        Assert.Equal(Strings.Get("ArchiveFilters"), _archive.FilterLabel);
        Assert.False(_archive.CanSelectMonth);
        Assert.Null(_archive.SourceId);
        Assert.Empty(_archive.Query);
        Assert.Equal(5, _archive.Rows.Count);
    }

    [Fact]
    public async Task DeleteUndoAndRestore_RefreshSelectedDayAndStatistics()
    {
        _archive.Year = _archive.Results.Years[1];
        _archive.Month = _archive.Results.Months[1];
        _archive.Day = _archive.Results.Days[1];
        var item = Assert.Single(_archive.Rows).Item;
        await _archive.DeleteArchivedTodoCommand.ExecuteAsync(item);
        Assert.Empty(_archive.Rows);
        Assert.Equal(0, _archive.Day!.Count);
        await _archive.UndoArchivedDeleteCommand.ExecuteAsync(null);
        Assert.Equal(item.Id, Assert.Single(_archive.Rows).Item.Id);
        Assert.Equal(1, _archive.Day.Count);
        await _archive.RestoreArchivedTodoCommand.ExecuteAsync(item);
        Assert.Empty(_archive.Rows);
        Assert.Equal(0, _archive.Results.ActiveDays);
        Assert.Equal(3, _archive.Year!.Count);
    }

    [Fact]
    public void RelativeHeadings_ShowFullDatesEvenAcrossNewYear()
    {
        var today = new DateTime(2025, 1, 1);
        var items = new[] { today, today.AddDays(-1) }.Select(date =>
        {
            var time = new DateTimeOffset(date);
            return new ArchivedTodoItemViewModel(new TodoItem(Guid.NewGuid(), _work, "Task",
                true, 0, time, time, time, true, time), "Work");
        }).ToArray();
        var results = ArchiveResults.Build(items, null, "", default, today, CancellationToken.None);
        Assert.Contains(Strings.Get("ArchiveToday"), results.Rows[0].Heading);
        Assert.Contains("2025", results.Rows[0].Heading);
        Assert.Contains(Strings.Get("ArchiveYesterday"), results.Rows[1].Heading);
        Assert.Contains("2024", results.Rows[1].Heading);
    }
}
