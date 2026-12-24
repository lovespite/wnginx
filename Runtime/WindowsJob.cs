using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wnginx;

// One unnamed, non-inheritable job per service. Closing our last handle also
// terminates descendants, including when the manager itself is terminated.
internal static partial class WindowsJob
{
    public static unsafe SafeFileHandle Create()
    {
        var job = CreateJobObjectW(0, 0);
        if (job.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        const uint JobObjectExtendedLimitInformation = 9;
        const uint KillOnJobClose = 0x2000;
        var limits = new ExtendedLimits { Basic = new() { Flags = KillOnJobClose } };
        if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, in limits, (uint)sizeof(ExtendedLimits)) == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error);
        }
        return job;
    }

    public static void Attach(SafeFileHandle job, Process process)
    {
        if (AssignProcessToJobObject(job, process.SafeHandle) != 0)
            return;

        var error = Marshal.GetLastPInvokeError();
        // A short-lived program can finish before assignment. Still drain
        // its redirected output and surface the actual exit code.
        if (!process.HasExited)
            throw new Win32Exception(error, $"无法将服务加入 Windows 作业对象（错误 {error}）。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int SetInformationJobObject(SafeFileHandle job, uint type, in ExtendedLimits info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
