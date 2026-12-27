using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using WitchDrawer.App.ViewModels;
using WitchDrawer.App.Views;
using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Logging;
using WitchDrawer.Core.Models;
using WitchDrawer.Native.Files;
using DropTarget = WitchDrawer.Native.Files.ApplicationFileDrop.Target;

namespace WitchDrawer.App.Infrastructure;

/// <summary>One transient application drop target per window, independent of box slots.</summary>
internal sealed class ApplicationIconDrop(IAppLogger logger, Action<string> showError)
{
    internal Func<string, Task<DropTarget?>> ResolveShortcut { get; init; } = ApplicationFileDrop.ResolveAsync;
    internal Func<string, DropTarget, string[], int, int, Task<bool>> OpenFiles { get; init; } = ApplicationFileDrop.OpenAsync;

    private enum Route { Blocked, Box, Open }
    private readonly record struct Decision(Route Route, DropTarget? Target = null);
    private sealed record Hover(FrameworkElement Frame, DrawerItemViewModel Item, Guid? DragId, IDataObject Data,
        string[] Files, Task<Decision> Inspection, UIElement Root, Rect Center)
    {
        // Only DragEnter/DragOver commits a decision. An async completion cannot change
        // the effect between the last cursor feedback and button-up.
        public Decision Preview { get; set; }
        public bool Invalidated { get; set; }
        public bool Leaving { get; set; }
    }

    private Hover? _hover;
    private Highlight? _highlight;

    private static bool IsDocument(string path) =>
        !ApplicationFileDrop.IsCandidate(path) && !WindowsFileShellActions.IsShortcut(path);

    internal static string? GetSourcePath(DrawerItem item)
    {
        var path = item.EffectivePath;
        return item.ItemKind == ItemKind.File && !string.IsNullOrWhiteSpace(path) && IsDocument(path)
            ? path : null;
    }

    private static Rect CenterBounds(Size size) =>
        new(size.Width * 0.15, size.Height * 0.15, size.Width * 0.7, size.Height * 0.7);

    internal static bool IsCenter(Size size, Point point) =>
        size.Width > 0 && size.Height > 0 && CenterBounds(size).Contains(point);

    internal static FrameworkElement? FindFrame(DependencyObject? source)
    {
        for (var node = source; node is not null; node = InputTree.GetParent(node))
            if (node is FrameworkElement { Name: "IconBorder" } frame) return frame;
        return null;
    }

    internal bool TryHandle(DragEventArgs e, bool drop)
    {
        // WPF keeps the same data object across child Leave/Enter transitions in
        // one OLE drag. A fresh external drag has no internal DragId. Drop itself
        // may rewrap the COM object, so Commit verifies the actual paths instead.
        if (_hover is { } active)
        {
            active.Leaving = false;
            if (!drop && !ReferenceEquals(active.Data, e.Data)) Reset();
        }

        var frame = FindFrame(e.OriginalSource as DependencyObject);
        var item = frame?.DataContext is DrawerCoverTileViewModel tile
            ? tile.Item : frame?.DataContext as DrawerItemViewModel;
        var candidate = frame is not null && item?.Model.ItemKind == ItemKind.File
            && ApplicationFileDrop.IsCandidate(item.PathLabel) && IsCenter(frame.RenderSize, e.GetPosition(frame));

        if (_hover is { } previous && (!candidate || previous.Invalidated
            || previous.Frame != frame || previous.Item != item))
        {
            // A refresh can recycle the visual under a stationary pointer. Require
            // a new preview outside the old center before accepting another target.
            if (drop || (PresentationSource.FromVisual(previous.Root) is { } source
                && e.OriginalSource is Visual visual && PresentationSource.FromVisual(visual) == source
                && previous.Center.Contains(e.GetPosition(previous.Root))))
            {
                Invalidate();
                return Reject(e, drop);
            }
            Reset();
        }

        if (!candidate || frame is null || item is null) return false;

        DesktopBoxWindow.DesktopBoxDragPayload? payload = null;
        if (e.Data.GetDataPresent(DesktopBoxWindow.InternalDrawerItemDragFormat))
        {
            if (!DesktopBoxWindow.TryGetInternalDragPayload(e.Data, out payload)
                || payload.ItemId == item.Id || payload.FileToOpen is null)
            {
                if (drop && _hover is not null) return Reject(e, true);
                Reset();
                return false;
            }
        }
        else if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            Reset();
            return false;
        }

        if (drop) return Commit(e, payload);

        if (_hover is null || _hover.DragId != payload?.DragId)
        {
            Reset();
            var files = payload?.FileToOpen is { } path ? [path] : ReadFiles(e);
            var root = PresentationSource.FromVisual(frame)?.RootVisual as UIElement ?? frame;
            var bounds = frame.TransformToAncestor(root).TransformBounds(CenterBounds(frame.RenderSize));
            _hover = new Hover(frame, item, payload?.DragId, e.Data, files,
                InspectAsync(item.PathLabel, files, payload is null), root, bounds);
        }

        var hover = _hover;
        hover.Preview = hover.Inspection.IsCompletedSuccessfully ? hover.Inspection.Result : default;
        if (hover.Preview.Route == Route.Box) return false;
        if (hover.Preview.Route != Route.Open || !e.AllowedEffects.HasFlag(DragDropEffects.Copy))
        {
            hover.Preview = default;
            ClearHighlight();
            return Reject(e, false);
        }

        if (_highlight is null && frame.IsVisible) ShowHighlight(hover);
        e.Handled = true;
        e.Effects = DragDropEffects.Copy;
        return true;
    }

    private string[] ReadFiles(DragEventArgs e)
    {
        try
        {
            // Snapshot CF_HDROP only once on entry and check it again at Drop.
            return e.Data.GetData(DataFormats.FileDrop) is string[] paths ? (string[])paths.Clone() : [];
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Could not read application drop.");
            return [];
        }
    }

    private async Task<Decision> InspectAsync(string icon, string[] files, bool external)
    {
        try
        {
            if (files.Length == 0) return default;
            if (external)
            {
                // Keep mixed selections together. No file attributes on the dispatcher.
                if (!IsDocument(files[0]) || await Task.Run(() => files.Any(path =>
                    !IsDocument(path) || File.GetAttributes(path).HasFlag(FileAttributes.Directory))).ConfigureAwait(false))
                    return new(Route.Box);
            }

            var target = WindowsFileShellActions.IsShortcut(icon)
                ? await ResolveShortcut(icon).ConfigureAwait(false) : new DropTarget(icon);
            return target is null ? new(Route.Box) : new(Route.Open, target);
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Could not identify application drop target or files.");
            return default;
        }
    }

    private bool Commit(DragEventArgs e, DesktopBoxWindow.DesktopBoxDragPayload? payload)
    {
        var hover = _hover;
        Reset();
        if (hover is null || hover.DragId != payload?.DragId || hover.Preview.Route == Route.Blocked
            || (payload is null && !hover.Files.SequenceEqual(ReadFiles(e), StringComparer.Ordinal)))
            return Reject(e, true);
        if (hover.Preview.Route == Route.Box) return false;
        if (!e.AllowedEffects.HasFlag(DragDropEffects.Copy)) return Reject(e, true);

        payload?.ConsumeForOpen();
        e.Handled = true;
        e.Effects = DragDropEffects.Copy;
        FireAndForget.Run(OpenAsync(hover, e), logger, "Application drop failed.");
        return true;
    }

    private bool Reject(DragEventArgs e, bool drop)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (drop)
        {
            if (e.Data.GetDataPresent(DesktopBoxWindow.InternalDrawerItemDragFormat)
                && DesktopBoxWindow.TryGetInternalDragPayload(e.Data, out var payload))
                payload.ConsumeForOpen();
            Reset();
            showError(Strings.Get("DropNotConfirmed"));
        }
        return true;
    }

    private async Task OpenAsync(Hover hover, DragEventArgs e)
    {
        try
        {
            var point = hover.Frame.PointToScreen(e.GetPosition(hover.Frame));
            if (await OpenFiles(hover.Item.PathLabel, hover.Preview.Target!, hover.Files, (int)point.X, (int)point.Y))
                return;
        }
        catch (Exception ex) { logger.Error(ex, "Shell rejected the application drop."); }
        showError(Strings.Format("DropOpenFailed", hover.Item.DisplayName));
    }

    private void ShowHighlight(Hover hover)
    {
        // The ScrollViewer clips adorners to the viewport, often just one row high.
        var root = PresentationSource.FromVisual(hover.Frame)?.RootVisual is Window { Content: UIElement content }
            ? content : hover.Frame;
        if (AdornerLayer.GetAdornerLayer(root) is not { } layer) return;
        _highlight = new Highlight(hover.Frame, Strings.Format("DropOpenWith", hover.Item.DisplayName))
            { IsHitTestVisible = false };
        layer.Add(_highlight);
    }

    internal void Leave()
    {
        if (_hover is not { } hover) return;
        // WPF dispatches Leave and Enter synchronously when the hit child changes.
        // Wait for the pair before deciding that the drag actually left the window.
        hover.Leaving = true;
        hover.Root.Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(_hover, hover) && hover.Leaving) Reset();
        });
    }

    internal void Invalidate()
    {
        if (_hover is { } hover) hover.Invalidated = true;
        ClearHighlight();
    }

    internal void Reset()
    {
        _hover = null;
        ClearHighlight();
    }

    private void ClearHighlight()
    {
        if (_highlight?.Parent is AdornerLayer layer) layer.Remove(_highlight);
        _highlight = null;
    }

    private sealed class Highlight(FrameworkElement frame, string message) : Adorner(frame)
    {
        protected override void OnRender(DrawingContext context)
        {
            var accent = frame.TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue;
            context.DrawRoundedRectangle(null, new Pen(accent, 2), new Rect(frame.RenderSize), 6, 6);
            if (Parent is not AdornerLayer layer || layer.ActualWidth < 50) return;
            var origin = TranslatePoint(default, layer);
            var text = new FormattedText(message, Strings.Culture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI, Microsoft YaHei UI"), 12, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                MaxTextWidth = Math.Min(260, layer.ActualWidth - 32),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            var width = text.Width + 12;
            var height = text.Height + 6;
            var x = Math.Clamp(origin.X + (ActualWidth - width) / 2, 10, Math.Max(10, layer.ActualWidth - width - 10)) - origin.X;
            var y = origin.Y >= height + 4 ? -height - 4
                : Math.Min(ActualHeight + 4, layer.ActualHeight - origin.Y - height);
            context.DrawRoundedRectangle(Brushes.DimGray, null, new Rect(x, y, width, height), 4, 4);
            context.DrawText(text, new Point(x + 6, y + 3));
        }
    }
}
