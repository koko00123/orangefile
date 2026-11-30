using System.Text.Json.Serialization;

namespace Orange.Island;

/// <summary>
/// Something another app shows in the island: a timer, a checklist and buttons.
/// Apps send it to the local Island API (see docs/island/API.md); the island draws it and sends clicks back.
/// </summary>
public sealed class IslandActivity
{
    public string Id { get; set; } = "";
    /// <summary>Display name of the app that owns it (e.g. "ONTY"). Set by the API from the URL.</summary>
    public string App { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Small line above the title (e.g. "Task", "Pomodoro · break").</summary>
    public string? Subtitle { get; set; }
    /// <summary>#RRGGBB used for the status dot and the progress bar.</summary>
    public string? Accent { get; set; }
    public IslandTimer? Timer { get; set; }
    public List<IslandDetail>? Details { get; set; }
    public string? Notes { get; set; }
    public List<IslandAction>? Actions { get; set; }
    /// <summary>Seconds the activity lives without being sent again (crashed apps don't leave it behind).</summary>
    public int Ttl { get; set; } = 120;

    [JsonIgnore] public DateTime ExpiresUtc { get; set; }
}

/// <summary>A clock the island counts by itself, so apps only send changes (start, pause…), not every second.</summary>
public sealed class IslandTimer
{
    /// <summary>"countdown" or "stopwatch".</summary>
    public string Mode { get; set; } = "countdown";
    public bool Running { get; set; }
    /// <summary>Countdown, running: when it reaches zero (Unix ms).</summary>
    public double? EndsAt { get; set; }
    /// <summary>Countdown, paused: seconds left.</summary>
    public double? Remaining { get; set; }
    /// <summary>Stopwatch, running: when it would have started without pauses (Unix ms).</summary>
    public double? StartedAt { get; set; }
    /// <summary>Stopwatch, paused: seconds counted.</summary>
    public double? Elapsed { get; set; }
    /// <summary>Full length in seconds, for the progress bar (optional).</summary>
    public double? Total { get; set; }
    /// <summary>Countdown keeps counting past zero as "+m:ss" (shown in red) instead of stopping at 0:00.</summary>
    public bool Overtime { get; set; }

    /// <summary>Seconds to show now: left (countdown, negative when over) or counted (stopwatch).</summary>
    public double SecondsAt(double nowMs)
    {
        if (Mode == "stopwatch")
            return Running && StartedAt is { } s ? (nowMs - s) / 1000 : Elapsed ?? 0;
        double left = Running && EndsAt is { } e ? (e - nowMs) / 1000 : Remaining ?? 0;
        return Overtime ? left : Math.Max(0, left);
    }

    /// <summary>0..1 for the progress bar, or null without <see cref="Total"/>.</summary>
    public double? ProgressAt(double nowMs)
    {
        if (Total is not > 0) return null;
        double sec = SecondsAt(nowMs);
        double done = Mode == "stopwatch" ? sec : Total.Value - sec;
        return Math.Clamp(done / Total.Value, 0, 1);
    }
}

public sealed class IslandDetail
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>null = plain line; true/false = checklist item the user can tick.</summary>
    public bool? Done { get; set; }
}

public sealed class IslandAction
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>"primary", "ok", "danger" or null.</summary>
    public string? Style { get; set; }
    /// <summary>Needs a second click (stop, finish…).</summary>
    public bool Confirm { get; set; }
}

/// <summary>A click in the island, delivered to the owning app.</summary>
public sealed record IslandEvent(long Seq, string Activity, string? Action, string? Item, bool? Done);

public static class IslandTime
{
    public static double NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>m:ss, h:mm:ss, or +m:ss when negative (countdown past zero).</summary>
    public static string Format(double seconds)
    {
        bool over = seconds < 0;
        long s = (long)(over ? Math.Ceiling(-seconds) : Math.Ceiling(seconds - 0.001));
        if (s < 0) s = 0;
        string t = s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
        return over ? "+" + t : t;
    }
}
