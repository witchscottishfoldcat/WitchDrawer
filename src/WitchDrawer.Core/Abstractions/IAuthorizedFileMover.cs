namespace WitchDrawer.Core.Abstractions;

public sealed record FileMoveRequest(string SourcePath, string TargetPath);

/// <summary>Requests Windows authorization for a batch of already journaled moves.</summary>
public interface IAuthorizedFileMover
{
    Task MoveAsync(IReadOnlyList<FileMoveRequest> moves, CancellationToken cancellationToken);
}
