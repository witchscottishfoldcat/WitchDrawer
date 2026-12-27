namespace WitchDrawer.Core.Models;

public sealed record FileImportRequest(string Path, int? GridColumn = null, int? GridRow = null);

public sealed record FileImportResult(IReadOnlyList<DrawerItem> Imported, Exception? Failure);
