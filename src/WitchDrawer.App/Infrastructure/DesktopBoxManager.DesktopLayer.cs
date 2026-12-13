using System.Windows.Threading;

namespace WitchDrawer.App.Infrastructure;

public sealed partial class DesktopBoxManager
{
    private DesktopLayerCoordinator? _layer;
    internal DesktopLayerCoordinator Layer
    {
        get => _layer ??= new DesktopLayerCoordinator(Dispatcher.CurrentDispatcher, _logger);
        init => _layer = value;
    }

    private void QueueDesktopLayerUpdate() => _layer?.Request();
}
