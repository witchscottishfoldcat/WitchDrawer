using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WitchDrawer.App.Infrastructure;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.App.Views;

public partial class LayoutBackupCard : UserControl
{
    internal IReadOnlySet<int> RecordedSlots { get; set; } = new HashSet<int>();

    public LayoutBackupCard() => InitializeComponent();

    internal event EventHandler<int>? RecordLayoutBackupRequested;
    internal event EventHandler<int>? RestoreLayoutBackupRequested;
    internal event EventHandler<int>? DeleteLayoutBackupRequested;

    private void OnRecordLayoutBackupClicked(object sender, RoutedEventArgs e)
    {
        if (!TryGetLayoutBackupSlot(sender, out var slot))
        {
            return;
        }

        if (RecordedSlots.Contains(slot))
        {
            var result = DialogService.Shared.Confirm(
                Strings.Format("BackupSlotAlreadyContainsALayoutNNOverwriteIt", slot),
                Strings.Get("OverwriteLayoutBackup"));
            if (!result)
            {
                return;
            }
        }

        RecordLayoutBackupRequested?.Invoke(this, slot);
    }

    private void OnRestoreLayoutBackupClicked(object sender, RoutedEventArgs e)
    {
        if (!TryGetLayoutBackupSlot(sender, out var slot))
        {
            return;
        }

        if (!RecordedSlots.Contains(slot))
        {
            return;
        }

        var result = DialogService.Shared.Confirm(
            Strings.Format("RestoreBackupSlotNNExistingBoxesWillMoveTo", slot),
            Strings.Get("RestoreLayout"));
        if (result)
        {
            RestoreLayoutBackupRequested?.Invoke(this, slot);
        }
    }

    private void OnDeleteLayoutBackupClicked(object sender, RoutedEventArgs e)
    {
        if (!TryGetLayoutBackupSlot(sender, out var slot)
            || !RecordedSlots.Contains(slot))
        {
            return;
        }

        var result = DialogService.Shared.Confirm(
            Strings.Format("DeleteBackupSlotNNTheSavedLayoutInThis", slot),
            Strings.Get("DeleteLayoutBackup"));
        if (result)
        {
            DeleteLayoutBackupRequested?.Invoke(this, slot);
        }
    }

    internal void SetLayoutBackupSlotState(int slot, bool hasBackup)
    {
        var controls = slot switch
        {
            1 => (LayoutBackupSlot1Status, LayoutBackupSlot1RecordButton, LayoutBackupSlot1RestoreButton, LayoutBackupSlot1DeleteButton),
            2 => (LayoutBackupSlot2Status, LayoutBackupSlot2RecordButton, LayoutBackupSlot2RestoreButton, LayoutBackupSlot2DeleteButton),
            3 => (LayoutBackupSlot3Status, LayoutBackupSlot3RecordButton, LayoutBackupSlot3RestoreButton, LayoutBackupSlot3DeleteButton),
            _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, "Layout backup slot must be from 1 to 3.")
        };
        var presentation = GetLayoutBackupSlotPresentation(hasBackup);

        controls.Item1.Text = presentation.StatusText;
        controls.Item1.FontWeight = hasBackup ? FontWeights.SemiBold : FontWeights.Normal;
        controls.Item1.SetResourceReference(
            TextBlock.ForegroundProperty,
            hasBackup ? "AccentBrush" : "TextMutedBrush");
        controls.Item2.Content = presentation.RecordButtonText;
        controls.Item3.Visibility = presentation.CanRestore ? Visibility.Visible : Visibility.Collapsed;
        controls.Item4.Visibility = presentation.CanDelete ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(
            controls.Item2,
            hasBackup
                ? Strings.Format("OverwriteTheLayoutInBackupSlot", slot)
                : Strings.Format("SaveTheCurrentLayoutToBackupSlot", slot));
    }

    private static bool TryGetLayoutBackupSlot(object sender, out int slot)
    {
        slot = 0;
        return sender is FrameworkElement { Tag: string raw }
            && int.TryParse(raw, out slot)
            && slot is >= 1 and <= 3;
    }

    internal static LayoutBackupSlotPresentation GetLayoutBackupSlotPresentation(bool hasBackup) =>
        hasBackup
            ? new LayoutBackupSlotPresentation(Strings.Get("Saved"), Strings.Get("Overwrite"), true, true)
            : new LayoutBackupSlotPresentation(Strings.Get("Empty"), Strings.Get("Save"), false, false);

    internal readonly record struct LayoutBackupSlotPresentation(
        string StatusText,
        string RecordButtonText,
        bool CanRestore,
        bool CanDelete);

}
