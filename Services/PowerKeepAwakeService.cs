using System.Runtime.InteropServices;

namespace AsistenteFotosAndroid.Services;

/// <summary>
/// Uses Windows native SetThreadExecutionState to prevent PC sleep, screen lock,
/// and screensaver while long scans, backups, or cleanups are running.
/// </summary>
public static class PowerKeepAwakeService
{
    [Flags]
    private enum ExecutionState : uint
    {
        ES_AWAYMODE_REQUIRED = 0x00000040,
        ES_CONTINUOUS = 0x80000000,
        ES_DISPLAY_REQUIRED = 0x00000002,
        ES_SYSTEM_REQUIRED = 0x00000001
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    private static int _activeLocks;

    public static void PreventSleep()
    {
        try
        {
            if (Interlocked.Increment(ref _activeLocks) >= 1)
            {
                SetThreadExecutionState(
                    ExecutionState.ES_CONTINUOUS |
                    ExecutionState.ES_SYSTEM_REQUIRED |
                    ExecutionState.ES_DISPLAY_REQUIRED);
            }
        }
        catch { }
    }

    public static void AllowSleep()
    {
        try
        {
            int remaining = Interlocked.Decrement(ref _activeLocks);
            if (remaining <= 0)
            {
                Interlocked.Exchange(ref _activeLocks, 0);
                SetThreadExecutionState(ExecutionState.ES_CONTINUOUS);
            }
        }
        catch { }
    }

    public static void ForceReset()
    {
        try
        {
            Interlocked.Exchange(ref _activeLocks, 0);
            SetThreadExecutionState(ExecutionState.ES_CONTINUOUS);
        }
        catch { }
    }
}
