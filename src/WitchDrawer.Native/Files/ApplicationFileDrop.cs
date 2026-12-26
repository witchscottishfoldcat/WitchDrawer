using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;

namespace WitchDrawer.Native.Files;

/// <summary>Forwards files to the Shell drop handler of an application icon.</summary>
public static class ApplicationFileDrop
{
    public sealed record Target(string Executable, string? ShortcutHash = null);

    private const uint Copy = 1;
    private const uint LeftButton = 1;
    private static readonly Guid ShellUiObject = new("3981E225-F559-11D3-8E3A-00C04F6837D5");
    private static readonly Guid ShellDataObject = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");

    public static bool IsCandidate(string path) =>
        Path.IsPathFullyQualified(path) && (IsExecutable(path) || IsLink(path));

    private static bool IsExecutable(string path) => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    private static bool IsLink(string path) => path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

    // null means a confirmed non-application. An unreadable shortcut must NOT
    // grant permission to import/move a file onto the underlying box.
    public static Task<Target?> ResolveAsync(string path) =>
        StaShellWorker.RunAsync(() =>
        {
            using var link = OpenShortcut(path);
            return Resolve(path, link);
        });

    private static FileStream? OpenShortcut(string path) =>
        IsCandidate(path) && IsLink(path) ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;

    private static Target? Resolve(string path, FileStream? link)
    {
        if (!IsCandidate(path)) return null;
        var target = link is null ? path : WindowsFileShellActions.ResolveShortcutTarget(path);
        if (!IsExecutable(target) || File.GetAttributes(target).HasFlag(FileAttributes.Directory)) return null;

        // Shell also honors arguments, working directory and other link properties.
        // Inspect and fingerprint the same read-locked version on the STA worker.
        return new Target(target, link is null ? null : Convert.ToHexString(SHA256.HashData(link)));
    }

    public static Task<bool> OpenAsync(string icon, Target preview, string[] files, int screenX, int screenY) =>
        StaShellWorker.RunAsync(() => Open(icon, preview, files, new ScreenPoint(screenX, screenY)));

    private static bool Open(string icon, Target preview, string[] files, ScreenPoint point)
    {
        if (files.Length == 0 || !IsCandidate(icon)) return false;
        foreach (var file in files)
        {
            if (!Path.IsPathFullyQualified(file) || !File.Exists(file)
                || string.Equals(file, icon, StringComparison.OrdinalIgnoreCase)
                || string.Equals(file, preview.Executable, StringComparison.OrdinalIgnoreCase)) return false;
        }

        IShellItem? item = null;
        IDropTarget? target = null;
        IDataObject? data = null;
        Marshal.ThrowExceptionForHR(OleInitialize(0));
        try
        {
            // Recheck the actual destination and keep the shortcut stable through Drop.
            // A folder shortcut also offers IDropTarget and would perform a file operation.
            using var link = OpenShortcut(icon);
            if (Resolve(icon, link) is not { } current || current.ShortcutHash != preview.ShortcutHash ||
                !current.Executable.Equals(preview.Executable, StringComparison.OrdinalIgnoreCase)) return false;

            // Bind to the original link to preserve its arguments and working directory.
            SHCreateItemFromParsingName(icon, 0, typeof(IShellItem).GUID, out item);
            item.BindToHandler(0, ShellUiObject, typeof(IDropTarget).GUID, out target);
            data = CreateDataObject(files);
            uint effect = Copy;
            var hr = target.DragEnter(data, LeftButton, point, ref effect);
            Marshal.ThrowExceptionForHR(hr);
            if (hr != 0 || (effect & Copy) == 0)
            {
                target.DragLeave();
                return false;
            }

            effect = Copy;
            hr = target.Drop(data, 0, point, ref effect);
            Marshal.ThrowExceptionForHR(hr);
            return hr == 0 && (effect & Copy) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
        finally
        {
            if (data is not null) Marshal.ReleaseComObject(data);
            if (target is not null) Marshal.ReleaseComObject(target);
            if (item is not null) Marshal.ReleaseComObject(item);
            OleUninitialize();
        }
    }

    // Build an independent Shell data object on this STA. The incoming WPF/OLE
    // data expires on return from Drop and internal drags carry no CF_HDROP.
    private static IDataObject CreateDataObject(string[] files)
    {
        var ids = new nint[files.Length];
        try
        {
            for (var i = 0; i < files.Length; i++)
                SHParseDisplayName(files[i], 0, out ids[i], 0, out _);
            SHCreateShellItemArrayFromIDLists((uint)ids.Length, ids, out var array);
            try
            {
                array.BindToHandler(0, ShellDataObject, typeof(IDataObject).GUID, out var data);
                return data;
            }
            finally { Marshal.ReleaseComObject(array); }
        }
        finally
        {
            foreach (var id in ids) Marshal.FreeCoTaskMem(id);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ScreenPoint(int X, int Y);

    [DllImport("ole32.dll")]
    private static extern int OleInitialize(nint reserved);

    [DllImport("ole32.dll")]
    private static extern void OleUninitialize();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string name, nint context, in Guid iid, out IShellItem item);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHParseDisplayName(string name, nint context, out nint id, uint mask, out uint attributes);

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateShellItemArrayFromIDLists(uint count, [In] nint[] ids, out IShellItemArray array);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out IDropTarget target);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out IDataObject data);
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter(IDataObject data, uint keys, ScreenPoint point, ref uint effect);
        [PreserveSig] int DragOver(uint keys, ScreenPoint point, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(IDataObject data, uint keys, ScreenPoint point, ref uint effect);
    }
}
