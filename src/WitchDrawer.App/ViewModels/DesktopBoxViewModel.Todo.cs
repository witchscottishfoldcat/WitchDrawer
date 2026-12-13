using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WitchDrawer.Core.Localization;
using System.Globalization;
using System.Windows.Data;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Models;

namespace WitchDrawer.App.ViewModels;

/// <summary>DesktopBoxViewModel 的待办部分：待办项增删改、撤销归档与待办面板尺寸逻辑。</summary>
public sealed partial class DesktopBoxViewModel : ITodoOrdering
{
    public IAsyncRelayCommand AddTodoCommand => _todos.AddTodoCommand;

    public IAsyncRelayCommand<TodoItemViewModel?> ToggleTodoCommand => _todos.ToggleTodoCommand;

    public IAsyncRelayCommand ArchiveCompletedTodosCommand => _todos.ArchiveCompletedTodosCommand;

    public IAsyncRelayCommand<TodoItemViewModel?> DeleteTodoCommand => _todos.DeleteTodoCommand;

    public IAsyncRelayCommand<TodoItemViewModel?> SaveTodoCommand => _todos.SaveTodoCommand;
    public IAsyncRelayCommand UndoDeleteCommand => _todos.UndoDeleteCommand;
    public TodoUndoViewModel Undo => _todos.Undo;
    public bool HasTodos => _todos.HasTodos;

    public string NewTodoTitle { get => _todos.NewTodoTitle; set => _todos.NewTodoTitle = value; }
    public int TodoRemainingCount => _todos.TodoRemainingCount;
    public int TodoCompletedCount => _todos.TodoCompletedCount;
    public TodoSortMode SortMode => _todos.SortMode;
    public bool IsManualOrder => _todos.IsManualOrder;
    public ListCollectionView PendingTodos => _todos.PendingTodos;
    public Task SetSortModeAsync(TodoSortMode mode) => _todos.SetSortModeAsync(mode);
    public Task MoveTodoAsync(TodoItemViewModel source, TodoItemViewModel target, bool after)
        => _todos.MoveTodoAsync(source, target, after);

    private void OnTodoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(e.PropertyName);
        if (e.PropertyName == nameof(HasTodos))
        {
            OnPropertyChanged(nameof(ItemCountLabel));
            OnPropertyChanged(nameof(ShowFileEmptyState));
        }
    }

    public void ResizeTodoPanel(double width, double height)
    {
        if (!IsTodoBox)
        {
            return;
        }

        var normalized = NormalizeTodoPanelSize(width, height);
        SetProperty(ref _todoPanelWidth, normalized.Width, nameof(TodoPanelWidth));
        SetProperty(ref _todoPanelHeight, normalized.Height, nameof(TodoPanelHeight));
    }

    public async Task LoadTodoPanelSizeAsync(StartupSettingsSnapshot? snapshot = null)
    {
        if (!IsTodoBox)
        {
            return;
        }

        try
        {
            var saved = await ReadSettingAsync(GetTodoPanelSizeSettingKey(BoxId), snapshot);
            if (TryParseTodoPanelSize(saved, out var width, out var height))
            {
                ResizeTodoPanel(width, height);
            }
            else
            {
                ResizeTodoPanel(DefaultTodoPanelWidth, DefaultTodoPanelHeight);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to load todo panel size.");
        }
    }

    public async Task<bool> SaveTodoPanelSizeAsync()
    {
        if (!IsTodoBox)
        {
            return true;
        }

        var value = string.Create(
            CultureInfo.InvariantCulture,
            $"{TodoPanelWidth:0.##},{TodoPanelHeight:0.##}");
        try
        {
            await _drawerService.SetSettingAsync(GetTodoPanelSizeSettingKey(BoxId), value);
            return true;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to save todo panel size.");
            StatusText = Strings.Get("CouldNotSaveSize");
            return false;
        }
    }

    internal static string GetTodoPanelSizeSettingKey(Guid boxId) =>
        $"{TodoPanelSizeSettingPrefix}{boxId:N}";

    internal static (double Width, double Height) NormalizeTodoPanelSize(double width, double height)
    {
        var normalizedWidth = double.IsFinite(width) ? width : DefaultTodoPanelWidth;
        var normalizedHeight = double.IsFinite(height) ? height : DefaultTodoPanelHeight;
        return (
            Math.Clamp(normalizedWidth, MinimumTodoPanelWidth, MaximumTodoPanelWidth),
            Math.Clamp(normalizedHeight, MinimumTodoPanelHeight, MaximumTodoPanelHeight));
    }

    internal static bool TryParseTodoPanelSize(string? value, out double width, out double height)
    {
        width = 0;
        height = 0;
        var parts = value?.Split(',', StringSplitOptions.TrimEntries);
        return parts is { Length: 2 }
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out width)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out height)
            && double.IsFinite(width)
            && double.IsFinite(height)
            && width > 0
            && height > 0;
    }
}
