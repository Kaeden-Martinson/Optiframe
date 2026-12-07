using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PCSpecOverlay.Core;

/// <summary>
/// The named events other programs (a second Optiframe, Project Hub) use to reach the running copy. Names get
/// <see cref="AppIdentity.Suffix"/> so a development build never answers the installed copy's events.
/// The events are created with an explicit ACL (current user: modify state + synchronize, nobody else) and a medium
/// mandatory label, so a non-elevated process of the same user can open and set them even when this copy runs elevated
/// (an elevated process would otherwise create objects a medium-integrity process may not write to).
/// </summary>
public static class SharedEvents
{
    public const string OpenOptimizer = @"Local\PCSpecOverlay.OpenOptimizer";
    public const string ShowOverlay = @"Local\PCSpecOverlay.ShowOverlay";
    public const string EnableStatsFeed = @"Local\PCSpecOverlay.EnableStatsFeed";

    private const int EventModifyState = 0x0002, Synchronize = 0x100000;

    /// <summary>The event a second launch should signal for these command-line arguments.</summary>
    public static string SwitchEvent(string[] args) =>
        args.Contains("--stats-feed", StringComparer.OrdinalIgnoreCase) ? EnableStatsFeed
        : args.Contains("--show-overlay", StringComparer.OrdinalIgnoreCase) ? ShowOverlay
        : OpenOptimizer;

    /// <summary>Creates (or opens, if it exists) the auto-reset event <paramref name="baseName"/> + suffix with the Hub-reachable ACL.</summary>
    public static EventWaitHandle Create(string baseName)
    {
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current user has no SID");
        // D: allow the current user modify-state + synchronize. S: mandatory label, medium integrity, no write-up.
        // Built natively: the managed EventWaitHandleSecurity path demands SeSecurityPrivilege as soon as a SACL is present,
        // which a normal process doesn't hold, although a label at or below the caller's own level needs no privilege.
        var sddl = $"D:(A;;0x{EventModifyState | Synchronize:X};;;{user.Value})S:(ML;;NW;;;ME)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, out _))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var handle = CreateEventExW(ref attributes, baseName + AppIdentity.Suffix, 0, EventAllAccess);
            if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var result = new EventWaitHandle(false, EventResetMode.AutoReset); // the constructor makes its own unnamed event
            result.SafeWaitHandle.Dispose(); // release that placeholder now instead of waiting for GC
            result.SafeWaitHandle = handle;
            return result;
        }
        finally { LocalFree(descriptor); }
    }

    private const uint EventAllAccess = 0x1F0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int InheritHandle; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, out uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateEventExW(ref SecurityAttributes attributes, string name, uint flags, uint access);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>Sets the event if a running copy has created it; false when none has or this caller may not set it.</summary>
    public static bool Signal(string baseName)
    {
        // Only the right to set it: the least this caller needs
        try
        {
            if (!EventWaitHandleAcl.TryOpenExisting(baseName + AppIdentity.Suffix, EventWaitHandleRights.Modify, out var handle)) return false;
            using (handle) return handle.Set();
        }
        catch (UnauthorizedAccessException) { return false; } // exists, but this caller may not set it
    }
}
