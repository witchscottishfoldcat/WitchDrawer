using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.App.Views;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using DropTarget = WitchDrawer.Native.Files.ApplicationFileDrop.Target;

namespace WitchDrawer.App.Tests;

[Collection("Desktop window ordering")]
public sealed class ApplicationIconDropTests
{
    [Theory]
    [InlineData(15, 15, true)]
    [InlineData(85, 85, true)]
    [InlineData(50, 50, true)]
    [InlineData(14, 50, false)]
    [InlineData(86, 50, false)]
    [InlineData(50, 14, false)]
    [InlineData(50, 86, false)]
    public void CenterLeavesRoomForSortingOnAllFourEdges(int x, int y, bool expected)
    {
        Assert.Equal(expected, ApplicationIconDrop.IsCenter(new Size(100, 100), new Point(x, y)));
    }

    [Fact]
    public void InternalFilesUseCurrentPathAndApplicationReordersStayMoves()
    {
        var item = Item(@"C:\original\document.txt");
        Assert.Equal(item.SourcePath, ApplicationIconDrop.GetSourcePath(item));
        var stored = item with { StoredPath = @"C:\box\document (1).txt" };
        Assert.Equal(stored.StoredPath, ApplicationIconDrop.GetSourcePath(stored));
        Assert.Null(ApplicationIconDrop.GetSourcePath(item with { ItemKind = ItemKind.Directory }));
        Assert.Null(ApplicationIconDrop.GetSourcePath(Item(@"C:\box\app.EXE")));
        Assert.Null(ApplicationIconDrop.GetSourcePath(Item(@"C:\box\app.lnk")));
        Assert.Null(ApplicationIconDrop.GetSourcePath(Item(@"C:\box\site.url")));
    }

    [Fact]
    public async Task IconDropConsumesGestureBeforeOpenEvenOnFailureAndLeavesNextDragUnaffected()
    {
        var item = Item(@"C:\box\one.txt");
        var drag = DesktopBoxWindow.DesktopBoxDragPayload.Create(item.Id, item.BoxId);
        drag.ConsumeForOpen();
        Assert.True(drag.WasDroppedInsideWitchDrawer);
        Assert.True(drag.DropCompletion.IsCompletedSuccessfully);
        Assert.False(await drag.DropCompletion);
        Assert.False(DesktopBoxWindow.ShouldExportItemAfterDrag(false, true, false, drag.WasDroppedInsideWitchDrawer));
        var next = DesktopBoxWindow.DesktopBoxDragPayload.Create(item.Id, item.BoxId);
        Assert.False(DesktopBoxWindow.ConsumeDroppedInsideWitchDrawer(next));
        Assert.True(DesktopBoxWindow.ShouldExportItemAfterDrag(false, true, false, next.WasDroppedInsideWitchDrawer));
    }

    [Fact]
    public void CenterOpensOnlyDocumentsAndEdgesKeepNormalRouting() => DesktopLayerUpdateQueueTests.RunSta(() =>
    {
        using var view = new DropView();
        var drag = view.BeginInternal();
        var center = view.Send();
        Assert.True(center.Handled);
        Assert.Equal(DragDropEffects.Copy, center.Effects);
        Assert.False(drag.WasDroppedInsideWitchDrawer);
        Assert.False(view.Send(x: 1).Handled);
        Assert.False(drag.DropCompletion.IsCompleted);

        view.BeginInternal(null);
        Assert.False(view.Send().Handled);
        Assert.False(view.Send(drop: true).Handled);
        view.BeginInternal();
        Assert.Equal(DragDropEffects.None, view.Send(allowed: DragDropEffects.Move).Effects);
        AssertBlocked(view.Send(drop: true));
        Assert.Empty(view.Opened);
        view.Frame.DataContext = new DrawerItemViewModel(Item(@"C:\doc.txt"));
        Assert.False(view.Send().Handled);
        view.Frame.DataContext = new DrawerItemViewModel(Item(@"C:\dir.exe") with { ItemKind = ItemKind.Directory });
        Assert.False(view.Send().Handled);
        Assert.Null(ApplicationIconDrop.FindFrame(new TextBlock()));
    });

    [Theory]
    [InlineData(@"C:\another.exe", false)]
    [InlineData(@"C:\document.txt", false)]
    [InlineData(@"C:\another.exe", true)]
    [InlineData(@"C:\document.txt", true)]
    public void RecycledTargetDoesNotLaunchOrMove(string newTarget, bool anotherPreview) =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            using var view = new DropView();
            var drag = view.BeginInternal();
            Assert.Equal(DragDropEffects.Copy, view.Send().Effects);
            view.Frame.DataContext = new DrawerItemViewModel(Item(newTarget));
            if (anotherPreview) AssertBlocked(view.Send());
            AssertBlocked(view.Send(drop: true));
            Assert.True(drag.WasDroppedInsideWitchDrawer);
            Assert.True(drag.DropCompletion.IsCompletedSuccessfully);
            Assert.Empty(view.Opened);
        });

    [Fact]
    public void LeavingTheOldIconCenterAllowsSortingAndNewTargets() => DesktopLayerUpdateQueueTests.RunSta(() =>
    {
        using var view = new DropView();
        view.BeginInternal();
        Assert.Equal(DragDropEffects.Copy, view.Send().Effects);
        view.Frame.DataContext = new DrawerItemViewModel(Item(@"C:\another.exe"));
        AssertBlocked(view.Send());
        Assert.False(view.Send(x: 2).Handled);
        Assert.Equal(DragDropEffects.Copy, view.Send().Effects);
        Assert.Equal(DragDropEffects.Copy, view.Send(drop: true).Effects);
        Assert.Equal(@"C:\another.exe", Assert.Single(view.Opened));
    });

    [Fact]
    public void MovingAwayFromOpenPreviewRestoresBoxDropAndClearsOldGesture() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            using var view = new DropView();
            var drag = view.BeginInternal();
            Assert.Equal(DragDropEffects.Copy, view.Send().Effects);
            Assert.False(view.Send(x: 1).Handled);
            Assert.False(view.Send(drop: true, x: 1).Handled);
            Assert.False(drag.WasDroppedInsideWitchDrawer);
            Assert.False(drag.DropCompletion.IsCompleted);
            Assert.Empty(view.Opened);
        });

    [Theory]
    [InlineData(null)]
    [InlineData(@"C:\app.exe")]
    public void ResolutionCannotChangeTheLastPreviewAtButtonUp(string? result) =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            var pending = new TaskCompletionSource<DropTarget?>();
            using var view = new DropView(_ => pending.Task);
            var drag = view.BeginInternal();
            AssertBlocked(view.Send());
            pending.SetResult(result is null ? null : new DropTarget(result));
            AssertBlocked(view.Send(drop: true));
            Assert.True(drag.WasDroppedInsideWitchDrawer);
            Assert.Empty(view.Opened);

            // A new, explicit preview can now use the final resolution.
            view.BeginInternal();
            var preview = view.Send();
            var drop = view.Send(drop: true);
            Assert.Equal(result is not null, preview.Handled);
            Assert.Equal(preview.Handled, drop.Handled);
            Assert.Equal(result is null ? 0 : 1, view.Opened.Count);
        });

    [Fact]
    public void FailedShortcutResolutionAndUnpreviewedDropCannotImport() => DesktopLayerUpdateQueueTests.RunSta(() =>
    {
        using var view = new DropView(_ => Task.FromException<DropTarget?>(new IOException("locked")));
        view.BeginInternal();
        AssertBlocked(view.Send(drop: true));
        view.BeginInternal();
        AssertBlocked(view.Send());
        AssertBlocked(view.Send(drop: true));
        Assert.Empty(view.Opened);
    });

    [Theory]
    [InlineData("other.exe")]
    [InlineData("shortcut.LNK")]
    [InlineData("site.url")]
    [InlineData("directory")]
    public void ExternalNonDocumentsAndMixedSelectionsStayOnBoxRoute(string name) =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            using var view = new DropView();
            var doc = typeof(ApplicationIconDropTests).Assembly.Location;
            var source = name == "directory" ? AppContext.BaseDirectory : Path.Combine(AppContext.BaseDirectory, name);
            foreach (var files in new[] { new[] { source }, new[] { doc, source } })
            {
                view.Data = new DataObject(DataFormats.FileDrop, files);
                Assert.True(SpinWait.SpinUntil(() => !view.Send().Handled, TimeSpan.FromSeconds(3)));
                Assert.False(view.Send(drop: true).Handled);
            }
            Assert.Empty(view.Opened);
        });

    [Fact]
    public void OleChildSwitchAtSamePointKeepsReplacementBlockedAfterLeaveCleanup() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            using var view = new DropView();
            var drag = view.BeginInternal();
            view.EnableOle();
            Assert.Equal(DragDropEffects.Copy, view.Ole("OleDragEnter"));
            view.Frame.DataContext = new DrawerItemViewModel(Item(@"C:\other.txt"));
            view.Frame.Child.IsHitTestVisible = false;
            Assert.Equal(DragDropEffects.None, view.Ole("OleDragOver"));
            Assert.Equal(1, view.Leaves);
            Assert.Equal(2, view.Entries);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(DragDropEffects.None, view.Ole("OleDrop"));
            Assert.True(drag.WasDroppedInsideWitchDrawer);
            Assert.Null(drag.TargetBoxId);
            Assert.Empty(view.Opened);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OleChildSwitchToEdgeAllowsImmediateBoxDrop(bool externalShortcut) =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            using var view = new DropView();
            if (externalShortcut) view.Data = new DataObject(DataFormats.FileDrop, new[] { @"C:\other.lnk" });
            else view.BeginInternal();
            view.EnableOle();
            Assert.Equal(externalShortcut ? DragDropEffects.Move : DragDropEffects.Copy, view.Ole("OleDragEnter"));
            Assert.Equal(DragDropEffects.Move, view.Ole("OleDragOver", 2));
            Assert.Equal(2, view.Entries);
            Assert.Equal(DragDropEffects.Move, view.Ole("OleDrop", 2));
            Assert.Empty(view.Opened);
        });

    [Fact]
    public void OleNewExternalDragBeforeLeaveCleanupUsesOnlySecondFile() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            using var view = new DropView();
            view.EnableOle();
            var second = typeof(ApplicationIconDrop).Assembly.Location;
            foreach (var path in new[] { typeof(ApplicationIconDropTests).Assembly.Location, second })
            {
                view.Data = new DataObject(DataFormats.FileDrop, new[] { path });
                view.Ole("OleDragEnter");
                Assert.True(SpinWait.SpinUntil(() => view.Ole("OleDragOver") == DragDropEffects.Copy,
                    TimeSpan.FromSeconds(3)));
                if (path != second) view.Ole("OleDragLeave");
            }
            Assert.Equal(DragDropEffects.Copy, view.Ole("OleDrop"));
            Assert.Equal(second, Assert.Single(view.OpenedFiles!));
        });

    [Fact]
    public void BusyStateCannotClearTheGuardUnderAStationaryPointer() =>
        DesktopLayerUpdateQueueTests.RunSta(() =>
        {
            using var view = new DropView();
            view.BeginInternal();
            Assert.Equal(DragDropEffects.Copy, view.Send().Effects);
            view.Handler.Invalidate();
            view.Frame.DataContext = new DrawerItemViewModel(Item(@"C:\other.txt"));
            AssertBlocked(view.Send());
            AssertBlocked(view.Send(drop: true));
            Assert.Empty(view.Opened);
        });

    [Fact]
    public void ExternalFilesMustMatchPreviewAndStillSupportMultiplePaths() => DesktopLayerUpdateQueueTests.RunSta(() =>
    {
        using var view = new DropView();
        string[] files = [typeof(ApplicationIconDropTests).Assembly.Location, typeof(ApplicationIconDrop).Assembly.Location];
        view.Data = new DataObject(DataFormats.FileDrop, files);
        Assert.True(SpinWait.SpinUntil(() => view.Send().Effects == DragDropEffects.Copy, TimeSpan.FromSeconds(3)));
        view.Data = new DataObject(DataFormats.FileDrop, new[] { files[1] });
        AssertBlocked(view.Send(drop: true));
        Assert.Empty(view.Opened);
        view.Data = new DataObject(DataFormats.FileDrop, files);
        Assert.True(SpinWait.SpinUntil(() => view.Send().Effects == DragDropEffects.Copy, TimeSpan.FromSeconds(3)));
        Assert.Equal(DragDropEffects.Copy, view.Send(drop: true).Effects);
        Assert.Single(view.Opened);
        Assert.Equal(files, view.OpenedFiles);
    });

    private static void AssertBlocked(DragEventArgs e)
    {
        Assert.True(e.Handled);
        Assert.Equal(DragDropEffects.None, e.Effects);
    }

    private sealed class DropView : IDisposable
    {
        private readonly HwndSource _host = new(new HwndSourceParameters("Drop test", 40, 40) { WindowStyle = 0 });
        private readonly Grid _image = new();
        private readonly ConstructorInfo _ctor = typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        public Border Frame { get; }
        public ApplicationIconDrop Handler { get; }
        public DataObject Data { get; set; } = new();
        public List<string> Opened { get; } = [];
        public string[]? OpenedFiles { get; private set; }
        private object? _ole;
        public int Entries { get; private set; }
        public int Leaves { get; private set; }

        public DropView(Func<string, Task<DropTarget?>>? resolve = null)
        {
            Handler = new ApplicationIconDrop(NullAppLogger.Instance, _ => { })
            {
                ResolveShortcut = resolve ?? (_ => throw new InvalidOperationException()),
                OpenFiles = (_, target, files, _, _) =>
                {
                    Opened.Add(target.Executable);
                    OpenedFiles = files;
                    return Task.FromResult(true);
                }
            };
            var app = Item(resolve is null ? @"C:\app.exe" : @"C:\app.lnk");
            Frame = new Border { Name = "IconBorder", Child = _image, DataContext = new DrawerItemViewModel(app) };
            _host.RootVisual = Frame;
            Frame.Measure(new Size(40, 40));
            Frame.Arrange(new Rect(0, 0, 40, 40));
        }

        public DesktopBoxWindow.DesktopBoxDragPayload BeginInternal(string? path = @"C:\box\document.txt")
        {
            var drag = new DesktopBoxWindow.DesktopBoxDragPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())
                { FileToOpen = path };
            Data = new DataObject();
            Data.SetData(DesktopBoxWindow.InternalDrawerItemDragFormat, drag, false);
            return drag;
        }

        // Exercise WPF hit testing and the actual Leave/Enter vs Over sequence.
        // Directly constructing DragEventArgs cannot reproduce this transition.
        public void EnableOle()
        {
            Frame.AllowDrop = true;
            Frame.Background = Brushes.Transparent;
            _image.Background = Brushes.Transparent;
            _image.Margin = new Thickness(6);
            Frame.UpdateLayout();
            Frame.PreviewDragLeave += (_, _) =>
            {
                Leaves++;
                Handler.Leave();
            };
            Frame.PreviewDragEnter += Preview;
            Frame.PreviewDragOver += Preview;
            Frame.PreviewDrop += Preview;
            var type = typeof(DragDrop).Assembly.GetType("System.Windows.OleDropTarget", throwOnError: true)!;
            _ole = type.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Single().Invoke([_host.Handle]);

            void Preview(object sender, DragEventArgs e)
            {
                if (e.RoutedEvent == DragDrop.PreviewDragEnterEvent) Entries++;
                if (Handler.TryHandle(e, e.RoutedEvent == DragDrop.PreviewDropEvent)) return;
                e.Handled = true;
                e.Effects = DragDropEffects.Move;
            }
        }

        public DragDropEffects Ole(string name, int x = 20)
        {
            var p = Frame.PointToScreen(new Point(x, 20));
            var point = ((long)(int)Math.Round(p.Y) << 32) | (uint)(int)Math.Round(p.X);
            const int allowed = (int)(DragDropEffects.Move | DragDropEffects.Copy);
            object[] args = name switch
            {
                "OleDragLeave" => [],
                "OleDragOver" => [1, point, allowed],
                _ => [Data, name == "OleDrop" ? 0 : 1, point, allowed]
            };
            var method = _ole!.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(m => m.Name.EndsWith("." + name, StringComparison.Ordinal));
            Assert.Equal(0, method.Invoke(_ole, args));
            return args.Length == 0 ? DragDropEffects.None : (DragDropEffects)(int)args[^1];
        }

        public DragEventArgs Send(bool drop = false, int x = 20, DragDropEffects allowed = DragDropEffects.Copy | DragDropEffects.Move)
        {
            var e = (DragEventArgs)_ctor.Invoke([Data, DragDropKeyStates.LeftMouseButton, allowed, _image, new Point(x, 20)]);
            e.RoutedEvent = drop ? DragDrop.PreviewDropEvent : DragDrop.PreviewDragOverEvent;
            e.Source = _image;
            Assert.Equal(Handler.TryHandle(e, drop), e.Handled);
            return e;
        }

        public void Dispose()
        {
            Handler.Reset();
            _host.Dispose();
        }
    }
    private static DrawerItem Item(string path) => new(Guid.NewGuid(), Guid.NewGuid(), "item",
        ItemKind.File, path, null, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
}
