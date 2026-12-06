using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TellTail.Agent.Inputs;

/// <summary>
/// Which file an open handle refers to, whatever its name: the volume and file id on Windows, the device and inode on Linux
/// (<c>statx</c>). Null where neither is available; the file input then follows files by path.
/// </summary>
internal static class FileIdentity
{
    private const int AtEmptyPath = 0x1000;
    private const uint StatxIno = 0x100;
    private const int StatxBytes = 256;

    private static readonly Lazy<StatxFunction?> Statx = new(LoadStatx);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int StatxFunction(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buffer);

    /// <summary>Whether this platform has file identities (else files are followed by path).</summary>
    public static bool Supported => OperatingSystem.IsWindows() || (OperatingSystem.IsLinux() && Statx.Value is not null);

    /// <summary>The identity of the file <paramref name="handle"/> is open on, or null when it can't be read.</summary>
    public static string? Get(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            return Windows(handle);
        }

        if (OperatingSystem.IsLinux() && Statx.Value is { } statx)
        {
            var added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                var buffer = new byte[StatxBytes];
                if (statx((int)handle.DangerousGetHandle(), "", AtEmptyPath, StatxIno, buffer) != 0
                    || (MemoryMarshal.Read<uint>(buffer) & StatxIno) == 0)
                {
                    return null;
                }

                // stx_ino at 32, stx_dev_major at 136, stx_dev_minor at 140 (a fixed kernel layout on every architecture).
                var inode = MemoryMarshal.Read<ulong>(buffer.AsSpan(32));
                var major = MemoryMarshal.Read<uint>(buffer.AsSpan(136));
                var minor = MemoryMarshal.Read<uint>(buffer.AsSpan(140));
                return string.Create(CultureInfo.InvariantCulture, $"{major}:{minor}:{inode}");
            }
            finally
            {
                if (added)
                {
                    handle.DangerousRelease();
                }
            }
        }

        return null;
    }

    private static string? Windows(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, out var info, Marshal.SizeOf<FileIdInfo>()))
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{info.VolumeSerialNumber:x16}:{info.FileIdHigh:x16}{info.FileIdLow:x16}");
    }

    private static StatxFunction? LoadStatx()
    {
        foreach (var name in new[] { "libc.so.6", "libc" })
        {
            if (NativeLibrary.TryLoad(name, out var library) && NativeLibrary.TryGetExport(library, "statx", out var statx))
            {
                return Marshal.GetDelegateForFunctionPointer<StatxFunction>(statx);
            }
        }

        return null;
    }

    private const int FileIdInfoClass = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

#pragma warning disable SYSLIB1054 // A blittable out struct: DllImport needs no generated marshalling (or unsafe code).
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileIdInfo info, int size);
#pragma warning restore SYSLIB1054
}
