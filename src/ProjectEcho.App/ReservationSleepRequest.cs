using System.Runtime.InteropServices;

namespace ProjectEcho.App;

/// <summary>Owned by the window's dispatcher thread. Only system idle sleep is inhibited.</summary>
internal sealed class ReservationSleepRequest(Func<uint, uint> setState)
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;
    private bool held;

    internal static ReservationSleepRequest ForWindows() => new(SetThreadExecutionState);

    internal bool SetWaiting(bool requested)
    {
        if (held == requested) return true;
        if (setState(requested ? Continuous | SystemRequired : Continuous) == 0) return false;
        held = requested;
        return true;
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
