using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using PCSpecOverlay.Core;
using PCSpecOverlay.Monitors;
using PCSpecOverlay.Optimizer;

namespace PCSpecOverlay;

public partial class App : Application
{
    private const int HotkeyId = 0x5043;

    private Mutex? _singleInstance;
    private EventWaitHandle? _openControlCenter, _showOverlay, _enableStatsFeed, _exitRequest;
    private Engine _engine = null!;
    private ThemeManager _theme = null!;
    private OverlayWindow _overlay = null!;
    private TrayIcon _tray = null!;
    private ControlCenterWindow? _controlCenter;
    private HistoryRecorder _history = null!;
    private DispatcherTimer _fpsTimer = null!, _statsTimer = null!;
    private readonly List<DispatcherTimer> _timers = [];
    private string? _registeredHotkey;
    private string? _layoutOverride;

    internal Engine Engine => _engine;
    internal HistoryRecorder History => _history;
    public Settings Settings => _engine.Settings;
    public ThemeManager Theme => _theme;
    public bool OverlayVisible => _overlay.IsVisible;
    public string? HotkeyInUse => _registeredHotkey;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppPaths.DataDirectory = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCSpecOverlay" + AppIdentity.Suffix);
        if (Installer.HandleCommandLine(e.Args)) { Shutdown(); return; }

        _singleInstance = new Mutex(false, @"Local\PCSpecOverlay.SingleInstance" + AppIdentity.Suffix);
        bool owned;
        try { owned = _singleInstance.WaitOne(TimeSpan.FromSeconds(10)); } // a restarting or updating copy may still be closing
        catch (AbandonedMutexException) { owned = true; } // previous instance crashed
        if (!owned)
        {
            // Already running: launching again asks the running instance to do what the switch says
            // (no switch: open the control center; --stats-feed; --show-overlay)
            SharedEvents.Signal(SharedEvents.SwitchEvent(e.Args));
            _singleInstance = null;
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("App", "Unexpected error", args.Exception);
            args.Handled = true; // keep running; the error is visible in Diagnostics
        };

        // Created with an ACL that lets a non-elevated process of this user (Project Hub) set them even if this copy is elevated
        _openControlCenter = ListenFor(SharedEvents.OpenOptimizer, OpenControlCenter);
        _showOverlay = ListenFor(SharedEvents.ShowOverlay, ShowOverlayIfHidden); // only ever shows
        _enableStatsFeed = ListenFor(SharedEvents.EnableStatsFeed, EnableStatsFeed);
        // The installer asks a running copy to exit (cleanly, restoring what it changed) before replacing it
        _exitRequest = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.ExitEventName);
        ThreadPool.RegisterWaitForSingleObject(_exitRequest,
            (_, _) => Dispatcher.BeginInvoke(Shutdown), null, Timeout.Infinite, executeOnlyOnce: true);

        Log.Info("App", $"Starting {Installer.Version} from {Installer.Describe(Environment.ProcessPath)}");
        _engine = new Engine();

        // By default the overlay draws on the CPU: GPU rendering loads the graphics driver into this process
        // (~100 MB more). Optional, because on some PCs it lowers CPU use. Must be set before any window exists.
        StartedWithGpuRendering = Settings.GpuRendering;
        if (!StartedWithGpuRendering) System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        Log.Info("App", $"Drawing with the {(StartedWithGpuRendering ? "graphics chip" : "CPU")}");
        _theme = new ThemeManager(Resources);
        _theme.Apply(Settings.Appearance);
        _history = new HistoryRecorder(_engine.Settings);

        _overlay = new OverlayWindow();
        _overlay.SetGpuName(_engine.Gpu?.Name);
        _overlay.ApplySettings(Settings);
        _overlay.SetAppTheme(_theme.Current);
        _theme.Changed += _overlay.SetAppTheme;
        _overlay.EnsureHandle();
        _overlay.Moved += SaveSettings;
        _overlay.Moved += () => _controlCenter?.OverlayMoved();
        _overlay.LayoutButtonClicked += ToggleLayout;
        _overlay.Pinned += () => Log.Info("Overlay", "Overlay pinned. It stays here and clicks pass through to your game. Use Move overlay in the tray to move it again.");
        HwndSource.FromHwnd(_overlay.Handle).AddHook(WndProc);

        TryRegisterHotkey(Settings.Hotkey); // a problem is written to the log
        _tray = new TrayIcon(this);
        if (Settings.Visible) _overlay.Show();

        _fpsTimer = StartTimer(TimeSpan.FromMilliseconds(Settings.FpsRefreshMs), UpdateFps);
        _statsTimer = StartTimer(TimeSpan.FromMilliseconds(Settings.StatsRefreshMs), UpdateStats);
        StartTimer(TimeSpan.FromSeconds(2), UpdateGaming);
        StartTimer(TimeSpan.FromSeconds(2), _overlay.KeepOnTop);
        var running = StartTimer(TimeSpan.FromSeconds(60), () => _engine.MarkRunning());
        running.Tick += (_, _) => running.Stop();
        // Update check: shortly after start (not during sign-in), then hourly; it only contacts GitHub once a day
        StartTimer(TimeSpan.FromHours(1), () => _ = CheckForUpdatesAsync(automatic: true));
        var firstCheck = StartTimer(TimeSpan.FromMinutes(2), () => _ = CheckForUpdatesAsync(automatic: true));
        firstCheck.Tick += (_, _) => firstCheck.Stop();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        UpdateStats();
        UpdateFps();

        if (e.Args.Contains("--startup-on", StringComparer.OrdinalIgnoreCase) && StartupTask.SetEnabled(true) is { } startupError)
            Log.Warn("Startup", $"Start with Windows: {startupError}");
        StartupTask.RepairIfMoved();
        // Switches given to the first copy: --stats-feed turns the feed on (and keeps it on), --show-overlay shows the overlay
        if (e.Args.Contains("--stats-feed", StringComparer.OrdinalIgnoreCase) && !Settings.StatsFeed)
        {
            Settings.StatsFeed = true;
            Settings.Save();
        }
        ApplyStatsFeed();
        if (e.Args.Contains("--show-overlay", StringComparer.OrdinalIgnoreCase) ) ShowOverlayIfHidden();
        // Recovery mode and settings restored from the last run are already in the log (Engine), and recovery
        // mode also shows on the Overview banner.
    }

    /// <summary>Creates a shared event and runs <paramref name="action"/> on the UI thread each time another process sets it.</summary>
    private EventWaitHandle ListenFor(string name, Action action)
    {
        var handle = SharedEvents.Create(name);
        ThreadPool.RegisterWaitForSingleObject(handle,
            (_, _) => Dispatcher.BeginInvoke(() =>
            {
                try { action(); }
                catch (Exception ex) { Log.Error("App", $"Handling {name} failed", ex); }
            }), null, Timeout.Infinite, executeOnlyOnce: false);
        return handle;
    }

    /// <summary>Another process (Project Hub, or a second launch with --stats-feed) asks for the stats feed to be on.</summary>
    private void EnableStatsFeed()
    {
        if (!Settings.StatsFeed)
        {
            Settings.StatsFeed = true;
            SaveSettings(); // saves, then starts the server
        }
        else ApplyStatsFeed(); // already on, but maybe stopped by a busy port: try again
    }

    private void OnDisplaysChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(_overlay.Reposition);

    // ---- periodic work ----

    private bool _statsChanged;

    /// <summary>
    /// The overlay is repainted only here: once per FPS tick, including any new sensor readings.
    /// It renders on the CPU, so every repaint costs; one combined repaint instead of one per timer
    /// roughly halves the overlay's CPU use.
    /// </summary>
    private void UpdateFps()
    {
        _engine.SampleFps(); // also when hidden: gaming mode needs to know when a game is in front
        if (!_overlay.IsVisible) return;
        _overlay.ShowFps(_engine.Latest);
        if (_statsChanged)
        {
            _overlay.ShowStats(_engine.Latest);
            _statsChanged = false;
        }
    }

    private void UpdateStats()
    {
        // Sensors are only read when something uses them, so a hidden overlay costs nothing
        var needed = _overlay.IsVisible || _controlCenter != null || _engine.Gaming.Active || FeedBeingRead;
        if (!needed) return;
        _engine.SampleStats();
        _history.Record(_engine.Latest, _engine.Game?.Label);
        _statsChanged = true;
        if (_feed != null) RebuildFeedSnapshot();
    }

    // ---- stats feed (read-only, loopback; see StatsFeedServer) ----

    private static readonly TimeSpan FeedActiveFor = TimeSpan.FromSeconds(30);
    private StatsFeedServer? _feed;
    private ProcessSampler? _feedSampler;
    private DispatcherTimer? _feedSamplerTimer;
    private List<AppUsage> _feedApps = [];
    private bool _feedSampling;
    private int _feedGeneration; // bumped when the feed stops, so a sample that finishes later is dropped
    private string? _loggedFeedError;
    private volatile string _feedJson = "{}";

    /// <summary>Why the stats feed isn't running although it is switched on (null when fine or off).</summary>
    public string? StatsFeedError { get; private set; }
    public bool StatsFeedRunning => _feed != null;

    /// <summary>The feed was fetched recently, so someone is looking: sensors and apps are sampled only then.</summary>
    private bool FeedBeingRead => _feed is { } f && DateTime.UtcNow - f.LastRead < FeedActiveFor;

    /// <summary>Starts or stops the stats feed to match Settings.StatsFeed. A start failure is logged and kept in StatsFeedError.</summary>
    public void ApplyStatsFeed()
    {
        StartOrStopStatsFeed();
        _controlCenter?.ShowStatsFeedStatus(); // its switch and port-in-use note follow, whoever asked (switch, event, startup, save)
    }

    private void StartOrStopStatsFeed()
    {
        if (!Settings.StatsFeed)
        {
            StopStatsFeed();
            StatsFeedError = null;
            _loggedFeedError = null;
            return;
        }
        if (_feed != null) return;

        var server = new StatsFeedServer(StatsFeed.Port, () => _feedJson);
        if (!server.Start(out var error))
        {
            server.Dispose();
            StatsFeedError = error;
            // Every settings save retries, so say it once per distinct problem
            if (error != _loggedFeedError) Log.Warn("StatsFeed", $"{error}. The stats feed stays off; Optiframe keeps working.");
            _loggedFeedError = error;
            return;
        }
        _feed = server;
        StatsFeedError = null;
        _loggedFeedError = null;
        _engine.SampleStats(); // so the first request has real readings
        RebuildFeedSnapshot();
        _feedSamplerTimer = StartTimer(TimeSpan.FromSeconds(2), SampleFeedApps);
        Log.Info("StatsFeed", $"Serving read-only stats on 127.0.0.1:{server.BoundPort}");
    }

    private void StopStatsFeed()
    {
        if (_feed == null) return;
        if (_feedSamplerTimer != null) { _feedSamplerTimer.Stop(); _timers.Remove(_feedSamplerTimer); _feedSamplerTimer = null; }
        _feed.Dispose();
        _feed = null;
        _feedGeneration++;
        _feedSampling = false;
        _feedSampler = null;
        _feedApps = [];
        Log.Info("StatsFeed", "Stats feed stopped");
    }

    private void RebuildFeedSnapshot() =>
        _feedJson = StatsFeed.ToJson(_engine.Latest, Settings, _feedApps, Installer.Version, DateTime.UtcNow, _engine.Gpu?.Name, _engine.Game?.Label);

    /// <summary>Every 2 s, but only while the feed is being read; otherwise the last sample stays.</summary>
    private void SampleFeedApps()
    {
        if (!FeedBeingRead) { _feedSampler = null; return; } // a new sampler later, so its first interval is short
        if (_feedSampler is null) { _feedSampler = new ProcessSampler(); return; }
        if (_feedSampling) return;
        _feedSampling = true;
        var sampler = _feedSampler;
        var generation = _feedGeneration;
        Task.Run(() => StatsFeed.TopApps(sampler.Sample())).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (generation != _feedGeneration || _feed == null) return; // the feed was stopped meanwhile
                _feedSampling = false;
                if (t.IsCompletedSuccessfully) _feedApps = t.Result;
                else Log.Warn("StatsFeed", $"App sampling failed: {t.Exception?.GetBaseException().Message}");
            });
        });
    }

    private void UpdateGaming()
    {
        _engine.TickGaming();
        _overlay.ShowStatus(new OverlayStatus(_engine.Gaming.Active, _engine.Boost.Active, _engine.OptimizationsPaused));

        // Per-game overlay layout
        var layout = _engine.Game?.Rule?.Layout;
        if (layout != _layoutOverride)
        {
            _layoutOverride = layout;
            _overlay.ApplySettings(Settings, layout);
        }
    }

    private DispatcherTimer StartTimer(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
        timer.Tick += (_, _) =>
        {
            try { tick(); }
            catch (Exception ex) { Log.Error("App", "Periodic update failed", ex); }
        };
        timer.Start();
        _timers.Add(timer);
        return timer;
    }

    // ---- actions used by the tray and control center ----

    public void OpenControlCenter()
    {
        if (_controlCenter is null)
        {
            _controlCenter = new ControlCenterWindow(this);
            _controlCenter.Closed += (_, _) => _controlCenter = null;
            _controlCenter.Show();
        }
        if (_controlCenter.WindowState == WindowState.Minimized) _controlCenter.WindowState = WindowState.Normal;
        _controlCenter.Activate();
    }

    /// <summary>Shows the overlay if needed and unlocks it for dragging; Pin on the overlay locks it again.</summary>
    public void MoveOverlay()
    {
        ShowOverlayIfHidden();
        _overlay.BeginMove();
    }

    /// <summary>Shows the overlay if it is hidden; does nothing when it is already visible (it never hides it).</summary>
    public void ShowOverlayIfHidden()
    {
        if (!_overlay.IsVisible) ToggleOverlay();
    }

    public void ToggleOverlay()
    {
        if (_overlay.IsVisible) _overlay.Hide();
        else
        {
            _overlay.Show();
            _overlay.ShowFps(_engine.Latest);
            _overlay.ShowStats(_engine.Latest);
            _overlay.KeepOnTop();
        }
        Settings.Visible = _overlay.IsVisible;
        Settings.Save();
    }

    /// <summary>
    /// The overlay's layout button: switches Strip and Panel, keeping the overlay's anchored edges. While a game with its
    /// own layout is in front, that game's layout is switched (and kept in the games list) instead.
    /// </summary>
    public void ToggleLayout()
    {
        var (forGame, next) = LayoutToggle.Flip(Settings.Layout, _layoutOverride);
        var rule = forGame ? _engine.Game?.Rule : null;
        if (forGame && rule is null) // the game just left: its layout no longer applies, so switch the normal one
        {
            _layoutOverride = null;
            (_, next) = LayoutToggle.Flip(Settings.Layout, null);
        }
        void Change()
        {
            if (rule is null) Settings.Layout = next;
            else rule.Layout = _layoutOverride = next;
        }
        if (_controlCenter is { } cc) cc.ChangeQuietly(Change); // its controls follow without counting as an edit
        else Change();
        Log.Info("Overlay", rule is null
            ? $"Layout button: switched to {LayoutName(next)}"
            : $"Layout button: switched to {LayoutName(next)} for {rule.Match}");
        SaveSettings(keepEdges: true);
        _controlCenter?.LayoutChanged();
    }

    private static string LayoutName(string layout) => layout == Settings.Expanded ? "Panel" : "Strip";

    /// <summary>Validates, saves and applies settings after any change in the control center.</summary>
    public void SaveSettings() => SaveSettings(keepEdges: false);

    private void SaveSettings(bool keepEdges)
    {
        Settings.Validate();
        Settings.Save();
        _overlay.ApplySettings(Settings, _layoutOverride, keepEdges);
        _fpsTimer.Interval = TimeSpan.FromMilliseconds(Settings.FpsRefreshMs);
        _statsTimer.Interval = TimeSpan.FromMilliseconds(Settings.StatsRefreshMs);
        if (_engine.Gpu != null) _engine.Gpu.LetSleep = Settings.LetGpuSleep;
        if (!_engine.OptimizationsPaused && !_engine.RecoveryMode && !_engine.Gaming.Active)
            _engine.Boost.SetEnabled(Settings.GameBoost);
        _theme.Apply(Settings.Appearance);
        ApplyStatsFeed();
    }

    /// <summary>Restores default preferences. Your games list and lowered-apps list are kept.</summary>
    public void ResetSettings()
    {
        var fresh = new Settings { Visible = Settings.Visible, GameRules = Settings.GameRules, BoostTargets = Settings.BoostTargets };
        foreach (var p in typeof(Settings).GetProperties().Where(p => p.CanWrite && p.GetIndexParameters().Length == 0))
            p.SetValue(Settings, p.GetValue(fresh));
        SaveSettings();
        TryRegisterHotkey(Settings.Hotkey);
        Log.Info("Settings", "Settings restored to defaults");
    }

    public bool StartedWithGpuRendering { get; private set; }

    // ---- updates ----

    public UpdateResult? LastUpdateCheck { get; private set; }

    /// <summary>Checks GitHub for a newer release. Automatic checks run at most once a day and announce each version once.</summary>
    public async Task<UpdateResult> CheckForUpdatesAsync(bool automatic)
    {
        if (automatic && (!Settings.CheckForUpdates || string.IsNullOrEmpty(Updates.Repository) ||
                          DateTime.UtcNow - _engine.State.LastUpdateCheckUtc < TimeSpan.FromDays(1)))
            return LastUpdateCheck ?? new UpdateResult(UpdateState.UpToDate, null, "");

        using var http = Updates.CreateClient();
        var current = Version.Parse(AppIdentity.Version);
        var result = await Updates.CheckAsync(http, current);
        LastUpdateCheck = result;
        if (result.State != UpdateState.Failed) _engine.State.LastUpdateCheckUtc = DateTime.UtcNow;

        if (automatic && result is { State: UpdateState.Available, Release: { } r } && _engine.State.AnnouncedVersion != r.Version.ToString())
        {
            _engine.State.AnnouncedVersion = r.Version.ToString();
            Log.Info("Updates", $"{r.Title} is available. Open the control center (Settings › Updates) to install it.");
        }
        _engine.State.Save();
        Log.Info("Updates", result.Message);
        return result;
    }

    /// <summary>Restarts the app (e.g. to switch rendering). The new copy waits for this one to exit.</summary>
    public void RestartApp()
    {
        Log.Info("App", "Restarting at the user's request");
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
        Shutdown();
    }

    public List<string> StopOptimizations() => _engine.StopOptimizations();
    public void ResumeOptimizations() => _engine.ResumeOptimizations();

    // ---- hotkey ----

    /// <returns>Null on success, otherwise why it couldn't be registered (the previous hotkey stays active).</returns>
    public string? TryRegisterHotkey(string text)
    {
        if (!Hotkeys.TryParse(text, out var mods, out var key))
        {
            var invalid = $"\"{text}\" isn't a valid shortcut. Use something like Alt+Shift+O.";
            Log.Warn("Hotkey", invalid);
            return invalid;
        }

        var previous = _registeredHotkey;
        if (previous != null) Native.UnregisterHotKey(_overlay.Handle, HotkeyId);
        if (Native.RegisterHotKey(_overlay.Handle, HotkeyId, mods | Native.MOD_NOREPEAT, (uint)KeyInterop.VirtualKeyFromKey(key)))
        {
            _registeredHotkey = Hotkeys.Format(mods, key);
            Settings.Hotkey = _registeredHotkey;
            Settings.Save();
            Log.Info("Hotkey", $"Using {_registeredHotkey}");
            return null;
        }

        if (previous != null && Hotkeys.TryParse(previous, out var pm, out var pk))
            Native.RegisterHotKey(_overlay.Handle, HotkeyId, pm | Native.MOD_NOREPEAT, (uint)KeyInterop.VirtualKeyFromKey(pk));
        else _registeredHotkey = null;
        var taken = $"{text} is already used by another app" + (previous != null ? $"; still using {previous}." : ". Choose another shortcut in the control center.");
        Log.Warn("Hotkey", taken);
        return taken;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            ToggleOverlay();
            handled = true;
        }
        return IntPtr.Zero;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        foreach (var t in _timers) t.Stop();
        StopStatsFeed();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _theme?.Dispose();
        if (_engine != null)
        {
            _history?.Flush();
            _engine.Dispose(); // ends gaming mode and Game Boost, restoring what they changed
            _engine.MarkRunning(); // a clean exit isn't a failed start
            Log.Info("App", "Exited cleanly");
        }
        if (_overlay?.Handle is { } h && h != IntPtr.Zero) Native.UnregisterHotKey(h, HotkeyId);
        _tray?.Dispose();
        try { _singleInstance?.ReleaseMutex(); } catch { /* not owned */ }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}

/// <summary>Parsing and formatting of shortcuts like "Ctrl+Alt+P".</summary>
public static class Hotkeys
{
    public static bool TryParse(string text, out uint mods, out Key key)
    {
        mods = 0;
        key = Key.None;
        foreach (var part in (text ?? "").Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "alt": mods |= Native.MOD_ALT; break;
                case "ctrl" or "control": mods |= Native.MOD_CONTROL; break;
                case "shift": mods |= Native.MOD_SHIFT; break;
                case "win": mods |= Native.MOD_WIN; break;
                default:
                    if (key != Key.None || !Enum.TryParse(part, ignoreCase: true, out key)) return false;
                    break;
            }
        }
        // A bare letter would steal normal typing; require a modifier unless it's a function key
        var functionKey = key is >= Key.F1 and <= Key.F24;
        return key != Key.None && (mods != 0 || functionKey);
    }

    public static string Format(uint mods, Key key)
    {
        var parts = new List<string>();
        if ((mods & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & Native.MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & Native.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((mods & Native.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }
}
