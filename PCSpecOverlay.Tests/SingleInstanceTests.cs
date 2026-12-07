using PCSpecOverlay.Core;

namespace PCSpecOverlay.Tests;

/// <summary>Uses unique mutex names only; never the real Local\PCSpecOverlay.SingleInstance, which the owner's running copy holds.</summary>
public class SingleInstanceTests
{
    private static string UniqueName() => @"Local\OptiframeTest.Single." + Guid.NewGuid().ToString("N");

    private sealed class Signals
    {
        public readonly List<string> Sent = [];
        public bool Send(string name) { Sent.Add(name); return true; }
    }

    [Fact]
    public void Mutex_name_is_the_documented_one()
    {
        Assert.Equal(@"Local\PCSpecOverlay.SingleInstance" + AppIdentity.Suffix, SingleInstance.MutexName);
    }

    [Fact]
    public void Denied_open_counts_as_running_and_signals_the_switch()
    {
        var signals = new Signals();
        var result = SingleInstance.AcquireOrSignal(["--stats-feed"],
            () => throw new UnauthorizedAccessException("denied"), signals.Send, TimeSpan.FromSeconds(1));
        Assert.Null(result);
        Assert.Equal([SharedEvents.EnableStatsFeed], signals.Sent);
    }

    [Fact]
    public void Unopenable_mutex_counts_as_running_and_signals_the_switch()
    {
        var signals = new Signals();
        var result = SingleInstance.AcquireOrSignal([],
            () => throw new WaitHandleCannotBeOpenedException("type clash"), signals.Send, TimeSpan.FromSeconds(1));
        Assert.Null(result);
        Assert.Equal([SharedEvents.OpenOptimizer], signals.Sent);
    }

    [Fact]
    public void First_copy_owns_the_mutex_and_signals_nothing()
    {
        var name = UniqueName();
        var signals = new Signals();
        using var mutex = SingleInstance.AcquireOrSignal([], () => new Mutex(false, name), signals.Send, TimeSpan.FromSeconds(1));
        Assert.NotNull(mutex);
        Assert.Empty(signals.Sent);
        mutex.ReleaseMutex();
    }

    [Fact]
    public void Second_copy_signals_when_another_owns_the_mutex()
    {
        var name = UniqueName();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            using var m = new Mutex(true, name);
            held.Set();
            release.Wait();
            m.ReleaseMutex();
        });
        owner.Start();
        try
        {
            Assert.True(held.Wait(5000));
            var signals = new Signals();
            var result = SingleInstance.AcquireOrSignal(["--show-overlay"], () => new Mutex(false, name), signals.Send,
                TimeSpan.FromMilliseconds(50));
            Assert.Null(result);
            Assert.Equal([SharedEvents.ShowOverlay], signals.Sent);
        }
        finally
        {
            release.Set();
            owner.Join();
        }
    }
}
