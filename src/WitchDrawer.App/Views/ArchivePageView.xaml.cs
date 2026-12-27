using System.Windows;
using System.Windows.Controls;
using WitchDrawer.App.Controls;
using WitchDrawer.App.ViewModels;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.Views;

public partial class ArchivePageView : UserControl
{
    public ArchivePageView() => InitializeComponent();

    private void OnDateChanged(object sender, SelectionChangedEventArgs e)
    {
        // One-way selection bindings keep WPF's temporary null on an ItemsSource reset
        // from clearing the displayed period when only the counts change.
        if (sender is not ComboBox { SelectedItem: ArchiveDateOption option, DataContext: ArchiveViewModel archive }) return;
        if (sender == YearFilter) archive.Year = option;
        else if (sender == MonthFilter) archive.Month = option;
        else if (sender == DayFilter) archive.Day = option;
    }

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
        menu.Items.Add(new MenuItem
        {
            Header = Strings.Get("Restore"),
            Command = archive.RestoreArchivedTodoCommand,
            CommandParameter = row.Item
        });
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
