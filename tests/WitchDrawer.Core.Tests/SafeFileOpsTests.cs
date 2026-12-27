using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using WitchDrawer.Core.Services;

namespace WitchDrawer.Core.Tests;

public sealed class SafeFileOpsTests
{
    [Theory]
    [InlineData(@"C:\source\file.txt", @"\\?\C:\destination\file.txt", true)]
    [InlineData(@"\\?\C:\source\file.txt", @"C:\destination\file.txt", true)]
    [InlineData(@"\\server\share\source.txt", @"\\?\UNC\server\share\destination.txt", true)]
    [InlineData(@"\\server\share\source.txt", @"\\?\UNC\server\other\destination.txt", false)]
    public void AreSameVolume_RecognizesExtendedPathAliases(string source, string destination, bool expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(expected, SafeFileOps.AreSameVolume(source, destination));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtendedDirectoryAlias_CannotBeMovedOrCopiedIntoItsOwnDescendant(bool copy)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace();
        var source = workspace.CreateDirectory("source");
        File.WriteAllText(Path.Combine(source, "payload.txt"), "payload");
        var destination = Path.Combine(source, "child");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => copy
            ? SafeFileOps.CopyAsync(@"\\?\" + source, destination, true, timeout.Token)
            : SafeFileOps.MoveAsync(@"\\?\" + source, destination, true, timeout.Token));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(source, "payload.txt")));
        Assert.Single(Directory.EnumerateFileSystemEntries(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyThenDelete_LongEntryName_PreservesContentAndRemovesSource(bool isDirectory)
    {
        var root = Path.Combine(Path.GetTempPath(), "WitchDrawer.LongNames", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, new string('s', 215) + ".txt");
            var destination = Path.Combine(root, new string('d', 215) + ".txt");
            if (isDirectory)
            {
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "payload.txt"), "payload");
            }
            else File.WriteAllText(source, "payload");

            SafeFileOps.CopyThenDelete(source, destination, isDirectory, CancellationToken.None);

            Assert.Equal("payload", File.ReadAllText(isDirectory ? Path.Combine(destination, "payload.txt") : destination));
            Assert.False(File.Exists(source) || Directory.Exists(source));
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AreSameVolume_ReturnsTrueForPathsOnSameRoot()
    {
        var root = Path.GetTempPath();
        var a = Path.Combine(root, "witchdrawer-a.txt");
        var b = Path.Combine(root, "nested", "witchdrawer-b.txt");

        Assert.True(SafeFileOps.AreSameVolume(a, b));
    }

    [Fact]
    public void Move_SameVolumeFile_RenamesSourceAway()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("source.txt", "hello");
        var target = Path.Combine(workspace.Root, "target.txt");

        SafeFileOps.Move(source, target, isDirectory: false);

        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal("hello", File.ReadAllText(target));
    }

    [Fact]
    public void Move_SameVolumeDirectory_RenamesSourceAway()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("source-dir");
        File.WriteAllText(Path.Combine(sourceDir, "nested.txt"), "payload");
        var targetDir = Path.Combine(workspace.Root, "target-dir");

        SafeFileOps.Move(sourceDir, targetDir, isDirectory: true);

        Assert.False(Directory.Exists(sourceDir));
        Assert.True(Directory.Exists(targetDir));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(targetDir, "nested.txt")));
    }

    [Fact]
    public void CopyThenDelete_File_CopiesContentAndRemovesSource()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("source.txt", "cross-volume");
        var target = Path.Combine(workspace.Root, "copied.txt");

        SafeFileOps.CopyThenDelete(source, target, isDirectory: false, CancellationToken.None);

        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal("cross-volume", File.ReadAllText(target));
    }

    [Fact]
    public void CopyThenDelete_Directory_CopiesTreeAndRemovesSource()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("source-dir");
        Directory.CreateDirectory(Path.Combine(sourceDir, "child"));
        File.WriteAllText(Path.Combine(sourceDir, "root.txt"), "root");
        File.WriteAllText(Path.Combine(sourceDir, "child", "nested.txt"), "nested");
        var targetDir = Path.Combine(workspace.Root, "copied-dir");

        SafeFileOps.CopyThenDelete(sourceDir, targetDir, isDirectory: true, CancellationToken.None);

        Assert.False(Directory.Exists(sourceDir));
        Assert.True(File.Exists(Path.Combine(targetDir, "root.txt")));
        Assert.True(File.Exists(Path.Combine(targetDir, "child", "nested.txt")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(targetDir, "child", "nested.txt")));
        Assert.Empty(Directory.GetDirectories(workspace.Root, "*.witchdrawer-*.tmp"));
        Assert.Empty(Directory.GetDirectories(workspace.Root, "*.witchdrawer-*.moving"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyDirectory_PreservesFolderAttributesAndLastWriteTime(bool move)
    {
        if (!OperatingSystem.IsWindows()) return;

        using var workspace = new TempWorkspace();
        var source = workspace.CreateDirectory("source-dir");
        var sourceChild = Directory.CreateDirectory(Path.Combine(source, "child")).FullName;
        File.WriteAllText(Path.Combine(sourceChild, "nested.txt"), "payload");
        var rootTimestamp = new DateTime(2024, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        var childTimestamp = new DateTime(2024, 5, 6, 7, 8, 10, DateTimeKind.Utc);
        const FileAttributes expectedAttributes = FileAttributes.Hidden | FileAttributes.ReadOnly;
        Directory.SetLastWriteTimeUtc(sourceChild, childTimestamp);
        File.SetAttributes(sourceChild, expectedAttributes);
        Directory.SetLastWriteTimeUtc(source, rootTimestamp);
        File.SetAttributes(source, expectedAttributes);

        var destination = Path.Combine(workspace.Root, "destination-dir");
        var destinationChild = Path.Combine(destination, "child");
        try
        {
            if (move)
                SafeFileOps.CopyThenDelete(source, destination, isDirectory: true, CancellationToken.None);
            else
                await SafeFileOps.CopyAsync(source, destination, isDirectory: true);

            Assert.Equal(!move, Directory.Exists(source));
            Assert.Equal("payload", File.ReadAllText(Path.Combine(destinationChild, "nested.txt")));
            Assert.Equal(rootTimestamp, Directory.GetLastWriteTimeUtc(destination));
            Assert.Equal(childTimestamp, Directory.GetLastWriteTimeUtc(destinationChild));
            Assert.Equal(expectedAttributes, File.GetAttributes(destination) & expectedAttributes);
            Assert.Equal(expectedAttributes, File.GetAttributes(destinationChild) & expectedAttributes);
        }
        finally
        {
            foreach (var path in new[] { sourceChild, source, destinationChild, destination })
            {
                if (Directory.Exists(path))
                    File.SetAttributes(path, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public async Task CopyThenDelete_DirectoryTemporarilyLockedForRename_RetriesAndCompletes()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("source-dir");
        File.WriteAllText(Path.Combine(sourceDir, "payload.txt"), "payload");
        var targetDir = Path.Combine(workspace.Root, "target-dir");

        using var directoryHandle = OpenDirectoryWithoutDeleteSharing(sourceDir);
        var moveTask = Task.Run(
            () => SafeFileOps.CopyThenDelete(
                sourceDir,
                targetDir,
                isDirectory: true,
                CancellationToken.None));

        var stagingAppeared = await WaitForConditionAsync(
            () => Directory.GetDirectories(workspace.Root, ".target-dir.witchdrawer-*.tmp").Length > 0,
            TimeSpan.FromSeconds(10));
        Assert.True(stagingAppeared, "The cross-volume staging directory was not observed.");

        // Explorer can keep this kind of handle briefly while the OLE Drop call unwinds.
        // Ensure the move has time to encounter the sharing violation before releasing it.
        await Task.Delay(150);
        directoryHandle.Dispose();

        await moveTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(Directory.Exists(sourceDir));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(targetDir, "payload.txt")));
        Assert.Empty(Directory.GetDirectories(workspace.Root, "*.witchdrawer-*.tmp"));
        Assert.Empty(Directory.GetDirectories(workspace.Root, "*.witchdrawer-*.moving"));
    }

    [Fact]
    public async Task CopyThenDelete_DirectoryChangesDuringCopy_PreservesUncopiedFiles()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("source-dir");
        var busyChild = Path.Combine(sourceDir, "busy-child");
        Directory.CreateDirectory(busyChild);
        for (var index = 0; index < 1_000; index++)
        {
            File.WriteAllText(Path.Combine(busyChild, $"payload-{index:D4}.txt"), $"payload-{index}");
        }

        var targetDir = Path.Combine(workspace.Root, "target-dir");
        var moveTask = Task.Run(
            () => SafeFileOps.CopyThenDelete(
                sourceDir,
                targetDir,
                isDirectory: true,
                CancellationToken.None));

        var stagingChildAppeared = await WaitForConditionAsync(
            () => Directory
                .GetDirectories(workspace.Root, ".target-dir.witchdrawer-*.tmp")
                .Any(staging => Directory.Exists(Path.Combine(staging, "busy-child"))),
            TimeSpan.FromSeconds(10));
        Assert.True(stagingChildAppeared, "The cross-volume staging directory was not observed.");

        var lateFile = Path.Combine(sourceDir, "late-arrival.txt");
        File.WriteAllText(lateFile, "must-not-be-lost");

        await Assert.ThrowsAsync<IOException>(() => moveTask);
        Assert.True(File.Exists(lateFile));
        Assert.Equal("must-not-be-lost", File.ReadAllText(lateFile));
        Assert.False(Directory.Exists(targetDir));
        Assert.Empty(Directory.GetDirectories(workspace.Root, "*.witchdrawer-*.tmp"));
        Assert.Empty(Directory.GetDirectories(workspace.Root, "*.witchdrawer-*.moving"));
    }

    [Fact]
    public void CopyThenDelete_File_LeavesNoStagingArtifactsAfterPromotion()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("source.lnk", "shortcut-payload");
        var target = Path.Combine(workspace.Root, "exported.lnk");

        SafeFileOps.CopyThenDelete(source, target, isDirectory: false, CancellationToken.None);

        Assert.False(File.Exists(source));
        Assert.True(File.Exists(target));
        Assert.Equal("shortcut-payload", File.ReadAllText(target));

        var stagingArtifacts = Directory.GetFiles(workspace.Root, "*.witchdrawer-*.tmp");
        Assert.Empty(stagingArtifacts);
    }

    [Fact]
    public async Task CopyThenDelete_FileCancellationBeforePromotion_HidesPartialTargetAndPreservesSource()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("source.txt", "must-survive");
        var target = Path.Combine(workspace.Root, "target.txt");
        using var cancellation = new CancellationTokenSource();
        using var lockStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);

        var moveTask = Task.Run(() => SafeFileOps.CopyThenDelete(
            source, target, isDirectory: false, cancellation.Token));
        var stagingAppeared = await WaitForConditionAsync(
            () => Directory.GetFiles(workspace.Root, ".target.txt.witchdrawer-*.tmp").Length > 0,
            TimeSpan.FromSeconds(10));
        Assert.True(stagingAppeared, "The staged file was not observed before promotion.");
        Assert.False(File.Exists(target));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask);

        Assert.Equal("must-survive", File.ReadAllText(source));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(workspace.Root, ".target.txt.witchdrawer-*.tmp"));
        Assert.Empty(Directory.GetFiles(workspace.Root, ".source.txt.witchdrawer-*.moving"));
    }

    [Fact]
    public async Task CopyThenDelete_FileDestinationCreatedDuringCopy_PreservesBothExistingFiles()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("source.txt", "original");
        var target = Path.Combine(workspace.Root, "target.txt");
        using var lockStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);

        var moveTask = Task.Run(() => SafeFileOps.CopyThenDelete(
            source, target, isDirectory: false, CancellationToken.None));
        var stagingAppeared = await WaitForConditionAsync(
            () => Directory.GetFiles(workspace.Root, ".target.txt.witchdrawer-*.tmp").Length > 0,
            TimeSpan.FromSeconds(10));
        Assert.True(stagingAppeared, "The staged file was not observed before promotion.");
        File.WriteAllText(target, "concurrent");
        lockStream.Dispose();

        await Assert.ThrowsAsync<IOException>(() => moveTask);
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("concurrent", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(workspace.Root, ".target.txt.witchdrawer-*.tmp"));
        Assert.Empty(Directory.GetFiles(workspace.Root, ".source.txt.witchdrawer-*.moving"));
    }

    [Fact]
    public void CopyThenDelete_DirectoryCopyInterruptedByLockedFile_PreservesSourceAndCleansStaging()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.CreateDirectory("source-dir");
        var lockedFile = Path.Combine(source, "locked.txt");
        File.WriteAllText(lockedFile, "payload");
        var target = Path.Combine(workspace.Root, "target-dir");

        using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => SafeFileOps.CopyThenDelete(
                source, target, isDirectory: true, CancellationToken.None));
        }

        Assert.Equal("payload", File.ReadAllText(lockedFile));
        Assert.False(Directory.Exists(target));
        Assert.Empty(Directory.GetDirectories(workspace.Root, ".target-dir.witchdrawer-*.tmp"));
        Assert.Empty(Directory.GetDirectories(workspace.Root, ".source-dir.witchdrawer-*.moving"));
    }

    [Fact]
    public async Task CopyThenDelete_DirectoryMutatedDuringMove_NeverLosesData()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.CreateDirectory("source-dir");
        for (var index = 0; index < 400; index++)
        {
            File.WriteAllText(Path.Combine(source, $"file-{index:D3}.txt"), "payload");
        }

        var target = Path.Combine(workspace.Root, "target-dir");
        var moveTask = Task.Run(() => SafeFileOps.CopyThenDelete(
            source, target, isDirectory: true, CancellationToken.None));

        // Mutate the tree the moment it is moved to the holding path. Depending on timing this
        // either aborts the move before promotion or fails the post-promotion cleanup; both
        // outcomes are safe. If the move finishes before we can interfere, that is safe too.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!moveTask.IsCompleted && DateTime.UtcNow < deadline)
        {
            var heldDuringMove = Directory.GetDirectories(
                workspace.Root, ".source-dir.witchdrawer-*.moving");
            if (heldDuringMove.Length > 0)
            {
                try
                {
                    File.WriteAllText(
                        Path.Combine(heldDuringMove[0], "file-000.txt"), "mutated-payload");
                }
                catch (DirectoryNotFoundException)
                {
                }
                catch (IOException)
                {
                }
            }

            await Task.Delay(1);
        }

        var failure = await Record.ExceptionAsync(() => moveTask);
        var sourceExists = Directory.Exists(source);
        var targetExists = Directory.Exists(target);
        var held = Directory.GetDirectories(workspace.Root, ".source-dir.witchdrawer-*.moving");

        if (failure is null)
        {
            // The mutation never landed: a clean move is also a valid outcome.
            Assert.True(targetExists);
            Assert.False(sourceExists);
            Assert.Empty(held);
            return;
        }

        Assert.IsType<IOException>(failure);
        Assert.NotEqual(sourceExists, targetExists);
        if (sourceExists)
        {
            // Aborted before promotion: the complete tree is back at the original path.
            Assert.Equal(400, Directory.GetFiles(source).Length);
        }
        else
        {
            // Promoted but cleanup failed: destination is complete, the held copy is quarantined.
            Assert.Equal(400, Directory.GetFiles(target).Length);
            Assert.Single(held);
        }
    }

    [Fact]
    public void Move_DirectoryIntoOwnDescendant_IsRejectedWithoutCreatingDestination()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.CreateDirectory("source");
        File.WriteAllText(Path.Combine(source, "payload.txt"), "payload");
        var destination = Path.Combine(source, "child");

        Assert.Throws<InvalidOperationException>(() =>
            SafeFileOps.Move(source, destination, isDirectory: true));

        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(destination));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(source, "payload.txt")));
    }

    [Fact]
    public void Move_ThrowsWhenDestinationExists()
    {
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("source.txt", "hello");
        var target = workspace.WriteFile("target.txt", "existing");

        Assert.Throws<IOException>(() => SafeFileOps.Move(source, target, isDirectory: false));
        Assert.True(File.Exists(source));
        Assert.Equal("existing", File.ReadAllText(target));
    }

    [Fact]
    public void Move_SameVolumeReadOnlyFile_RenamesSourceAway()
    {
        // 同卷 rename 不校验只读位：这条路径本来就不受只读影响。
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("readonly-source.txt", "hello");
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var target = Path.Combine(workspace.Root, "target.txt");
        try
        {
            SafeFileOps.Move(source, target, isDirectory: false);

            Assert.False(File.Exists(source));
            Assert.True(File.Exists(target));
        }
        finally
        {
            if (File.Exists(source))
            {
                File.SetAttributes(source, FileAttributes.Normal);
            }

            if (File.Exists(target))
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public void CopyThenDelete_ReadOnlyFile_RemovesSourceAndKeepsCopyReadOnly()
    {
        // 跨卷回退路径（copy+delete）：File.Copy 保留只读位，而 File.Delete
        // 遇到只读源会抛 UnauthorizedAccessException——删除普通盒子时
        // "Access to the path is denied" 的复现。
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("readonly-source.txt", "payload");
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var target = Path.Combine(workspace.Root, "readonly-target.txt");
        try
        {
            SafeFileOps.CopyThenDelete(source, target, isDirectory: false, CancellationToken.None);

            Assert.False(File.Exists(source));
            Assert.True(File.Exists(target));
            Assert.Equal("payload", File.ReadAllText(target));
            Assert.True((File.GetAttributes(target) & FileAttributes.ReadOnly) != 0);
        }
        finally
        {
            if (File.Exists(source))
            {
                File.SetAttributes(source, FileAttributes.Normal);
            }

            if (File.Exists(target))
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public void CopyThenDelete_DirectoryWithReadOnlyFile_RemovesSourceTree()
    {
        // Directory.Delete(recursive) 遇到树内只读文件同样抛 UnauthorizedAccessException。
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("readonly-dir");
        var innerFile = Path.Combine(sourceDir, "inner.txt");
        File.WriteAllText(innerFile, "inner");
        File.SetAttributes(innerFile, FileAttributes.ReadOnly);
        var targetDir = Path.Combine(workspace.Root, "copied-dir");
        var copiedInner = Path.Combine(targetDir, "inner.txt");
        try
        {
            SafeFileOps.CopyThenDelete(sourceDir, targetDir, isDirectory: true, CancellationToken.None);

            Assert.False(Directory.Exists(sourceDir));
            Assert.True(File.Exists(copiedInner));
            Assert.Equal("inner", File.ReadAllText(copiedInner));
        }
        finally
        {
            if (File.Exists(innerFile))
            {
                File.SetAttributes(innerFile, FileAttributes.Normal);
            }

            if (File.Exists(copiedInner))
            {
                File.SetAttributes(copiedInner, FileAttributes.Normal);
            }
        }
    }

    [Fact]
    public void Move_DirectoryWithLockedFile_PreservesEntireSourceAndRemovesStaging()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("locked-dir");
        var ordinaryFile = Path.Combine(sourceDir, "a.txt");
        var sourceFile = Path.Combine(sourceDir, "locked.txt");
        File.WriteAllText(ordinaryFile, "ordinary-must-survive");
        File.WriteAllText(sourceFile, "must-survive");
        var targetDir = Path.Combine(workspace.Root, "copied-dir");

        using var lockStream = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Throws<IOException>(
            () => SafeFileOps.Move(
                sourceDir,
                targetDir,
                isDirectory: true,
                CancellationToken.None));

        Assert.True(File.Exists(ordinaryFile));
        Assert.Equal("ordinary-must-survive", File.ReadAllText(ordinaryFile));
        Assert.True(File.Exists(sourceFile));
        Assert.Equal("must-survive", File.ReadAllText(sourceFile));
        Assert.False(Directory.Exists(targetDir));
        Assert.Empty(Directory.GetDirectories(workspace.Root, ".copied-dir.witchdrawer-*.tmp"));
        Assert.Empty(Directory.GetDirectories(workspace.Root, ".locked-dir.witchdrawer-*.moving"));
    }

    [Fact]
    public async Task Move_SameVolumeFileInUse_FailsWithoutCopyingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("in-use.txt", "payload");
        var targetDirectory = workspace.CreateDirectory("target");
        var created = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var sentinelSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(targetDirectory);
        watcher.Created += (_, args) =>
        {
            if (args.Name == "sentinel") sentinelSeen.TrySetResult();
            else created.Enqueue(args.Name!);
        };
        watcher.EnableRaisingEvents = true;

        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => SafeFileOps.Move(
                source, Path.Combine(targetDirectory, "in-use.txt"), isDirectory: false));
        }

        // Events arrive in order, so seeing the sentinel proves no copy was started before it.
        File.WriteAllText(Path.Combine(targetDirectory, "sentinel"), string.Empty);
        await sentinelSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(created);
        Assert.Equal("payload", File.ReadAllText(source));
    }

    [Fact]
    public void Move_SameVolumeFileInUse_StopsIfRetryCannotVerifyTheSource()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("brief.txt", "payload");
        var target = Path.Combine(workspace.Root, "moved.txt");
        using var held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var guard = new ChangedSource(held);
        var error = Assert.Throws<IOException>(() => SafeFileOps.Move(source, target, false,
            openRenameSource: _ => guard));
        Assert.Equal("source changed", error.Message);
        Assert.True(guard.Disposed);
        Assert.Equal("payload", File.ReadAllText(source));
        Assert.False(File.Exists(target));
    }

    private sealed class ChangedSource(FileStream held) : WitchDrawer.Core.Abstractions.IRenameSource
    {
        public bool Disposed { get; private set; }
        public bool TryRename(string destinationPath, Action validateBeforeRename)
        {
            held.Dispose(); // A copy fallback here would wrongly consume the now-unlocked source.
            throw new IOException("source changed");
        }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void CopyThenDelete_SourceDeleteFails_RollbackRemovesReadOnlyCopy()
    {
        // 源被占用（无法删除）时回滚必须连只读副本一起清掉，否则目标位置残留重复文件。
        using var workspace = new TempWorkspace();
        var source = workspace.WriteFile("locked-readonly.txt", "payload");
        File.SetAttributes(source, FileAttributes.ReadOnly);
        var target = Path.Combine(workspace.Root, "target.txt");
        try
        {
            using var lockStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);

            Assert.Throws<IOException>(
                () => SafeFileOps.CopyThenDelete(source, target, isDirectory: false, CancellationToken.None));
            Assert.True(File.Exists(source));
            Assert.True((File.GetAttributes(source) & FileAttributes.ReadOnly) != 0);
            Assert.False(File.Exists(target));
        }
        finally
        {
            if (File.Exists(source))
            {
                File.SetAttributes(source, FileAttributes.Normal);
            }

            if (File.Exists(target))
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }
        }
    }

    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "WitchDrawer.SafeFileOps.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string WriteFile(string name, string content)
        {
            var path = Path.Combine(Root, name);
            File.WriteAllText(path, content);
            return path;
        }

        public string CreateDirectory(string name)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<bool> WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(1);
        }

        return condition();
    }

    private static SafeFileHandle OpenDirectoryWithoutDeleteSharing(string path)
    {
        const uint genericRead = 0x80000000;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        var handle = CreateFile(
            path,
            genericRead,
            FileShare.Read | FileShare.Write,
            IntPtr.Zero,
            openExisting,
            backupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Failed to open directory test handle: {path}", error);
        }

        return handle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);
}

public sealed class SafeFileOpsRollbackTests
{
    [Fact]
    public void CopyThenDelete_DirectoryCopyFailure_RemovesPartialDestinationTree()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("source-dir");
        File.WriteAllText(Path.Combine(sourceDir, "root.txt"), "root");
        Directory.CreateDirectory(Path.Combine(sourceDir, "child"));
        File.WriteAllText(Path.Combine(sourceDir, "child", "nested.txt"), "nested");

        // 预置最终目标：操作必须在复制前拒绝它，并保护其中已有内容。
        var targetDir = Path.Combine(workspace.Root, "copied-dir");
        Directory.CreateDirectory(Path.Combine(targetDir, "child"));
        var sentinel = Path.Combine(targetDir, "child", "nested.txt");
        File.WriteAllText(sentinel, "conflict");

        Assert.Throws<IOException>(() =>
            SafeFileOps.CopyThenDelete(sourceDir, targetDir, isDirectory: true, CancellationToken.None));

        Assert.True(Directory.Exists(targetDir));
        Assert.Equal("conflict", File.ReadAllText(sentinel));
        Assert.True(File.Exists(Path.Combine(sourceDir, "root.txt")));
        Assert.True(File.Exists(Path.Combine(sourceDir, "child", "nested.txt")));
    }

    [Fact]
    public void RestoreHeldSource_SourcePathWasRecreated_PreservesBothRecoveryCopies()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = workspace.CreateDirectory("source-dir");
        var heldSourceDir = workspace.CreateDirectory(".source-dir.witchdrawer-test.moving");
        var stagingDir = workspace.CreateDirectory(".target-dir.witchdrawer-test.tmp");
        File.WriteAllText(Path.Combine(sourceDir, "foreign.txt"), "do-not-overwrite");
        File.WriteAllText(Path.Combine(heldSourceDir, "original.txt"), "original");
        File.WriteAllText(Path.Combine(stagingDir, "original.txt"), "original");

        var restored = SafeFileOps.RestoreHeldSourceOrPreserveStaging(
            sourceDir,
            heldSourceDir,
            stagingDir,
            sourceMovedToHolding: true);

        Assert.False(restored);
        Assert.Equal("do-not-overwrite", File.ReadAllText(Path.Combine(sourceDir, "foreign.txt")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(heldSourceDir, "original.txt")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(stagingDir, "original.txt")));
    }

    [Fact]
    public void RestoreHeldSource_HeldPathDisappeared_PreservesVerifiedStagingCopy()
    {
        using var workspace = new TempWorkspace();
        var sourceDir = Path.Combine(workspace.Root, "source-dir");
        var heldSourceDir = Path.Combine(workspace.Root, ".source-dir.witchdrawer-test.moving");
        var stagingDir = workspace.CreateDirectory(".target-dir.witchdrawer-test.tmp");
        var stagedFile = Path.Combine(stagingDir, "original.txt");
        File.WriteAllText(stagedFile, "last-known-complete-copy");

        var restored = SafeFileOps.RestoreHeldSourceOrPreserveStaging(
            sourceDir,
            heldSourceDir,
            stagingDir,
            sourceMovedToHolding: true);

        Assert.False(restored);
        Assert.True(File.Exists(stagedFile));
        Assert.Equal("last-known-complete-copy", File.ReadAllText(stagedFile));
    }

    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "WitchDrawer.SafeFileOps.RollbackTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string CreateDirectory(string name)
        {
            var path = Path.Combine(Root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
