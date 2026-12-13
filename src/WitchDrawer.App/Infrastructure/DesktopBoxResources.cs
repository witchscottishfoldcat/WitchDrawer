using System.Windows;

namespace WitchDrawer.App.Infrastructure;

/// <summary>Styles and templates are reusable within one WPF UI thread.
/// Keep dynamic brushes and per-box measurements on the owning window and list.</summary>
public sealed class DesktopBoxResources : ResourceDictionary
{
    [ThreadStatic]
    private static ResourceDictionary? _shared;

    public DesktopBoxResources()
    {
        _shared ??= new ResourceDictionary
        {
            Source = new Uri("/WitchDrawer.App;component/Views/Styles/DesktopBoxResources.xaml", UriKind.Relative)
        };
        MergedDictionaries.Add(_shared);
    }
}
