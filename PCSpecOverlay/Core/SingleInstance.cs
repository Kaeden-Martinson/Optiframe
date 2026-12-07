namespace PCSpecOverlay.Core;

/// <summary>
/// The single-instance check at startup. A copy that can't even open the mutex (an elevated copy created it, so this
/// non-elevated launch is denied) is by definition already running, so that counts the same as "another copy owns it".
/// </summary>
public static class SingleInstance
{
    public static string MutexName => @"Local\PCSpecOverlay.SingleInstance" + AppIdentity.Suffix;

    /// <summary>
    /// Returns the owned mutex when this is the first copy. Otherwise asks the running copy to do what
    /// <paramref name="args"/> say (through <paramref name="signal"/>) and returns null.
    /// </summary>
    public static Mutex? AcquireOrSignal(string[] args, Func<Mutex> open, Func<string, bool> signal, TimeSpan wait)
    {
        Mutex? mutex = null;
        bool owned;
        try
        {
            mutex = open();
            try { owned = mutex.WaitOne(wait); } // a restarting or updating copy may still be closing
            catch (AbandonedMutexException) { owned = true; } // previous instance crashed
        }
        catch (UnauthorizedAccessException) { owned = false; } // an elevated copy holds it
        catch (WaitHandleCannotBeOpenedException) { owned = false; }
        if (owned) return mutex;

        mutex?.Dispose();
        // Already running: launching again asks the running instance to do what the switch says
        // (no switch: open the control center; --stats-feed; --show-overlay)
        signal(SharedEvents.SwitchEvent(args));
        return null;
    }
}
