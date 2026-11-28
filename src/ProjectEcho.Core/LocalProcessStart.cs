using System.Diagnostics;

namespace ProjectEcho.Core;

public static class LocalProcessStart
{
    // Process.Start may inherit handles on Windows. No other local worker may
    // start while ASR's child-side pipe handles are temporarily inheritable.
    internal static readonly object InheritanceGate = new();

    public static Process Start(ProcessStartInfo info)
    {
        lock (InheritanceGate)
            return Process.Start(info) ?? throw new IOException("本地工作进程未启动。");
    }
}
