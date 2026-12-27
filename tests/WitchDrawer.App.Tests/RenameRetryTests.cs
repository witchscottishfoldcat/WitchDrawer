using System.IO;
using WitchDrawer.Core;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Services;
using WitchDrawer.Core.Storage;
using WitchDrawer.Native.Files;

namespace WitchDrawer.App.Tests;

public sealed class RenameRetryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportAfterSharingViolation_MovesOnlyTheOriginalFile(bool replace)
    {
        var root = Path.Combine(Path.GetTempPath(), "WitchDrawerTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "测试.txt");
            var previous = Path.Combine(root, "previous.txt");
            File.WriteAllText(source, "original");
            var timestamp = File.GetLastWriteTimeUtc(source);
            using var held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None);
            var paths = new AppPaths(Path.Combine(root, "data"));
            var drawer = new DrawerService(paths, new DrawerRepository(paths.DatabasePath),
                openRenameSource: path => new ReleaseOnRetry(
                    Assert.IsAssignableFrom<IRenameSource>(WindowsRenameSource.TryOpen(path)), () =>
                    {
                        held.Dispose();
                        if (!replace) return;
                        File.Move(source, previous);
                        File.WriteAllText(source, "replaced");
                        File.SetLastWriteTimeUtc(source, timestamp);
                    }));
            await drawer.InitializeAsync();
            var box = await drawer.CreateBoxAsync("box", BoxType.Normal);
            if (replace)
            {
                await Assert.ThrowsAsync<IOException>(() => drawer.ImportPathAsync(box.Id, source));
                Assert.Equal("original", File.ReadAllText(previous));
                Assert.Equal("replaced", File.ReadAllText(source));
                Assert.Empty(Directory.GetFileSystemEntries(box.StoragePath!));
                Assert.Empty(await drawer.GetItemsAsync(box.Id));
            }
            else
            {
                var item = await drawer.ImportPathAsync(box.Id, source);
                Assert.False(File.Exists(source));
                Assert.Equal("original", File.ReadAllText(item.StoredPath!));
                Assert.Equal(item.Id, Assert.Single(await drawer.GetItemsAsync(box.Id)).Id);
            }
        }
        finally { await TestDirectoryCleanup.DeleteAsync(root); }
    }

    // Release only after a real, unsuccessful retry, without timing the thread pool.
    private sealed class ReleaseOnRetry(IRenameSource original, Action release) : IRenameSource
    {
        private bool _released;
        public bool TryRename(string destinationPath, Action validateBeforeRename)
        {
            if (_released) return original.TryRename(destinationPath, validateBeforeRename);
            Assert.False(original.TryRename(destinationPath, validateBeforeRename));
            _released = true;
            release();
            return false;
        }
        public void Dispose() => original.Dispose();
    }
}
