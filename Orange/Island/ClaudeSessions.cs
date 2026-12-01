using System.Text.Json;
using Orange.Core;

namespace Orange.Island;

/// <summary>
/// Claude Code sessions on this PC, fed by Claude Code's own HTTP hooks (see <see cref="ClaudeHooks"/>), shown as a
/// panel of the island. Permission requests wait here until the user clicks Allow / Deny in the island, or until
/// the wait runs out and Claude Code asks in the terminal as usual. Thread-safe: hooks arrive on Kestrel threads.
/// </summary>
public sealed class ClaudeSessions
{
    public const string App = "Claude", PanelId = "sessions";
    private const int MaxSessions = 8;
    private static readonly TimeSpan Forget = TimeSpan.FromHours(6);
    /// <summary>How long "Claude finished" (green ring) stays after a session stops.</summary>
    private static readonly TimeSpan DoneLasts = TimeSpan.FromSeconds(6);

    public enum State { Working, Waiting, Idle }

    public sealed class Session
    {
        public string Id = "";
        public string Folder = "";
        public State State = State.Idle;
        public string? Doing;
        public DateTime SeenUtc;
        /// <summary>The Claude Code process (found from the hook's connection), to bring its window forward.</summary>
        public uint Pid;
    }

    private sealed record Pending(string Id, string SessionId, string Tool, string What, TaskCompletionSource<string?> Answer);

    private readonly object _lock = new();
    private readonly Dictionary<string, Session> _sessions = new();
    private readonly List<Pending> _pending = [];
    private readonly IslandHub _hub;
    private readonly System.Threading.Timer _doneTimer;
    private DateTime _doneUntilUtc;
    private long _next;

    /// <summary>Show Orange's mascot for these sessions (in the collapsed island, Home and the tab).</summary>
    public bool ShowMascot { get; set; } = true;

    /// <summary>How long a permission request waits for the island before Claude Code asks in the terminal.</summary>
    public TimeSpan PermissionWait { get; set; } = TimeSpan.FromSeconds(120);

    public ClaudeSessions(IslandHub hub)
    {
        _hub = hub;
        _hub.Clicked += OnClick;
        _doneTimer = new System.Threading.Timer(_ => Publish()); // one shot: ends the "finished" moment
    }

    public IReadOnlyList<Session> Snapshot()
    {
        lock (_lock) return _sessions.Values.OrderByDescending(s => s.SeenUtc).ToList();
    }

    public int PendingCount { get { lock (_lock) return _pending.Count; } }

    /// <summary>One hook event from Claude Code. Returns the JSON to answer with, or null for "no opinion".
    /// Only PermissionRequest waits (for the island's answer); the rest return at once.
    /// <paramref name="caller"/> finds the sending process; it is asked once per session (and on SessionStart).</summary>
    public async Task<string?> HandleAsync(JsonElement e, CancellationToken ct, Func<uint>? caller = null)
    {
        string ev = Str(e, "hook_event_name") ?? "";
        string sid = Str(e, "session_id") ?? "";
        if (sid.Length == 0) return null;
        bool needPid;
        lock (_lock) needPid = ev == "SessionStart" || !_sessions.TryGetValue(sid, out var known) || known.Pid == 0;
        uint pid = needPid && caller is not null ? SafePid(caller) : 0;

        lock (_lock)
        {
            if (ev == "SessionEnd") { _sessions.Remove(sid); DropPending(sid); }
            else
            {
                var s = Touch(sid, Str(e, "cwd"));
                if (pid != 0) s.Pid = pid;
                switch (ev)
                {
                    case "SessionStart": s.State = State.Idle; s.Doing = null; break;
                    case "UserPromptSubmit": s.State = State.Working; s.Doing = null; _doneUntilUtc = default; break;
                    case "PreToolUse": s.State = State.Working; s.Doing = Describe(e); break;
                    case "PostToolUse": if (s.State == State.Waiting && !_pending.Any(p => p.SessionId == sid)) s.State = State.Working; break;
                    case "Notification":
                        // A permission prompt in the terminal (or Claude waiting for the user's next message).
                        string type = Str(e, "notification_type") ?? "";
                        if (type == "idle_prompt") { s.State = State.Idle; s.Doing = null; }
                        else if (type == "permission_prompt") s.State = State.Waiting;
                        break;
                    case "Stop":
                        s.State = State.Idle; s.Doing = null; DropPending(sid);
                        _doneUntilUtc = DateTime.UtcNow + DoneLasts;
                        _doneTimer.Change(DoneLasts + TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan);
                        break;
                }
            }
        }

        if (ev != "PermissionRequest") { Publish(); return null; }
        return await AskAsync(e, sid, ct);
    }

    private async Task<string?> AskAsync(JsonElement e, string sid, CancellationToken ct)
    {
        string tool = Str(e, "tool_name") ?? "?";
        Pending p;
        lock (_lock)
        {
            var s = Touch(sid, Str(e, "cwd"));
            s.State = State.Waiting;
            p = new Pending("p" + ++_next, sid, tool, Describe(e) ?? tool, new(TaskCreationOptions.RunContinuationsAsynchronously));
            _pending.Add(p);
        }
        Publish();
        string? answer = null;
        try { answer = await p.Answer.Task.WaitAsync(PermissionWait, ct); }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { } // Claude Code gave up on the hook (Esc, or its own timeout)
        lock (_lock)
        {
            _pending.Remove(p);
            if (_sessions.TryGetValue(sid, out var s) && !_pending.Any(x => x.SessionId == sid))
                s.State = answer is null ? State.Waiting : State.Working; // no answer: the terminal asks now
        }
        Publish();
        return answer;
    }

    private static uint SafePid(Func<uint> caller)
    {
        try { return caller(); }
        catch (Exception ex) { JobRunner.Log($"Claude: could not tell which process sent a hook: {ex.Message}"); return 0; }
    }

    /// <summary>Allow / Deny / "Ask in terminal" clicked on a pending row, or a session row clicked ("open").
    /// Clicks come from the island, on the UI thread.</summary>
    private void OnClick(string app, IslandEvent ev)
    {
        if (!app.Equals(App, StringComparison.OrdinalIgnoreCase) || ev.Item is null) return;
        if (ev.Action == "open")
        {
            uint pid;
            lock (_lock) pid = _sessions.TryGetValue(ev.Item, out var s) ? s.Pid : 0;
            Orange.Input.SessionWindow.Focus(pid);
            return;
        }
        Pending? p;
        lock (_lock) p = _pending.FirstOrDefault(x => x.Id == ev.Item);
        if (p is null) return;
        string? json = ev.Action switch
        {
            "allow" => Decision("allow", null),
            "deny" => Decision("deny", Loc.T("Denied from Orange's island.")),
            _ => null, // "terminal": no opinion, Claude Code shows its own prompt
        };
        p.Answer.TrySetResult(json);
    }

    internal static string Decision(string behavior, string? message)
    {
        var decision = new Dictionary<string, object> { ["behavior"] = behavior };
        if (message is not null) decision["message"] = message;
        return JsonSerializer.Serialize(new { hookSpecificOutput = new { hookEventName = "PermissionRequest", decision } });
    }

    private Session Touch(string sid, string? cwd)
    {
        if (!_sessions.TryGetValue(sid, out var s))
        {
            // Sessions that ended without SessionEnd (killed terminal) are forgotten after a while.
            foreach (var old in _sessions.Values.Where(x => DateTime.UtcNow - x.SeenUtc > Forget).Select(x => x.Id).ToList())
                _sessions.Remove(old);
            if (_sessions.Count >= MaxSessions)
                _sessions.Remove(_sessions.Values.MinBy(x => x.SeenUtc)!.Id);
            _sessions[sid] = s = new Session { Id = sid };
        }
        if (!string.IsNullOrEmpty(cwd)) s.Folder = Path.GetFileName(cwd.TrimEnd('\\', '/')) is { Length: > 0 } f ? f : cwd;
        s.SeenUtc = DateTime.UtcNow;
        return s;
    }

    private void DropPending(string sid)
    {
        foreach (var p in _pending.Where(p => p.SessionId == sid).ToList()) p.Answer.TrySetResult(null);
    }

    /// <summary>"Bash · npm test", "Edit · Program.cs"… short enough for one row.</summary>
    internal static string? Describe(JsonElement e)
    {
        string? tool = Str(e, "tool_name");
        if (tool is null) return null;
        if (!e.TryGetProperty("tool_input", out var input) || input.ValueKind != JsonValueKind.Object) return tool;
        string? arg = Str(input, "command") ?? Str(input, "description") ?? FileName(Str(input, "file_path") ?? Str(input, "notebook_path"))
            ?? Str(input, "pattern") ?? Str(input, "url") ?? Str(input, "query") ?? Str(input, "prompt");
        if (string.IsNullOrWhiteSpace(arg)) return tool;
        arg = arg.ReplaceLineEndings(" ").Trim();
        if (arg.Length > 120) arg = arg[..120] + "…";
        return tool + " · " + arg;
    }

    private static string? FileName(string? path) => path is null ? null : Path.GetFileName(path);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Redraws the island's "Code" tab. It stays with no session too: it also holds the Claude usage.</summary>
    public void Publish()
    {
        IslandPanel panel;
        lock (_lock) panel = BuildPanel();
        _hub.SetPanel(App, panel);
    }

    private IslandPanel BuildPanel()
    {
        var sections = new List<IslandSection>();
        if (_pending.Count > 0)
            sections.Add(new IslandSection
            {
                Title = Loc.T("Needs your permission"),
                Rows = _pending.Select(p => new IslandRow
                {
                    Id = p.Id,
                    Title = p.What,
                    Subtitle = _sessions.TryGetValue(p.SessionId, out var s) ? s.Folder : null,
                    Accent = "#E8A33D",
                    Actions =
                    [
                        new IslandAction { Id = "allow", Label = Loc.T("Allow"), Style = "ok" },
                        new IslandAction { Id = "deny", Label = Loc.T("Deny"), Style = "danger" },
                        new IslandAction { Id = "terminal", Label = Loc.T("Terminal") },
                    ],
                }).ToList(),
            });
        if (_sessions.Count > 0)
            sections.Add(new IslandSection
        {
            Title = Loc.T("Sessions"),
            Rows = _sessions.Values.OrderByDescending(s => s.SeenUtc).Select(s => new IslandRow
            {
                Id = s.Id,
                Title = s.Folder.Length > 0 ? s.Folder : Loc.T("Claude Code"),
                Subtitle = s.State switch
                {
                    State.Working => s.Doing ?? Loc.T("Working…"),
                    State.Waiting => Loc.T("Waiting for you"),
                    _ => Loc.T("Done"),
                },
                Accent = s.State switch { State.Working => "#D97757", State.Waiting => "#E8A33D", _ => "#6FBF73" },
                Opens = s.Pid != 0,
            }).ToList(),
        });

        int waiting = _pending.Count;
        int working = _sessions.Values.Count(s => s.State == State.Working);
        bool done = waiting == 0 && working == 0 && DateTime.UtcNow < _doneUntilUtc;
        string mood = waiting > 0 ? "waiting" : working > 0 ? "working" : done ? "done" : "idle";
        return new IslandPanel
        {
            IsClaude = true,
            Mascot = ShowMascot ? mood : null,
            Id = PanelId,
            Title = "Code",
            Empty = Loc.T("No Claude Code sessions right now."),
            Icon = "claude",
            Accent = "#D97757",
            Badge = waiting > 0 ? waiting : null,
            Live = waiting > 0 ? new IslandLive { Text = Loc.T("Claude needs permission") }
                : working > 0 ? new IslandLive { Text = working == 1 ? Loc.T("Claude is working") : Loc.F("{0} Claude sessions working", working) }
                : done ? new IslandLive { Text = Loc.T("Claude finished") }
                : null,
            Sections = sections,
            Ttl = 86400,
        };
    }
}
