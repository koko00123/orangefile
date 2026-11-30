using System.Windows.Threading;
using Orange.Desktop.Layout;
using static Orange.Input.Native;

namespace Orange.UI.Island;

/// <summary>
/// Tells which monitor has a full-screen app in front (game, video, F11 browser), so the island can step aside.
/// Event-driven: foreground changes and moves of the foreground window; nothing runs otherwise.
/// </summary>
internal sealed class FullscreenWatcher : IDisposable
{
    private static readonly HashSet<string> ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];
    private readonly Dispatcher _ui;
    private readonly WinEventProc _proc; // kept alive: the hook calls it from native code
    private readonly IntPtr _fg, _move;
    private bool _queued;

    /// <summary>Bounds of the monitor covered by a full-screen window, or null. Raised on the UI thread.</summary>
    public event Action<PixelRect?>? Changed;
    public PixelRect? Covered { get; private set; }

    public FullscreenWatcher(Dispatcher ui, Func<IReadOnlyList<PixelRect>> monitors)
    {
        _ui = ui;
        _monitors = monitors;
        _proc = OnEvent;
        _fg = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT);
        _move = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT);
        Check();
    }

    private readonly Func<IReadOnlyList<PixelRect>> _monitors;

    private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Location changes fire for every window (and the caret): only the foreground window matters.
        if (evt == EVENT_OBJECT_LOCATIONCHANGE && (idObject != OBJID_WINDOW || hwnd != GetForegroundWindow())) return;
        if (_queued) return;
        _queued = true;
        _ui.BeginInvoke(DispatcherPriority.Background, () => { _queued = false; Check(); });
    }

    private void Check()
    {
        PixelRect? covered = null;
        var h = GetForegroundWindow();
        if (h != IntPtr.Zero && !ShellClasses.Contains(ClassOf(h)) && GetWindowRect(h, out var r))
            foreach (var m in _monitors())
                if (r.Left <= m.X && r.Top <= m.Y && r.Right >= m.Right && r.Bottom >= m.Bottom) { covered = m; break; }
        if (covered == Covered) return;
        Covered = covered;
        Changed?.Invoke(covered);
    }

    public void Dispose()
    {
        if (_fg != IntPtr.Zero) UnhookWinEvent(_fg);
        if (_move != IntPtr.Zero) UnhookWinEvent(_move);
    }
}
