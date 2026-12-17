using System.Runtime.InteropServices;

namespace PixTone;

/// <summary>
///     Short exact sleeps on Linux: <c>clock_nanosleep</c> with the thread's timer slack at 1 us, so waiting the
///     last millisecond or two before a packet is due costs no CPU (Thread.Sleep only has ~1 ms granularity, so
///     this used to spin). Elsewhere <see cref="Available" /> is false and callers keep their old wait.
/// </summary>
internal static class PreciseSleep
{
    private const int ClockMonotonic = 1;
    private const int PrSetTimerSlack = 29;

    [ThreadStatic] private static bool _slackSet;

    public static bool Available { get; } = Probe();

    public static void Sleep(TimeSpan span)
    {
        if (span <= TimeSpan.Zero) return;
        if (!_slackSet)
        {
            _slackSet = true;
            try { _ = prctl(PrSetTimerSlack, 1000, 0, 0, 0); }
            catch (Exception) { }
        }

        var ns = span.Ticks * 100;
        var ts = new Timespec { Sec = (nint)(ns / 1_000_000_000), Nsec = (nint)(ns % 1_000_000_000) };
        _ = clock_nanosleep(ClockMonotonic, 0, ref ts, IntPtr.Zero);   // EINTR: the caller loops
    }

    private static bool Probe()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var ts = new Timespec { Sec = 0, Nsec = 1 };
            return clock_nanosleep(ClockMonotonic, 0, ref ts, IntPtr.Zero) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint Sec;
        public nint Nsec;
    }

    [DllImport("libc", EntryPoint = "clock_nanosleep")]
    private static extern int clock_nanosleep(int clockId, int flags, ref Timespec request, IntPtr remain);

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
