using System.Windows;
using System.Windows.Controls;
using WitchDrawer.App.Infrastructure;

namespace WitchDrawer.App.Views;

/// <summary>
/// 拖放目标端：DragOver/Leave/Drop 处理、三形态落点预览（网格槽/列表插入线/封面格）与视觉复位。
/// </summary>
public partial class DesktopBoxWindow
{
    private int _noticeVersion;

    private async void ShowFileMoveNotice(string message)
    {
        var version = ++_noticeVersion;
        FileMoveNotice.Text = message;
        FileMoveNotice.Visibility = Visibility.Visible;
        await Task.Delay(TimeSpan.FromSeconds(5));
        if (_noticeVersion == version)
            FileMoveNotice.Visibility = Visibility.Collapsed;
    }

    private void OnDrawerPopupDrag(object sender, DragEventArgs e)
    {
        // The secondary popup owns a separate HWND and has no grid drop slots.
        CancelPendingDragLeaveReset();
        var drop = e.RoutedEvent == DragDrop.PreviewDropEvent;
        if (ViewModel.IsBusy)
        {
            if (drop) _applicationDrop.Reset();
            else _applicationDrop.Invalidate();
        }
        else if (_applicationDrop.TryHandle(e, drop)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
    }

    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        // WPF 切换命中的子控件时只发 Leave + Enter，松手前不一定还有 Over。
        CancelPendingDragLeaveReset();
        CancelPendingHoverRollUp();
        if (ViewModel.IsRolledUp)
        {
            RequestHoverExpand();
        }

        // OLE 拖拽期间 MouseEnter/MouseLeave 不会触发：拖拽悬停也要取消隐藏，
        // 否则拖文件到高度透明的盒上时落点不可见。重复 DragOver 由管理器侧去重。
        if (_autoHideEnabled)
        {
            AutoHideHoverEntered?.Invoke(this, EventArgs.Empty);
        }

        if (ViewModel.IsTodoBox || ViewModel.IsBusy)
        {
            _applicationDrop.Invalidate();
            ViewModel.IsDragOver = false;
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_applicationDrop.TryHandle(e, drop: false))
        {
            ViewModel.HideDragPreview();
            HideMappingListDropIndicator();
            ViewModel.IsDragOver = false;
            return;
        }

        var acceptsDrop = false;
        var showPreview = false;
        if (e.Data.GetDataPresent(InternalDrawerItemDragFormat))
        {
            acceptsDrop = TryGetInternalDragPayload(e.Data, out var payload);
            // 固定模式（硬约束）：盒已满时拒绝拖入。
            if (acceptsDrop && !ViewModel.HasFreeSlotForDrop(
                    payload.SourceBoxId == ViewModel.BoxId ? payload.ItemId : (Guid?)null))
            {
                acceptsDrop = false;
            }

            // 排序模式的落点由排序键决定（盒内拖动为空操作），槽位预览会误导：
            // 只保留盒子高亮，不显示落点框。
            showPreview = acceptsDrop && ViewModel.IsFreeSort;
            e.Effects = acceptsDrop ? DragDropEffects.Move : DragDropEffects.None;
            if (showPreview)
            {
                ShowDropPreview(e, payload);
            }
        }
        else
        {
            var dropEffect = FileDropPolicy.ChooseEffect(ViewModel.Type, e.AllowedEffects);
            acceptsDrop = e.Data.GetDataPresent(DataFormats.FileDrop) && dropEffect != DragDropEffects.None;
            // 固定模式（硬约束）：盒已满时拒绝拖入文件。
            if (acceptsDrop && !ViewModel.HasFreeSlotForDrop())
            {
                acceptsDrop = false;
            }

            showPreview = acceptsDrop && ViewModel.IsFreeSort;
            e.Effects = acceptsDrop ? dropEffect : DragDropEffects.None;
            if (showPreview)
            {
                ShowDropPreview(e, null);
            }
        }

        if (!showPreview)
        {
            ViewModel.HideDragPreview();
            HideMappingListDropIndicator();
        }

        ViewModel.IsDragOver = acceptsDrop;

        e.Handled = true;
    }

    private void OnPreviewDragLeave(object sender, DragEventArgs e)
    {
        ScheduleHoverRollUp();
        // SizeToContent 窗口随拖拽预览在指针下方生长时，OLE 会补发 DragLeave/DragEnter 对
        // （churn）。若在此同步复位，就会出现"复位→下一帧 DragOver 再显示→再复位"的疯狂频闪。
        // 延迟复位由紧跟的 DragEnter 或 DragOver 取消，真正离开/取消时才生效。
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _dragLeaveResetCts, cts);
        previous?.Cancel();
        previous?.Dispose();
        FireAndForget.Run(
                ResetDragVisualStateAfterSettlingAsync(cts),
                ViewModel.Logger,
                $"Failed to reset drag visual state for box {ViewModel.BoxId:N}.");
    }

    private async Task ResetDragVisualStateAfterSettlingAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(90, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!cts.IsCancellationRequested)
        {
            ResetDragVisualState();
        }
    }

    private void CancelPendingDragLeaveReset()
    {
        var cts = Interlocked.Exchange(ref _dragLeaveResetCts, null);
        cts?.Cancel();
        cts?.Dispose();
    }

    private async void OnFilesDropped(object sender, DragEventArgs e)
    {
        if (ViewModel.IsTodoBox || ViewModel.IsBusy)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            ResetDragVisualState();
            return;
        }

        if (!e.Data.GetDataPresent(InternalDrawerItemDragFormat)
            && !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        e.Handled = true;
        try
        {
            if (_applicationDrop.TryHandle(e, drop: true)) return;

            if (e.Data.GetDataPresent(InternalDrawerItemDragFormat))
            {
                if (TryGetInternalDragPayload(e.Data, out var payload))
                {
                    var slot = GetDropSlot(e, payload);
                    if (slot is null)
                    {
                        // 固定模式盒已满：拒绝落放，不标记为内部移动，项目保留在原盒。
                        e.Effects = DragDropEffects.None;
                        return;
                    }

                    e.Effects = DragDropEffects.Move;
                    // Mark synchronously (same object instance, in-process) so the source
                    // box sees it immediately after DoDragDrop returns and treats this as
                    // an internal move/rearrange rather than a move-out to the desktop.
                    payload.WasDroppedInsideWitchDrawer = true;
                    payload.TargetBoxId = ViewModel.BoxId;
                    FireAndForget.Run(
                        CompleteInternalDropAsync(payload, slot.Value),
                        ViewModel.Logger,
                        $"Failed to complete internal drop for box {ViewModel.BoxId:N}.");
                }

                return;
            }

            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                var dropEffect = FileDropPolicy.ChooseEffect(ViewModel.Type, e.AllowedEffects);
                if (paths.Length == 0 || dropEffect == DragDropEffects.None)
                {
                    e.Effects = DragDropEffects.None;
                    return;
                }

                var slot = GetDropSlot(e);
                if (slot is null)
                {
                    // 固定模式盒已满：拒绝导入，文件保持原样。
                    e.Effects = DragDropEffects.None;
                    return;
                }

                e.Effects = dropEffect;
                ResetDragVisualState();
                ResetDragCursor();
                // ImportPathsAsync already reloads the box internally; no extra LoadAsync here.
                var importedIds = await ViewModel.ImportPathsAsync(paths, slot.Value.Column, slot.Value.Row);
                var lastImportedId = importedIds.LastOrDefault();
                var importedItem = lastImportedId != Guid.Empty
                    ? ViewModel.Items.FirstOrDefault(candidate => candidate.Id == lastImportedId)
                    : null;
                if (importedItem is not null)
                {
                    importedItem.ReloadIconIfNeeded();
                    // Only keep keyboard selection while this box actually has focus.
                    // External Explorer drops often leave the window non-activated; a sticky
                    // SelectedItem then cannot be cleared by clicking the desktop.
                    if (IsActive)
                    {
                        _selection.SelectItem(ActiveItemsList, importedItem);
                    }
                    else
                    {
                        ClearItemSelection();
                    }
                }
            }
        }
        finally
        {
            ResetDragVisualState();
            ResetDragCursor();
        }
    }

    private (int Column, int Row)? GetDropSlot(DragEventArgs e, DesktopBoxDragPayload? payload = null)
    {
        var movingItemId = payload?.SourceBoxId == ViewModel.BoxId ? payload.ItemId : (Guid?)null;
        if (ViewModel.IsMappingListMode)
        {
            return (0, GetMappingListDropIndex(e, movingItemId));
        }

        if (ViewModel.IsDrawerCollapsed)
        {
            // The collapsed drawer cover is not the item grid (the IconList is hidden and
            // has zero size), so pointer coordinates cannot select a grid cell. Append
            // after the last item, the same fallback the mapping list view uses.
            return ViewModel.GetListDropSlot(movingItemId);
        }

        var itemList = ActiveItemsList;
        var point = e.GetPosition(itemList);
        var padding = itemList.Padding;
        var rawSlot = ViewModel.GetGridSlot(
            point.X - padding.Left,
            point.Y - padding.Top,
            Math.Max(0, itemList.ActualWidth - padding.Left - padding.Right),
            Math.Max(0, itemList.ActualHeight - padding.Top - padding.Bottom));

        // 固定模式（硬约束）：盒内找不到空位时返回 null，调用方据此拒绝拖放。
        return ViewModel.TryGetAvailableDropSlot(rawSlot.Column, rawSlot.Row, movingItemId, out var slot)
            ? slot
            : null;
    }

    private int GetMappingListDropIndex(DragEventArgs e, Guid? movingItemId)
    {
        var sourceIndex = movingItemId is Guid itemId
            ? ViewModel.GetDropItemIndex(itemId)
            : -1;
        var source = e.OriginalSource as DependencyObject;
        var container = source is null
            ? null
            : ItemsControl.ContainerFromElement(FileList, source) as ListBoxItem;
        if (container is null)
        {
            return ViewModel.Items.Count - (sourceIndex >= 0 ? 1 : 0);
        }

        var hoveredIndex = FileList.ItemContainerGenerator.IndexFromContainer(container);
        var insertAfter = e.GetPosition(container).Y >= container.ActualHeight / 2;
        return CalculateListInsertionIndex(
            ViewModel.Items.Count,
            sourceIndex,
            hoveredIndex,
            insertAfter);
    }

    internal static int CalculateListInsertionIndex(
        int itemCount,
        int sourceIndex,
        int hoveredIndex,
        bool insertAfter)
    {
        itemCount = Math.Max(0, itemCount);
        var hasSource = sourceIndex >= 0 && sourceIndex < itemCount;
        var boundary = Math.Clamp(hoveredIndex, 0, Math.Max(0, itemCount - 1))
            + (insertAfter ? 1 : 0);
        if (hasSource && sourceIndex < boundary)
        {
            boundary--;
        }

        var remainingCount = itemCount - (hasSource ? 1 : 0);
        return Math.Clamp(boundary, 0, remainingCount);
    }

    private void ShowDropPreview(DragEventArgs e, DesktopBoxDragPayload? payload)
    {
        if (ViewModel.IsMappingListMode)
        {
            var movingItemId = payload?.SourceBoxId == ViewModel.BoxId
                ? payload.ItemId
                : (Guid?)null;
            ViewModel.HideDragPreview();
            ShowMappingListDropIndicator(e, movingItemId);
            return;
        }

        HideMappingListDropIndicator();
        if (ViewModel.IsDrawerCollapsed)
        {
            var coverMovingItemId = payload?.SourceBoxId == ViewModel.BoxId ? payload.ItemId : (Guid?)null;
            ShowDrawerCoverDropPreview(coverMovingItemId);
            return;
        }

        var slot = GetDropSlot(e, payload);
        if (slot is null)
        {
            // 固定模式盒已满：不显示落点预览，DragOver 已给出禁止光标。
            ViewModel.HideDragPreview();
            return;
        }

        ViewModel.ShowDragPreview(slot.Value.Column, slot.Value.Row);
    }

    private void ShowMappingListDropIndicator(DragEventArgs e, Guid? movingItemId)
    {
        var insertionIndex = GetMappingListDropIndex(e, movingItemId);
        var sourceIndex = movingItemId is Guid id ? ViewModel.GetDropItemIndex(id) : -1;
        var remainingCount = ViewModel.Items.Count - (sourceIndex >= 0 ? 1 : 0);

        FrameworkElement? boundaryContainer = null;
        var useContainerBottom = false;
        if (remainingCount > 0)
        {
            // Translate the insertion index without copying the entire mapped
            // folder on every OLE DragOver, including repeats in the same row.
            var boundaryIndex = Math.Min(insertionIndex, remainingCount - 1);
            if (sourceIndex >= 0 && boundaryIndex >= sourceIndex) boundaryIndex++;
            boundaryContainer = FileList.ItemContainerGenerator.ContainerFromIndex(boundaryIndex) as FrameworkElement;
            useContainerBottom = insertionIndex >= remainingCount;
        }

        if (boundaryContainer is null)
        {
            var source = e.OriginalSource as DependencyObject;
            var hoveredContainer = source is null
                ? null
                : ItemsControl.ContainerFromElement(FileList, source) as FrameworkElement;
            boundaryContainer = hoveredContainer ?? FileList;
            useContainerBottom = hoveredContainer is not null
                && e.GetPosition(hoveredContainer).Y >= hoveredContainer.ActualHeight / 2;
        }

        MappingListDropOverlay.ShowBoundary(boundaryContainer, useContainerBottom);
    }

    private void HideMappingListDropIndicator()
    {
        MappingListDropOverlay.Visibility = Visibility.Collapsed;
    }

    private void ShowDrawerCoverDropPreview(Guid? movingItemId)
    {
        // Dropped items append after the last item (see GetDropSlot), so the preview
        // frame marks the exact cover cell the item will occupy -- the same
        // "frame == landing spot" contract the normal grid boxes have.
        var insertIndex = ViewModel.GetDropItemCount(movingItemId);
        if (insertIndex >= ViewModel.DrawerCoverCapacity
            || DrawerCoverItems.ActualWidth <= 0
            || DrawerCoverItems.ActualHeight <= 0)
        {
            // The item lands in the overflow popup (or the cover is not measured yet):
            // there is no cover cell to point at, keep just the box highlight.
            ViewModel.HideDragPreview();
            return;
        }

        // FixedCellGridPanel places cells at these fixed steps, rather than
        // dividing a DPI-rounded surface size. The overlay anchors to that panel
        // during arrange, including on the first drag while it was still hidden.
        var cell = CalculateCoverCellRect(insertIndex, ViewModel.DrawerCoverDisplayColumns,
            ViewModel.LayoutSettings.DrawerCoverCellWidth, ViewModel.LayoutSettings.DrawerCoverCellHeight);
        ViewModel.ShowDragPreviewAt(cell.X, cell.Y, cell.Width, cell.Height);
    }

    internal static Rect CalculateCoverCellRect(
        int cellIndex,
        int columns,
        double cellWidth,
        double cellHeight)
    {
        var safeColumns = Math.Max(1, columns);
        cellWidth = double.IsFinite(cellWidth) ? Math.Max(1, cellWidth) : 1;
        cellHeight = double.IsFinite(cellHeight) ? Math.Max(1, cellHeight) : 1;
        var safeIndex = Math.Max(0, cellIndex);
        var cellColumn = safeIndex % safeColumns;
        var cellRow = safeIndex / safeColumns;
        return new Rect(
            cellColumn * cellWidth,
            cellRow * cellHeight,
            cellWidth,
            cellHeight);
    }

    private async Task CompleteInternalDropAsync(DesktopBoxDragPayload payload, (int Column, int Row) slot)
    {
        var moved = false;
        try
        {
            moved = await ViewModel.DropDrawerItemAsync(payload.ItemId, slot.Column, slot.Row, payload.SourceBoxId);
            if (moved)
            {
                MarkDroppedInsideWitchDrawer(payload);
                SelectItem(payload.ItemId);
            }
        }
        finally
        {
            payload.CompleteDrop(moved);
        }
    }

    private void ResetDragVisualState(bool preserveTarget = false)
    {
        // 失焦不代表拖拽结束。保留目标保护，也让已离开的拖拽按时释放。
        if (preserveTarget) _applicationDrop.Invalidate();
        else
        {
            _applicationDrop.Reset();
            CancelPendingDragLeaveReset();
        }
        ViewModel.HideDragPreview();
        HideMappingListDropIndicator();
        ViewModel.IsDragOver = false;

        // 同步自动隐藏的悬停态：指针仍在盒上（如点击触发的全局清理）保持 reveal；
        // 真正拖离或落放后指针不在盒上则恢复隐藏。拖拽中 WPF 不发鼠标事件，
        // 残留的 reveal 会在下一次鼠标移动触发 MouseEnter/Leave 时自行校正。
        if (_autoHideEnabled)
        {
            if (IsMouseOver)
            {
                AutoHideHoverEntered?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                AutoHideHoverLeft?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private static void ResetAllDragVisualStates()
    {
        if (Application.Current is null)
        {
            return;
        }

        foreach (var window in Application.Current.Windows.OfType<DesktopBoxWindow>())
        {
            window.ResetDragVisualState();
        }
    }

}
