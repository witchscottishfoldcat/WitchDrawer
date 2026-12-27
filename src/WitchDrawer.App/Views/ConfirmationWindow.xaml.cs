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

public partial class ConfirmationWindow : Window
{
    internal ConfirmationWindow(string title, string message, bool canCancel)
        : this(title)
    {
        HeaderIcon.Data = System.Windows.Media.Geometry.Parse(
            "M10,1 A9,9 0 1 1 10,19 A9,9 0 1 1 10,1 M10,9 V14 M10,5.7 V6");
        Message.Text = message;
        MessagePanel.Visibility = Visibility.Visible;
        AllowButton.Content = Strings.Get("OK");
        if (!canCancel)
        {
            CancelButton.Visibility = Visibility.Collapsed;
            AllowButton.IsDefault = true;
            FocusManager.SetFocusedElement(this, AllowButton);
        }
    }

    private ConfirmationWindow(string title)
    {
        InitializeComponent();
        Title = title;
        Loaded += (_, _) => WindowMotion.PopIn(this, 0.985, 130);
    }

    internal ConfirmationWindow(IReadOnlyList<MoveSource> sources, bool fromPublicDesktop)
        : this(Strings.Get("MovePermissionRequired"))
    {
        SourcePanel.Visibility = Visibility.Visible;
        Sources.ItemsSource = sources;
        if (sources.Count > 1) ItemCount.Text = Strings.Format("Items", sources.Count);
        PublicDesktopWarning.Visibility = fromPublicDesktop ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void ShowDetails(string title, string details)
    {
        if (string.IsNullOrWhiteSpace(details)) return;
        DetailsTitle.Text = title;
        Details.Text = details;
        DetailsPanel.Visibility = Visibility.Visible;
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
