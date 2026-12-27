using WitchDrawer.Core.Abstractions;
using WitchDrawer.Native.Files;

namespace WitchDrawer.Native.Tests;

public sealed class WindowsRenameSourceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("WitchDrawer-Rename-");

    [Fact]
    public void Retry_RejectsReplacementDirectory()
    {
        var source = _root.CreateSubdirectory("source").FullName;
        var previous = Path.Combine(_root.FullName, "previous");
        var target = Path.Combine(_root.FullName, "target");
        using var rename = Assert.IsAssignableFrom<IRenameSource>(WindowsRenameSource.TryOpen(source));
        Directory.Move(source, previous);
        Directory.CreateDirectory(source);

        Assert.Throws<IOException>(() => rename.TryRename(target, () => Assert.Fail("Source was replaced")));
        Assert.True(Directory.Exists(previous));
        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void Retry_MovesTheOriginalDirectoryWithItsContents()
    {
        var source = _root.CreateSubdirectory("source").FullName;
        var target = Path.Combine(_root.FullName, "目标");
        File.WriteAllText(Path.Combine(source, "data.txt"), "original");
        using var rename = Assert.IsAssignableFrom<IRenameSource>(WindowsRenameSource.TryOpen(source));

        var validated = false;
        Assert.True(rename.TryRename(target, () => validated = true));
        Assert.True(validated);
        Assert.False(Directory.Exists(source));
        Assert.Equal("original", File.ReadAllText(Path.Combine(target, "data.txt")));
    }

    [Fact]
    public void Retry_NeverReplacesAConcurrentDestination()
    {
        var source = Path.Combine(_root.FullName, "source.txt");
        var target = Path.Combine(_root.FullName, "target.txt");
        File.WriteAllText(source, "original");
        using var rename = Assert.IsAssignableFrom<IRenameSource>(WindowsRenameSource.TryOpen(source));
        File.WriteAllText(target, "concurrent");

        Assert.Throws<IOException>(() => rename.TryRename(target, () => { }));
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("concurrent", File.ReadAllText(target));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
