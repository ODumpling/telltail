using System.Runtime.InteropServices;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Makes a folder's entries durable: after a file is renamed into a folder (or a folder is created in one), a crash can
/// still lose the entry until the folder itself is flushed (fsync on its descriptor, on Linux and macOS). On Windows the
/// file system journals renames and a folder can't be flushed this way: nothing to do.
/// </summary>
internal static class DurableFolder
{
    private const int ReadOnly = 0;

    // fsync on a folder where the file system doesn't support it (some network file systems): nothing more can be done.
    private const int InvalidArgument = 22;
    private const int NotSupportedLinux = 95;
    private const int NotSupportedMac = 45;

    /// <summary>
    /// Creates <paramref name="folder"/> and any missing parents (with <paramref name="unixMode"/> on Unix), flushing the
    /// entry of each folder it creates in its parent.
    /// </summary>
    /// <exception cref="IOException">A folder couldn't be flushed.</exception>
    public static void CreateDirectory(string folder, UnixFileMode? unixMode = null)
    {
        var created = new List<string>();
        for (var missing = Path.GetFullPath(folder); missing is not null && !Directory.Exists(missing); missing = Path.GetDirectoryName(missing))
        {
            created.Add(missing);
        }

        if (unixMode is { } mode && !OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder, mode);
        }
        else
        {
            Directory.CreateDirectory(folder);
        }

        // Outermost first: each new folder's entry in its parent.
        for (var i = created.Count - 1; i >= 0; i--)
        {
            if (Path.GetDirectoryName(created[i]) is { } parent)
            {
                Flush(parent);
            }
        }
    }

    /// <summary>Flushes <paramref name="folder"/>'s entries to disk.</summary>
    /// <exception cref="IOException">It couldn't be opened or flushed (the file system supports flushing folders).</exception>
    public static void Flush(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        int descriptor;
        try
        {
            descriptor = Open(folder, ReadOnly);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // A C library the runtime can't find by this name (not Linux or macOS): the file contents are flushed regardless.
            return;
        }

        if (descriptor < 0)
        {
            throw new IOException($"Couldn't open the folder {folder} to flush it to disk (error {Marshal.GetLastPInvokeError()}).");
        }

        try
        {
            if (Fsync(descriptor) < 0 && Marshal.GetLastPInvokeError() is var error and not (InvalidArgument or NotSupportedLinux or NotSupportedMac))
            {
                throw new IOException($"Couldn't flush the folder {folder} to disk (error {error}).");
            }
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

#pragma warning disable SYSLIB1054 // Blittable arguments and a UTF-8 path: DllImport needs no generated marshalling (or unsafe code).
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);
#pragma warning restore SYSLIB1054
}
