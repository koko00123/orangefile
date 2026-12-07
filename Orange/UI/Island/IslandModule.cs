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
    private static readonly TimeSpan NoticeLasts = TimeSpan.FromSeconds(8);
    private const int MaxNotices = 3;

    private readonly Dispatcher _ui;
    private readonly IslandApi _api;
    private readonly List<IslandWindow> _windows = [];
    private readonly DispatcherTimer _pausedHide, _noticeExpiry;
    private readonly List<IslandNotice> _notices = []; // newest first; touched on the UI thread only
    private NotificationWatcher? _notifications;
    private uint _ownId = uint.MaxValue; // ids for Orange's own notices, far from Windows' ones
    private FullscreenWatcher? _fullscreen;
    private bool _pending;

    public IslandHub Hub { get; } = new();
    /// <summary>Claude Code sessions (its HTTP hooks), or null when that tab is off.</summary>
    public ClaudeSessions? Claude { get; }
    public MediaWatcher? Media { get; private set; }
    /// <summary>Last Claude usage read (AI tab), or null before the first read.</summary>
    public AiUsage? AiUsage { get; private set; }
    private bool _aiLoading;

    /// <summary>One tab of the bar under the open island.</summary>
    public sealed record Tab(string Key, string Glyph, string Label, int? Badge, string? Icon = null, string? Image = null);

    /// <summary>The tabs to show, in order: Home, Music, AI usage, then the apps' panels; minus the hidden ones.</summary>
    public IReadOnlyList<Tab> Tabs(IReadOnlyList<IslandPanel> panels)
    {
        var s = Settings.Current;
        var tabs = new List<Tab> { new("home", IslandIcons.Glyph("home"), Loc.T("Home"), null) };
        if (Media is not null && !s.IslandHiddenTabs.Contains("music")) tabs.Add(new("music", IslandIcons.Glyph("music"), Loc.T("Music"), null));
        // With the Claude Code tab on, the usage lives inside its "Code" tab instead of a tab of its own.
        if (Claude is null && UsageShown) tabs.Add(new("ai", IslandIcons.Glyph("ai"), Loc.T("AI usage"), null));
        foreach (var p in panels)
            if (!s.IslandHiddenTabs.Contains(p.Key))
                tabs.Add(new(p.Key, IslandIcons.Glyph(p.Icon), p.Title.Length > 0 ? p.Title : p.Id, p.Badge is > 0 ? p.Badge : null, p.Icon, p.Image));
        return tabs;
    }

    /// <summary>Claude's usage is on and its tab ("ai") isn't hidden: shown in the AI tab, or inside "Code".</summary>
    public bool UsageShown => Settings.Current.IslandAiUsage && !Settings.Current.IslandHiddenTabs.Contains("ai");

    /// <summary>The AI tab opened: read the usage again if the last read is over a minute old. UI thread.</summary>
    public async void RequestAiUsage()
    {
        if (_aiLoading || AiUsage is { } u && DateTimeOffset.Now - u.At < TimeSpan.FromMinutes(1)) return;
        _aiLoading = true;
        try { AiUsage = await ClaudeUsage.FetchAsync(); }
        catch (Exception ex) { JobRunner.Log($"Island: AI usage failed: {ex.Message}"); }
        finally { _aiLoading = false; }
        Refresh();
    }

    public IslandModule(Dispatcher ui)
    {
        _ui = ui;
        if (Settings.Current.IslandClaude)
            Claude = new ClaudeSessions(Hub)
            {
                PermissionWait = TimeSpan.FromSeconds(Settings.Current.IslandClaudeWait),
                ShowMascot = Settings.Current.IslandClaudeMascot,
            };
        _api = new IslandApi(Hub, Claude);
        _pausedHide = new DispatcherTimer(DispatcherPriority.Background, ui);
        _pausedHide.Tick += (_, _) => { _pausedHide.Stop(); Refresh(); };
        _noticeExpiry = new DispatcherTimer(DispatcherPriority.Background, ui);
        _noticeExpiry.Tick += (_, _) => { _noticeExpiry.Stop(); ExpireNotices(); };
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
        if (Settings.Current.IslandNotifications)
        {
            _notifications = new NotificationWatcher(_ui);
            _notifications.Arrived += AddNotice;
            _ = _notifications.StartAsync();
        }
        Claude?.Publish(); // the "Code" tab is there before the first session
        Refresh();
    }

    /// <summary>Orange's own notifications: shown in the island instead of the tray balloon when notifications
    /// are on and "Orange" passes the app filter. False = the caller shows the balloon. UI thread.</summary>
    public bool TryNotify(string title, string text, Action? onClick)
    {
        if (_notifications is null || _windows.Count == 0 || !NotificationWatcher.Allowed("Orange", null, "")) return false;
        AddNotice(new IslandNotice(_ownId--, "Orange", title, text, IslandTime.NowMs, onClick));
        return true;
    }

    private void AddNotice(IslandNotice n)
    {
        _notices.Insert(0, n);
        if (_notices.Count > MaxNotices) _notices.RemoveRange(MaxNotices, _notices.Count - MaxNotices);
        Refresh();
    }

    /// <summary>Dismiss (✕) or click: the notice leaves the island; it stays in Windows' notification center.</summary>
    public void RemoveNotice(IslandNotice n)
    {
        if (_notices.Remove(n)) Refresh();
    }

    private void ExpireNotices()
    {
        // Not while the user is reading them: try again a moment after the island closes.
        if (_windows.Any(w => w.IsOpen)) { ArmNoticeExpiry(TimeSpan.FromSeconds(2)); return; }
        double cutoff = IslandTime.NowMs - NoticeLasts.TotalMilliseconds;
        if (_notices.RemoveAll(n => n.AtMs <= cutoff) > 0) Refresh();
        else ArmNoticeExpiry(null);
    }

    private void ArmNoticeExpiry(TimeSpan? after)
    {
        _noticeExpiry.Stop();
        if (_notices.Count == 0) return;
        var left = after ?? TimeSpan.FromMilliseconds(_notices.Min(n => n.AtMs) + NoticeLasts.TotalMilliseconds - IslandTime.NowMs);
        _noticeExpiry.Interval = left > TimeSpan.FromMilliseconds(50) ? left : TimeSpan.FromMilliseconds(50);
        _noticeExpiry.Start();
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

    public void Refresh()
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
        ArmNoticeExpiry(null);
        var notices = _notices.ToList();
        var panels = Hub.Panels();
        foreach (var w in _windows)
        {
            try { w.Update(acts, media, notices, panels); }
            catch (Exception ex) { JobRunner.Log($"Island: draw failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplays;
        _fullscreen?.Dispose();
        Hub.Changed -= Schedule;
        _pausedHide.Stop();
        _noticeExpiry.Stop();
        _notifications?.Dispose();
        foreach (var w in _windows) w.Close();
        _windows.Clear();
        Media?.Dispose();
        Hub.Dispose();
        Task.Run(_api.StopAsync).Wait(2000);
    }
}
