using System.Diagnostics;
using Orange.Core;
using static Orange.Input.Native;

namespace Orange.Input;

/// <summary>
/// Brings the window a Claude Code process runs in to the front: its console window (classic console, or the
/// Windows Terminal window that hosts it), else the first window up its parent chain (VS Code, the Claude app…).
/// Only on a click: nothing here runs in the background.
/// </summary>
internal static class SessionWindow
{
    public static bool Focus(uint pid)
    {
        if (pid == 0 || !Alive(pid)) return false;
        try
        {
            var hwnd = ConsoleWindowOf(pid);
            if (hwnd == IntPtr.Zero)
            {
                var parents = ParentProcesses();
                for (uint p = pid, i = 0; p != 0 && i < 10 && hwnd == IntPtr.Zero; p = parents.GetValueOrDefault(p), i++)
                    hwnd = TopWindowOf(p);
            }
            return hwnd != IntPtr.Zero && Bring(hwnd);
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Claude: could not bring the session's window forward: {ex.Message}");
            return false;
        }
    }

    private static bool Alive(uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return !p.HasExited; }
        catch { return false; }
    }

    /// <summary>The console the process writes to. Under Windows Terminal that is a hidden pseudo-console window
    /// owned by the terminal's window, so the root owner is taken when the console itself isn't visible.</summary>
    private static IntPtr ConsoleWindowOf(uint pid)
    {
        // Orange has no console of its own (WinExe); a Ctrl+C typed there during these microseconds is ignored.
        FreeConsole();
        SetConsoleCtrlHandler(IntPtr.Zero, true);
        try
        {
            if (!AttachConsole(pid)) return IntPtr.Zero;
            var hwnd = GetConsoleWindow();
            FreeConsole();
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            // Windows Terminal's PseudoConsoleWindow says it is visible but never shows: its owner is the real
            // terminal window (the right one, when there are several), so the owner wins whenever there is one.
            var owner = GetAncestor(hwnd, GA_ROOTOWNER);
            if (owner != IntPtr.Zero && owner != hwnd && IsWindowVisible(owner)) return owner;
            return IsWindowVisible(hwnd) ? hwnd : IntPtr.Zero;
        }
        finally { SetConsoleCtrlHandler(IntPtr.Zero, false); }
    }

    /// <summary>A visible top-level window (no owner) of the process, or zero.</summary>
    private static IntPtr TopWindowOf(uint pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint owner);
            if (owner != pid || !IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static bool Bring(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (SetForegroundWindow(hwnd)) return true;
        // Windows only lets the app that got the last input take the foreground; the island never activates,
        // so a tap of Alt makes this the "last input" and the call is allowed.
        keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        return SetForegroundWindow(hwnd);
    }
}
