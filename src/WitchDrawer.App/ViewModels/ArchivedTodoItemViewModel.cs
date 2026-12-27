using WitchDrawer.Core.Localization;
using WitchDrawer.Core.Models;

namespace WitchDrawer.App.ViewModels;

public sealed class ArchivedTodoItemViewModel : WitchDrawer.App.Localization.LocalizedObservableObject
{
    public ArchivedTodoItemViewModel(TodoItem model, string boxName)
    {
        Model = model;
        LocalTime = (model.ArchivedAt ?? model.UpdatedAt).ToLocalTime();
        BoxName = boxName;
    }

    public TodoItem Model { get; }

    public Guid Id => Model.Id;

    public string Title => Model.Title;

    public string BoxName { get; }

    public DateTimeOffset LocalTime { get; }

    public string ShortTime => LocalTime.ToString("HH:mm", Strings.Culture);
    public string ArchivedTimeLabel => Strings.Format("ArchivedOn", LocalTime);
}
