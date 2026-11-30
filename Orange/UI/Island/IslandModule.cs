using System.Windows.Threading;
using Microsoft.Win32;
using Orange.Core;
using Orange.Island;

namespace Orange.UI.Island;

/// <summary>
/// The Dynamic Island module (off by default): one <see cref="IslandWindow"/> per monitor, fed by the local
/// Island API (activities from other apps) and by Windows' media controls. Event-driven: nothing runs while
/// nothing is shown, except the clock of a running timer.
/// </summary>
internal sealed class IslandModule : IDisposable
{
    private static readonly TimeSpan PausedMediaHides = TimeSpan.FromMinutes(10);

    private readonly Dispatcher _ui;
    private readonly IslandApi _api;
    private readonly List<IslandWindow> _windows = [];
    private readonly DispatcherTimer _pausedHide;
    private FullscreenWatcher? _fullscreen;
    private bool _pending;

    public IslandHub Hub { get; } = new();
    public MediaWatcher? Media { get; private set; }

    public IslandModule(Dispatcher ui)
    {
        _ui = ui;
        _api = new IslandApi(Hub);
        _pausedHide = new DispatcherTimer(DispatcherPriority.Background, ui);
        _pausedHide.Tick += (_, _) => { _pausedHide.Stop(); Refresh(); };
    }

    public void Start()
    {
        CreateWindows();
        if (Settings.Current.IslandHideFullscreen)
        {
            _fullscreen = new FullscreenWatcher(_ui, () => _windows.Select(w => w.Monitor).ToList());
            _fullscreen.Changed += ApplyFullscreen;
            ApplyFullscreen(_fullscreen.Covered);
        }
        Hub.Changed += Schedule;
        SystemEvents.DisplaySettingsChanged += OnDisplays;
        _ = _api.StartAsync(Settings.Current.IslandPort);
        if (Settings.Current.IslandMedia)
        {
            Media = new MediaWatcher();
            Media.Changed += Schedule;
            _ = Media.StartAsync();
        }
        Refresh();
    }

    private void OnDisplays(object? sender, EventArgs e) => _ui.BeginInvoke(() => { CreateWindows(); Refresh(); });

    private void CreateWindows()
    {
        foreach (var w in _windows) w.Close();
        _windows.Clear();
        var s = Settings.Current;
        bool notch = s.IslandStyle == IslandStyle.Notch;
        double speed = s.IslandSpeed switch { IslandSpeed.Slow => 1.6, IslandSpeed.Fast => 0.55, _ => 1.0 };
        foreach (var m in new Orange.Desktop.Shell.Win32Monitors().GetMonitors())
            if (m.IsPrimary || !Settings.Current.IslandPrimaryOnly)
                _windows.Add(new IslandWindow(this, m.Bounds, notch, s.IslandScale, speed));
        if (_fullscreen?.Covered is { } c) ApplyFullscreen(c);
    }

    private void ApplyFullscreen(Orange.Desktop.Layout.PixelRect? covered)
    {
        foreach (var w in _windows) w.SetSuppressed(covered == w.Monitor);
    }

    // Several changes in a row (media sends three events per song) → one redraw.
    private void Schedule()
    {
        lock (_windows)
        {
            if (_pending) return;
            _pending = true;
        }
        _ui.BeginInvoke(DispatcherPriority.Background, () =>
        {
            lock (_windows) _pending = false;
            Refresh();
        });
    }

    private void Refresh()
    {
        var acts = Hub.Snapshot();
        var media = Media?.Current;
        // A paused song stays for a while, then the island lets it go.
        _pausedHide.Stop();
        if (media is { Playing: false })
        {
            var left = TimeSpan.FromMilliseconds(media.PausedSinceMs + PausedMediaHides.TotalMilliseconds - IslandTime.NowMs);
            if (left <= TimeSpan.Zero) media = null;
            else { _pausedHide.Interval = left; _pausedHide.Start(); }
        }
        foreach (var w in _windows)
        {
            try { w.Update(acts, media); }
            catch (Exception ex) { JobRunner.Log($"Island: draw failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplays;
        _fullscreen?.Dispose();
        Hub.Changed -= Schedule;
        _pausedHide.Stop();
        foreach (var w in _windows) w.Close();
        _windows.Clear();
        Media?.Dispose();
        Hub.Dispose();
        Task.Run(_api.StopAsync).Wait(2000);
    }
}
