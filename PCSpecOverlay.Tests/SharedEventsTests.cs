using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using PCSpecOverlay.Core;

namespace PCSpecOverlay.Tests;

/// <summary>Uses unique event names only; never the real Local\PCSpecOverlay.* ones, which the owner's running copy holds.</summary>
public class SharedEventsTests
{
    private static string UniqueName() => @"Local\OptiframeTest." + Guid.NewGuid().ToString("N");

    [Fact]
    public void Event_names_are_the_documented_ones()
    {
        Assert.Equal(@"Local\PCSpecOverlay.OpenOptimizer", SharedEvents.OpenOptimizer);
        Assert.Equal(@"Local\PCSpecOverlay.ShowOverlay", SharedEvents.ShowOverlay);
        Assert.Equal(@"Local\PCSpecOverlay.EnableStatsFeed", SharedEvents.EnableStatsFeed);
    }

    [Fact]
    public void SwitchEvent_maps_switches()
    {
        Assert.Equal(SharedEvents.EnableStatsFeed, SharedEvents.SwitchEvent(["--stats-feed"]));
        Assert.Equal(SharedEvents.EnableStatsFeed, SharedEvents.SwitchEvent(["--STATS-Feed"]));
        Assert.Equal(SharedEvents.ShowOverlay, SharedEvents.SwitchEvent(["--show-overlay"]));
        Assert.Equal(SharedEvents.ShowOverlay, SharedEvents.SwitchEvent(["--Show-Overlay"]));
        Assert.Equal(SharedEvents.OpenOptimizer, SharedEvents.SwitchEvent([]));
        Assert.Equal(SharedEvents.OpenOptimizer, SharedEvents.SwitchEvent(["--startup-on"]));
    }

    [Fact]
    public void Create_grants_current_user_modify_state_and_synchronize()
    {
        var name = UniqueName();
        using var handle = SharedEvents.Create(name);
        var me = WindowsIdentity.GetCurrent().User!;
        var rules = handle.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<EventWaitHandleAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(me))
            .ToList();
        Assert.NotEmpty(rules);
        var rights = rules.Aggregate(default(EventWaitHandleRights), (a, r) => a | r.EventWaitHandleRights);
        Assert.True(rights.HasFlag(EventWaitHandleRights.Modify), $"rights were {rights}");
        Assert.True(rights.HasFlag(EventWaitHandleRights.Synchronize), $"rights were {rights}");
    }

    [Fact]
    public void Create_does_not_grant_other_principals()
    {
        using var handle = SharedEvents.Create(UniqueName());
        var me = WindowsIdentity.GetCurrent().User!;
        var others = handle.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<EventWaitHandleAccessRule>()
            .Where(r => !r.IdentityReference.Equals(me));
        Assert.Empty(others);
    }

    [Fact]
    public void Create_sets_a_medium_integrity_label()
    {
        using var handle = SharedEvents.Create(UniqueName());
        var sddl = ReadLabelSddl(handle);
        Assert.Contains("(ML;;NW;;;ME)", sddl); // mandatory label: medium, no write-up
    }

    private const uint LabelSecurityInformation = 0x10;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(IntPtr handle, uint information, byte[]? descriptor, uint length, out uint needed);

    /// <summary>GetAccessControl never reads the label, so ask for it directly.</summary>
    private static string ReadLabelSddl(EventWaitHandle handle)
    {
        var raw = handle.SafeWaitHandle.DangerousGetHandle();
        GetKernelObjectSecurity(raw, LabelSecurityInformation, null, 0, out var needed);
        var bytes = new byte[needed];
        Assert.True(GetKernelObjectSecurity(raw, LabelSecurityInformation, bytes, needed, out _), "label not readable");
        Assert.True(ConvertSecurityDescriptorToStringSecurityDescriptorW(bytes, 1, LabelSecurityInformation, out var text, out _));
        try { return Marshal.PtrToStringUni(text)!; }
        finally { LocalFree(text); }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(byte[] descriptor, uint revision, uint information, out IntPtr text, out uint length);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [Fact]
    public void Signal_sets_existing_event()
    {
        var name = UniqueName();
        using var h = SharedEvents.Create(name);
        Assert.True(SharedEvents.Signal(name));
        Assert.True(h.WaitOne(1000));
    }

    [Fact]
    public void Signal_returns_false_when_missing()
    {
        Assert.False(SharedEvents.Signal(UniqueName()));
    }
}
