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
/// </summary>
public sealed partial class IslandApi
{
    public const string Header = "X-Orange-Island";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IslandHub _hub;
    private WebApplication? _server;

    public IslandApi(IslandHub hub) => _hub = hub;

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
                if (ctx.Request.Headers.ContainsKey("Origin") || !ctx.Request.Headers.ContainsKey(Header))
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

            app.MapPut("/island/v1/apps/{app}/activities/{id}", async (string app, string id, HttpRequest req) =>
            {
                if (!Name().IsMatch(app) || !Name().IsMatch(id)) return Results.BadRequest();
                var a = await JsonSerializer.DeserializeAsync<IslandActivity>(req.Body, Json);
                if (a is null) return Results.BadRequest();
                a.Id = id;
                Trim(a);
                return _hub.Set(app, a) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status429TooManyRequests);
            });

            app.MapDelete("/island/v1/apps/{app}/activities/{id}", (string app, string id) =>
            {
                _hub.Remove(app, id);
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

    // Keeps a misbehaving app from filling the screen.
    private static void Trim(IslandActivity a)
    {
        static string Cut(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n];
        a.Title = Cut(a.Title, 200);
        a.Subtitle = a.Subtitle is null ? null : Cut(a.Subtitle, 80);
        a.Notes = a.Notes is null ? null : Cut(a.Notes, 2000);
        a.Details = a.Details?.Take(30).Select(d => { d.Text = Cut(d.Text, 200); return d; }).ToList();
        a.Actions = a.Actions?.Take(8).Select(x => { x.Label = Cut(x.Label, 30); return x; }).ToList();
    }
}
