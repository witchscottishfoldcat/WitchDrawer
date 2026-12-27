namespace WitchDrawer.Core.Abstractions;

/// <summary>Holds the source identity across a sharing violation. Never rename a replacement.</summary>
public interface IRenameSource : IDisposable
{
    /// <returns>False only if the original entry is still busy.</returns>
    bool TryRename(string destinationPath, Action validateBeforeRename);
}
