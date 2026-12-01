using System.Text.Json;
using System.Text.Json.Nodes;
using Orange.Island;

namespace Orange.Tests.Island;

public class ClaudeTests
{
    private static JsonElement Ev(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task SessionsFollowHookEvents()
    {
        using var hub = new IslandHub();
        var c = new ClaudeSessions(hub);
        await c.HandleAsync(Ev("""{"hook_event_name":"SessionStart","session_id":"s1","cwd":"C:\\work\\demo"}"""), default);
        await c.HandleAsync(Ev("""{"hook_event_name":"PreToolUse","session_id":"s1","tool_name":"Bash","tool_input":{"command":"dotnet test"}}"""), default);
        var s = Assert.Single(c.Snapshot());
        Assert.Equal("demo", s.Folder);
        Assert.Equal(ClaudeSessions.State.Working, s.State);
        Assert.Equal("Bash · dotnet test", s.Doing);
        Assert.Equal("working", hub.Panels().Single().Mascot);

        await c.HandleAsync(Ev("""{"hook_event_name":"Stop","session_id":"s1"}"""), default);
        Assert.Equal("done", hub.Panels().Single().Mascot);
        Assert.NotNull(hub.Panels().Single().Live);

        await c.HandleAsync(Ev("""{"hook_event_name":"SessionEnd","session_id":"s1"}"""), default);
        Assert.Empty(c.Snapshot());
        // The "Code" tab stays (it also holds the usage), with no rows.
        Assert.Empty(hub.Panels().Single().Sections!.Where(s => s.Rows is { Count: > 0 }));
    }

    [Theory]
    [InlineData("allow", "allow")]
    [InlineData("deny", "deny")]
    [InlineData("terminal", null)]
    public async Task PermissionWaitsForTheIsland(string click, string? behavior)
    {
        using var hub = new IslandHub();
        var c = new ClaudeSessions(hub);
        var ask = c.HandleAsync(Ev("""{"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"Write","tool_input":{"file_path":"C:\\x\\a.txt"}}"""), default);
        Assert.False(ask.IsCompleted);
        var row = hub.Panels().Single().Sections![0].Rows!.Single();
        Assert.Equal("Write · a.txt", row.Title);

        hub.Send(ClaudeSessions.App, ClaudeSessions.PanelId, click, row.Id);
        var answer = await ask.WaitAsync(TimeSpan.FromSeconds(5));
        if (behavior is null) Assert.Null(answer);
        else
        {
            var d = JsonDocument.Parse(answer!).RootElement.GetProperty("hookSpecificOutput");
            Assert.Equal("PermissionRequest", d.GetProperty("hookEventName").GetString());
            Assert.Equal(behavior, d.GetProperty("decision").GetProperty("behavior").GetString());
        }
        Assert.Equal(0, c.PendingCount);
    }

    [Fact]
    public async Task UnansweredPermissionFallsBackToTheTerminal()
    {
        using var hub = new IslandHub();
        var c = new ClaudeSessions(hub) { PermissionWait = TimeSpan.FromMilliseconds(50) };
        var answer = await c.HandleAsync(Ev("""{"hook_event_name":"PermissionRequest","session_id":"s1","tool_name":"Bash"}"""), default);
        Assert.Null(answer);
        Assert.Equal(ClaudeSessions.State.Waiting, c.Snapshot().Single().State);
    }

    [Fact]
    public void HooksInstallAndUninstallWithoutTouchingTheRest()
    {
        var dir = Directory.CreateTempSubdirectory("orange-hooks");
        var old = ClaudeHooks.SettingsPath;
        try
        {
            ClaudeHooks.SettingsPath = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(ClaudeHooks.SettingsPath, """
                { "model": "opus", "hooks": { "Stop": [ { "hooks": [ { "type": "command", "command": "echo hi" } ] } ] } }
                """);
            Assert.False(ClaudeHooks.IsInstalled());
            Assert.Null(ClaudeHooks.Install(47815, 120));
            Assert.Null(ClaudeHooks.Install(47815, 120)); // twice: still one of each
            Assert.True(ClaudeHooks.IsInstalled());
            var root = JsonNode.Parse(File.ReadAllText(ClaudeHooks.SettingsPath))!;
            Assert.Equal(2, root["hooks"]!["Stop"]!.AsArray().Count);
            Assert.Equal(135, root["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!["timeout"]!.GetValue<int>());

            Assert.Null(ClaudeHooks.Uninstall());
            Assert.False(ClaudeHooks.IsInstalled());
            root = JsonNode.Parse(File.ReadAllText(ClaudeHooks.SettingsPath))!;
            Assert.Equal("opus", root["model"]!.GetValue<string>());
            Assert.Equal("echo hi", root["hooks"]!["Stop"]![0]!["hooks"]![0]!["command"]!.GetValue<string>());
            Assert.Null(root["hooks"]!["PreToolUse"]);
        }
        finally
        {
            ClaudeHooks.SettingsPath = old;
            dir.Delete(true);
        }
    }
}
