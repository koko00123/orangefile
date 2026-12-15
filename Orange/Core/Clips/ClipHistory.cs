namespace Orange.Core.Clips;

public enum ClipKind { Text, Image, Files }

/// <summary>One thing that was copied. Immutable: pinning or reusing it makes a new copy.</summary>
public sealed record ClipItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public ClipKind Kind { get; init; }
    /// <summary>Content hash: copying the same thing again moves the old entry up instead of adding a twin.</summary>
    public string Hash { get; init; } = "";
    public DateTime Time { get; init; } = DateTime.UtcNow;
    public bool Pinned { get; init; }
    /// <summary>Process that put it on the clipboard (e.g. "chrome"), when Windows says.</summary>
    public string? App { get; init; }

    public string? Text { get; init; }
    public string? Rtf { get; init; }
    public string? Html { get; init; }
    public List<string>? Files { get; init; }
    /// <summary>PNG file name inside the history's image folder.</summary>
    public string? Image { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
}

/// <summary>
/// The list behind the clipboard window: newest first, pinned entries never fall off.
/// Pure logic (no clipboard, no disk), so it can be tested; the caller saves and deletes images.
/// </summary>
public sealed class ClipHistory
{
    private readonly List<ClipItem> _items;

    public ClipHistory(IEnumerable<ClipItem>? items = null, int max = 200)
    {
        _items = (items ?? []).OrderByDescending(i => i.Time).ToList();
        Max = max;
    }

    /// <summary>Unpinned entries kept; older ones are dropped.</summary>
    public int Max { get; set; }

    public IReadOnlyList<ClipItem> Items => _items;

    /// <summary>Puts the item on top. Same content already there moves up and keeps its pin and id.
    /// Returns the entries that fell off the end (their images can be deleted).</summary>
    public List<ClipItem> Add(ClipItem item)
    {
        int i = _items.FindIndex(x => x.Hash == item.Hash);
        if (i >= 0)
        {
            var old = _items[i];
            _items.RemoveAt(i);
            // Our own paste-back can come back without an owner app; keep the one we knew.
            item = item with { Id = old.Id, Pinned = old.Pinned, Image = item.Image ?? old.Image, App = item.App ?? old.App };
        }
        _items.Insert(0, item);
        return Trim();
    }

    /// <summary>Moves an entry to the top, as if it had just been copied (it was pasted again).</summary>
    public bool Touch(string id)
    {
        int i = _items.FindIndex(x => x.Id == id);
        if (i < 0) return false;
        var item = _items[i] with { Time = DateTime.UtcNow };
        _items.RemoveAt(i);
        _items.Insert(0, item);
        return true;
    }

    public ClipItem? Remove(string id)
    {
        int i = _items.FindIndex(x => x.Id == id);
        if (i < 0) return null;
        var item = _items[i];
        _items.RemoveAt(i);
        return item;
    }

    public bool SetPinned(string id, bool pinned)
    {
        int i = _items.FindIndex(x => x.Id == id);
        if (i < 0 || _items[i].Pinned == pinned) return false;
        // An unpinned entry over the limit falls off with the next copy (Add returns it then).
        _items[i] = _items[i] with { Pinned = pinned };
        return true;
    }

    /// <summary>Removes every unpinned entry and returns them.</summary>
    public List<ClipItem> Clear()
    {
        var gone = _items.Where(x => !x.Pinned).ToList();
        _items.RemoveAll(x => !x.Pinned);
        return gone;
    }

    private List<ClipItem> Trim()
    {
        var gone = new List<ClipItem>();
        int unpinned = _items.Count(x => !x.Pinned);
        for (int i = _items.Count - 1; i >= 0 && unpinned > Max; i--)
        {
            if (_items[i].Pinned) continue;
            gone.Add(_items[i]);
            _items.RemoveAt(i);
            unpinned--;
        }
        return gone;
    }

    /// <summary>What the window lists: pinned first, then newest first; every word of the query must match.</summary>
    public List<ClipItem> View(string? query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return _items.Where(x => words.All(w => Matches(x, w))).OrderByDescending(x => x.Pinned).ToList(); // stable: keeps recency
    }

    private static bool Matches(ClipItem item, string word) =>
        Contains(item.Text, word) || Contains(item.App, word)
        || (item.Files?.Any(f => Contains(Path.GetFileName(f.TrimEnd('\\')), word) || Contains(f, word)) ?? false)
        || (item.Kind == ClipKind.Image && Contains("image imagen imagem", word));

    private static bool Contains(string? text, string word) => text?.Contains(word, StringComparison.CurrentCultureIgnoreCase) == true;

    /// <summary>Short one-line preview for the list.</summary>
    public static string Preview(ClipItem item, int max = 160)
    {
        var text = item.Kind switch
        {
            ClipKind.Files => string.Join(", ", (item.Files ?? []).Select(f => Path.GetFileName(f.TrimEnd('\\')) is { Length: > 0 } n ? n : f)),
            ClipKind.Image => $"{item.Width} × {item.Height}",
            _ => item.Text ?? "",
        };
        // Collapse whitespace so multi-line text still reads as a preview.
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    public static string HashOf(params string?[] parts)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join('\u0001', parts.Select(p => p ?? "")));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }
}
