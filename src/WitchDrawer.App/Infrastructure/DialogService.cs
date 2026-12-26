using System.Windows;
using Microsoft.Win32;
using WitchDrawer.App.Views;
using WitchDrawer.Core.Abstractions;

namespace WitchDrawer.App.Infrastructure;

internal interface IDialogService
{
    bool Confirm(string message, string title);
    string? SelectPluginPackage();
}

internal sealed class DialogService : IDialogService
{
    public static DialogService Shared { get; } = new();

    public bool Confirm(string message, string title)
        => Show(new ConfirmationWindow(title, message, canCancel: true), Application.Current.MainWindow);

    public bool ConfirmWithDetails(string message, string title, string detailsTitle, string details)
    {
        var dialog = new ConfirmationWindow(title, message, canCancel: true);
        dialog.ShowDetails(detailsTitle, details);
        return Show(dialog, Application.Current.MainWindow);
    }

    public void Notify(string message, string title, Window? owner = null)
        => Show(new ConfirmationWindow(title, message, canCancel: false), owner ?? Application.Current.MainWindow);

    public bool ConfirmMove(IReadOnlyList<FileMoveRequest> moves)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        var sources = moves.Select(move => new MoveSource(move.SourcePath)).ToArray();
        var fromPublicDesktop = sources.Any(source =>
            string.Equals(source.Directory, desktop, StringComparison.OrdinalIgnoreCase));
        var owner = Application.Current.MainWindow;
        return Show(new ConfirmationWindow(sources, fromPublicDesktop), owner is { IsActive: true } ? owner : null);
    }

    public string? SelectPluginPackage()
    {
        var dialog = new OpenFileDialog { Filter = "WitchDrawer plugin (*.zip)|*.zip", CheckFileExists = true };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    private static bool Show(Window dialog, Window? owner)
    {
        if (owner is { IsVisible: true, WindowState: not WindowState.Minimized })
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        return dialog.ShowDialog() == true;
    }
}
