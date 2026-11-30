using Orange.Core;
using Windows.Media.Control;

namespace Orange.Island;

/// <summary>What is playing on the PC, from Windows' media controls (the volume flyout): any player that
/// publishes there (YouTube Music apps, Spotify, browsers…).</summary>
public sealed record MediaInfo(string Title, bool Playing, double Position, double Duration, double AtMs, double PausedSinceMs);

/// <summary>
/// Follows Windows' media sessions through their events (no polling) and exposes the one to show:
/// the one playing, else the one Windows calls current. Events arrive on WinRT threads; <see cref="Changed"/> too.
/// </summary>
public sealed class MediaWatcher : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _mgr;
    private readonly HashSet<GlobalSystemMediaTransportControlsSession> _hooked = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public MediaInfo? Current { get; private set; }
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

    private GlobalSystemMediaTransportControlsSession? Pick()
    {
        if (_mgr is null) return null;
        var sessions = _mgr.GetSessions();
        return sessions.FirstOrDefault(s => s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
               ?? _mgr.GetCurrentSession();
    }

    private async Task RefreshAsync()
    {
        if (_disposed || _mgr is null) return;
        await _gate.WaitAsync();
        try
        {
            foreach (var s in _mgr.GetSessions())
            {
                if (!_hooked.Add(s)) continue;
                s.MediaPropertiesChanged += (_, _) => _ = RefreshAsync();
                s.PlaybackInfoChanged += (_, _) => _ = RefreshAsync();
                s.TimelinePropertiesChanged += (_, _) => _ = RefreshAsync();
            }
            Current = await ReadAsync(Pick(), Current);
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Island: could not read media: {ex.Message}");
            Current = null;
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private static async Task<MediaInfo?> ReadAsync(GlobalSystemMediaTransportControlsSession? s, MediaInfo? prev)
    {
        if (s is null) return null;
        var props = await s.TryGetMediaPropertiesAsync();
        var title = props?.Title ?? "";
        if (title.Length == 0) return null;
        bool playing = s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var tl = s.GetTimelineProperties();
        double now = IslandTime.NowMs;
        double pos = tl.Position.TotalSeconds;
        double updated = tl.LastUpdatedTime.ToUnixTimeMilliseconds();
        // The position is as of its last update: while playing, add the time since then.
        if (playing && updated > 0 && updated <= now) pos += (now - updated) / 1000;
        double since = playing ? 0 : prev is { Playing: false } p && p.Title == title ? p.PausedSinceMs : now;
        return new MediaInfo(title, playing, Math.Max(0, pos), Math.Max(0, tl.EndTime.TotalSeconds), now, since);
    }

    public async Task ControlAsync(string action, double seconds = 0)
    {
        try
        {
            var s = Pick();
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
