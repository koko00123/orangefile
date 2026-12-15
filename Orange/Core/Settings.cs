using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orange.Core;

public enum ModKey { Shift, Ctrl, Alt }

public enum OutputMode { NextToOriginal, Folder }

/// <summary>How desktop boxes are drawn: behind the icons (wallpaper layer) or as a frame with a hole.</summary>
public enum DesktopRenderMode { Wallpaper, Frame }

/// <summary>Island shape: a notch hanging from the top edge, or a floating pill.</summary>
public enum IslandStyle { Notch, Pill }

/// <summary>How fast the island opens and closes.</summary>
public enum IslandSpeed { Slow, Normal, Fast }

/// <summary>What happens to boxes whose monitor is not connected.</summary>
public enum DesktopOrphanBoxes { Hide, MoveToPrimary }

/// <summary>User preferences, stored as JSON in %LOCALAPPDATA%\Orange\settings.json.</summary>
public sealed class Settings
{
    // First run: follow the Windows display language when Orange speaks it.
    public string Language { get; set; } = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
    {
        "es" => "es",
        "pt" => "pt",
        _ => "en",
    };
    public double WheelScale { get; set; } = 0.8;
    public ModKey ConvertKey { get; set; } = ModKey.Shift;
    public ModKey ToolsKey { get; set; } = ModKey.Ctrl;
    public ModKey ActionsKey { get; set; } = ModKey.Alt;
    public OutputMode Output { get; set; } = OutputMode.NextToOriginal;
    public string OutputFolder { get; set; } = "";
    public int ImageQuality { get; set; } = 90;
    public bool Notifications { get; set; } = true;

    /// <summary>Drags only open the wheel when they start in one of these processes (browsers etc. are left alone).</summary>
    public List<string> DragSourceApps { get; set; } = [.. FileManagers];

    /// <summary>File managers whose drags always count (rustyfiles can replace Explorer as the default file manager).</summary>
    public static readonly string[] FileManagers = ["explorer.exe", "rustyfiles.exe"];

    // Updates
    public bool AutoCheckUpdates { get; set; } = true;

    // Desktop boxes (off by default; boxes themselves live in desktop.json)
    public bool DesktopModuleEnabled { get; set; } = false;
    public DesktopRenderMode DesktopRenderMode { get; set; } = DesktopRenderMode.Wallpaper;
    public DesktopOrphanBoxes DesktopOrphanBoxes { get; set; } = DesktopOrphanBoxes.Hide;
    public string DesktopEditHotkey { get; set; } = "Ctrl+Alt+D";
    /// <summary>Hides/shows every desktop icon and box. Empty = no shortcut (tray menu only).</summary>
    public string DesktopHideHotkey { get; set; } = "";

    // Dynamic island (off by default): activities from other apps via the local Island API, and media
    public bool IslandEnabled { get; set; } = false;
    public bool IslandMedia { get; set; } = true;
    public IslandStyle IslandStyle { get; set; } = IslandStyle.Notch;
    public bool IslandPrimaryOnly { get; set; } = false;
    public bool IslandHideFullscreen { get; set; } = true;
    /// <summary>Island size, 0.8–1.4 (1 = 100 %).</summary>
    public double IslandScale { get; set; } = 1.0;
    public IslandSpeed IslandSpeed { get; set; } = IslandSpeed.Normal;
    /// <summary>Loopback port of the Island API (docs/island/API.md).</summary>
    public int IslandPort { get; set; } = 47815;
    /// <summary>Show Windows notifications in the island (off by default: they can be private).</summary>
    public bool IslandNotifications { get; set; } = false;
    /// <summary>Only notifications from these apps (matched by name, any part, ignoring case). Empty = every app.</summary>
    public List<string> IslandNotifyApps { get; set; } = [];
    /// <summary>"AI usage" tab: reads Claude Code's sign-in to show the plan's limits (off by default).</summary>
    public bool IslandAiUsage { get; set; } = false;
    /// <summary>"Claude Code" tab: sessions on this PC and Allow / Deny for their permission requests, through
    /// HTTP hooks Orange adds to ~/.claude/settings.json (off by default).</summary>
    public bool IslandClaude { get; set; } = false;
    /// <summary>Seconds a permission request waits for the island before Claude Code asks in the terminal.</summary>
    public int IslandClaudeWait { get; set; } = 120;
    /// <summary>Orange's mascot beside the Claude Code sessions (collapsed island, Home, the tab).</summary>
    public bool IslandClaudeMascot { get; set; } = true;
    /// <summary>Tabs the user turned off: "music", "ai" or an app's panel ("app/panel").</summary>
    public List<string> IslandHiddenTabs { get; set; } = [];

    // Clipboard history (off by default: it keeps what you copy on disk; entries live in clipboard\history.json)
    public bool ClipboardEnabled { get; set; } = false;
    /// <summary>Opens the list. Windows keeps Win+V for its own history.</summary>
    public string ClipboardHotkey { get; set; } = "Ctrl+Alt+V";
    /// <summary>Unpinned entries kept (pinned ones don't count).</summary>
    public int ClipboardMaxItems { get; set; } = 200;
    /// <summary>Leave out what password managers mark as private (the flags Windows' own history obeys).</summary>
    public bool ClipboardSkipPrivate { get; set; } = true;

    // Phone sharing ("AirDrop" over Wi-Fi)
    public bool PhoneSharing { get; set; } = true;
    public int PhonePort { get; set; } = 8765;
    public string PhoneToken { get; set; } = "";
    public string PhoneInbox { get; set; } = "";

    /// <summary>Where files from the phone land (default: Downloads\From iPhone).</summary>
    public string PhoneInboxOrDefault => Directory.Exists(PhoneInbox) ? PhoneInbox
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "From iPhone");

    private static readonly string FilePath = Path.Combine(Paths.AppData, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static Settings Current { get; private set; } = Load();

    /// <summary>Raised after <see cref="Save"/> so open UI can refresh (e.g. a new language).</summary>
    public static event Action? Changed;

    public WheelMode? ModeFor(ModKey key) =>
        key == ConvertKey ? WheelMode.Convert :
        key == ToolsKey ? WheelMode.Tools :
        key == ActionsKey ? WheelMode.Actions : null;

    public ModKey KeyFor(WheelMode mode) => mode switch
    {
        WheelMode.Convert => ConvertKey,
        WheelMode.Tools => ToolsKey,
        _ => ActionsKey,
    };

    public static string KeyName(ModKey key) => key == ModKey.Ctrl ? "Ctrl" : key.ToString();

    private static Settings Load()
    {
        Settings? s = null;
        try
        {
            if (File.Exists(FilePath))
                s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json);
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Could not read settings, using defaults: {ex.Message}");
        }

        s ??= new Settings();
        bool newToken = s.PhoneToken.Length < 16;
        s = Sanitize(s);
        // Keep a freshly generated phone key, or the QR code would change on every start.
        if (newToken)
        {
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(s, Json)); } catch { }
        }
        return s;
    }

    public static void Save(Settings updated)
    {
        Current = Sanitize(updated);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, Json));
        Changed?.Invoke();
    }

    public Settings Clone() => (Settings)MemberwiseClone();

    public static string NewToken() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');

    private static Settings Sanitize(Settings s)
    {
        s.WheelScale = Math.Clamp(s.WheelScale, 0.5, 1.2);
        s.ImageQuality = Math.Clamp(s.ImageQuality, 40, 100);
        if (s.PhonePort is < 1024 or > 65535) s.PhonePort = 8765;
        if (s.IslandPort is < 1024 or > 65535) s.IslandPort = 47815;
        s.IslandScale = Math.Clamp(s.IslandScale, 0.8, 1.4);
        s.IslandClaudeWait = Math.Clamp(s.IslandClaudeWait, 5, 590);
        s.IslandHiddenTabs = (s.IslandHiddenTabs ?? []).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct().ToList();
        s.IslandNotifyApps = (s.IslandNotifyApps ?? []).Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // The secret key in the QR code. Generated once; "New key" in the pairing window replaces it.
        if (s.PhoneToken.Length < 16) s.PhoneToken = NewToken();
        if (!Loc.Languages.ContainsKey(s.Language)) s.Language = "en";
        s.DragSourceApps ??= [];
        // Older settings files only list explorer.exe; add the file managers they are missing.
        foreach (var app in FileManagers)
            if (!s.DragSourceApps.Contains(app, StringComparer.OrdinalIgnoreCase)) s.DragSourceApps.Add(app);
        if (string.IsNullOrWhiteSpace(s.DesktopEditHotkey)) s.DesktopEditHotkey = "Ctrl+Alt+D";
        s.DesktopHideHotkey ??= "";
        if (string.IsNullOrWhiteSpace(s.ClipboardHotkey)) s.ClipboardHotkey = "Ctrl+Alt+V";
        s.ClipboardMaxItems = Math.Clamp(s.ClipboardMaxItems, 10, 5000);
        // Every mode needs its own key; fall back to the defaults if two collide.
        if (s.ConvertKey == s.ToolsKey || s.ToolsKey == s.ActionsKey || s.ConvertKey == s.ActionsKey)
            (s.ConvertKey, s.ToolsKey, s.ActionsKey) = (ModKey.Shift, ModKey.Ctrl, ModKey.Alt);
        return s;
    }
}
