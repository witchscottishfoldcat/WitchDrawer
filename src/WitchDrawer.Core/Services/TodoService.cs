using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;
using WitchDrawer.Core.Storage;

namespace WitchDrawer.Core.Services;

public sealed class TodoService
{
    public const int MaximumTitleLength = 200;
    public static readonly TimeSpan DeleteUndoWindow = TimeSpan.FromSeconds(10);
    private readonly DrawerRepository _repository;
    public BoxChangeNotifier Changes { get; }
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Dictionary<Guid, (TodoItem Item, DateTimeOffset ExpiresAt)> _undoEntries = [];

    public TodoService(DrawerRepository repository, TimeProvider? timeProvider = null, BoxChangeNotifier? changes = null)
    {
        _repository = repository;
        Changes = changes ?? new BoxChangeNotifier();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private Task<T> ExecuteAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var token in _undoEntries.Where(entry => entry.Value.ExpiresAt <= _timeProvider.GetUtcNow()).Select(entry => entry.Key).ToArray())
                    _undoEntries.Remove(token);
                return await operation().ConfigureAwait(false);
            }
            finally { _operationGate.Release(); }
        }, cancellationToken);
    }

    public Task<IReadOnlyList<TodoItem>> GetTodosAsync(Guid boxId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => _repository.GetTodosAsync(boxId, cancellationToken), cancellationToken);

    private static string SortSetting(Guid boxId) => $"TodoSortMode:{boxId:N}";

    private async Task<TodoSortMode> ReadSortModeAsync(Guid boxId, CancellationToken token)
    {
        var value = await _repository.GetSettingAsync(SortSetting(boxId), token);
        return Enum.TryParse<TodoSortMode>(value, out var mode) && Enum.IsDefined(mode)
            ? mode : TodoSortMode.Manual;
    }

    public Task<TodoListSnapshot> GetListAsync(Guid boxId, CancellationToken token = default) =>
        ExecuteAsync(async () => new TodoListSnapshot(await ReadSortModeAsync(boxId, token),
            await _repository.GetTodosAsync(boxId, token)), token);

    public Task SetSortModeAsync(Guid boxId, TodoSortMode mode, CancellationToken token = default) =>
        ExecuteAsync(async () =>
        {
            if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            await RequireTodoBoxAsync(boxId, token);
            await _repository.SetSettingAsync(SortSetting(boxId), mode.ToString(), token);
            Changes.Publish(boxId);
            return true;
        }, token);

    public Task MoveTodoAsync(Guid boxId, Guid itemId, Guid anchorId, bool completed, bool after,
        CancellationToken token = default) => ExecuteAsync(async () =>
    {
        if (await ReadSortModeAsync(boxId, token) != TodoSortMode.Manual)
            throw new InvalidOperationException(Strings.Get("TodoOrderChanged"));
        var changed = await _repository.MoveTodoAsync(boxId, itemId, anchorId, completed, after, token);
        if (changed) Changes.Publish(boxId);
        return changed;
    }, token);

    public Task<IReadOnlyList<TodoItem>> GetArchivedTodosAsync(Guid? boxId = null, CancellationToken cancellationToken = default) =>
        ExecuteAsync(() => _repository.GetArchivedTodosAsync(boxId, cancellationToken), cancellationToken);

    public Task<TodoItem> AddTodoAsync(Guid boxId, string title, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            await RequireTodoBoxAsync(boxId, cancellationToken);
            var normalizedTitle = NormalizeTitle(title);
            var now = _timeProvider.GetUtcNow();
            var todo = new TodoItem(Guid.NewGuid(), boxId, normalizedTitle, false,
                await _repository.GetNextTodoSortOrderAsync(boxId, cancellationToken), now, now);
            await _repository.AddTodoAsync(todo, cancellationToken);
            Changes.Publish(boxId);
            return todo;
        }, cancellationToken);

    public Task<TodoItem> UpdateTitleAsync(Guid todoId, string title, string expectedTitle, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            var normalizedTitle = NormalizeTitle(title);
            var existing = await RequireTodoAsync(todoId, cancellationToken, expectedArchived: false);
            var updatedAt = _timeProvider.GetUtcNow();
            await _repository.UpdateTodoTitleAsync(todoId, normalizedTitle, expectedTitle, updatedAt, cancellationToken);
            Changes.Publish(existing.BoxId);
            return existing with { Title = normalizedTitle, UpdatedAt = updatedAt };
        }, cancellationToken);

    public Task<TodoItem> SetCompletedAsync(Guid todoId, bool isCompleted, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            var existing = await RequireTodoAsync(todoId, cancellationToken, expectedArchived: false);
            if (existing.IsCompleted == isCompleted) return existing;
            var updatedAt = _timeProvider.GetUtcNow();
            DateTimeOffset? completedAt = isCompleted ? updatedAt : null;
            await _repository.UpdateTodoCompletionAsync(todoId, isCompleted, completedAt, updatedAt, cancellationToken);
            Changes.Publish(existing.BoxId);
            return existing with { IsCompleted = isCompleted, CompletedAt = completedAt, UpdatedAt = updatedAt };
        }, cancellationToken);

    public Task DeleteTodoAsync(Guid todoId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            var existing = await _repository.GetTodoAsync(todoId, cancellationToken);
            await _repository.RemoveTodoAsync(todoId, cancellationToken);
            if (existing is not null) Changes.Publish(existing.BoxId);
            return true;
        }, cancellationToken);

    public Task<TodoDeleteUndo> DeleteWithUndoAsync(Guid todoId, CancellationToken cancellationToken = default, bool? expectedArchived = null) =>
        ExecuteAsync(async () =>
        {
            var existing = await RequireTodoAsync(todoId, cancellationToken, expectedArchived);
            await _repository.RemoveTodoAsync(todoId, cancellationToken, existing.IsArchived);
            var undo = new TodoDeleteUndo(Guid.NewGuid(), existing.BoxId, _timeProvider.GetUtcNow() + DeleteUndoWindow);
            _undoEntries.Add(undo.Token, (existing, undo.ExpiresAt));
            Changes.Publish(existing.BoxId);
            return undo;
        }, cancellationToken);

    public Task<TodoItem> UndoDeleteAsync(Guid token, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            if (!_undoEntries.TryGetValue(token, out var entry)) throw new InvalidOperationException(Strings.Get("UndoExpiredOrAlreadyCompleted"));
            await RequireTodoBoxAsync(entry.Item.BoxId, cancellationToken);
            await _repository.AddTodoAsync(entry.Item, cancellationToken);
            _undoEntries.Remove(token);
            Changes.Publish(entry.Item.BoxId);
            return entry.Item;
        }, cancellationToken);

    public Task<int> ArchiveCompletedAsync(Guid boxId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            await RequireTodoBoxAsync(boxId, cancellationToken);
            var count = await _repository.ArchiveCompletedTodosAsync(boxId, _timeProvider.GetUtcNow(), cancellationToken);
            if (count > 0) Changes.Publish(boxId);
            return count;
        }, cancellationToken);

    public Task<TodoItem> RestoreArchivedAsync(Guid todoId, CancellationToken cancellationToken = default) =>
        ExecuteAsync(async () =>
        {
            var existing = await RequireTodoAsync(todoId, cancellationToken);
            if (!existing.IsArchived) return existing;
            var updatedAt = _timeProvider.GetUtcNow();
            await _repository.UpdateTodoArchiveStateAsync(todoId, false, null, updatedAt, cancellationToken);
            Changes.Publish(existing.BoxId);
            return existing with { IsArchived = false, ArchivedAt = null, UpdatedAt = updatedAt };
        }, cancellationToken);

    private async Task RequireTodoBoxAsync(Guid boxId, CancellationToken cancellationToken)
    {
        var box = await _repository.GetBoxAsync(boxId, cancellationToken) ?? throw new InvalidOperationException(Strings.Get("TheTaskBoxDoesNotExistOrWasDeleted"));
        if (box.Type != BoxType.Todo) throw new InvalidOperationException(Strings.Get("OnlyTasksInTaskBoxesCanBeEdited"));
    }
    private async Task<TodoItem> RequireTodoAsync(Guid todoId, CancellationToken cancellationToken, bool? expectedArchived = null)
    {
        var item = await _repository.GetTodoAsync(todoId, cancellationToken)
            ?? throw new InvalidOperationException(Strings.Get("TheTaskDoesNotExistOrWasDeleted"));
        if (expectedArchived.HasValue && item.IsArchived != expectedArchived)
        {
            throw new InvalidOperationException(Strings.Get("TheTaskWasChangedOrDeletedCancelEditingAnd"));
        }

        return item;
    }

    private static string NormalizeTitle(string title)
    {
        var normalized = title?.Trim() ?? string.Empty;
        if (normalized.Length == 0) throw new ArgumentException(Strings.Get("TaskTextCannotBeEmpty"), nameof(title));
        if (normalized.Length > MaximumTitleLength) throw new ArgumentException(Strings.Format("TaskTextCannotExceedCharacters", MaximumTitleLength), nameof(title));
        return normalized;
    }
}
