using Orange.Island;

namespace Orange.Tests.Island;

public class IslandTests
{
    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(59.2, "1:00")]
    [InlineData(61, "1:01")]
    [InlineData(3725, "1:02:05")]
    [InlineData(-5, "+0:05")]
    [InlineData(-61, "+1:01")]
    public void FormatsClock(double seconds, string expected) => Assert.Equal(expected, IslandTime.Format(seconds));

    [Fact]
    public void AppPicturesMustBeSmallPngDataUrls()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        var ok = IslandImage.Prefix + Convert.ToBase64String(png);
        Assert.Equal(ok, IslandImage.Clean(ok));
        Assert.Null(IslandImage.Clean(null));
        Assert.Null(IslandImage.Clean("data:image/jpeg;base64," + Convert.ToBase64String(png)));
        Assert.Null(IslandImage.Clean(IslandImage.Prefix + "not base64!"));
        Assert.Null(IslandImage.Clean(IslandImage.Prefix + Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 })));
        var big = new byte[IslandImage.MaxBytes + 1];
        png.CopyTo(big, 0);
        Assert.Null(IslandImage.Clean(IslandImage.Prefix + Convert.ToBase64String(big)));
    }

    [Fact]
    public void CountdownCountsDownAndStopsAtZeroUnlessOvertime()
    {
        var t = new IslandTimer { Mode = "countdown", Running = true, EndsAt = 10_000, Total = 20 };
        Assert.Equal(5, t.SecondsAt(5_000), 3);
        Assert.Equal(0.75, t.ProgressAt(5_000)!.Value, 3);
        Assert.Equal(0, t.SecondsAt(15_000));
        t.Overtime = true;
        Assert.Equal(-5, t.SecondsAt(15_000), 3);
    }

    [Fact]
    public void PausedTimersUseTheirStoredValue()
    {
        Assert.Equal(42, new IslandTimer { Mode = "countdown", Running = false, Remaining = 42 }.SecondsAt(999_999));
        Assert.Equal(7, new IslandTimer { Mode = "stopwatch", Running = false, Elapsed = 7 }.SecondsAt(999_999));
        Assert.Equal(3, new IslandTimer { Mode = "stopwatch", Running = true, StartedAt = 1_000 }.SecondsAt(4_000), 3);
    }

    [Fact]
    public async Task ClicksReachTheOwningAppOnly()
    {
        using var hub = new IslandHub();
        var a = new IslandActivity { Id = "timer", Title = "Write report" };
        Assert.True(hub.Set("onty", a));
        hub.Send(a, "pause");
        hub.Send(a, null, "step-1", true);

        var (seq, events) = await hub.WaitEventsAsync("onty", 0, TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal(2, events.Count);
        Assert.Equal("pause", events[0].Action);
        Assert.Equal("step-1", events[1].Item);
        Assert.True(events[1].Done);

        var (_, none) = await hub.WaitEventsAsync("other", 0, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Empty(none);
        var (_, later) = await hub.WaitEventsAsync("onty", seq, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Empty(later);
    }

    [Fact]
    public void LimitsActivitiesPerAppAndRemoves()
    {
        using var hub = new IslandHub();
        for (int i = 0; i < 4; i++) Assert.True(hub.Set("app", new IslandActivity { Id = "a" + i }));
        Assert.False(hub.Set("app", new IslandActivity { Id = "a4" }));
        Assert.True(hub.Set("app", new IslandActivity { Id = "a0", Title = "updated" })); // replacing is fine
        hub.Remove("app", "a1");
        Assert.Equal(3, hub.Snapshot().Count);
    }

    [Fact]
    public async Task InputEventsCarryTheirText()
    {
        using var hub = new IslandHub();
        hub.Send("nancy", "finanzas", "input", null, null, "hola");
        var (_, events) = await hub.WaitEventsAsync("nancy", 0, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Equal("hola", Assert.Single(events).Text);
    }

    [Theory]
    [InlineData("open", @"C:\Users\me\Downloads\a.zip", true)]
    [InlineData("reveal", @"D:\x.txt", true)]
    [InlineData("open", @"\\server\share\a.exe", false)]
    [InlineData("open", "https://example.com/a.exe", false)]
    [InlineData("open", "a.exe", false)]
    [InlineData("delete", @"C:\a.txt", false)]
    public void RunNeedsALocalFullPath(string run, string path, bool kept)
    {
        var a = new IslandAction { Id = "open", Run = run, Path = path };
        IslandApi.CleanRun(a);
        Assert.Equal(kept, a.Run is not null && a.Path == path);
    }
}
