using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Orange.Core;

namespace Orange.Island;

/// <summary>
/// Local HTTP API so other apps can show activities in the island (docs/island/API.md).
/// Loopback only. Web pages are refused (no Origin header allowed, and a custom header is required,
/// which a browser can't send cross-site without a CORS preflight this server never answers).
/// Browser extensions are let in: their Origin is chrome-extension:// or moz-extension://, which no web page can
/// send, and they still need the custom header (the Vivaldi downloads extension uses this).
/// </summary>
public sealed partial class IslandApi
{
    public const string Header = "X-Orange-Island";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IslandHub _hub;
    private readonly ClaudeSessions? _claude;
    private WebApplication? _server;

    public IslandApi(IslandHub hub, ClaudeSessions? claude = null)
    {
        _hub = hub;
        _claude = claude;
    }

    /// <summary>Orange's own panels (Claude Code): outside apps may not overwrite them with look-alike buttons.</summary>
    private static bool Reserved(string app) => app.Equals(ClaudeSessions.App, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^[A-Za-z0-9._-]{1,40}$")]
    private static partial Regex Name();

    public async Task StartAsync(int port)
    {
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, port);
                k.Limits.MaxRequestBodySize = 256 * 1024;
            });
            var app = builder.Build();

            app.Use(async (ctx, next) =>
            {
                if (!OriginAllowed(ctx.Request.Headers.Origin.ToString()) || !ctx.Request.Headers.ContainsKey(Header))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                try { await next(); }
                catch (Exception ex)
                {
                    JobRunner.Log($"Island API: {ctx.Request.Method} {ctx.Request.Path} failed: {ex.Message}");
                    if (!ctx.Response.HasStarted) ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                }
            });

            app.MapGet("/island/v1", () => Results.Json(new { name = "Orange Island", version = 1 }));

            // Claude Code's HTTP hooks (installed by ClaudeHooks). Answers at once, except a permission request,
            // which waits for Allow / Deny in the island. An empty 2xx = no opinion: Claude Code carries on as usual.
            app.MapPost("/island/v1/claude/hook", async (HttpContext ctx) =>
            {
                if (_claude is null) return Results.NoContent();
                // Write/Edit events carry the whole file; only a few fields are read, but the body must fit.
                if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } max)
                    max.MaxRequestBodySize = 64L * 1024 * 1024;
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                int client = ctx.Connection.RemotePort, server = ctx.Connection.LocalPort;
                var answer = await _claude.HandleAsync(doc.RootElement, ctx.RequestAborted, () => Orange.Input.Native.LoopbackClientProcess(client, server));
                return answer is null ? Results.NoContent() : Results.Content(answer, "application/json");
            });

            app.MapPut("/island/v1/apps/{app}/activities/{id}", async (string app, string id, HttpRequest req) =>
            {
                if (Reserved(app)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!Name().IsMatch(app) || !Name().IsMatch(id)) return Results.BadRequest();
                var a = await JsonSerializer.DeserializeAsync<IslandActivity>(req.Body, Json);
                if (a is null) return Results.BadRequest();
                a.Id = id;
                Trim(a);
                return _hub.Set(app, a) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status429TooManyRequests);
            });

            app.MapDelete("/island/v1/apps/{app}/activities/{id}", (string app, string id) =>
            {
                if (Reserved(app)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                _hub.Remove(app, id);
                return Results.NoContent();
            });

            app.MapPut("/island/v1/apps/{app}/panels/{id}", async (string app, string id, HttpRequest req) =>
            {
                if (Reserved(app)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!Name().IsMatch(app) || !Name().IsMatch(id)) return Results.BadRequest();
                var p = await JsonSerializer.DeserializeAsync<IslandPanel>(req.Body, Json);
                if (p is null) return Results.BadRequest();
                p.Id = id;
                Trim(p);
                return _hub.SetPanel(app, p) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status429TooManyRequests);
            });

            app.MapDelete("/island/v1/apps/{app}/panels/{id}", (string app, string id) =>
            {
                if (Reserved(app)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                _hub.RemovePanel(app, id);
                return Results.NoContent();
            });

            // Long-poll: waits up to 25 s for clicks in the island.
            app.MapGet("/island/v1/apps/{app}/events", async (string app, long? after, HttpContext ctx) =>
            {
                if (!Name().IsMatch(app)) return Results.BadRequest();
                var (seq, events) = await _hub.WaitEventsAsync(app, after ?? 0, TimeSpan.FromSeconds(25), ctx.RequestAborted);
                return Results.Json(new { seq, events }, Json);
            });

            await app.StartAsync();
            _server = app;
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Island API: could not listen on 127.0.0.1:{port}: {ex.Message}");
        }
    }

    public async Task StopAsync()
    {
        if (_server is null) return;
        try { await _server.StopAsync(); await _server.DisposeAsync(); } catch { }
        _server = null;
    }

    private static bool OriginAllowed(string origin) =>
        origin.Length == 0 || origin.StartsWith("chrome-extension://", StringComparison.Ordinal) || origin.StartsWith("moz-extension://", StringComparison.Ordinal);

    private static string Cut(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n];

    private static void Trim(IslandPanel p)
    {
        p.Title = Cut(p.Title, 40);
        p.Image = IslandImage.Clean(p.Image);
        p.Empty = p.Empty is null ? null : Cut(p.Empty, 200);
        if (p.Input is { } inp) inp.Placeholder = inp.Placeholder is null ? null : Cut(inp.Placeholder, 80);
        p.Badge = p.Badge is { } b ? Math.Clamp(b, 0, 999) : null;
        if (p.Live is { } l) { l.Text = Cut(l.Text, 80); l.Progress = l.Progress is { } x ? Math.Clamp(x, 0, 1) : null; }
        p.Actions = p.Actions?.Take(4).Select(x => { x.Label = Cut(x.Label, 30); return x; }).ToList();
        if (p.Calendar is { } cal)
        {
            static bool IsDay(string? s) => s is { Length: 10 } && DateOnly.TryParseExact(s, "yyyy-MM-dd", out _);
            cal.Marks = cal.Marks?.Where(IsDay).Distinct().Take(400).ToList();
            if (!IsDay(cal.Selected)) cal.Selected = null;
        }
        p.Sections = p.Sections?.Take(4).Select(s =>
        {
            s.Title = s.Title is null ? null : Cut(s.Title, 60);
            s.Rows = s.Rows?.Take(40).Select(r =>
            {
                r.Title = Cut(r.Title, 200);
                r.Subtitle = r.Subtitle is null ? null : Cut(r.Subtitle, 120);
                r.Progress = r.Progress is { } x ? Math.Clamp(x, 0, 1) : null;
                r.Actions = r.Actions?.Take(3).Select(x => { x.Label = Cut(x.Label, 20); CleanRun(x); return x; }).ToList();
                return r;
            }).ToList();
            return s;
        }).ToList();
    }

    /// <summary>Keeps <see cref="IslandAction.Run"/> only for a full path on a local drive (no shares, no URLs).</summary>
    internal static void CleanRun(IslandAction x)
    {
        bool ok = x.Run is "open" or "reveal" && x.Path is { Length: > 3 and < 1024 } p
                  && p.IndexOfAny(Path.GetInvalidPathChars()) < 0
                  && p.Length > 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';
        if (!ok) { x.Run = null; x.Path = null; }
    }

    // Keeps a misbehaving app from filling the screen.
    private static void Trim(IslandActivity a)
    {
        a.Title = Cut(a.Title, 200);
        a.Image = IslandImage.Clean(a.Image);
        a.Subtitle = a.Subtitle is null ? null : Cut(a.Subtitle, 80);
        a.Notes = a.Notes is null ? null : Cut(a.Notes, 2000);
        a.Details = a.Details?.Take(30).Select(d => { d.Text = Cut(d.Text, 200); return d; }).ToList();
        a.Actions = a.Actions?.Take(8).Select(x => { x.Label = Cut(x.Label, 30); return x; }).ToList();
    }
}
