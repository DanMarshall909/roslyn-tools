using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace RoslynTools.Core;

/// <summary>
///     Identifies the state of a file without reading it. Windows moves the change time on every ordinary
///     write, and an edit that puts the modified time back still moves it. An edit through a memory-mapped
///     view does not, so a stamp stands in for the content only of a file that no project uses.
/// </summary>
internal readonly record struct FileStamp(
    ulong Volume,
    UInt128 FileId,
    long Length,
    long ModifiedTime,
    long ChangeTime)
{
    /// <summary>Longer than one step of the Windows clock, so a write after it gets a later change time.</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(50);

    private static readonly string[] FileSystemsWithChangeTime = ["NTFS", "ReFS"];

    /// <summary>
    ///     Reads the stamp, or returns null when the platform, the file system or a network drive does not
    ///     give a change time that can be relied on.
    /// </summary>
    internal static FileStamp? TryRead(string path)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        using var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (!IsLocal(handle)
            || !HasReliableChangeTime(handle)
            || !GetFileInformationByHandleEx(
                handle, BasicInformationClass, out BasicInformation basic, Marshal.SizeOf<BasicInformation>())
            || !GetFileInformationByHandleEx(
                handle, IdInformationClass, out IdInformation id, Marshal.SizeOf<IdInformation>())
            || basic.ChangeTime <= 0)
        {
            return null;
        }

        return new FileStamp(
            id.VolumeSerialNumber,
            new UInt128(id.FileIdHigh, id.FileIdLow),
            RandomAccess.GetLength(handle),
            basic.LastWriteTime,
            basic.ChangeTime);
    }

    /// <summary>True when a write from now on is sure to give a different stamp.</summary>
    internal bool IsSettledAt(DateTime utcNow) => DateTime.FromFileTimeUtc(ChangeTime) < utcNow - SettleTime;

    /// <summary>True when the change time is later, as after the clock was set back.</summary>
    internal bool IsAheadOf(DateTime utc) => DateTime.FromFileTimeUtc(ChangeTime) > utc;

    /// <summary>Only a local file refuses the remote query as invalid. Any other outcome is not trusted.</summary>
    private static bool IsLocal(SafeFileHandle handle) =>
        !GetFileInformationByHandleEx(
            handle,
            RemoteProtocolInformationClass,
            out RemoteProtocolInformation _,
            Marshal.SizeOf<RemoteProtocolInformation>())
        && Marshal.GetLastPInvokeError() == InvalidParameterError;

    private static bool HasReliableChangeTime(SafeFileHandle handle)
    {
        var name = new char[MaximumFileSystemNameLength];
        return GetVolumeInformationByHandleW(
                   handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, name, name.Length)
               && FileSystemsWithChangeTime.Contains(
                   new string(name).TrimEnd('\0'),
                   StringComparer.OrdinalIgnoreCase);
    }

    private const int InvalidParameterError = 87;
    private const int BasicInformationClass = 0;
    private const int RemoteProtocolInformationClass = 13;
    private const int IdInformationClass = 18;
    private const int MaximumFileSystemNameLength = 261;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInformation
    {
        internal ulong VolumeSerialNumber;
        internal ulong FileIdLow;
        internal ulong FileIdHigh;
    }

    /// <summary>Only the size matters: the call fails for a local file.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 116)]
    private struct RemoteProtocolInformation
    {
        internal ushort StructureVersion;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, out BasicInformation information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, out IdInformation information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, out RemoteProtocolInformation information, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(
        SafeFileHandle file,
        IntPtr volumeName,
        int volumeNameSize,
        IntPtr serialNumber,
        IntPtr maximumComponentLength,
        IntPtr flags,
        [Out] char[] fileSystemName,
        int fileSystemNameSize);
}
