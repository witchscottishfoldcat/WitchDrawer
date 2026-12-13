# WitchDrawer Architecture

## Runtime
- Target runtime: .NET 10 LTS, locked by `global.json`.
- UI: WPF on `net10.0-windows`.
- Persistence: SQLite at `%LocalAppData%\WitchDrawer\witchdrawer.db`.
- User file storage for normal boxes: `%LocalAppData%\WitchDrawer\Boxes\{BoxId}`.

## Layers
- `WitchDrawer.App`: WPF shell, main drawer, quick panel, drag/drop, command binding, and hotkey message handling.
- `WitchDrawer.Core`: `Box`, `DrawerItem`, SQLite repository, import/delete/open orchestration, path validation, and file-name conflict handling.
- `WitchDrawer.Native`: Windows Shell, desktop integration, icon extraction, update/restart process helpers, and global hotkeys.
- `WitchDrawer.PluginSdk` exposes the WPF widget contract to external plugins.

Core defines abstractions for native operations. Native implements them. App composes the concrete services.

## Dependency Direction

App references Core, Native and PluginSdk. Native references Core. Core has no WPF or Native dependency. `App.xaml.cs` composes runtime objects without a DI framework.

## File and storage services

`DrawerService` preserves the public API. It creates a single `FileOperationCoordinator` and shares it across file workflows.

| Responsibility | Implementation |
| --- | --- |
| Box metadata, initial boxes and path repair | `BoxService` |
| Item reads, search and recovery before reads | `BoxQueryService` |
| Imports and batched Windows authorization | `FileImportService` |
| Grid positions, cross-box moves and export | `FileTransferService` |
| Copy and rename | `FileCommandService` |
| Item and box deletion, restore planning | `FileRestoreService` |
| Storage ownership and source validation | `BoxStoragePathResolver` |
| Serialization, durable intent, compensation and crash recovery | `FileOperationCoordinator` |

File workflows queue at the coordinator before dispatch to a worker. The coordinator releases its gate before delivering batched content changes. Recovery uses the same gate so it cannot inspect live staging files. An access denial during import or restore can trigger `IAuthorizedFileMover`. The Windows adapter performs the Shell operation. Core checks each outcome and reconciles the journal even if the Shell reports cancellation.

`DrawerRepository` owns schema setup, migration, and the guarded connection factory. `BoxRepository`, `ItemRepository`, `SearchRepository`, `TodoRepository`, `FileJournalRepository` and `SettingsRepository` share that factory. File journal completion and item updates stay in one transaction.

Commands from a file view carry the box ID observed when the item was selected. Core validates ownership before moving, exporting or restoring a file. Grid writes include the box ID in the SQLite predicate. If a stale row is found, the whole batch rolls back. Todo edits require an active task. Delete commands identify whether they came from the archive or the active list.

## View Model Responsibilities

- `MainViewModel`: navigation, box collection, selection, and file commands.
- `SettingsViewModel`: theme, transparency, auto-hide, and desktop preferences.
- `UpdateViewModel`: update checks, progress, and confirmation events.
- `ArchiveViewModel`: archived todo loading, restore, delete, and undo.
- `MaintenanceViewModel`: data migration and diagnostic log export.
- `UiOperationState`: shared busy state and status text for page operations. Child view models do not reference MainViewModel or the quick panel.

`ArchiveViewModel` builds the source list on a worker. For 256 or more tasks, it also filters and groups a snapshot off the dispatcher, cancelling superseded searches. `PluginsViewModel` indexes catalog and installation records by ID and retains unchanged rows during refresh.

### Desktop widgets

`PluginService` separates catalog transport, package handling and installed state. `PluginRuntime` owns each session lifetime. Settings saves carry a cancellation token and the installed generation, which Core checks under the storage lock. Synchronous widget callbacks over one 120 Hz frame are logged.

`DesktopLayerCoordinator` groups boxes and widgets on the compatibility desktop layer. Shell event bursts schedule at most one trailing repair. On legacy desktops, widget ownership and Show Desktop changes drive repairs. `DesktopAlignment` keeps the previous guide only during a drag. `SnapGeometry` evaluates the nearest eligible line on each axis and merges spans for the same line.

### Startup and WPF resources

`BoxToolbarView` owns the selected-box menus. `LayoutBackupCard` owns backup slot actions. `DesktopTodoPanel` owns scrolling, input and resizing and is instantiated only for a todo box.

Database recovery and the settings read overlap main window construction. Both must finish before the saved language, theme and shortcut are applied. Hidden page bindings default to collapsed until their source resolves. Desktop windows apply their theme before layout and yield to input between construction and display. The desktop task composer creates its text editor on first use.

The startup log measures main-window display and desktop readiness separately. Startup completion includes restoring enabled widgets. The original background timer covers the entire startup. A second timer samples dispatcher availability at input priority after the shell opens. These gaps include scheduling latency and are not render times.

Silent startup registers the global shortcut and Explorer restart hook on a hidden message receiver. The control center loads its XAML on the first restore. The settings page and todo details use LazyPageHost. The box display options are created when their popup first opens.

Desktop startup reads file boxes together. Each window consumes its rows once, and a newer content revision invalidates remaining rows. The UI thread shares desktop styles and templates across windows. Each icon list publishes its own layout measurements as dynamic resources so preset changes stay local to that box. Recycled containers inherit pixel styling and hover behavior from the list. `VirtualizingCanvas` reads item coordinates directly and uses `GridLayoutVersion` to detect changes that leave the extent unchanged.

The main window and desktop box backgrounds use `SurfaceBorder` for solid fills with uniform corner radii. It draws the shadow with a center fill and eight gradient regions, keeping the blur independent of the live content. The shadow follows the fill alpha and surface opacity. Its outer margin ignores pointer input.

The icon cache retains up to 512 entries and an estimated 16 MiB of decoded pixels. It evicts least recently used images first. Recycled rows release their image when the last consumer detaches. Images still being displayed can outlive cache eviction.

### Desktop and dialog state

`DesktopBoxViewModel` forwards the existing bindings to `BoxTodoViewModel` and coordinates the item list. `BoxItemLayout` supplies grid placement rules, `BoxDropGrid` caches drag targets, and `DrawerItemSorter` reads sort metadata on a worker. `BoxSelectionController` owns the pending drag gesture and keyboard selection. `HoverRollUpController` owns delayed expansion and collapse.

`DialogService` opens the themed `ConfirmationWindow` for confirmations, notifications and move authorization. The plugin view model receives `IDialogService` through its constructor. Windows still owns the file picker and UAC prompt. Startup failures retain a system dialog because WPF resources may be unavailable.

## Settings Storage

New settings components depend on `ISettingsStore`. `SettingsService` owns background reads and ordered writes; `SettingsRepository` owns settings SQL. It reuses the main repository's connection factory and migration guard, so settings access cannot bypass the migration lock. Original settings methods on DrawerService and DrawerRepository remain thin compatibility forwarders.

## Content Synchronization

File and todo services share one `BoxChangeNotifier`. Each published change carries a revision and the affected box IDs. A cross-box move publishes source and target together. If cancellation interrupts a batch, changes that already committed still produce one notification. Notification failures cannot turn committed file operations into apparent failures.

`BoxContentSyncCoordinator` dispatches to the WPF UI thread, merges affected box IDs, and refreshes MainViewModel, QuickPanelViewModel, and DesktopBoxManager independently. A failed surface does not block other surfaces. The main window queues changes while busy and replays them afterwards. Refreshes do not publish further changes. The coordinator unsubscribes during shutdown.

The quick panel merges notifications while hidden. On first open or after a change it requests the first 300 rows and a count in one SQLite snapshot. Small collections filter immediately. For larger collections, a cancellable background search uses grid order and compares the displayed name, effective path and box name with ordinal case folding. A new page reuses unchanged view models.

Normal imports reserve names and capacity in chunks of up to 32. The journal transaction commits before the first move. A second transaction records successful moves, with individual retries and compensation after a rollback. Authorization runs once for the denied subset across chunks. Mapping imports only batch reference inserts.

Hidden desktop boxes reload when shown again. `BoxItemsRefresh` serializes desktop reads and records the revision observed before each successful read. The main window tracks the revision and selected box together. A command and its change notification can reuse a read. Manual refreshes always reload, and a commit that occurs during a read still triggers a follow-up.

## Native Adapters

- `IDesktopIntegration` is implemented by `WindowsDesktopIntegration` for startup registry settings and desktop icon visibility.
- `IUpdateInstaller` is implemented by `WindowsUpdateInstaller`. Core downloads, verifies hashes, and extracts packages; Native owns update scripts, helper processes, and elevation.
- `ShellIconExtractor` owns native HICON/HBITMAP extraction and safe handles. App's `ShellIconProvider` copies pixels to frozen WPF images off the UI thread and retains its bounded cache.
- Native owns Windows restart helpers; App owns the decision to restart and the window lifecycle.
- Windows updater and restart regression tests live in `WitchDrawer.Native.Tests`; Core tests do not reference Native.

## Data Flow
- Startup creates app directories, initializes SQLite schema, and creates the default normal and mapping boxes if the database is empty.
- Dragging into a normal box moves the file or folder into that box's storage directory, then persists a `DrawerItem`.
- Dragging into a mapping box stores the original absolute path only. The source file remains untouched.
- Quick panel reloads indexed items from SQLite and filters in memory for fast interactive search.

## File Safety
- Derive every box root from the configured data directory and the box ID. A stale database path cannot redirect writes to another box or to an external folder. If startup cannot safely repair the path, a new write fails before consuming the source.
- Normal-box name conflicts use `name (1).ext`, `name (2).ext`, and so on.
- Delete restores stored items to their original `SourcePath`; if that directory is missing, files fall back to the desktop. Name conflicts use `name (1).ext`, `name (2).ext`, and so on.
- File moves use same-volume rename when possible and fall back to copy-then-delete across volumes.
- Deleting a storage box restores items one-by-one and only removes the box when every restore succeeds.
- Mapping items are removed from SQLite only; their source files are not changed.

## Performance Budget
- UI thread must not perform file IO, SQLite writes, or thumbnail/icon extraction.
- List controls must keep virtualization enabled.
- Quick panel should open from hotkey in under 200 ms for normal MVP-sized indexes.
- Idle CPU should stay near 0%, and idle memory should be kept under 150 MB where practical.

