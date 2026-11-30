using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Orange.Core;

namespace Orange.Island;

/// <summary>Claude plan limits: how much of the 5-hour session and of the week is used (0–100).</summary>
public sealed record AiUsage(double? SessionUsed, DateTimeOffset? SessionResets, double? WeekUsed, DateTimeOffset? WeekResets,
    string? Plan, string? Error, DateTimeOffset At);

/// <summary>
/// Reads the user's Claude plan usage with Claude Code's own sign-in (~/.claude/.credentials.json), the way
/// Claude Code's /usage does. Only when asked (the island's AI tab opens), never in the background.
/// The token is read, sent only to api.anthropic.com, and never stored or logged; it is never refreshed here
/// (refreshing would rotate Claude Code's own token).
/// </summary>
public static class ClaudeUsage
{
    // TODO(verify): not a documented public API; the response shape may change. Failures show as a message.
    private const string Url = "https://api.anthropic.com/api/oauth/usage";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private static string CredentialsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");

    public static async Task<AiUsage> FetchAsync()
    {
        var now = DateTimeOffset.Now;
        string? token, plan;
        try
        {
            if (!File.Exists(CredentialsPath)) return Fail("Sign in to Claude Code to see your usage.");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(CredentialsPath));
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out var o)) return Fail("Sign in to Claude Code to see your usage.");
            token = o.TryGetProperty("accessToken", out var t) ? t.GetString() : null;
            plan = o.TryGetProperty("subscriptionType", out var p) ? p.GetString() : null;
            if (o.TryGetProperty("expiresAt", out var e) && e.TryGetInt64(out var exp) && DateTimeOffset.FromUnixTimeMilliseconds(exp) < DateTimeOffset.UtcNow)
                return Fail("Claude Code's sign-in expired: open Claude Code to renew it.");
            if (string.IsNullOrEmpty(token)) return Fail("Sign in to Claude Code to see your usage.");
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Island: could not read Claude Code's sign-in: {ex.Message}");
            return Fail("Could not read your Claude usage.");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, Url);
            req.Headers.Authorization = new("Bearer", token);
            req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            req.Headers.UserAgent.ParseAdd("Orange-Island");
            using var res = await Http.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.Unauthorized) return Fail("Claude Code's sign-in expired: open Claude Code to renew it.");
            if (!res.IsSuccessStatusCode)
            {
                JobRunner.Log($"Island: Claude usage answered {(int)res.StatusCode}.");
                return Fail("Could not read your Claude usage.");
            }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var (su, sr) = Window(doc.RootElement, "five_hour");
            var (wu, wr) = Window(doc.RootElement, "seven_day");
            return new AiUsage(su, sr, wu, wr, plan, null, now);
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Island: could not read Claude usage: {ex.Message}");
            return Fail("Could not read your Claude usage. Are you online?");
        }

        AiUsage Fail(string msg) => new(null, null, null, null, null, Loc.T(msg), now);
    }

    private static (double?, DateTimeOffset?) Window(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return (null, null);
        double? used = w.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() : null;
        DateTimeOffset? resets = w.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(r.GetString(), out var at) ? at.ToLocalTime() : null;
        return (used, resets);
    }
}
