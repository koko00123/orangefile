using Orange.Core;
using static Orange.Input.Native;
using Forms = System.Windows.Forms;

namespace Orange.Input;

/// <summary>
/// Message-only window that Windows tells when the clipboard changes (AddClipboardFormatListener):
/// no polling, nothing runs while nobody copies. Lives on the UI thread, so <see cref="Changed"/> does too.
/// </summary>
internal sealed class ClipboardWatcher : Forms.NativeWindow, IDisposable
{
    public event Action? Changed;

    public bool Start()
    {
        CreateHandle(new Forms.CreateParams { Parent = HWND_MESSAGE });
        if (AddClipboardFormatListener(Handle)) return true;
        JobRunner.Log($"Clipboard: could not listen for changes (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
        return false;
    }

    protected override void WndProc(ref Forms.Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE) Changed?.Invoke();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}
