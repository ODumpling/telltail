using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TellTail.Server;

/// <summary>
/// A plugin process and every process it starts, so they can be killed together even after the plugin process itself
/// has exited (when <see cref="Process.Kill(bool)"/> can no longer find its children). Windows: a job object that kills
/// its processes when closed, the process assigned to it right after it starts. Linux: the process starts in a session
/// of its own (through <c>setsid</c>, when installed), and killing kills every process of that session. Elsewhere (or
/// when neither works) only the process tree of a running plugin is killed.
/// </summary>
/// <remarks>
/// When the server itself is killed outright (no chance to stop), the job object closes with it on Windows and its
/// processes die; on Linux nothing tells the plugin (no parent-death signal is set), but its standard input reaches end of
/// file, which ends an SDK plugin (and should end any plugin). Children a plugin started and left running are orphaned.
/// </remarks>
internal sealed class PluginProcessTree : IDisposable
{
    private static readonly string? Setsid = OperatingSystem.IsLinux()
        ? new[] { "/usr/bin/setsid", "/bin/setsid" }.FirstOrDefault(File.Exists)
        : null;

    private readonly SafeWaitHandle? _job;
    private readonly int _session;

    private PluginProcessTree(SafeWaitHandle? job, int session)
    {
        _job = job;
        _session = session;
    }

    /// <summary>Sets <paramref name="info"/> up to start <paramref name="program"/>: through <c>setsid</c> on Linux when it is installed.</summary>
    /// <returns>Whether the process gets a session of its own.</returns>
    public static bool Prepare(ProcessStartInfo info, string program)
    {
        if (Setsid is null)
        {
            info.FileName = program;
            return false;
        }

        // setsid execs the program in the same process (it isn't a process group leader), so the process id is the plugin's.
        info.FileName = Setsid;
        info.ArgumentList.Insert(0, program);
        return true;
    }

    /// <summary>Tracks a started process: on Windows assigns it to a new job; <paramref name="ownSession"/> from <see cref="Prepare"/>.</summary>
    /// <remarks>
    /// Windows: the process runs before it is assigned (<see cref="Process.Start()"/> doesn't start it suspended), so a
    /// child it starts in that first moment isn't in the job and isn't killed with it. Plugins start children (if at all)
    /// after <c>initialize</c>, well after this.
    /// </remarks>
    public static PluginProcessTree Track(Process process, bool ownSession)
    {
        if (OperatingSystem.IsWindows())
        {
            return new PluginProcessTree(CreateJob(process), 0);
        }

        return new PluginProcessTree(null, ownSession ? process.Id : 0);
    }

    /// <summary>Kills every process left of the tree (the plugin process too, if it still runs); never throws.</summary>
    public void Kill()
    {
        try
        {
            if (_job is { IsInvalid: false, IsClosed: false })
            {
                TerminateJobObject(_job, 1);
            }
            else if (_session > 0)
            {
                KillSession(_session);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Kills what is left (closing the job kills its processes).</summary>
    public void Dispose()
    {
        if (_session > 0)
        {
            Kill();
        }

        _job?.Dispose();
    }

    private static SafeWaitHandle? CreateJob(Process process)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var job = new SafeWaitHandle(handle, ownsHandle: true);
        var limits = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref limits, Marshal.SizeOf<JobObjectExtendedLimitInformation>())
            || !AssignProcessToJobObject(job, process.SafeHandle))
        {
            // Not tracked (e.g. the process already exited): only its running tree can be killed.
            job.Dispose();
            return null;
        }

        return job;
    }

    /// <summary>Kills the processes whose session is <paramref name="session"/> (field 6 of <c>/proc/&lt;pid&gt;/stat</c>).</summary>
    private static void KillSession(int session)
    {
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == Environment.ProcessId)
            {
                continue;
            }

            try
            {
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));

                // "pid (comm) state ppid pgrp session …": comm may hold spaces and parentheses, so read after the last ')'.
                var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 3 && int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var sid) && sid == session)
                {
                    using var process = Process.GetProcessById(pid);
                    process.Kill();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Gone meanwhile, or not ours to kill.
            }
        }
    }

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

#pragma warning disable SYSLIB1054 // Blittable arguments: DllImport needs no generated marshalling (or unsafe code).
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr jobAttributes, IntPtr name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeWaitHandle job, int infoClass, ref JobObjectExtendedLimitInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeWaitHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeWaitHandle job, uint exitCode);
#pragma warning restore SYSLIB1054
}
