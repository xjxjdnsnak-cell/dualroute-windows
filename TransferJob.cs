using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DualRoute
{
    // The child waits for its config on stdin. Never release a URL to a child
    // that couldn't be attached. The parent keeps the only job handle.
    internal sealed class TransferJob : IDisposable
    {
        private readonly SafeFileHandle handle;

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct ExtendedLimits64
        {
            [FieldOffset(16)] public uint Flags;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
        private static extern SafeFileHandle CreateJob(IntPtr security, IntPtr name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits64 data, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

        public TransferJob()
        {
            handle = CreateJob(IntPtr.Zero, IntPtr.Zero);
            var limits = new ExtendedLimits64 { Flags = 0x2000 }; // KILL_ON_JOB_CLOSE
            if (handle.IsInvalid || !SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf(typeof(ExtendedLimits64))))
            {
                int code = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(code);
            }
        }

        public void Attach(Process child)
        {
            if (!AssignProcessToJobObject(handle, child.Handle)) throw new Win32Exception();
        }

        public void Dispose() { handle.Dispose(); }
    }
}
