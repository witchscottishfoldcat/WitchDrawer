using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core.Logging;

namespace WitchDrawer.App.Views;

public partial class BoxToolbarView : UserControl
{
    internal IAppLogger Logger { get; set; } = NullAppLogger.Instance;
    internal event EventHandler<Guid>? ReopenBoxRequested;
    internal event EventHandler<Guid>? RecallBoxToScreenCenterRequested;
    private MainViewModel ViewModel => (MainViewModel)DataContext;

    public BoxToolbarView() => InitializeComponent();

    private void OnOpenBoxDisplaySettings(object sender, RoutedEventArgs e)
    {
        var open = !BoxDisplaySettingsPopup.IsOpen;
        CloseBoxPopups();
        if (open && BoxDisplaySettingsPopup.Child is Border surface)
        {
            var chromeWidth = surface.Padding.Left + surface.Padding.Right + surface.BorderThickness.Left + surface.BorderThickness.Right;
            var chromeHeight = surface.Padding.Top + surface.Padding.Bottom + surface.BorderThickness.Top + surface.BorderThickness.Bottom;
            if (surface.Child is not BoxDisplaySettingsView settings)
            {
                settings = new BoxDisplaySettingsView { Logger = this.Logger };
                surface.Child = settings;
            }
            var expanded = settings.MeasureExpandedSize(surface.Width - chromeWidth);
            BoxSettingsPopupPlacement.Configure(BoxDisplaySettingsPopup, BoxDisplaySettingsButton,
                new Size(surface.Width, expanded.Height + chromeHeight));
        }
        BoxDisplaySettingsPopup.IsOpen = open && ViewModel.SelectedBox is not null;
        e.Handled = true;
    }

    internal void CloseBoxPopups()
    {
        if (!IsInitialized || BoxDisplaySettingsPopup is null) return;
        BoxDisplaySettingsPopup.IsOpen = false;
        DrawerSortPopup.IsOpen = false;
        BoxActionsPopup.IsOpen = false;
        RenameBoxPopup.IsOpen = false;
        DeleteConfirmPopup.IsOpen = false;
        RecallBoxConfirmPopup.IsOpen = false;
    }

    private void OnBoxPopupKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (e.OriginalSource is ComboBox { IsDropDownOpen: true }) return;
        CloseBoxPopups();
        e.Handled = true;
    }

    private void OnOpenDrawerSortMenu(object sender, RoutedEventArgs e)
    {
        var open = !DrawerSortPopup.IsOpen;
        CloseBoxPopups();
        DrawerSortPopup.IsOpen = open;
        e.Handled = true;
    }

    private void OnDrawerSortOptionClicked(object sender, RoutedEventArgs e)
    {
        DrawerSortPopup.IsOpen = false;
    }

    private void OnOpenBoxActionsMenu(object sender, RoutedEventArgs e)
    {
        var open = !BoxActionsPopup.IsOpen;
        CloseBoxPopups();
        BoxActionsPopup.IsOpen = open;
        e.Handled = true;
    }

    private void OnBoxActionMenuItemClicked(object sender, RoutedEventArgs e)
    {
        BoxActionsPopup.IsOpen = false;
    }

    private void OnShowDesktopBoxClicked(object sender, RoutedEventArgs e)
    {
        BoxActionsPopup.IsOpen = false;
        if (ViewModel.SelectedBox is { } box)
        {
            ReopenBoxRequested?.Invoke(this, box.Id);
        }
    }

    private void OnRecallBoxClicked(object sender, RoutedEventArgs e)
    {
        BoxActionsPopup.IsOpen = false;
        RecallBoxConfirmPopup.IsOpen = ViewModel.SelectedBox is not null;
    }

    private void OnCancelRecallBoxClicked(object sender, RoutedEventArgs e)
    {
        RecallBoxConfirmPopup.IsOpen = false;
    }

    private void OnConfirmRecallBoxClicked(object sender, RoutedEventArgs e)
    {
        RecallBoxConfirmPopup.IsOpen = false;
        if (ViewModel.SelectedBox is { } box)
        {
            RecallBoxToScreenCenterRequested?.Invoke(this, box.Id);
        }
    }

    internal void HandleOutsideClick(MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (IsWithinBoxControl(BtnMoreBoxActions, source)
            || IsWithinBoxControl(BoxDisplaySettingsButton, source)
            || IsWithinBoxControl(DrawerSortMenuButton, source)) return;
        foreach (var popup in new[] { BoxDisplaySettingsPopup, BoxActionsPopup, DrawerSortPopup })
        {
            if (popup.IsOpen && IsWithinBoxControl(popup, source)) return;
        }
        BoxActionsPopup.IsOpen = false;
        BoxDisplaySettingsPopup.IsOpen = false;
    }

    internal static bool IsWithinBoxControl(DependencyObject control, DependencyObject source)
    {
        // ComboBox dropdowns have a separate visual root. Follow logical and
        // template ownership as well, so an option click can finish selection
        // before any outside-click handling closes the settings panel.
        var popupContent = (control as Popup)?.Child;
        for (DependencyObject? current = source; current is not null;)
        {
            if (ReferenceEquals(current, control) || ReferenceEquals(current, popupContent)) return true;
            current = LogicalTreeHelper.GetParent(current)
                ?? (current as FrameworkElement)?.TemplatedParent
                ?? InputTree.GetParent(current);
        }
        return false;
    }

    private void OnDeleteBoxClicked(object sender, RoutedEventArgs e)
    {
        BoxActionsPopup.IsOpen = false;
        DeleteConfirmPopup.IsOpen = true;
    }

    private void OnCancelDeleteBoxClicked(object sender, RoutedEventArgs e)
    {
        DeleteConfirmPopup.IsOpen = false;
    }

    private void OnConfirmDeleteBoxClicked(object sender, RoutedEventArgs e)
    {
        DeleteConfirmPopup.IsOpen = false;
        if (ViewModel.DeleteSelectedBoxCommand.CanExecute(null))
        {
            ViewModel.DeleteSelectedBoxCommand.Execute(null);
        }
    }

    private void OnRenameBoxClicked(object sender, RoutedEventArgs e)
    {
        CloseBoxPopups();
        RenameBoxPopup.IsOpen = true;
        TxtRenameBox.Text = ViewModel.SelectedBox?.Name ?? "";

        Dispatcher.InvokeAsync(() =>
        {
            TxtRenameBox.Focus();
            System.Windows.Input.Keyboard.Focus(TxtRenameBox);
            TxtRenameBox.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnRenameBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && sender is System.Windows.Controls.TextBox tb)
        {
            var caret = tb.CaretIndex;
            tb.Text = tb.Text.Insert(caret, " ");
            tb.CaretIndex = caret + 1;
            e.Handled = true;
        }
    }

    private void OnConfirmRenameBoxClicked(object sender, RoutedEventArgs e)
    {
        var newName = TxtRenameBox.Text ?? "";

        RenameBoxPopup.IsOpen = false;
        if (ViewModel.RenameSelectedBoxCommand.CanExecute(newName))
        {
            ViewModel.RenameSelectedBoxCommand.Execute(newName);
        }
    }

    private void OnRenameBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnConfirmRenameBoxClicked(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            RenameBoxPopup.IsOpen = false;
        }
    }
}
