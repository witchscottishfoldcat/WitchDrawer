using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;

namespace WitchDrawer.App;

public partial class MainWindow
{
    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(BoxListDragFormat))
        {
            // Let the sidebar ListBox handle its own reorder drag event.
            e.Handled = false;
            return;
        }

        if (_applicationDrop.TryHandle(e, drop: false)) return;

        if (e.Data.GetDataPresent(InternalDrawerItemDragFormat))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (!ViewModel.CanImportFiles)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? FileDropPolicy.ChooseEffect(ViewModel.SelectedBox?.Model.Type, e.AllowedEffects)
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFilesDropped(object sender, DragEventArgs e)
    {
        if (_applicationDrop.TryHandle(e, drop: true)) return;

        if (e.Data.GetDataPresent(InternalDrawerItemDragFormat))
        {
            e.Handled = true;
            return;
        }

        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (!ViewModel.CanImportFiles)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Handled = true;
        var dropEffect = FileDropPolicy.ChooseEffect(ViewModel.SelectedBox?.Model.Type, e.AllowedEffects);
        e.Effects = dropEffect;
        if (dropEffect == DragDropEffects.None) return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            await ViewModel.ImportPathsAsync(paths);
            var lastItem = ViewModel.Items.LastOrDefault();
            if (lastItem is not null)
            {
                MainItemsList.SelectedItem = lastItem;
                MainItemsList.Focus();
            }
        }
    }

    private async void OnItemsMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.OriginalSource is DependencyObject source)
        {
            var item = ItemsControl.ContainerFromElement((ItemsControl)sender, source) as FrameworkElement;
            if (item?.DataContext is DrawerItemViewModel drawerItem)
            {
                await ViewModel.OpenItemCommand.ExecuteAsync(drawerItem);
            }
        }
    }

    private void OnBoxesSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox listBox && listBox.SelectedItem is not null)
        {
            listBox.ScrollIntoView(listBox.SelectedItem);
            BoxToolbar?.CloseBoxPopups();
            ShowSelectedBoxOverview();
        }
    }

    private void OnBoxesPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(BoxesList, source) is not ListBoxItem)
        {
            return;
        }

        ShowSelectedBoxOverview();
    }

    private void ShowSelectedBoxOverview()
    {
        if (ViewModel.ShowDashboardCommand.CanExecute(null))
        {
            ViewModel.ShowDashboardCommand.Execute(null);
        }
    }

    private void OnBoxesPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _boxDragStart = e.GetPosition(BoxesList);
        _boxDragSource = e.OriginalSource is DependencyObject source
            ? (ItemsControl.ContainerFromElement(BoxesList, source) as ListBoxItem)?.DataContext as BoxViewModel
            : null;
    }

    private void OnBoxesPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || _boxDragStart is null
            || _boxDragSource is null)
        {
            return;
        }

        var current = e.GetPosition(BoxesList);
        if (Math.Abs(current.X - _boxDragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _boxDragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var data = new DataObject(BoxListDragFormat, _boxDragSource.Id.ToString("D"));
        try
        {
            e.Handled = true;
            DragDrop.DoDragDrop(BoxesList, data, DragDropEffects.Move);
        }
        finally
        {
            _boxDragStart = null;
            _boxDragSource = null;
            ClearBoxDropIndicator();
        }
    }

    private void OnBoxesDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(BoxListDragFormat)
            || !TryGetBoxDropTarget(e, out var target, out var insertAfter))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            ClearBoxDropIndicator();
            return;
        }

        if (!ReferenceEquals(_boxDropTarget, target)
            || !string.Equals(
                target.Tag as string,
                insertAfter ? "DropAfter" : "DropBefore",
                StringComparison.Ordinal))
        {
            ClearBoxDropIndicator();
            _boxDropTarget = target;
            target.Tag = insertAfter ? "DropAfter" : "DropBefore";
            BoxesList.ScrollIntoView(target.DataContext);
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private async void OnBoxesDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(BoxListDragFormat)
            || e.Data.GetData(BoxListDragFormat) is not string draggedIdText
            || !Guid.TryParse(draggedIdText, out var draggedId)
            || !TryGetBoxDropTarget(e, out var target, out var insertAfter)
            || target.DataContext is not BoxViewModel targetBox)
        {
            ClearBoxDropIndicator();
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        ClearBoxDropIndicator();
        await ViewModel.ReorderBoxAsync(draggedId, targetBox.Id, insertAfter);
    }

    private bool TryGetBoxDropTarget(
        DragEventArgs e,
        out ListBoxItem target,
        out bool insertAfter)
    {
        var position = e.GetPosition(BoxesList);
        var hit = BoxesList.InputHitTest(position) as DependencyObject;
        var container = hit is null
            ? null
            : ItemsControl.ContainerFromElement(BoxesList, hit) as ListBoxItem;

        if (container is null && BoxesList.Items.Count > 0)
        {
            container = BoxesList.ItemContainerGenerator.ContainerFromIndex(
                BoxesList.Items.Count - 1) as ListBoxItem;
            insertAfter = true;
        }
        else
        {
            insertAfter = container is not null
                && e.GetPosition(container).Y >= container.ActualHeight / 2.0;
        }

        target = container!;
        return container is not null;
    }

    private void ClearBoxDropIndicator()
    {
        if (_boxDropTarget is not null)
        {
            _boxDropTarget.Tag = null;
            _boxDropTarget = null;
        }
    }
}
