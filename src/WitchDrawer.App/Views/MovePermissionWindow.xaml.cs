using System.IO;
using System.Windows;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.Views;

internal sealed record MoveSource(string FullPath)
{
    public string Name { get; } = Path.GetFileName(FullPath);
    public string? Directory { get; } = Path.GetDirectoryName(FullPath);
}

public partial class MovePermissionWindow : Window
{
    internal MovePermissionWindow(IReadOnlyList<MoveSource> sources, bool fromPublicDesktop)
    {
        InitializeComponent();
        Sources.ItemsSource = sources;
        if (sources.Count > 1) ItemCount.Text = Strings.Format("Items", sources.Count);
        PublicDesktopWarning.Visibility = fromPublicDesktop ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => WindowMotion.PopIn(this, 0.985, 130);
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OnAllowMove(object sender, RoutedEventArgs e) => DialogResult = true;
}
