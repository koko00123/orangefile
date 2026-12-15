using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orange.Core.Clips;

/// <summary>
/// The history on disk: history.json plus one PNG per image, in %LOCALAPPDATA%\Orange\clipboard.
/// Every write runs in order on one background chain, so the UI never waits for the disk and a delete
/// can't overtake the write of the same image.
/// </summary>
public sealed class ClipStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private int _saveVersion;

    public ClipStore(string folder)
    {
        Folder = folder;
        Images = Path.Combine(folder, "images");
    }

    public static ClipStore Default() => new(Path.Combine(Paths.AppData, "clipboard"));

    public string Folder { get; }
    public string Images { get; }
    private string FilePath => Path.Combine(Folder, "history.json");

    public List<ClipItem> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            var items = JsonSerializer.Deserialize<List<ClipItem>>(File.ReadAllText(FilePath), Json) ?? [];
            // An image whose file is gone can't be pasted; drop it.
            return items.Where(i => i.Kind != ClipKind.Image || (i.Image is not null && File.Exists(ImagePath(i.Image)))).ToList();
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Clipboard: could not read the history, starting empty: {ex.Message}");
            return [];
        }
    }

    public string ImagePath(string name) => Path.Combine(Images, Path.GetFileName(name));

    /// <summary>Saves a snapshot. When several are queued only the newest is written.</summary>
    public void Save(IReadOnlyList<ClipItem> items)
    {
        var snapshot = items.ToArray();
        int version = Interlocked.Increment(ref _saveVersion);
        Enqueue(() =>
        {
            if (version != Volatile.Read(ref _saveVersion)) return;
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, Json));
            File.Move(tmp, FilePath, overwrite: true);
        });
    }

    /// <summary>Runs work on the write chain, after everything queued before it. Errors are logged.</summary>
    public void Enqueue(Action work)
    {
        lock (_gate)
            _tail = _tail.ContinueWith(_ =>
            {
                try { work(); }
                catch (Exception ex) { JobRunner.Log($"Clipboard: {ex.Message}"); }
            }, TaskScheduler.Default);
    }

    /// <summary>Deletes the image files of entries that left the history, unless another entry still uses them.</summary>
    public void DeleteImages(IEnumerable<ClipItem> gone, IReadOnlyList<ClipItem> remaining)
    {
        var inUse = remaining.Select(i => i.Image).Where(n => n is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = gone.Select(i => i.Image).Where(n => n is not null && !inUse.Contains(n)).Cast<string>().ToList();
        if (names.Count == 0) return;
        Enqueue(() =>
        {
            foreach (var name in names)
                if (File.Exists(ImagePath(name))) File.Delete(ImagePath(name));
        });
    }

    /// <summary>Removes image files no entry points to (left behind by a crash). Runs once at start.</summary>
    public void DeleteOrphans(IReadOnlyList<ClipItem> items)
    {
        var inUse = items.Select(i => i.Image).Where(n => n is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Enqueue(() =>
        {
            if (!Directory.Exists(Images)) return;
            foreach (var file in Directory.EnumerateFiles(Images, "*.png"))
                if (!inUse.Contains(Path.GetFileName(file))) File.Delete(file);
        });
    }

    /// <summary>Waits for queued writes (tests, and quitting).</summary>
    public void Flush(int timeoutMs = 3000)
    {
        Task tail;
        lock (_gate) tail = _tail;
        tail.Wait(timeoutMs);
    }
}
