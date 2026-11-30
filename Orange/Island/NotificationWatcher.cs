using System.Windows.Threading;
using Orange.Core;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using static Orange.Input.Native;

namespace Orange.Island;

/// <summary>A notification shown in the island. <see cref="OnClick"/> is set only for Orange's own ones.</summary>
public sealed record IslandNotice(uint Id, string App, string Title, string Body, double AtMs, Action? OnClick = null);

/// <summary>
/// Picks up Windows notifications (toasts) for the island.
/// UserNotificationListener.NotificationChanged needs package identity (fails with 0x80070490 for Orange), so
/// instead this waits for Windows to pop a toast — its CoreWindow in ShellExperienceHost gets uncloaked — and
/// only then reads the list. No polling. Toasts that Windows keeps quiet (Do not disturb) are not seen.
/// </summary>
public sealed class NotificationWatcher : IDisposable
{
    private const string ToastClass = "Windows.UI.Core.CoreWindow";
    private readonly Dispatcher _ui;
    private readonly WinEventProc _proc; // kept alive: the hook calls it from native code
    private IntPtr _hook;
    private UserNotificationListener? _listener;
    private HashSet<uint> _seen = [];
    private bool _queued, _disposed;

    /// <summary>A new notification that passed the app filter. Raised on the UI thread.</summary>
    public event Action<IslandNotice>? Arrived;

    public NotificationWatcher(Dispatcher ui)
    {
        _ui = ui;
        _proc = OnEvent;
    }

    public async Task StartAsync()
    {
        try
        {
            _listener = UserNotificationListener.Current;
            var access = await _listener.RequestAccessAsync();
            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                JobRunner.Log($"Island: notification access is {access} (Windows Settings → Privacy → Notifications).");
                return;
            }
            // What is already in the notification center is old news: only later ones show.
            _seen = (await _listener.GetNotificationsAsync(NotificationKinds.Toast)).Select(n => n.Id).ToHashSet();
            if (_disposed) return;
            _hook = SetWinEventHook(EVENT_OBJECT_UNCLOAKED, EVENT_OBJECT_UNCLOAKED, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT);
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Island: notifications unavailable: {ex.Message}");
        }
    }

    private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Uncloaks are rare (store app windows, toasts); a class check is all that runs here.
        if (idObject != OBJID_WINDOW || _queued || ClassOf(hwnd) != ToastClass) return;
        _queued = true;
        _ui.BeginInvoke(DispatcherPriority.Background, async () => { _queued = false; await CheckAsync(); });
    }

    private async Task CheckAsync()
    {
        if (_disposed || _listener is null) return;
        try
        {
            var list = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            var fresh = list.Where(n => !_seen.Contains(n.Id)).ToList();
            // Only the ids still listed: the set stays as small as the notification center.
            _seen = list.Select(n => n.Id).ToHashSet();
            foreach (var n in fresh)
                if (Read(n) is { } notice && Allowed(notice.App, n.AppInfo?.AppUserModelId, notice.Body))
                    Arrived?.Invoke(notice);
        }
        catch (Exception ex) { JobRunner.Log($"Island: could not read notifications: {ex.Message}"); }
    }

    private static IslandNotice? Read(UserNotification n)
    {
        string app = "";
        try { app = n.AppInfo?.DisplayInfo?.DisplayName ?? ""; } catch { /* some senders have no display info */ }
        var texts = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric)?.GetTextElements()
            .Select(t => t.Text?.Trim() ?? "").Where(t => t.Length > 0).ToList() ?? [];
        if (texts.Count == 0) return null;
        return new IslandNotice(n.Id, app, texts[0], string.Join("\n", texts.Skip(1)), IslandTime.NowMs);
    }

    /// <summary>The Settings filter: empty lets every app through; otherwise any entry found in the app's name,
    /// its id, or the last text line (browsers put the site there, e.g. a web app's notifications from Vivaldi).</summary>
    public static bool Allowed(string app, string? aumid, string body)
    {
        var filter = Settings.Current.IslandNotifyApps;
        if (filter.Count == 0) return true;
        var site = body.Split('\n')[^1];
        return filter.Any(f => app.Contains(f, StringComparison.OrdinalIgnoreCase)
                               || (aumid ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
                               || site.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _disposed = true;
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }
}
