using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Local.Lm;

/// <summary>
/// [2026-12-09] While the stand-in LM runs on Windows, ask Windows not to slow this program down. The LM sends a link frame to
/// every cab about 60 times a second from a timer. Windows 11 lowers the timer precision and the speed of a program whose windows
/// are covered or minimized (for example behind a fullscreen game), and the default timer step is 15.6 ms, so the frames can come
/// out at half rate or worse while the game is in front. This turns the power-throttling "execution speed" and "timer resolution"
/// switches off for this process and asks for a 1 ms timer step, only while an LM is running, and gives them back when the last
/// LM stops. Anything that fails is ignored: it is a request, never a requirement. Not used on Linux.
/// </summary>
public sealed class LmTimerBoost
{
    private readonly object _gate = new();
    private int _users;
    private readonly Func<bool> _begin;
    private readonly Action _end;
    private readonly Func<string?> _throttleOff;

    public LmTimerBoost(Func<bool> begin, Action end, Func<string?> throttleOff)
    {
        _begin = begin; _end = end; _throttleOff = throttleOff;
    }

    /// <summary>Number of LMs holding the boost right now.</summary>
    public int Users { get { lock (_gate) return _users; } }

    /// <summary>Take the boost for one LM; dispose the result when that LM stops. <paramref name="note"/> gets one plain line the first time.</summary>
    public IDisposable Acquire(Action<string>? note = null)
    {
        lock (_gate)
        {
            if (_users++ == 0)
            {
                var timer = false;
                string? off = null;
                try { timer = _begin(); } catch (Exception) { }
                try { off = _throttleOff(); } catch (Exception) { }
                note?.Invoke("Windows power throttling and timer precision: " + (off ?? "not changed") + "; 1 ms timer step " + (timer ? "on" : "not available") +
                             " (keeps the LM's link frames steady while a game is in front).");
            }
        }
        return new Lease(this);
    }

    private void Release()
    {
        lock (_gate)
        {
            if (_users <= 0) return;
            if (--_users == 0) { try { _end(); } catch (Exception) { } }
        }
    }

    private sealed class Lease(LmTimerBoost owner) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release(); }
    }

    /// <summary>The boost for this process: real Windows calls on Windows, nothing elsewhere.</summary>
    public static LmTimerBoost Shared { get; } = OperatingSystem.IsWindows()
        ? new LmTimerBoost(Native.BeginPeriod, Native.EndPeriod, Native.ThrottleOff)
        : new LmTimerBoost(() => false, () => { }, () => null);

    private static class Native
    {
        private const uint Period = 1;
        private const int ProcessPowerThrottling = 4;
        private const uint ExecutionSpeed = 0x1, IgnoreTimerResolution = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        private struct ThrottleState { public uint Version, ControlMask, StateMask; }

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint ms);
        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint ms);
        [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(nint process, int infoClass, ref ThrottleState info, int size);

        public static bool BeginPeriod() => TimeBeginPeriod(Period) == 0;
        public static void EndPeriod() => TimeEndPeriod(Period);

        /// <summary>Switch off execution-speed throttling and timer-resolution throttling for this process (state 0 = not throttled).</summary>
        public static string? ThrottleOff()
        {
            var st = new ThrottleState { Version = 1, ControlMask = ExecutionSpeed | IgnoreTimerResolution, StateMask = 0 };
            return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref st, Marshal.SizeOf<ThrottleState>())
                ? "turned off for this program"
                : "not changed (this Windows version doesn't offer it)";
        }
    }
}
