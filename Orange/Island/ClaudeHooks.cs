using System.Text.Json;
using System.Text.Json.Nodes;
using Orange.Core;

namespace Orange.Island;

/// <summary>
/// Adds / removes Orange's HTTP hooks in Claude Code's user settings (~/.claude/settings.json), so every Claude Code
/// session on this PC reports to the island. Only entries whose URL is Orange's are touched; everything else in the
/// file stays as it was. A copy of the file is kept next to it before each change.
/// If Orange isn't running, Claude Code just can't reach the URL: a non-blocking error, the session goes on.
/// </summary>
public static class ClaudeHooks
{
    public const string HookPath = "/island/v1/claude/hook";

    /// <summary>Events Orange listens to. Tool events match every tool.</summary>
    private static readonly string[] ToolEvents = ["PreToolUse", "PostToolUse", "PermissionRequest"];
    private static readonly string[] OtherEvents = ["SessionStart", "UserPromptSubmit", "Notification", "Stop", "SessionEnd"];

    public static string SettingsPath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");

    public static string Url(int port) => $"http://127.0.0.1:{port}{HookPath}";

    public static bool IsInstalled()
    {
        try { return Load() is { } root && Hooks(root) is { } h && OursIn(h).Any(); }
        catch { return false; }
    }

    /// <summary>Adds the hooks (replacing older Orange ones, e.g. with another port). Returns an error text or null.</summary>
    public static string? Install(int port, int permissionWaitSeconds)
    {
        try
        {
            var root = Load() ?? new JsonObject();
            string before = root.ToJsonString();
            var hooks = Hooks(root) ?? (JsonObject)(root["hooks"] = new JsonObject());
            RemoveOurs(hooks);
            foreach (var ev in ToolEvents.Concat(OtherEvents))
            {
                // A permission request is held until the user answers in the island; the rest answer at once.
                int timeout = ev == "PermissionRequest" ? permissionWaitSeconds + 15 : 5;
                var hook = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = Url(port),
                    ["headers"] = new JsonObject { [IslandApi.Header] = "claude-code" },
                    ["timeout"] = timeout,
                };
                var entry = new JsonObject { ["hooks"] = new JsonArray(hook) };
                if (ToolEvents.Contains(ev)) entry["matcher"] = "*";
                if (hooks[ev] is not JsonArray list) hooks[ev] = list = new JsonArray();
                list.Add(entry);
            }
            if (root.ToJsonString() != before) Save(root);
            return null;
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Claude hooks: install failed: {ex.Message}");
            return ex.Message;
        }
    }

    /// <summary>Removes Orange's hooks only. Returns an error text or null.</summary>
    public static string? Uninstall()
    {
        try
        {
            if (Load() is not { } root || Hooks(root) is not { } hooks) return null;
            if (!RemoveOurs(hooks)) return null;
            if (hooks.Count == 0) root.Remove("hooks");
            Save(root);
            return null;
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Claude hooks: uninstall failed: {ex.Message}");
            return ex.Message;
        }
    }

    private static JsonObject? Load()
    {
        if (!File.Exists(SettingsPath)) return null;
        var text = File.ReadAllText(SettingsPath);
        if (string.IsNullOrWhiteSpace(text)) return null;
        // A file we can't parse is left alone (the exception reaches the caller): never overwrite it.
        return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject
            ?? throw new InvalidDataException("settings.json is not a JSON object");
    }

    private static void Save(JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        if (File.Exists(SettingsPath)) File.Copy(SettingsPath, SettingsPath + ".orange-backup", overwrite: true);
        var tmp = SettingsPath + ".orange-tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, SettingsPath, overwrite: true);
    }

    private static JsonObject? Hooks(JsonObject root) => root["hooks"] as JsonObject;

    private static bool IsOurs(JsonNode? hook) =>
        hook is JsonObject h && h["url"]?.GetValueKind() == JsonValueKind.String && h["url"]!.GetValue<string>().Contains(HookPath, StringComparison.Ordinal);

    private static IEnumerable<JsonNode> OursIn(JsonObject hooks) =>
        hooks.Select(kv => kv.Value).OfType<JsonArray>().SelectMany(a => a).OfType<JsonObject>()
            .SelectMany(e => e["hooks"] as JsonArray ?? []).Where(IsOurs)!;

    /// <summary>Drops Orange's hooks; entries and events left empty go too. True when something changed.</summary>
    private static bool RemoveOurs(JsonObject hooks)
    {
        bool changed = false;
        foreach (var (ev, node) in hooks.ToList())
        {
            if (node is not JsonArray entries) continue;
            bool here = false;
            foreach (var entry in entries.OfType<JsonObject>().ToList())
            {
                if (entry["hooks"] is not JsonArray list) continue;
                var ours = list.Where(IsOurs).ToList();
                if (ours.Count == 0) continue;
                foreach (var h in ours) list.Remove(h);
                if (list.Count == 0) entries.Remove(entry);
                here = true;
            }
            if (here && entries.Count == 0) hooks.Remove(ev);
            changed |= here;
        }
        return changed;
    }
}
