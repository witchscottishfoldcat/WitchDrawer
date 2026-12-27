using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WitchDrawer.App.ViewModels;

namespace WitchDrawer.App.Infrastructure;

/// <summary>One selection and pending gesture shared by the grid, mapping list and cover tiles.</summary>
internal sealed class BoxSelectionController
{
    private Point _origin;
    private DrawerItemViewModel? _pending;
    public DrawerItemViewModel? KeyboardTarget { get; set; }

    public void SelectCover(IEnumerable<DrawerCoverTileViewModel> tiles, DrawerCoverTileViewModel? selected,
        ListBox icons, ListBox files)
    {
        icons.SelectedItem = null;
        files.SelectedItem = null;
        foreach (var tile in tiles)
            tile.IsSelected = ReferenceEquals(tile, selected);
        KeyboardTarget = selected?.Item;
    }

    public void SelectItem(ListBox list, DrawerItemViewModel item)
    {
        list.SelectedItem = item;
        KeyboardTarget = item;
        list.Focus();
    }

    public void BeginDrag(Point origin, DrawerItemViewModel item)
    {
        _origin = origin;
        _pending = item;
    }

    public void CancelDrag() => _pending = null;

    public DrawerItemViewModel? TakeDrag(MouseEventArgs e, IInputElement coordinateSpace, bool allowModifiers)
    {
        if (_pending is null) return null;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            CancelDrag();
            return null;
        }

        var current = e.GetPosition(coordinateSpace);
        if (Math.Abs(current.X - _origin.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _origin.Y) < SystemParameters.MinimumVerticalDragDistance)
            return null;

        // Consume the gesture before OLE starts a nested message loop. Modified grid clicks select only.
        var item = _pending;
        CancelDrag();
        return allowModifiers || Keyboard.Modifiers == ModifierKeys.None ? item : null;
    }
}
