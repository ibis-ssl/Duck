using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Duck.WindowsReplay
{
    // The test harness assigns its own driver before New Session.
    // No named object and no breakaway permission are provided.
    public sealed class OwnedEdgeJob : IDisposable
    {
        private readonly SafeFileHandle handle;

        public OwnedEdgeJob()
        {
            handle = CreateJobObject(IntPtr.Zero, null);
            if (handle.IsInvalid) throw Error(nameof(CreateJobObject));
        }

        public void Assign(Process process)
        {
            if (!AssignProcessToJobObject(handle, process.SafeHandle))
                throw Error(nameof(AssignProcessToJobObject));
        }

        public bool Contains(Process process)
        {
            if (!IsProcessInJob(process.SafeHandle, handle, out bool result))
                throw Error(nameof(IsProcessInJob));
            return result;
        }

        public uint ActiveProcesses()
        {
            const int basicAccountingInformation = 1;
            if (!QueryInformationJobObject(handle, basicAccountingInformation,
                                          out Accounting result, Marshal.SizeOf<Accounting>(), IntPtr.Zero))
                throw Error(nameof(QueryInformationJobObject));
            return result.ActiveProcesses;
        }

        public void Terminate()
        {
            if (!TerminateJobObject(handle, 1))
                throw Error(nameof(TerminateJobObject));
        }

        public void Dispose() => handle.Dispose();

        private static Win32Exception Error(string operation)
        {
            int error = Marshal.GetLastWin32Error();
            return new Win32Exception(error, operation + " failed with Win32 error " + error);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Accounting
        {
            public long TotalUserTime;
            public long TotalKernelTime;
            public long ThisPeriodTotalUserTime;
            public long ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount;
            public uint TotalProcesses;
            public uint ActiveProcesses;
            public uint TotalTerminatedProcesses;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsProcessInJob(
            SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObject(
            SafeFileHandle job, int informationClass, out Accounting information, int size, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    }
}
