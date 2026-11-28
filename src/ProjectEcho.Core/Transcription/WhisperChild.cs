using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ProjectEcho.Core.Transcription;

/// <summary>Starts only the selected ASR executable in an owned Windows job, with its own standard streams.</summary>
internal sealed class WhisperChild(Process process, StreamReader output, StreamReader error, SafeFileHandle? job) : IDisposable
{
    public Process Process { get; } = process;
    public StreamReader Output { get; } = output;
    public StreamReader Error { get; } = error;

    public static WhisperChild Start(ProcessStartInfo start)
    {
        if (!OperatingSystem.IsWindows())
        {
            var child = System.Diagnostics.Process.Start(start) ?? throw new IOException("本地转写进程未启动。");
            return new(child, child.StandardOutput, child.StandardError, null);
        }
        lock (LocalProcessStart.InheritanceGate) return StartWindows(start);
    }

    private static WhisperChild StartWindows(ProcessStartInfo start)
    {
        var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) { var ex = new Win32Exception(); job.Dispose(); throw ex; }
        AnonymousPipeServerStream? stdout = null, stderr = null;
        try
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()));
            stdout = new(PipeDirection.In, HandleInheritability.Inheritable);
            stderr = new(PipeDirection.In, HandleInheritability.Inheritable);
            using var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            Process child;
            try { child = Launch(start, job, stdin.ClientSafePipeHandle, stdout.ClientSafePipeHandle, stderr.ClientSafePipeHandle); }
            finally { stdin.DisposeLocalCopyOfClientHandle(); }
            stdout.DisposeLocalCopyOfClientHandle(); stderr.DisposeLocalCopyOfClientHandle();
            return new(child, new StreamReader(stdout, Encoding.UTF8), new StreamReader(stderr, Encoding.UTF8), job);
        }
        catch
        {
            job.Dispose();
            stdout?.DisposeLocalCopyOfClientHandle(); stderr?.DisposeLocalCopyOfClientHandle();
            stdout?.Dispose(); stderr?.Dispose();
            throw;
        }
    }

    private static Process Launch(ProcessStartInfo start, SafeFileHandle job, SafePipeHandle input, SafePipeHandle output, SafePipeHandle error)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 2, 0, ref size);
        nint list = Marshal.AllocHGlobal(checked((int)size));
        nint handles = Marshal.AllocHGlobal(4 * IntPtr.Size);
        bool initialized = false;
        try
        {
            Check(InitializeProcThreadAttributeList(list, 2, 0, ref size)); initialized = true;
            var info = new StartupEx { List = list, Startup = new StartupInfo
            {
                Size = (uint)Marshal.SizeOf<StartupEx>(), Flags = 0x100, Input = input.DangerousGetHandle(),
                Output = output.DangerousGetHandle(), Error = error.DangerousGetHandle()
            }};
            Marshal.WriteIntPtr(handles, info.Startup.Input);
            Marshal.WriteIntPtr(handles, IntPtr.Size, info.Startup.Output);
            Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, info.Startup.Error);
            Marshal.WriteIntPtr(handles, 3 * IntPtr.Size, job.DangerousGetHandle());
            // HANDLE_LIST restricts inheritance to these three pipe ends. JOB_LIST attaches the job
            // at creation, before user code can run or a parent crash can strand a worker.
            Check(UpdateProcThreadAttribute(list, 0, 0x20002, handles, (nuint)(3 * IntPtr.Size), 0, 0));
            Check(UpdateProcThreadAttribute(list, 0, 0x2000D, handles + 3 * IntPtr.Size, (nuint)IntPtr.Size, 0, 0));
            var command = new StringBuilder(string.Join(" ", start.ArgumentList.Prepend(start.FileName).Select(QuoteArgument)));
            Check(CreateProcessW(start.FileName, command, 0, 0, true, 0x08080004, 0, start.WorkingDirectory, ref info, out var native));
            using var processHandle = new SafeFileHandle(native.Process, true);
            using var threadHandle = new SafeFileHandle(native.Thread, true);
            var process = System.Diagnostics.Process.GetProcessById(native.ProcessId);
            try
            {
                _ = process.Handle; // pin this process before resuming even a fast-exiting executable
                Check(ResumeThread(threadHandle) != uint.MaxValue);
                return process;
            }
            catch { process.Dispose(); throw; }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(handles); Marshal.FreeHGlobal(list);
            GC.KeepAlive(job); GC.KeepAlive(input); GC.KeepAlive(output); GC.KeepAlive(error);
        }
    }

    private static string QuoteArgument(string value)
    {
        var text = new StringBuilder().Append('"'); int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { backslashes++; continue; }
            text.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return text.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    public void Dispose() { job?.Dispose(); Output.Dispose(); Error.Dispose(); Process.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime; public uint Flags; public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit; public nuint Affinity; public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic; public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size; public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XChars, YChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize; public nint ReservedData, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] private struct StartupEx { public StartupInfo Startup; public nint List; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, uint size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returned);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, nint security, nint threadSecurity,
        bool inherit, uint flags, nint environment, string directory, ref StartupEx startup, out ProcessInfo process);
    [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
}
