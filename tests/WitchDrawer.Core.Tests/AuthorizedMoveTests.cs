using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class AuthorizedMoveTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("WitchDrawer.Permission.");
    private readonly List<Action> _restorePermissions = [];
    private readonly TestMover _mover = new();
    private readonly DrawerRepository _repository;
    private readonly DrawerService _service;

    public AuthorizedMoveTests()
    {
        var paths = new AppPaths(Path.Combine(_root.FullName, "data"));
        _repository = new DrawerRepository(paths.DatabasePath);
        _service = new DrawerService(paths, _repository, authorizedMover: _mover);
    }

    [Fact]
    public async Task DropBatchesDeniedItemsOnlyAndReservesNamesAndSlots()
    {
        await _service.InitializeAsync();
        var box = (await _service.GetBoxesAsync()).Single(box => box.Type == BoxType.Normal);
        var first = CreateFile("first");
        var second = CreateFile("second");
        var normal = CreateFile("normal");
        Protect(first);
        Protect(second);
        _mover.Run = async moves =>
        {
            Assert.Equal([first, second], moves.Select(move => move.SourcePath));
            Assert.Equal(2, (await _repository.GetPendingFileOperationsAsync()).Count);
            RestorePermissions();
            foreach (var move in moves) File.Move(move.SourcePath, move.TargetPath);
        };

        var result = await _service.ImportPathsAsync(box.Id,
            [new(first, 0, 0), new(normal, 1, 0), new(second, 2, 0)], capacity: 3);

        Assert.Null(result.Failure);
        Assert.Equal(1, _mover.Calls);
        Assert.Equal(["file.txt", "file (1).txt", "file (2).txt"], result.Imported.Select(item => item.DisplayName));
        Assert.Equal([0, 1, 2], result.Imported.Select(item => item.GridColumn!.Value));
        Assert.Equal(["first", "normal", "second"], result.Imported.Select(item => File.ReadAllText(item.StoredPath!)));
        Assert.Empty(await _repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task CancellationCommitsOnlyCompletedMovesAndLeavesRemainingSourceIntact()
    {
        await _service.InitializeAsync();
        var box = (await _service.GetBoxesAsync()).Single(box => box.Type == BoxType.Normal);
        var first = CreateFile("first");
        var second = CreateFile("second");
        Protect(first);
        Protect(second);
        _mover.Run = moves =>
        {
            RestorePermissions();
            File.Move(moves[0].SourcePath, moves[0].TargetPath);
            throw new OperationCanceledException();
        };
        var result = await _service.ImportPathsAsync(box.Id, [new(first), new(second)]);
        Assert.IsType<OperationCanceledException>(result.Failure);
        Assert.Equal(first, Assert.Single(result.Imported).SourcePath);
        Assert.Equal("second", File.ReadAllText(second));
        Assert.Single(await _repository.GetItemsAsync(box.Id));
        Assert.Empty(await _repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task RestoreCanBeCancelledAndRetriedWithoutLosingStoredItem()
    {
        await _service.InitializeAsync();
        var box = (await _service.GetBoxesAsync()).Single(box => box.Type == BoxType.Normal);
        var source = CreateFile("original");
        var item = await _service.ImportPathAsync(box.Id, source);
        Assert.Equal(0, _mover.Calls);
        Deny(new DirectoryInfo(Path.GetDirectoryName(source)!), FileSystemRights.CreateFiles);
        _mover.Run = _ => throw new OperationCanceledException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.DeleteItemAsync(item.Id));
        Assert.True(File.Exists(item.StoredPath));
        Assert.NotNull(await _repository.GetItemAsync(item.Id));
        Assert.Empty(await _repository.GetPendingFileOperationsAsync());

        _mover.Run = moves =>
        {
            RestorePermissions();
            var move = Assert.Single(moves);
            File.Move(move.SourcePath, move.TargetPath);
            return Task.CompletedTask;
        };
        var result = await _service.DeleteItemAsync(item.Id);
        Assert.Equal(source, result.RestoredPath);
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Null(await _repository.GetItemAsync(item.Id));
        Assert.Empty(await _repository.GetPendingFileOperationsAsync());
    }

    [Fact]
    public async Task ShellNoOpCannotCreateAStoredItemAndMappingNeverPrompts()
    {
        await _service.InitializeAsync();
        var boxes = await _service.GetBoxesAsync();
        var normal = boxes.Single(box => box.Type == BoxType.Normal);
        var source = CreateFile("protected");
        Protect(source);
        var reference = await _service.ImportPathAsync(boxes.Single(box => box.Type == BoxType.Mapping).Id, source);
        Assert.Null(reference.StoredPath);
        Assert.Equal(0, _mover.Calls);
        await Assert.ThrowsAsync<IOException>(() => _service.ImportPathAsync(normal.Id, source));
        Assert.Equal(1, _mover.Calls);
        Assert.Empty(await _repository.GetItemsAsync(normal.Id));
        Assert.Empty(await _repository.GetPendingFileOperationsAsync());
        Assert.True(File.Exists(source));
    }

    private string CreateFile(string folder)
    {
        var path = Path.Combine(_root.CreateSubdirectory(folder).FullName, "file.txt");
        File.WriteAllText(path, folder);
        return path;
    }

    private void Protect(string path)
    {
        Deny(new FileInfo(path).Directory!, FileSystemRights.DeleteSubdirectoriesAndFiles);
        var file = new FileInfo(path);
        var restricted = file.GetAccessControl();
        var rule = DenyRule(FileSystemRights.Delete);
        restricted.AddAccessRule(rule);
        file.SetAccessControl(restricted);
        _restorePermissions.Add(() =>
        {
            restricted.RemoveAccessRuleSpecific(rule);
            file.SetAccessControl(restricted);
        });
    }

    private void Deny(DirectoryInfo directory, FileSystemRights rights)
    {
        var restricted = directory.GetAccessControl();
        var rule = DenyRule(rights);
        restricted.AddAccessRule(rule);
        directory.SetAccessControl(restricted);
        _restorePermissions.Add(() =>
        {
            restricted.RemoveAccessRuleSpecific(rule);
            directory.SetAccessControl(restricted);
        });
    }

    private static FileSystemAccessRule DenyRule(FileSystemRights rights)
        => new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), rights, AccessControlType.Deny);

    private void RestorePermissions()
    {
        foreach (var restore in _restorePermissions) restore();
        _restorePermissions.Clear();
    }

    public void Dispose()
    {
        RestorePermissions();
        _root.Delete(recursive: true);
    }

    private sealed class TestMover : IAuthorizedFileMover
    {
        public int Calls { get; private set; }
        public Func<IReadOnlyList<FileMoveRequest>, Task> Run { get; set; } = _ => Task.CompletedTask;

        public Task MoveAsync(IReadOnlyList<FileMoveRequest> moves, CancellationToken cancellationToken)
        {
            Calls++;
            return Run(moves);
        }
    }
}
