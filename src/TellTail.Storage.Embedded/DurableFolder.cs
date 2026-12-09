using System.Runtime.InteropServices;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Makes a folder's entries durable: after a file is renamed into a folder, a crash can still lose the rename until the
/// folder itself is flushed (fsync on its descriptor, on Linux and macOS). On Windows the file system journals renames
/// and a folder can't be flushed this way: nothing to do.
/// </summary>
internal static class DurableFolder
{
    private const int ReadOnly = 0;

    /// <summary>Flushes <paramref name="folder"/>'s entries to disk; best effort (never throws).</summary>
    public static void Flush(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var descriptor = Open(folder, ReadOnly);
            if (descriptor < 0)
            {
                return;
            }

            try
            {
                _ = Fsync(descriptor);
            }
            finally
            {
                _ = Close(descriptor);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // A C library the runtime can't find by this name: the file contents are flushed regardless.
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
