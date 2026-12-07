namespace Orange.Island;

/// <summary>
/// An app's own picture for its activities and tab (a mascot or logo), sent as a PNG data: URL.
/// Small on purpose: the island draws it at 16–32 px, and every update carries it again.
/// </summary>
public static class IslandImage
{
    public const string Prefix = "data:image/png;base64,";
    public const int MaxBytes = 48 * 1024;
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The PNG's bytes, or null when the value is missing, not a PNG data: URL, or too big.</summary>
    public static byte[]? Decode(string? value)
    {
        if (value is null || !value.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        // Base64 is 4/3 of the bytes: refuse oversized strings before decoding them.
        if (value.Length - Prefix.Length > (MaxBytes + 2) / 3 * 4) return null;
        try
        {
            var bytes = Convert.FromBase64String(value[Prefix.Length..]);
            return bytes.Length is > 8 and <= MaxBytes && bytes.AsSpan(0, 8).SequenceEqual(Png) ? bytes : null;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>The value if it is a valid image, otherwise null (so a bad picture falls back to the dot or icon).</summary>
    public static string? Clean(string? value) => Decode(value) is null ? null : value;
}
