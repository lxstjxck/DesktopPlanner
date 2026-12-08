using System.ComponentModel;
using System.IO;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DesktopPlanner.App;

// The named job outlives the helper while any setup process is still running.
internal static class UpdateInstaller
{
    private static string CurrentUserJobName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $@"Global\DesktopPlanner.SetupProcesses.{identity.User}";
    }
    private const int FileNotFound = 2;

    internal static bool IsRunning(string? jobName = null)
    {
        using var job = OpenJobObject(4, false, jobName ?? CurrentUserJobName());
        if (!job.IsInvalid) return true;
        return Marshal.GetLastWin32Error() != FileNotFound;
    }

    internal static async Task<int> RunAsync(string installer, string[] arguments, Action slow,
        string? jobName = null, TimeSpan? warningAfter = null)
    {
        using var job = CreateJobObject(IntPtr.Zero, jobName ?? CurrentUserJobName());
        var error = Marshal.GetLastWin32Error();
        if (job.IsInvalid || error == 183) throw new Win32Exception(error);

        using var process = StartInJob(job, installer, arguments);
        var warningAt = warningAfter ?? TimeSpan.FromMinutes(2);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var warned = false;
        while (HasProcesses(job))
        {
            if (!warned && timer.Elapsed >= warningAt)
            {
                warned = true;
                slow();
            }
            await Task.Delay(250);
        }

        if (!GetExitCodeProcess(process, out var exitCode)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return unchecked((int)exitCode);
    }

    internal static async Task<bool> RunWithRetryAsync(Func<bool, Task<string?>> attempt, Func<string, bool> askRetry,
        Action<bool> recordDecision)
    {
        var retry = false;
        do
        {
            var error = await attempt(retry);
            if (error is null) return true;
            retry = askRetry(error);
            recordDecision(retry);
        } while (retry);
        return false;
    }

    private static bool HasProcesses(SafeFileHandle job)
    {
        if (!QueryInformationJobObject(job, 1, out var accounting, Marshal.SizeOf<JobAccounting>(), IntPtr.Zero))
        {
            // Once setup starts, a diagnostics error must not release the update gate.
            return true;
        }
        return accounting.ActiveProcesses != 0;
    }

    private static SafeFileHandle StartInJob(SafeFileHandle job, string path, string[] arguments)
    {
        IntPtr size = IntPtr.Zero;
        _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        if (size == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var list = Marshal.AllocHGlobal(size);
        var initialized = false;
        var jobHandle = IntPtr.Zero;
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            initialized = true;
            jobHandle = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobHandle, job.DangerousGetHandle());
            const int jobListAttribute = 0x0002000D;
            if (!UpdateProcThreadAttribute(list, 0, jobListAttribute, jobHandle, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var startup = new ExtendedStartupInfo { Attributes = list };
            startup.Info.Size = Marshal.SizeOf<ExtendedStartupInfo>();
            var command = new StringBuilder(string.Join(" ", arguments.Prepend(path).Select(Quote)));
            const uint extendedStartupInfoPresent = 0x00080000;
            if (!CreateProcess(path, command, IntPtr.Zero, IntPtr.Zero, false,
                    extendedStartupInfoPresent, IntPtr.Zero, Path.GetDirectoryName(path)!, ref startup, out var process))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using var thread = new SafeFileHandle(process.Thread, ownsHandle: true);
            return new SafeFileHandle(process.Process, ownsHandle: true);
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(jobHandle);
            Marshal.FreeHGlobal(list);
        }
    }

    private static string Quote(string value)
    {
        // Setup switches contain only fixed strings and Windows paths, which cannot contain quotes.
        if (value.Contains('"')) throw new ArgumentException("Unexpected quote in setup argument.");
        var trailingSlashes = value.Length - value.TrimEnd('\\').Length;
        return "\"" + value + new string('\\', trailingSlashes) + "\"";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        internal long TotalUserTime, TotalKernelTime, ThisPeriodUserTime, ThisPeriodKernelTime;
        internal uint TotalPageFaults, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        internal int Size;
        internal IntPtr Reserved, Desktop, Title;
        internal int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        internal short ShowWindow, ReservedSize;
        internal IntPtr ReservedBytes, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedStartupInfo
    {
        internal StartupInfo Info;
        internal IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

    [DllImport("kernel32.dll", EntryPoint = "OpenJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenJobObject(uint access, bool inherit, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, out JobAccounting data,
        int length, IntPtr returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size,
        IntPtr previousValue, IntPtr returnedSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string directory,
        ref ExtendedStartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);
}
