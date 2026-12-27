using System.Windows;
using System.Windows.Controls;
using WitchDrawer.App.ViewModels;

namespace WitchDrawer.App.Views;

public partial class PluginsPageView : UserControl
{
    public PluginsPageView() => InitializeComponent();

    private void OnBrowsePlugins(object sender, RoutedEventArgs e)
    {
        CatalogTab.IsSelected = true;
        CatalogTab.Focus();
    }

    private void ShowInstalledSelection(object sender, RoutedEventArgs e)
    {
        if (InstalledList.IsLoaded && InstalledList.SelectedItem is { } selected)
            InstalledList.ScrollIntoView(selected);
    }

    private async void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && DataContext is PluginsViewModel model) await model.LoadAsync();
    }
}
