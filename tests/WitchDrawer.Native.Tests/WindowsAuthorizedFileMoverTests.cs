using WitchDrawer.Core.Abstractions;
using WitchDrawer.Native.Files;

namespace WitchDrawer.Native.Tests;

public sealed class WindowsAuthorizedFileMoverTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("WitchDrawer.ShellMove.");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task ShellMovesBatchToExactRequestedNames()
    {
        var destination = _root.CreateSubdirectory("盒子");
        var moves = new[]
        {
            new FileMoveRequest(Path.Combine(_root.FullName, "文件.txt"), Path.Combine(destination.FullName, "文件 (1).txt")),
            new FileMoveRequest(Path.Combine(_root.FullName, "second.txt"), Path.Combine(destination.FullName, "second.txt"))
        };
        foreach (var move in moves) File.WriteAllText(move.SourcePath, move.SourcePath);

        await new WindowsAuthorizedFileMover(_ => true).MoveAsync(moves, CancellationToken.None);

        foreach (var move in moves)
        {
            Assert.False(File.Exists(move.SourcePath));
            Assert.Equal(move.SourcePath, File.ReadAllText(move.TargetPath));
        }
    }
}
