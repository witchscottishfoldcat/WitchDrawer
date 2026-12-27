using Microsoft.Data.Sqlite;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Tests;

public sealed class FileCommandTests
{
    [Fact]
    public async Task ExtendedDatabaseAlias_IsRejectedWithoutChangingTheDatabase()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var w = await Workspace.CreateAsync();
        var before = await w.Service.GetBoxesAsync();
        var alias = @"\\?\" + w.Paths.DatabasePath;

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.ImportPathAsync(w.Box.Id, alias));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.CopyPathToBoxAsync(w.Box.Id, alias));

        Assert.True(File.Exists(w.Paths.DatabasePath));
        Assert.Equal(before.Select(box => box.Id), (await w.Service.GetBoxesAsync()).Select(box => box.Id));
        Assert.Empty(await w.Service.GetItemsAsync(w.Box.Id));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
        Assert.Empty(Directory.EnumerateFileSystemEntries(w.Box.StoragePath!));
    }

    [Fact]
    public async Task ExtendedConfigurationSidecarAlias_IsRejectedBeforeImport()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var w = await Workspace.CreateAsync();
        var source = Path.Combine(w.Paths.RootDirectory, StorageLocationStore.ConfigFileName + ".backup");
        File.WriteAllText(source, "configuration backup");
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.ImportPathAsync(w.Box.Id, @"\\?\" + source));
        Assert.Equal("configuration backup", File.ReadAllText(source));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task ExtendedStoredFileAlias_CannotBeImportedAndKeepsItsOriginalRestoreLocationWhenCopied()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var w = await Workspace.CreateAsync();
        var source = w.Source("original", "payload");
        var original = await w.Service.ImportPathAsync(w.Box.Id, source);
        var secondBox = await w.Service.CreateBoxAsync("second", BoxType.Normal);
        var alias = @"\\?\" + original.StoredPath;

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.ImportPathAsync(secondBox.Id, alias));
        Assert.Equal("payload", File.ReadAllText(original.StoredPath!));
        Assert.Equal(original.Id, Assert.Single(await w.Service.GetItemsAsync(w.Box.Id)).Id);
        Assert.Empty(await w.Service.GetItemsAsync(secondBox.Id));

        var copied = await w.Service.CopyPathToBoxAsync(secondBox.Id, alias);
        Assert.Equal(source, copied.SourcePath);
        Assert.Equal("payload", File.ReadAllText(copied.StoredPath!));
        Assert.Equal("payload", File.ReadAllText(original.StoredPath!));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task ExtendedOrdinaryFilePath_CanBeImportedAndRestoredWithoutRewritingItsIoPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var w = await Workspace.CreateAsync();
        var source = w.Source("original", "payload");
        var alias = @"\\?\" + source;
        var item = await w.Service.ImportPathAsync(w.Box.Id, alias);
        Assert.Equal(alias, item.SourcePath);
        Assert.False(File.Exists(source));
        var restored = await w.Service.DeleteItemAsync(item.Id);
        Assert.Equal(alias, restored.RestoredPath);
        Assert.Equal("payload", File.ReadAllText(source));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LongNameConflicts_ImportAndRestoreEveryItemWithValidSuffixes(bool directory)
    {
        using var w = await Workspace.CreateAsync();
        var stem = new string('a', directory ? 255 : 251);
        var source = w.Source(stem, "first", directory);
        var first = await w.Service.ImportPathAsync(w.Box.Id, source);
        var second = await w.Service.ImportPathAsync(w.Box.Id, w.Source(stem, "second", directory));
        Assert.EndsWith(" (1)" + (directory ? "" : ".txt"), second.DisplayName);
        Assert.True(second.DisplayName.Length <= 255);
        w.Source(stem, "external", directory);

        var deleted = await w.Service.DeleteBoxAsync(w.Box.Id);

        Assert.True(deleted.BoxRemoved);
        Assert.Equal(2, deleted.RestoredCount);
        Assert.Equal("external", w.Read(source, directory));
        var restored = Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(source)!).ToArray();
        Assert.Equal(3, restored.Length);
        Assert.All(restored, path => Assert.True(Path.GetFileName(path).Length <= 255));
        Assert.Contains(restored, path => w.Read(path, directory) == "first");
        Assert.Contains(restored, path => w.Read(path, directory) == "second");
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData("import")]
    [InlineData("copy")]
    [InlineData("rename")]
    public async Task LongNameConflict_WithPendingTargetReservation_UsesABoundedSuffix(string command)
    {
        using var w = await Workspace.CreateAsync();
        var name = new string('a', 251) + ".txt";
        var target = Path.Combine(w.Box.StoragePath!, name);
        var now = DateTimeOffset.UtcNow;
        var reservedItem = new DrawerItem(Guid.NewGuid(), w.Box.Id, name, ItemKind.File,
            Path.Combine(w.Root, "missing.txt"), target, 0, now, now);
        var pending = new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Copy,
            reservedItem.Id, reservedItem.SourcePath!, target, false, reservedItem);
        await w.Repository.AddPendingFileOperationAsync(pending);

        var source = w.Source(command == "rename" ? "before" : new string('a', 251), "payload");
        var item = command switch
        {
            "copy" => await w.Service.CopyPathToBoxAsync(w.Box.Id, source),
            "rename" => await w.Service.RenameItemAsync(w.Box.Id,
                (await w.Service.ImportPathAsync(w.Box.Id, source)).Id, name),
            _ => await w.Service.ImportPathAsync(w.Box.Id, source)
        };

        Assert.EndsWith(" (1).txt", item.DisplayName);
        Assert.Equal(255, item.DisplayName.Length);
        Assert.False(File.Exists(target));
        Assert.Equal("payload", File.ReadAllText(item.StoredPath!));
        Assert.Equal(command == "copy", File.Exists(source));
        Assert.Equal(item.Id, Assert.Single(await w.Service.GetItemsAsync(w.Box.Id)).Id);
        Assert.Equal(pending.Id, Assert.Single(await w.Repository.GetPendingFileOperationsAsync()).Id);
    }

    [Fact]
    public async Task RunBatch_KeepsTheWalBetweenStepsAndReleasesTheDatabaseEvenAfterAFailure()
    {
        using var w = await Workspace.CreateAsync();
        var wal = w.Paths.DatabasePath + "-wal";
        await w.Service.CopyPathToBoxAsync(w.Box.Id, w.Source("single", "content"));
        Assert.False(File.Exists(wal));

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.RunBatchAsync(async () =>
        {
            await w.Service.CopyPathToBoxAsync(w.Box.Id, w.Source("first", "content"));
            Assert.True(File.Exists(wal));
            await w.Service.CopyPathToBoxAsync(w.Box.Id, w.Source("second", "content"));
            throw new InvalidOperationException("stop");
        }));

        Assert.False(File.Exists(wal));
        // Nothing keeps the database open, and every finished step was saved.
        using (File.Open(w.Paths.DatabasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(3, (await w.Service.GetItemsAsync(w.Box.Id)).Count);
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copy_PreservesSourceAndSuffixesConflicts(bool directory)
    {
        using var w = await Workspace.CreateAsync();
        var source = w.Source("source", "content", directory);
        var first = await w.Service.CopyPathToBoxAsync(w.Box.Id, source);
        var second = await w.Service.CopyPathToBoxAsync(w.Box.Id, source);
        Assert.Equal(directory ? "source (1)" : "source (1).txt", second.DisplayName);
        Assert.Equal("content", w.Read(source, directory));
        Assert.Equal("content", w.Read(first.StoredPath!, directory));
        Assert.Equal("content", w.Read(second.StoredPath!, directory));
        Assert.Equal(2, (await w.Service.GetItemsAsync(w.Box.Id)).Count);
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task CopyManagedItem_KeepsOriginalRestoreDirectory()
    {
        using var w = await Workspace.CreateAsync();
        var source = w.Source("original", "payload");
        var original = await w.Service.ImportPathAsync(w.Box.Id, source);
        var second = await w.Service.CreateBoxAsync("second", BoxType.Normal);
        var copied = await w.Service.CopyPathToBoxAsync(second.Id, original.StoredPath!);
        Assert.Equal(source, copied.SourcePath);
        Assert.Equal(source, (await w.Service.DeleteItemAsync(copied.Id)).RestoredPath);
        Assert.Equal("payload", File.ReadAllText(original.StoredPath!));
        Assert.Equal("payload", File.ReadAllText(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rename_UpdatesActualNameAndRestoreLocation(bool directory)
    {
        using var w = await Workspace.CreateAsync();
        var source = w.Source("old", "payload", directory);
        var item = await w.Service.ImportPathAsync(w.Box.Id, source);
        var renamed = await w.Service.RenameItemAsync(w.Box.Id, item.Id, directory ? "new" : "new.txt");
        Assert.False(File.Exists(item.StoredPath) || Directory.Exists(item.StoredPath));
        Assert.Equal("payload", w.Read(renamed.StoredPath!, directory));
        Assert.Equal(renamed.StoredPath, (await w.Repository.GetItemAsync(item.Id))!.StoredPath);
        var restored = await w.Service.DeleteItemAsync(item.Id);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(source)!, renamed.DisplayName), restored.RestoredPath);
        Assert.Equal("payload", w.Read(restored.RestoredPath!, directory));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rename_CaseOnlyChangesActualDirectoryEntry(bool directory)
    {
        using var w = await Workspace.CreateAsync();
        var item = await w.Service.ImportPathAsync(w.Box.Id, w.Source("Mixed", "payload", directory));
        var name = directory ? "MIXED" : "MIXED.txt";
        var renamed = await w.Service.RenameItemAsync(w.Box.Id, item.Id, name);
        Assert.Contains(Directory.EnumerateFileSystemEntries(w.Box.StoragePath!), path => Path.GetFileName(path) == name);
        Assert.Equal("payload", w.Read(renamed.StoredPath!, directory));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task Rename_ConflictSuffixesAndPreservesBothFiles()
    {
        using var w = await Workspace.CreateAsync();
        var first = await w.Service.ImportPathAsync(w.Box.Id, w.Source("first", "first"));
        var second = await w.Service.ImportPathAsync(w.Box.Id, w.Source("second", "second"));
        var renamed = await w.Service.RenameItemAsync(w.Box.Id, first.Id, "second.txt");
        Assert.Equal("second (1).txt", renamed.DisplayName);
        Assert.Equal("first", File.ReadAllText(renamed.StoredPath!));
        Assert.Equal("second", File.ReadAllText(second.StoredPath!));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("bad:name.txt")]
    [InlineData("CON.txt")]
    [InlineData("LPT1")]
    [InlineData("ending.")]
    [InlineData(" ")]
    public async Task Rename_InvalidNamePreservesOriginal(string name)
    {
        using var w = await Workspace.CreateAsync();
        var item = await w.Service.ImportPathAsync(w.Box.Id, w.Source("safe", "safe"));
        await Assert.ThrowsAsync<ArgumentException>(() => w.Service.RenameItemAsync(w.Box.Id, item.Id, name));
        Assert.Equal(item.StoredPath, (await w.Repository.GetItemAsync(item.Id))!.StoredPath);
        Assert.Equal("safe", File.ReadAllText(item.StoredPath!));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task RenameMappingReference_ChangesOnlyAliasEvenIfSourceIsMissing()
    {
        using var w = await Workspace.CreateAsync();
        var box = await w.Service.CreateBoxAsync("mapped", BoxType.Mapping);
        var source = w.Source("mapped", "source");
        var item = await w.Service.ImportPathAsync(box.Id, source);
        var renamed = await w.Service.RenameItemAsync(box.Id, item.Id, "alias.txt");
        Assert.Equal(source, renamed.SourcePath);
        Assert.Null(renamed.StoredPath);
        Assert.Equal("source", File.ReadAllText(source));
        File.Delete(source);
        await w.Service.RenameItemAsync(box.Id, item.Id, "missing-alias.txt");
        Assert.Equal("missing-alias.txt", (await w.Repository.GetItemAsync(item.Id))!.DisplayName);
    }

    [Fact]
    public async Task StaleBoxActions_RejectMovedItem()
    {
        using var w = await Workspace.CreateAsync();
        var item = await w.Service.ImportPathAsync(w.Box.Id, w.Source("moved", "payload"));
        var second = await w.Service.CreateBoxAsync("second", BoxType.Normal);
        await w.Service.MoveItemToBoxAsync(item.Id, second.Id, 2, 3, expectedBoxId: w.Box.Id);
        var other = await w.Service.ImportPathAsync(w.Box.Id, w.Source("other", "other"));
        await w.Service.MoveItemToBoxAsync(other.Id, w.Box.Id, 0, 0, expectedBoxId: w.Box.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            w.Service.UpdateItemGridPositionAsync(item.Id, 9, 9, expectedBoxId: w.Box.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            w.Service.UpdateItemGridPositionsAsync(new Dictionary<Guid, (int, int)>
            {
                [other.Id] = (8, 8),
                [item.Id] = (9, 9)
            }, expectedBoxId: w.Box.Id));
        Assert.Equal(0, (await w.Repository.GetItemAsync(other.Id))!.GridColumn);
        Assert.Equal(2, (await w.Repository.GetItemAsync(item.Id))!.GridColumn);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            w.Service.MoveItemToBoxAsync(item.Id, w.Box.Id, expectedBoxId: w.Box.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            w.Service.ExportItemToDirectoryAsync(item.Id, Path.GetDirectoryName(other.SourcePath!)!, expectedBoxId: w.Box.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.RenameItemAsync(w.Box.Id, item.Id, "wrong.txt"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.DeleteItemFromBoxAsync(w.Box.Id, item.Id));
        var current = await w.Repository.GetItemAsync(item.Id);
        Assert.Equal(second.Id, current!.BoxId);
        Assert.Equal("payload", File.ReadAllText(current.StoredPath!));
    }

    [Fact]
    public async Task Copy_RecordFailurePreservesBothFilesAndRecoversOnRestart()
    {
        using var w = await Workspace.CreateAsync();
        var source = w.Source("copied", "payload");
        await w.Sql("CREATE TRIGGER FailCopy BEFORE INSERT ON Items BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
        await Assert.ThrowsAsync<IOException>(() => w.Service.CopyPathToBoxAsync(w.Box.Id, source));
        var pending = Assert.Single(await w.Repository.GetPendingFileOperationsAsync());
        Assert.Equal(PendingFileOperationKind.Copy, pending.Kind);
        Assert.Equal("payload", File.ReadAllText(source));
        Assert.Equal("payload", File.ReadAllText(pending.TargetPath));
        var next = w.Source("second", "keep");
        await Assert.ThrowsAsync<BoxFullException>(() => w.Service.ImportPathAsync(w.Box.Id, next, capacity: 1));
        Assert.True(File.Exists(next));
        await w.Sql("DROP TRIGGER FailCopy;");
        var restarted = new DrawerService(w.Paths, w.Repository);
        await restarted.InitializeAsync();
        Assert.Equal(pending.TargetPath, (await w.Repository.GetItemAsync(pending.ItemId))!.StoredPath);
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
        Assert.Empty(restarted.RecoveryWarnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyRecovery_PromotedCopyCommitsEvenIfSourceIsNowMissing(bool sourceExists)
    {
        using var w = await Workspace.CreateAsync();
        var source = w.Source("recovery", "payload");
        var target = Path.Combine(w.Box.StoragePath!, "copy.txt");
        var now = DateTimeOffset.UtcNow;
        var item = new DrawerItem(Guid.NewGuid(), w.Box.Id, "copy.txt", ItemKind.File, source, target, 0, now, now);
        var operation = new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Copy, item.Id, source, target, false, item);
        await w.Repository.AddPendingFileOperationAsync(operation);
        File.Copy(source, target);
        if (!sourceExists) File.Delete(source);
        var restarted = new DrawerService(w.Paths, w.Repository);
        await restarted.InitializeAsync();
        Assert.NotNull(await w.Repository.GetItemAsync(item.Id));
        Assert.Equal("payload", File.ReadAllText(target));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameRecovery_CaseOnlyStagingFinishesRename(bool directory)
    {
        using var w = await Workspace.CreateAsync();
        var item = await w.Service.ImportPathAsync(w.Box.Id, w.Source("Name", "payload", directory));
        var target = Path.Combine(w.Box.StoragePath!, directory ? "NAME" : "NAME.txt");
        var result = item with { StoredPath = target, DisplayName = Path.GetFileName(target) };
        var operation = new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Rename,
            item.Id, item.StoredPath!, target, directory, result);
        await w.Repository.AddPendingFileOperationAsync(operation);
        var stage = SafeFileOps.CreateStagingPath(target, operation.Id);
        if (directory) Directory.Move(item.StoredPath!, stage);
        else File.Move(item.StoredPath!, stage);
        var restarted = new DrawerService(w.Paths, w.Repository);
        await restarted.InitializeAsync();
        Assert.Equal(Path.GetFileName(target), (await w.Repository.GetItemAsync(item.Id))!.DisplayName);
        Assert.Equal("payload", w.Read(target, directory));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopyRecovery_PartialStagingUsesSourceAvailability(bool sourceExists)
    {
        using var w = await Workspace.CreateAsync();
        var source = w.Source("partial", "complete source");
        var target = Path.Combine(w.Box.StoragePath!, "copy.txt");
        var now = DateTimeOffset.UtcNow;
        var item = new DrawerItem(Guid.NewGuid(), w.Box.Id, "copy.txt", ItemKind.File, source, target, 0, now, now);
        var operation = new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Copy,
            item.Id, source, target, false, item);
        await w.Repository.AddPendingFileOperationAsync(operation);
        var stage = SafeFileOps.CreateStagingPath(target, operation.Id);
        File.WriteAllText(stage, "partial");
        if (!sourceExists) File.Delete(source);

        var restarted = new DrawerService(w.Paths, w.Repository);
        await restarted.InitializeAsync();

        Assert.Null(await w.Repository.GetItemAsync(item.Id));
        Assert.False(File.Exists(target));
        if (sourceExists)
        {
            Assert.Equal("complete source", File.ReadAllText(source));
            Assert.False(File.Exists(stage));
            Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
        }
        else
        {
            Assert.Equal("partial", File.ReadAllText(stage));
            Assert.Single(await w.Repository.GetPendingFileOperationsAsync());
            Assert.NotEmpty(restarted.RecoveryWarnings);
        }
    }

    [Fact]
    public async Task CopyRecovery_StagingAndOccupiedTargetPreserveBothForInspection()
    {
        using var w = await Workspace.CreateAsync();
        var source = w.Source("conflict", "source");
        var target = Path.Combine(w.Box.StoragePath!, "copy.txt");
        var now = DateTimeOffset.UtcNow;
        var item = new DrawerItem(Guid.NewGuid(), w.Box.Id, "copy.txt", ItemKind.File, source, target, 0, now, now);
        var operation = new PendingFileOperation(Guid.NewGuid(), PendingFileOperationKind.Copy,
            item.Id, source, target, false, item);
        await w.Repository.AddPendingFileOperationAsync(operation);
        var stage = SafeFileOps.CreateStagingPath(target, operation.Id);
        File.WriteAllText(stage, "partial");
        File.WriteAllText(target, "other process");

        var restarted = new DrawerService(w.Paths, w.Repository);
        await restarted.InitializeAsync();

        Assert.Null(await w.Repository.GetItemAsync(item.Id));
        Assert.Equal("source", File.ReadAllText(source));
        Assert.Equal("partial", File.ReadAllText(stage));
        Assert.Equal("other process", File.ReadAllText(target));
        Assert.Single(await w.Repository.GetPendingFileOperationsAsync());
        Assert.NotEmpty(restarted.RecoveryWarnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rename_RecordFailurePreservesFileAndRecovers(bool caseOnly)
    {
        using var w = await Workspace.CreateAsync();
        var item = await w.Service.ImportPathAsync(w.Box.Id, w.Source("original", "payload"));
        var name = caseOnly ? "ORIGINAL.txt" : "renamed.txt";
        await w.Sql("CREATE TRIGGER FailRename BEFORE UPDATE ON Items BEGIN SELECT RAISE(ABORT, 'fixture'); END;");

        await Assert.ThrowsAsync<IOException>(() => w.Service.RenameItemAsync(w.Box.Id, item.Id, name));

        Assert.Equal("payload", File.ReadAllText(item.StoredPath!));
        Assert.Equal(item.StoredPath, (await w.Repository.GetItemAsync(item.Id))!.StoredPath);
        await w.Sql("DROP TRIGGER FailRename;");
        var restarted = new DrawerService(w.Paths, w.Repository);
        await restarted.InitializeAsync();
        var current = (await w.Repository.GetItemAsync(item.Id))!;
        Assert.Equal(caseOnly ? name : item.DisplayName, current.DisplayName);
        Assert.Equal("payload", File.ReadAllText(current.StoredPath!));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
        Assert.Empty(restarted.RecoveryWarnings);
    }

    [Fact]
    public async Task ConcurrentCopyAndImport_OnlyOneCanClaimTheLastSlot()
    {
        using var w = await Workspace.CreateAsync();
        var copySource = w.Source("copy", "copy payload");
        var importSource = w.Source("import", "import payload");
        var otherService = new DrawerService(w.Paths, w.Repository);
        var copy = w.Service.CopyPathToBoxAsync(w.Box.Id, copySource, capacity: 1);
        var import = otherService.ImportPathAsync(w.Box.Id, importSource, capacity: 1);

        await Assert.ThrowsAsync<BoxFullException>(() => Task.WhenAll(copy, import));
        var stored = Assert.Single(await w.Service.GetItemsAsync(w.Box.Id));
        Assert.True(copy.IsCompletedSuccessfully ^ import.IsCompletedSuccessfully);
        Assert.Equal(import.IsCompletedSuccessfully ? importSource : copySource, stored.SourcePath);
        Assert.Equal(!import.IsCompletedSuccessfully, File.Exists(importSource));
        Assert.True(File.Exists(copySource));
        Assert.Single(Directory.GetFileSystemEntries(w.Box.StoragePath!));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task Copy_RejectsInternalPathsAndHonorsCancellation()
    {
        using var w = await Workspace.CreateAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.CopyPathToBoxAsync(w.Box.Id, w.Paths.DatabasePath));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.CopyPathToBoxAsync(w.Box.Id, w.Box.StoragePath!));
        var source = w.Source("canceled", "preserved");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.Service.CopyPathToBoxAsync(w.Box.Id, source, new CancellationToken(true)));
        Assert.Equal("preserved", File.ReadAllText(source));
        Assert.Empty(await w.Service.GetItemsAsync(w.Box.Id));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task BatchImport_ReservesNamesAndStopsAtRemainingCapacityAcrossChunks()
    {
        using var w = await Workspace.CreateAsync();
        var requests = Enumerable.Range(0, 73).Select(i =>
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(w.Root, $"dir{i}")).FullName, "item.txt");
            File.WriteAllText(path, i.ToString());
            return new FileImportRequest(path);
        }).ToArray();
        File.WriteAllText(Path.Combine(w.Box.StoragePath!, "item (1).txt"), "preserved");
        var result = await w.Service.ImportPathsAsync(w.Box.Id, requests, capacity: 69);

        Assert.IsType<BoxFullException>(result.Failure);
        Assert.Equal(69, result.Imported.Count);
        Assert.Equal("item.txt", result.Imported[0].DisplayName);
        Assert.Equal("item (69).txt", result.Imported[^1].DisplayName);
        Assert.Equal("preserved", File.ReadAllText(Path.Combine(w.Box.StoragePath!, "item (1).txt")));
        Assert.Equal(Enumerable.Range(0, 69).Select(i => i.ToString()),
            result.Imported.Select(item => File.ReadAllText(item.StoredPath!)));
        Assert.All(requests.Skip(69), request => Assert.True(File.Exists(request.Path)));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task BatchImport_MoveFailureCommitsPrefixAndReleasesUnattemptedIntents()
    {
        using var w = await Workspace.CreateAsync();
        var first = w.Source("first", "moved");
        var blocked = w.Source("blocked", "locked");
        var last = w.Source("last", "untouched");
        using (File.Open(blocked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = await w.Service.ImportPathsAsync(w.Box.Id, [new(first), new(blocked), new(last)]);
            Assert.IsAssignableFrom<IOException>(result.Failure);
            Assert.Equal("moved", File.ReadAllText(Assert.Single(result.Imported).StoredPath!));
        }
        Assert.Equal("locked", File.ReadAllText(blocked));
        Assert.Equal("untouched", File.ReadAllText(last));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
        Assert.Single(await w.Repository.GetItemsAsync(w.Box.Id));
        Assert.Equal("last.txt", (await w.Service.ImportPathAsync(w.Box.Id, last)).DisplayName);
    }

    [Fact]
    public async Task BatchImport_CompensatesOnlyFailedRecordAfterCommitRollback()
    {
        using var w = await Workspace.CreateAsync();
        await w.Sql("CREATE TRIGGER FailOne BEFORE INSERT ON Items WHEN NEW.DisplayName = 'bad.txt' BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
        var failed = w.Source("bad", "restore");
        var result = await w.Service.ImportPathsAsync(w.Box.Id,
            [new(w.Source("a", "a")), new(failed), new(w.Source("b", "b"))]);

        Assert.IsType<IOException>(result.Failure);
        Assert.Equal("restore", File.ReadAllText(failed));
        Assert.Equal(["a.txt", "b.txt"], result.Imported.Select(item => item.DisplayName));
        Assert.Equal(2, (await w.Repository.GetItemsAsync(w.Box.Id)).Count);
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData(BoxType.Normal)]
    [InlineData(BoxType.Mapping)]
    public async Task BatchImport_InvalidSourceKeepsValidPrefix(BoxType type)
    {
        using var w = await Workspace.CreateAsync();
        var box = await w.Service.CreateBoxAsync("prefix", type);
        var a = w.Source("a", "a");
        var b = w.Source("b", "b");
        var untouched = w.Source("c", "c");
        var result = await w.Service.ImportPathsAsync(box.Id, [new(a), new(b), new(a + ".missing"), new(untouched)]);

        Assert.IsType<FileNotFoundException>(result.Failure);
        Assert.Equal(2, result.Imported.Count);
        Assert.Equal(type == BoxType.Mapping, File.Exists(a));
        Assert.Equal(type == BoxType.Mapping, File.Exists(b));
        Assert.True(File.Exists(untouched));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData("import")]
    [InlineData("copy")]
    [InlineData("rename")]
    [InlineData("move")]
    public async Task MissingStoredName_StaysReservedAcrossFileCommands(string operation)
    {
        using var w = await Workspace.CreateAsync();
        var original = w.Source("report", "original");
        var missing = await w.Service.ImportPathAsync(w.Box.Id, original);
        var external = Path.Combine(w.Root, "external.txt");
        File.Move(missing.StoredPath!, external);
        var newFile = Path.Combine(w.Root, "REPORT.txt");
        File.WriteAllText(newFile, "new");
        DrawerItem added;
        if (operation == "move")
        {
            var other = await w.Service.CreateBoxAsync("other", BoxType.Normal);
            var moved = await w.Service.ImportPathAsync(other.Id, newFile);
            await w.Service.MoveItemToBoxAsync(moved.Id, w.Box.Id);
            added = (await w.Repository.GetItemAsync(moved.Id))!;
        }
        else if (operation == "rename")
        {
            var item = await w.Service.ImportPathAsync(w.Box.Id, w.Source("other", "new"));
            added = await w.Service.RenameItemAsync(w.Box.Id, item.Id, "REPORT.txt");
        }
        else
        {
            added = operation == "copy" ? await w.Service.CopyPathToBoxAsync(w.Box.Id, newFile)
                : await w.Service.ImportPathAsync(w.Box.Id, newFile);
        }

        Assert.Equal("REPORT (1).txt", added.DisplayName);
        Assert.True((await w.Service.DeleteItemAsync(missing.Id)).RemovedMissingRecord);
        Assert.False(File.Exists(original));
        Assert.Equal("new", File.ReadAllText(added.StoredPath!));
        Assert.Equal("original", File.ReadAllText(external));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task DuplicateStoredPath_BlocksAmbiguousMutationsAndKeepsBothRecords()
    {
        using var w = await Workspace.CreateAsync();
        var original = await w.Service.ImportPathAsync(w.Box.Id, w.Source("old", "keep"));
        var second = original with { Id = Guid.NewGuid(), SourcePath = Path.Combine(w.Root, "other.txt") };
        await w.Repository.AddItemAsync(second);
        var other = await w.Service.CreateBoxAsync("other", BoxType.Normal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.CopyPathToBoxAsync(other.Id, original.StoredPath!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.DeleteItemAsync(original.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.RenameItemAsync(w.Box.Id, second.Id, "new.txt"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.MoveItemToBoxAsync(original.Id, other.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.ExportItemToDirectoryAsync(second.Id, w.Root));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service.DeleteBoxAsync(w.Box.Id));
        Assert.Equal(2, (await w.Service.GetItemsAsync(w.Box.Id)).Count);
        Assert.Equal("keep", File.ReadAllText(original.StoredPath!));
        Assert.Empty(await w.Repository.GetPendingFileOperationsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MappingListInsertion_RollsBackShiftedRowsWhenWriteFails(bool crossBox)
    {
        using var w = await Workspace.CreateAsync();
        var target = await w.Service.CreateBoxAsync("target", BoxType.Mapping);
        var source = await w.Service.CreateBoxAsync("source", BoxType.Mapping);
        var first = await w.Service.ImportPathAsync(target.Id, w.Source("first", "first"), 0, 0);
        var incoming = w.Source("new", "keep");
        var moved = await w.Service.ImportPathAsync(source.Id, incoming);
        await w.Sql("""
            CREATE TRIGGER FailMappingInsert BEFORE INSERT ON Items WHEN NEW.DisplayName = 'new.txt'
                BEGIN SELECT RAISE(ABORT, 'fixture'); END;
            CREATE TRIGGER FailMappingMove BEFORE UPDATE OF BoxId ON Items WHEN NEW.DisplayName = 'new.txt'
                BEGIN SELECT RAISE(ABORT, 'fixture'); END;
            """);

        if (crossBox)
            await Assert.ThrowsAsync<SqliteException>(() => w.Service.MoveItemToBoxAsync(
                moved.Id, target.Id, expectedBoxId: source.Id, mappingListIndex: 0));
        else
        {
            var result = await w.Service.ImportPathsAsync(target.Id, [new(incoming)], mappingListIndex: 0);
            Assert.IsType<SqliteException>(result.Failure);
            Assert.Empty(result.Imported);
        }

        Assert.Equal(first, Assert.Single(await w.Service.GetItemsAsync(target.Id)));
        Assert.Equal(moved, Assert.Single(await w.Service.GetItemsAsync(source.Id)));
        Assert.Equal("keep", File.ReadAllText(incoming));
    }

    [Fact]
    public async Task ConcurrentMappingImports_OnlyOneCanClaimTheLastSlot()
    {
        using var w = await Workspace.CreateAsync();
        var box = await w.Service.CreateBoxAsync("mapping", BoxType.Mapping);
        var other = new DrawerService(w.Paths, w.Repository);
        var first = w.Source("first", "first");
        var second = w.Source("second", "second");
        var a = w.Service.ImportPathAsync(box.Id, first, capacity: 1);
        var b = other.ImportPathAsync(box.Id, second, capacity: 1);

        await Assert.ThrowsAsync<BoxFullException>(() => Task.WhenAll(a, b));
        var reference = Assert.Single(await w.Service.GetItemsAsync(box.Id));
        Assert.True(a.IsCompletedSuccessfully ^ b.IsCompletedSuccessfully);
        Assert.Equal(a.IsCompletedSuccessfully ? first : second, reference.SourcePath);
        Assert.Null(reference.StoredPath);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
    }

    [Fact]
    public async Task MappingListInsertion_PreservesValidPrefixAcrossBatchBoundaryAndUnpositionedRows()
    {
        using var w = await Workspace.CreateAsync();
        var box = await w.Service.CreateBoxAsync("list", BoxType.Mapping);
        var a = await w.Service.ImportPathAsync(box.Id, w.Source("a", "a"));
        var b = await w.Service.ImportPathAsync(box.Id, w.Source("b", "b"));
        var requests = Enumerable.Range(0, 35).Select(i => new FileImportRequest(w.Source($"f{i}", "ok"))).ToList();
        requests.Add(new(Path.Combine(w.Root, "does-not-exist")));
        requests.Add(new(w.Source("skipped", "skipped")));

        var result = await w.Service.ImportPathsAsync(box.Id, requests, mappingListIndex: 1);
        Assert.IsType<FileNotFoundException>(result.Failure);
        Assert.Equal(35, result.Imported.Count);
        var items = await w.Service.GetItemsAsync(box.Id);
        Assert.Equal(new[] { a.Id }.Concat(result.Imported.Select(item => item.Id)).Append(b.Id),
            items.Select(item => item.Id));
        Assert.Equal(items.Count, items.Select(item => (item.GridColumn, item.GridRow)).Distinct().Count());
        Assert.All(items, item => Assert.True(File.Exists(item.SourcePath)));
    }

    private sealed class Workspace : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "WitchDrawer.FileCommands", Guid.NewGuid().ToString("N"));
        public AppPaths Paths { get; }
        public DrawerRepository Repository { get; }
        public DrawerService Service { get; }
        public Box Box { get; private set; } = null!;
        private Workspace()
        {
            Paths = new AppPaths(Path.Combine(Root, "data"));
            Repository = new DrawerRepository(Paths.DatabasePath);
            Service = new DrawerService(Paths, Repository);
        }
        public static async Task<Workspace> CreateAsync()
        {
            var w = new Workspace(); await w.Service.InitializeAsync();
            w.Box = await w.Service.CreateBoxAsync("files", BoxType.Normal); return w;
        }
        public string Source(string name, string content, bool directory = false)
        {
            var parent = Path.Combine(Root, "sources"); Directory.CreateDirectory(parent);
            var path = Path.Combine(parent, name + (directory ? "" : ".txt"));
            if (directory) { Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path, "nested.txt"), content); }
            else File.WriteAllText(path, content);
            return path;
        }
        public string Read(string path, bool directory) => File.ReadAllText(directory ? Path.Combine(path, "nested.txt") : path);
        public async Task Sql(string sql)
        {
            await using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Paths.DatabasePath, Pooling = false }.ToString());
            await c.OpenAsync(); using var command = c.CreateCommand(); command.CommandText = sql; await command.ExecuteNonQueryAsync();
        }
        public void Dispose() => TempDirectoryCleanup.Delete(Root);
    }
}
