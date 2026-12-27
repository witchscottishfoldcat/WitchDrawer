using System.Runtime.InteropServices;
using Microsoft.Win32;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.Native.Files;

public sealed class WindowsAuthorizedFileMover(Func<IReadOnlyList<FileMoveRequest>, bool> confirmSilentMove)
    : IAuthorizedFileMover
{
    private const uint NoConnectedElements = 0x2000;
    private const uint NoErrorUI = 0x0400;
    private const uint ShowElevationPrompt = 0x00040000;
    private const uint EarlyFailure = 0x00100000;
    private const uint AlreadyConfirmedElevation = 0x10000000;
    private const string SystemPolicy = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private static readonly Guid FileOperationClass = new("3AD05575-8857-4850-9277-11B85BDB8E09");
    private static readonly Guid ShellItemInterface = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    public Task MoveAsync(IReadOnlyList<FileMoveRequest> moves, CancellationToken cancellationToken)
        => StaShellWorker.RunAsync(() =>
        {
            var flags = NoConnectedElements | NoErrorUI | ShowElevationPrompt | EarlyFailure;
            if (Registry.GetValue(SystemPolicy, "ConsentPromptBehaviorAdmin", null) is 0)
            {
                // Windows can auto-approve this request. Keep one explicit decision per drop.
                if (!confirmSilentMove(moves))
                    throw new OperationCanceledException(Strings.Get("MoveAuthorizationCanceled"));
                flags |= AlreadyConfirmedElevation;
            }
            var type = Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!;
            var shell = (IFileOperation)Activator.CreateInstance(type)!;
            try
            {
                // Keep the Windows permission prompt. Never accept overwrite or merge prompts automatically.
                shell.SetOperationFlags(flags);
                foreach (var move in moves)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    QueueMove(shell, move);
                }

                cancellationToken.ThrowIfCancellationRequested();
                var result = shell.PerformOperations();
                shell.GetAnyOperationsAborted(out var aborted);
                if (result is unchecked((int)0x800704C7) or unchecked((int)0x80270000)
                    or unchecked((int)0x80004004) || (result >= 0 && aborted))
                    throw new OperationCanceledException(Strings.Get("MoveAuthorizationCanceled"));
                Marshal.ThrowExceptionForHR(result);
                return true;
            }
            finally
            {
                Marshal.ReleaseComObject(shell);
            }
        }, cancellationToken);

    private static void QueueMove(IFileOperation shell, FileMoveRequest move)
    {
        nint source = 0;
        nint destination = 0;
        try
        {
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(
                move.SourcePath, 0, in ShellItemInterface, out source));
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(
                Path.GetDirectoryName(move.TargetPath)!, 0, in ShellItemInterface, out destination));
            shell.MoveItem(source, destination, Path.GetFileName(move.TargetPath), 0);
        }
        finally
        {
            if (destination != 0) Marshal.Release(destination);
            if (source != 0) Marshal.Release(source);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        string path, nint bindContext, in Guid interfaceId, out nint shellItem);

    // IFileOperation vtable order from shobjidl_core.h. Unused slots are never invoked.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(nint sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint properties);
        void SetOwnerWindow(nint window);
        void ApplyPropertiesToItem(nint item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(nint item, nint name, nint sink);
        void RenameItems(nint items, nint name);
        void MoveItem(nint source, nint destination, [MarshalAs(UnmanagedType.LPWStr)] string name, nint sink);
        void MoveItems(nint items, nint destination);
        void CopyItem(nint source, nint destination, nint name, nint sink);
        void CopyItems(nint items, nint destination);
        void DeleteItem(nint item, nint sink);
        void DeleteItems(nint items);
        void NewItem(nint destination, uint attributes, nint name, nint template, nint sink);
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
