using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WitchDrawer.Core.Abstractions;
using WitchDrawer.Core.Localization;

namespace WitchDrawer.Native.Files;

/// <summary>Keep the original entry alive so that its file ID cannot be recycled during a retry.</summary>
public sealed class WindowsRenameSource : IRenameSource
{
    private const uint DeleteAccess = 0x10000;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileIdInfo = 18;
    private const int FileRenameInfo = 3;
    private readonly string _path;
    private readonly SafeFileHandle _original;

    private WindowsRenameSource(string path, SafeFileHandle original)
        => (_path, _original) = (path, original);

    public static IRenameSource? TryOpen(string path)
    {
        // A metadata-only handle works even when a writer denies data access.
        var handle = Open(path, 0, FileShare.ReadWrite | FileShare.Delete);
        if (!handle.IsInvalid) return new WindowsRenameSource(path, handle);
        handle.Dispose();
        return null;
    }

    public bool TryRename(string destinationPath, Action validateBeforeRename)
    {
        // Exclude competing renames until the verified handle has performed the move.
        using var current = Open(_path, DeleteAccess, FileShare.ReadWrite);
        if (current.IsInvalid) return HandleFailure(Marshal.GetLastPInvokeError());
        if (!GetFileInformationByHandleEx(_original, FileIdInfo, out var before, Marshal.SizeOf<FileId>())
            || !GetFileInformationByHandleEx(current, FileIdInfo, out var now, Marshal.SizeOf<FileId>())
            || before != now || (before.Low == 0 && before.High == 0))
            throw new IOException(Strings.Get("MovePathsChanged"));

        validateBeforeRename();
        // FILE_RENAME_INFO: ReplaceIfExists = false, RootDirectory = NULL, byte count, UTF-16 name.
        var lengthOffset = 2 * IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(int);
        var length = Encoding.Unicode.GetByteCount(destinationPath);
        var buffer = new byte[nameOffset + length + sizeof(char)];
        BitConverter.TryWriteBytes(buffer.AsSpan(lengthOffset), length);
        Encoding.Unicode.GetBytes(destinationPath, buffer.AsSpan(nameOffset));
        return SetFileInformationByHandle(current, FileRenameInfo, buffer, buffer.Length)
            || HandleFailure(Marshal.GetLastPInvokeError());
    }

    private static bool HandleFailure(int error)
    {
        if (error is 32 or 33) return false;
        var cause = new Win32Exception(error);
        throw new IOException(cause.Message, cause);
    }

    public void Dispose() => _original.Dispose();

    private static SafeFileHandle Open(string path, uint access, FileShare share)
        => CreateFileW(path, access, share, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileId(ulong Volume, ulong Low, ulong High);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileId id, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
        byte[] info, int size);
}
