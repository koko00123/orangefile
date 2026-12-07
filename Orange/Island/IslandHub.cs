namespace Orange.Island;

/// <summary>
/// Activities sent by other apps, and the clicks waiting to go back to them. Thread-safe: the API writes from
/// Kestrel threads, the island reads on the UI thread through <see cref="Changed"/>.
/// No polling: expiry uses one timer set to the next deadline.
/// </summary>
public sealed class IslandHub : IDisposable
{
    private const int MaxActivitiesPerApp = 4, MaxPanelsPerApp = 4;
    private readonly object _lock = new();
    private readonly Dictionary<string, IslandActivity> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IslandPanel> _panels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<IslandEvent>> _events = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TaskCompletionSource> _waiters = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Timer _expiry;
    private long _seq;

    public IslandHub() => _expiry = new System.Threading.Timer(_ => Expire());

    /// <summary>Raised (on any thread) when an activity is added, changed or removed.</summary>
    public event Action? Changed;

    private static string Key(string app, string id) => app + "/" + id;

    public IReadOnlyList<IslandActivity> Snapshot()
    {
        lock (_lock) return _items.Values.OrderBy(a => a.App).ThenBy(a => a.Id).ToList();
    }

    public IReadOnlyList<IslandPanel> Panels()
    {
        lock (_lock) return _panels.Values.OrderBy(p => p.App).ThenBy(p => p.Id).ToList();
    }

    public bool SetPanel(string app, IslandPanel p)
    {
        p.App = app;
        p.Ttl = Math.Clamp(p.Ttl, 5, 86400);
        p.ExpiresUtc = DateTime.UtcNow.AddSeconds(p.Ttl);
        lock (_lock)
        {
            if (!_panels.ContainsKey(Key(app, p.Id)) && _panels.Values.Count(x => x.App.Equals(app, StringComparison.OrdinalIgnoreCase)) >= MaxPanelsPerApp)
                return false;
            _panels[Key(app, p.Id)] = p;
            ScheduleExpiry();
        }
        Changed?.Invoke();
        return true;
    }

    public void RemovePanel(string app, string id)
    {
        bool removed;
        lock (_lock)
        {
            removed = _panels.Remove(Key(app, id));
            ScheduleExpiry();
        }
        if (removed) Changed?.Invoke();
    }

    public bool Set(string app, IslandActivity a)
    {
        a.App = app;
        a.Ttl = Math.Clamp(a.Ttl, 5, 3600);
        a.ExpiresUtc = DateTime.UtcNow.AddSeconds(a.Ttl);
        lock (_lock)
        {
            if (!_items.ContainsKey(Key(app, a.Id)) && _items.Values.Count(x => x.App.Equals(app, StringComparison.OrdinalIgnoreCase)) >= MaxActivitiesPerApp)
                return false;
            _items[Key(app, a.Id)] = a;
            ScheduleExpiry();
        }
        Changed?.Invoke();
        return true;
    }

    public void Remove(string app, string id)
    {
        bool removed;
        lock (_lock)
        {
            removed = _items.Remove(Key(app, id));
            ScheduleExpiry();
        }
        if (removed) Changed?.Invoke();
    }

    /// <summary>A click in the island: queued for the app and wakes up its long-poll.</summary>
    public void Send(IslandActivity a, string? action, string? item = null, bool? done = null) => Send(a.App, a.Id, action, item, done);

    public void Send(string app, string id, string? action, string? item = null, bool? done = null, string? text = null)
    {
        IslandEvent ev;
        lock (_lock)
        {
            if (!_events.TryGetValue(app, out var list)) _events[app] = list = [];
            list.Add(ev = new IslandEvent(++_seq, id, action, item, done, text));
            if (list.Count > 50) list.RemoveRange(0, list.Count - 50);
            if (_waiters.Remove(app, out var w)) w.TrySetResult();
        }
        try { Clicked?.Invoke(app, ev); }
        catch (Exception ex) { Orange.Core.JobRunner.Log($"Island: click handler failed: {ex.Message}"); }
    }

    /// <summary>A click, for listeners inside Orange (Claude Code approvals); outside apps use the long-poll.</summary>
    public event Action<string, IslandEvent>? Clicked;

    /// <summary>Events after <paramref name="after"/>, waiting up to <paramref name="wait"/> for a new one.</summary>
    public async Task<(long Seq, List<IslandEvent> Events)> WaitEventsAsync(string app, long after, TimeSpan wait, CancellationToken ct)
    {
        Task waitTask;
        lock (_lock)
        {
            var now = Pending(app, after);
            if (now.Count > 0 || after > _seq) return (_seq, now);
            if (!_waiters.TryGetValue(app, out var tcs)) _waiters[app] = tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = tcs.Task;
        }
        try { await waitTask.WaitAsync(wait, ct); } catch (TimeoutException) { } catch (OperationCanceledException) { }
        lock (_lock) return (_seq, Pending(app, after));
    }

    private List<IslandEvent> Pending(string app, long after) =>
        _events.TryGetValue(app, out var list) ? list.Where(e => e.Seq > after).ToList() : [];

    private void ScheduleExpiry()
    {
        if (_items.Count == 0 && _panels.Count == 0) { _expiry.Change(Timeout.Infinite, Timeout.Infinite); return; }
        var next = _items.Values.Select(a => a.ExpiresUtc).Concat(_panels.Values.Select(p => p.ExpiresUtc)).Min() - DateTime.UtcNow;
        _expiry.Change(next < TimeSpan.Zero ? TimeSpan.Zero : next + TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan);
    }

    private void Expire()
    {
        bool removed = false;
        lock (_lock)
        {
            foreach (var k in _items.Where(p => p.Value.ExpiresUtc <= DateTime.UtcNow).Select(p => p.Key).ToList())
                removed |= _items.Remove(k);
            foreach (var k in _panels.Where(p => p.Value.ExpiresUtc <= DateTime.UtcNow).Select(p => p.Key).ToList())
                removed |= _panels.Remove(k);
            ScheduleExpiry();
        }
        if (removed) Changed?.Invoke();
    }

    public void Dispose() => _expiry.Dispose();
}
