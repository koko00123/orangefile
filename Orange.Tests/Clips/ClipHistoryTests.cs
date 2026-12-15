using Orange.Core.Clips;

namespace Orange.Tests.Clips;

public class ClipHistoryTests
{
    private static ClipItem Text(string text, bool pinned = false) =>
        new() { Kind = ClipKind.Text, Text = text, Hash = ClipHistory.HashOf("text", text), Pinned = pinned };

    [Fact]
    public void NewestFirstAndSameContentMovesUp()
    {
        var h = new ClipHistory();
        h.Add(Text("a"));
        h.Add(Text("b"));
        var firstA = h.Items[1];
        h.SetPinned(firstA.Id, true);
        h.Add(Text("a"));

        Assert.Equal(["a", "b"], h.Items.Select(i => i.Text));
        Assert.Equal(firstA.Id, h.Items[0].Id);   // same entry, not a twin
        Assert.True(h.Items[0].Pinned);           // keeps its pin
    }

    [Fact]
    public void OldUnpinnedEntriesFallOffButPinnedStay()
    {
        var h = new ClipHistory(max: 2);
        h.Add(Text("pinned", pinned: true));
        h.Add(Text("1"));
        h.Add(Text("2"));
        var gone = h.Add(Text("3"));

        Assert.Equal(["1"], gone.Select(i => i.Text));
        Assert.Equal(["3", "2", "pinned"], h.Items.Select(i => i.Text));
    }

    [Fact]
    public void ClearKeepsPinned()
    {
        var h = new ClipHistory();
        h.Add(Text("keep", pinned: true));
        h.Add(Text("drop"));
        var gone = h.Clear();
        Assert.Equal(["drop"], gone.Select(i => i.Text));
        Assert.Equal(["keep"], h.Items.Select(i => i.Text));
    }

    [Fact]
    public void ViewPutsPinnedFirstAndMatchesEveryWord()
    {
        var h = new ClipHistory();
        h.Add(Text("hola mundo", pinned: true));
        h.Add(Text("Hello world"));
        h.Add(new ClipItem { Kind = ClipKind.Files, Files = [@"C:\docs\report.pdf"], Hash = "f" });

        Assert.Equal(["hola mundo", null, "Hello world"], h.View("").Select(i => i.Text));
        Assert.Equal(["Hello world"], h.View("WORLD hel").Select(i => i.Text));
        Assert.Single(h.View("report"));
        Assert.Empty(h.View("hello mundo"));
    }

    [Fact]
    public void TouchMovesToTop()
    {
        var h = new ClipHistory();
        h.Add(Text("a"));
        h.Add(Text("b"));
        Assert.True(h.Touch(h.Items[1].Id));
        Assert.Equal("a", h.Items[0].Text);
    }

    [Fact]
    public void PreviewIsOneShortLine()
    {
        Assert.Equal("one two three", ClipHistory.Preview(Text("  one\r\n two\tthree ")));
        Assert.Equal("abc…", ClipHistory.Preview(Text("abcdef"), max: 3));
        Assert.Equal("report.pdf, photos", ClipHistory.Preview(new ClipItem { Kind = ClipKind.Files, Files = [@"C:\a\report.pdf", @"C:\a\photos\"] }));
    }

    [Fact]
    public void StoreRoundTripsAndDeletesUnusedImages()
    {
        var dir = Path.Combine(Path.GetTempPath(), "orange-clips-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ClipStore(dir);
            Directory.CreateDirectory(store.Images);
            File.WriteAllBytes(store.ImagePath("a.png"), [1]);
            File.WriteAllBytes(store.ImagePath("orphan.png"), [1]);
            var image = new ClipItem { Kind = ClipKind.Image, Image = "a.png", Width = 2, Height = 3, Hash = "img" };
            var missing = new ClipItem { Kind = ClipKind.Image, Image = "gone.png", Hash = "img2" };
            store.Save([Text("x", pinned: true), image, missing]);
            store.DeleteOrphans([image]);
            store.Flush();

            var loaded = new ClipStore(dir).Load();
            Assert.Equal(2, loaded.Count);              // the image whose file is missing is dropped
            Assert.True(loaded[0].Pinned);
            Assert.Equal(image, loaded[1] with { Files = null });
            Assert.False(File.Exists(store.ImagePath("orphan.png")));

            store.DeleteImages([image], []);
            store.Flush();
            Assert.False(File.Exists(store.ImagePath("a.png")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
