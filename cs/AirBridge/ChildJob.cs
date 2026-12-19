using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AirBridge;

/// <summary>
/// 把子进程挂进一个"随父进程关闭"的作业对象。
///
/// 起因：AirBridge 被强杀（任务管理器 / 崩溃）时，Dispose 跑不到，
/// 原生采集进程会变成孤儿——继续占着显卡和音频设备，下次启动还会和旧进程抢麦。
/// 作业对象由内核负责：句柄一关（父进程怎么死都算），整组子进程一起收掉。
/// </summary>
internal static class ChildJob
{
    static IntPtr _job;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateJobObject(IntPtr attrs, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, int len);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemory;
        public UIntPtr PeakJobMemory;
    }

    const int ExtendedLimitInformation = 9;
    const uint KillOnJobClose = 0x2000;

    public static void Attach(Process p)
    {
        if (p == null) return;
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObject(IntPtr.Zero, null);
                if (_job == IntPtr.Zero) return;
                var info = new ExtendedLimits();
                info.Basic.LimitFlags = KillOnJobClose;
                int size = Marshal.SizeOf(info);
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, buf, false);
                    SetInformationJobObject(_job, ExtendedLimitInformation, buf, size);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            AssignProcessToJobObject(_job, p.Handle);
        }
        catch { }
    }
}
