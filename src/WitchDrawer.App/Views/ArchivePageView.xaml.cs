using System.Windows;
using System.Windows.Controls;
using WitchDrawer.App.Controls;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.Views;

public partial class ArchivePageView : UserControl
{
    public ArchivePageView() => InitializeComponent();

    private void OnChooseSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ArchiveViewModel archive } button) return;
        var menu = new TodoPopupMenu(button) { MinWidth = 160, MaxWidth = 340 };
        AddOption(null, Strings.Get("ArchiveAllSources"));
        foreach (var (id, name) in archive.Sources.OrderBy(pair => pair.Value))
            AddOption(id, name);
        menu.IsOpen = true;

        void AddOption(Guid? id, string name)
        {
            var option = new MenuItem
            {
                Header = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis },
                IsChecked = id == archive.SourceId
            };
            option.Click += (_, _) => archive.SourceId = id;
            menu.Items.Add(option);
        }
    }

    private void OnArchiveActions(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ArchiveRow row } button ||
            DataContext is not ArchiveViewModel archive) return;
        var menu = new TodoPopupMenu(button);
        var delete = new MenuItem
        {
            Header = Strings.Get("DeleteTask"),
            Command = archive.DeleteArchivedTodoCommand,
            CommandParameter = row.Item
        };
        delete.SetResourceReference(ForegroundProperty, "DangerBrush");
        menu.Items.Add(delete);
        menu.IsOpen = true;
    }
}
