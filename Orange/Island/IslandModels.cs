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
    /// <summary>The app's own picture (a PNG data: URL, see <see cref="IslandImage"/>), drawn in place of the dot.</summary>
    public string? Image { get; set; }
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
    /// <summary>
    /// "open" or "reveal": Orange itself opens <see cref="Path"/> or shows it selected in its folder on click,
    /// because browser extensions can't (opening needs a click inside the browser; their worker may be asleep).
    /// </summary>
    public string? Run { get; set; }
    /// <summary>Local file for <see cref="Run"/>: a full path on a local drive.</summary>
    public string? Path { get; set; }
}

/// <summary>
/// A tab another app adds to the island's tab bar (downloads, tasks, calendar…): sections of rows with
/// checkboxes, progress bars and buttons. Optional <see cref="Live"/> also shows in the collapsed island.
/// </summary>
public sealed class IslandPanel
{
    public string Id { get; set; } = "";
    /// <summary>Set by the API from the URL.</summary>
    public string App { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>A name from <see cref="IslandIcons"/> (download, tasks, calendar…).</summary>
    public string? Icon { get; set; }
    /// <summary>The app's own picture (a PNG data: URL, see <see cref="IslandImage"/>), drawn in place of the icon.</summary>
    public string? Image { get; set; }
    public string? Accent { get; set; }
    /// <summary>Small number on the tab (new items).</summary>
    public int? Badge { get; set; }
    /// <summary>Shown in the collapsed island while set (a download in progress…).</summary>
    public IslandLive? Live { get; set; }
    public List<IslandSection>? Sections { get; set; }
    /// <summary>Text when there are no rows.</summary>
    public string? Empty { get; set; }
    /// <summary>Buttons under the rows (e.g. "Open ONTY").</summary>
    public List<IslandAction>? Actions { get; set; }
    /// <summary>A small month view beside the rows; clicking a day sends action "day" with item "yyyy-MM-dd".</summary>
    public IslandCalendar? Calendar { get; set; }
    /// <summary>A text box under the rows; Enter sends action "input" with what was typed in <see cref="IslandEvent.Text"/>.</summary>
    public IslandInput? Input { get; set; }
    public int Ttl { get; set; } = 600;

    /// <summary>Orange's own Claude Code panel only: the mascot's state ("working", "waiting", "done", "idle"),
    /// or null when the mascot is turned off. Not settable through the API.</summary>
    [JsonIgnore] public string? Mascot { get; set; }
    /// <summary>Orange's own Claude Code panel (gets a card in Home). Not settable through the API.</summary>
    [JsonIgnore] public bool IsClaude { get; set; }

    [JsonIgnore] public DateTime ExpiresUtc { get; set; }
    [JsonIgnore] public string Key => (App + "/" + Id).ToLowerInvariant();
}

public sealed class IslandInput
{
    /// <summary>Grey hint shown while the box is empty.</summary>
    public string? Placeholder { get; set; }
}

public sealed class IslandLive
{
    public string Text { get; set; } = "";
    /// <summary>0..1, drawn as a small ring; null = no ring.</summary>
    public double? Progress { get; set; }
}

public sealed class IslandCalendar
{
    /// <summary>Days that have something ("yyyy-MM-dd"): drawn with a dot.</summary>
    public List<string>? Marks { get; set; }
    /// <summary>The day the rows are about ("yyyy-MM-dd"); null = today.</summary>
    public string? Selected { get; set; }
}

public sealed class IslandSection
{
    public string? Title { get; set; }
    public List<IslandRow>? Rows { get; set; }
}

public sealed class IslandRow
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Subtitle { get; set; }
    public string? Accent { get; set; }
    /// <summary>null = no checkbox; true/false = a box the user can tick.</summary>
    public bool? Done { get; set; }
    /// <summary>0..1 progress bar under the row; null = none.</summary>
    public double? Progress { get; set; }
    public List<IslandAction>? Actions { get; set; }
    /// <summary>Orange's own rows (Claude Code sessions): clicking the row sends action "open". Not settable through the API.</summary>
    [JsonIgnore] public bool Opens { get; set; }
}

/// <summary>Icon names apps may use, mapped to Segoe Fluent Icons glyphs.</summary>
public static class IslandIcons
{
    public static string Glyph(string? name) => name switch
    {
        "home" => "\uE80F",
        "music" => "\uE8D6",
        "ai" => "\uE945",
        "download" => "\uE896",
        "tasks" => "\uE9D5",
        "calendar" => "\uE787",
        "note" => "\uE70B",
        "timer" => "\uE916",
        "star" => "\uE734",
        "bell" => "\uEA8F",
        _ => "\uE71D",
    };
}

/// <summary>A click in the island, delivered to the owning app. <see cref="Activity"/> is the activity's or
/// the panel's id; for a panel row, <see cref="Item"/> is the row's id.</summary>
public sealed record IslandEvent(long Seq, string Activity, string? Action, string? Item, bool? Done, string? Text = null);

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
