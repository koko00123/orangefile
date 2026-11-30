using Orange.Core;
using Windows.Media.Control;

namespace Orange.Island;

/// <summary>What is playing on the PC, from Windows' media controls (the volume flyout): any player that
/// publishes there (YouTube Music apps, Spotify, browsers…). <see cref="Source"/> names the app;
/// <see cref="Index"/>/<see cref="Count"/> place it among the sources there are.</summary>
public sealed record MediaInfo(string Title, bool Playing, double Position, double Duration, double AtMs, double PausedSinceMs,
    string Source = "", int Index = 0, int Count = 1);

/// <summary>One audio source in the list (music tab).</summary>
public sealed record MediaSource(string Source, string Title, bool Playing);

/// <summary>
/// Follows Windows' media sessions through their events (no polling) and exposes the one to show:
/// the one the user picked with <see cref="Cycle"/>, else the one playing, else the one Windows calls current.
/// Events arrive on WinRT threads; <see cref="Changed"/> too.
/// </summary>
public sealed class MediaWatcher : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _mgr;
    private readonly HashSet<GlobalSystemMediaTransportControlsSession> _hooked = [];
    private readonly Dictionary<GlobalSystemMediaTransportControlsSession, double> _pausedSince = [];
    private readonly Dictionary<GlobalSystemMediaTransportControlsSession, bool> _wasPlaying = [];
    private readonly Dictionary<string, string> _names = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private GlobalSystemMediaTransportControlsSession? _picked; // chosen by the user with the wheel
    private GlobalSystemMediaTransportControlsSession? _shown;
    private bool _disposed;

    public MediaInfo? Current { get; private set; }
    /// <summary>Every source with something to show, in the order the wheel walks them.</summary>
    public IReadOnlyList<MediaSource> Sources { get; private set; } = [];
    public event Action? Changed;

    public async Task StartAsync()
    {
        try
        {
            _mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _mgr.SessionsChanged += (_, _) => _ = RefreshAsync();
            _mgr.CurrentSessionChanged += (_, _) => _ = RefreshAsync();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Island: media controls unavailable: {ex.Message}");
        }
    }

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSession s) =>
        s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

    /// <summary>Show the source at <paramref name="index"/> in <see cref="Sources"/>. Called from the UI thread.</summary>
    public async Task SelectAsync(int index)
    {
        if (_disposed || _mgr is null) return;
        await _gate.WaitAsync();
        try
        {
            var list = await ListAsync();
            if (index >= 0 && index < list.Count) _picked = list[index].Session;
        }
        catch (Exception ex) { JobRunner.Log($"Island: could not switch media source: {ex.Message}"); }
        finally { _gate.Release(); }
        await RefreshAsync();
    }

    /// <summary>Show the next (+1) or previous (-1) source that has something to show. Called from the UI thread.</summary>
    public async Task CycleAsync(int step)
    {
        if (_disposed || _mgr is null) return;
        await _gate.WaitAsync();
        try
        {
            var list = await ListAsync();
            if (list.Count < 2) return;
            int i = _shown is null ? 0 : list.FindIndex(x => ReferenceEquals(x.Session, _shown));
            _picked = list[((i < 0 ? 0 : i) + step % list.Count + list.Count) % list.Count].Session;
        }
        catch (Exception ex) { JobRunner.Log($"Island: could not switch media source: {ex.Message}"); }
        finally { _gate.Release(); }
        await RefreshAsync();
    }

    /// <summary>Sessions with a title, in Windows' order (stable, so the wheel walks them predictably).</summary>
    private async Task<List<(GlobalSystemMediaTransportControlsSession Session, string Title)>> ListAsync()
    {
        var list = new List<(GlobalSystemMediaTransportControlsSession, string)>();
        foreach (var s in _mgr!.GetSessions())
        {
            try
            {
                var title = (await s.TryGetMediaPropertiesAsync())?.Title ?? "";
                if (title.Length > 0) list.Add((s, title));
            }
            catch (Exception ex) { JobRunner.Log($"Island: could not read a media session: {ex.Message}"); }
        }
        return list;
    }

    private async Task RefreshAsync()
    {
        if (_disposed || _mgr is null) return;
        await _gate.WaitAsync();
        try
        {
            var all = _mgr.GetSessions();
            foreach (var s in all)
            {
                if (!_hooked.Add(s)) continue;
                s.MediaPropertiesChanged += (_, _) => _ = RefreshAsync();
                s.PlaybackInfoChanged += (_, _) => _ = RefreshAsync();
                s.TimelinePropertiesChanged += (_, _) => _ = RefreshAsync();
            }
            // Forget sessions that closed (their apps quit), so nothing piles up.
            _hooked.RemoveWhere(s => !all.Contains(s));
            foreach (var gone in _pausedSince.Keys.Where(s => !_hooked.Contains(s)).ToList()) _pausedSince.Remove(gone);
            foreach (var gone in _wasPlaying.Keys.Where(s => !_hooked.Contains(s)).ToList()) _wasPlaying.Remove(gone);

            var list = await ListAsync();
            double now = IslandTime.NowMs;
            bool otherStarted = false;
            foreach (var (s, _) in list)
            {
                bool playing = IsPlaying(s);
                if (playing && _wasPlaying.TryGetValue(s, out var was) && !was && !ReferenceEquals(s, _picked)) otherStarted = true;
                _wasPlaying[s] = playing;
                if (playing) _pausedSince.Remove(s);
                else _pausedSince.TryAdd(s, now);
            }
            // The user's pick holds until it goes away or another source starts playing.
            if (_picked is not null && (otherStarted || !list.Any(x => ReferenceEquals(x.Session, _picked)))) _picked = null;

            int idx = _picked is not null ? list.FindIndex(x => ReferenceEquals(x.Session, _picked)) : -1;
            if (idx < 0) idx = list.FindIndex(x => IsPlaying(x.Session));
            if (idx < 0 && _mgr.GetCurrentSession() is { } cur) idx = list.FindIndex(x => ReferenceEquals(x.Session, cur));
            if (idx < 0 && list.Count > 0) idx = 0;

            _shown = idx >= 0 ? list[idx].Session : null;
            Sources = list.Select(x => new MediaSource(SourceName(x.Session.SourceAppUserModelId), x.Title, IsPlaying(x.Session))).ToList();
            Current = _shown is null ? null : Read(_shown, list[idx].Title, now, idx, list.Count);
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Island: could not read media: {ex.Message}");
            Current = null;
            _shown = null;
            Sources = [];
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private MediaInfo Read(GlobalSystemMediaTransportControlsSession s, string title, double now, int index, int count)
    {
        bool playing = IsPlaying(s);
        var tl = s.GetTimelineProperties();
        double pos = tl.Position.TotalSeconds;
        double updated = tl.LastUpdatedTime.ToUnixTimeMilliseconds();
        // The position is as of its last update: while playing, add the time since then.
        if (playing && updated > 0 && updated <= now) pos += (now - updated) / 1000;
        double since = playing ? 0 : _pausedSince.GetValueOrDefault(s, now);
        return new MediaInfo(title, playing, Math.Max(0, pos), Math.Max(0, tl.EndTime.TotalSeconds), now, since,
            SourceName(s.SourceAppUserModelId), index, count);
    }

    /// <summary>A readable name for the app behind a session ("chrome.exe" → "Chrome"). Cached.</summary>
    private string SourceName(string? aumid)
    {
        aumid ??= "";
        if (_names.TryGetValue(aumid, out var name)) return name;
        name = "";
        try
        {
            // Store apps (Spotify, Media Player…) know their own display name.
            if (aumid.Contains('!')) name = Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(aumid).DisplayInfo.DisplayName;
        }
        catch { /* not a packaged app: fall back below */ }
        if (name.Length == 0) name = FriendlyName(aumid);
        _names[aumid] = name;
        return name;
    }

    internal static string FriendlyName(string aumid)
    {
        var n = aumid;
        int bang = n.LastIndexOf('!');
        if (bang >= 0) n = n[(bang + 1)..];
        n = System.IO.Path.GetFileName(n.Replace('/', '\\'));
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        // Browsers register ids like "Vivaldi.MNKAF…" (name + install code): keep the name.
        else if (n.IndexOf('.') is > 0 and var dot) n = n[..dot];
        return n.ToLowerInvariant() switch
        {
            "" => "",
            "chrome" => "Chrome",
            "msedge" or "microsoftedge" => "Edge",
            "firefox" or "308046b0af4a39cb" => "Firefox", // Firefox registers under this id
            "opera" => "Opera",
            "brave" => "Brave",
            "vivaldi" => "Vivaldi",
            "spotify" => "Spotify",
            _ => char.ToUpperInvariant(n[0]) + n[1..],
        };
    }

    public async Task ControlAsync(string action, double seconds = 0)
    {
        try
        {
            var s = _shown; // the one on screen, so the buttons act on what the user sees
            if (s is null) return;
            _ = action switch
            {
                "toggle" => await s.TryTogglePlayPauseAsync(),
                "next" => await s.TrySkipNextAsync(),
                "prev" => await s.TrySkipPreviousAsync(),
                "seek" => await s.TryChangePlaybackPositionAsync((long)(Math.Max(0, seconds) * 10_000_000)),
                _ => false,
            };
        }
        catch (Exception ex) { JobRunner.Log($"Island: media {action} failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        _disposed = true;
        _gate.Dispose();
    }
}
