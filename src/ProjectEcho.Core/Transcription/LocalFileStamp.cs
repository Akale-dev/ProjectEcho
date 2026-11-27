using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ProjectEcho.Core.Transcription;

// A path and modification time alone cannot distinguish replaced or backdated files.
// Read identity and NTFS change time from the same write-excluding handle as the data.
internal readonly record struct LocalFileStamp(uint Volume, ulong FileId, long ChangeTime, long Size)
{
    public static LocalFileStamp? Read(FileStream stream)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var drive = new DriveInfo(Path.GetPathRoot(stream.Name)!);
        if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) return null;
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var id) ||
            !GetFileInformationByHandleEx(stream.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()) ||
            basic.ChangeTime <= 0 || (id.IndexHigh == 0 && id.IndexLow == 0)) return null;
        return new(id.Volume, (ulong)id.IndexHigh << 32 | id.IndexLow, basic.ChangeTime, stream.Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public long Created, Accessed, Written, ChangeTime; public uint Attributes; }
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicInfo info, uint size);
}
