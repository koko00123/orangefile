using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Orange.Core;
using Orange.Core.Clips;
using Orange.Input;
using static Orange.Input.Native;
using WpfClipboard = System.Windows.Clipboard;

namespace Orange.UI.Clips;

/// <summary>
/// Clipboard history: records what is copied (text, images, files), opens a searchable list with a
/// global shortcut and pastes the chosen entry into the window that was in front. Event-driven only:
/// at rest it waits for WM_CLIPBOARDUPDATE or WM_HOTKEY and uses no CPU.
/// </summary>
internal sealed class ClipboardModule : IDisposable
{
    private const int HotkeyOpen = 1;
    private const int MaxText = 1_000_000;          // characters; bigger copies (logs, dumps) are not kept
    private const int MaxRich = 2_000_000;          // RTF/HTML beside the text; dropped when bigger
    private const long MaxPixels = 40_000_000;      // ~ an 8K screenshot

    private readonly Dispatcher _dispatcher;
    private readonly ClipStore _store = ClipStore.Default();
    private ClipboardWatcher? _watcher;
    private Orange.UI.Desktop.HotkeyWindow? _hotkey;
    private ClipboardWindow? _window;
    private uint _ownSequence;

    public ClipboardModule(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public ClipHistory History { get; private set; } = new();
    public ClipStore Store => _store;

    /// <summary>False when the shortcut could not be registered (taken by another app); recording still works.</summary>
    public bool Start()
    {
        var items = _store.Load();
        History = new ClipHistory(items, Settings.Current.ClipboardMaxItems);
        _store.DeleteOrphans(History.Items);

        _watcher = new ClipboardWatcher();
        _watcher.Changed += OnClipboardChanged;
        _watcher.Start();

        _hotkey = new Orange.UI.Desktop.HotkeyWindow();
        _hotkey.Pressed += id => { if (id == HotkeyOpen) Open(); };
        return _hotkey.Register(HotkeyOpen, Settings.Current.ClipboardHotkey);
    }

    /// <summary>Shows the list over the window in front (hotkey). From a desktop/taskbar shortcut or the tray
    /// menu, the app in front is the shell itself, so Enter pastes into the last app window instead.</summary>
    public void Open(bool fromShortcut = false)
    {
        try
        {
            var target = GetForegroundWindow();
            if (fromShortcut && IsShell(target)) target = TopAppWindow();
            _window ??= new ClipboardWindow(this);
            if (_window.IsVisible) { _window.Hide(); return; }   // the shortcut again closes it
            _window.ShowFor(target);
        }
        catch (Exception ex) { JobRunner.Log($"Clipboard: could not open the list: {ex}"); }
    }

    private static readonly string[] ShellClasses = ["Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland"];

    private static bool IsShell(IntPtr hwnd) => hwnd == IntPtr.Zero || ShellClasses.Contains(ClassOf(hwnd));

    /// <summary>The highest normal app window (EnumWindows goes front to back): visible, titled, not a tool
    /// window, not hidden by DWM (suspended Store apps), not the shell and not Orange.</summary>
    private static IntPtr TopAppWindow()
    {
        IntPtr found = IntPtr.Zero;
        uint self = (uint)Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h) || GetWindowTextLength(h) == 0 || IsShell(h)) return true;
            if ((GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == self) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    // ── Recording ─────────────────────────────────────────────────────────

    private void OnClipboardChanged()
    {
        // Our own paste-back: the entry was already moved up in Use().
        if (GetClipboardSequenceNumber() == _ownSequence) return;
        try { Capture(); }
        catch (Exception ex) { JobRunner.Log($"Clipboard: could not read what was copied: {ex.Message}"); }
    }

    private void Capture()
    {
        var data = Read();
        if (data is null) return;
        if (Settings.Current.ClipboardSkipPrivate && IsPrivate(data)) return;
        var app = ProcessNameOf(GetClipboardOwner()) is { } exe ? Path.GetFileNameWithoutExtension(exe) : null;

        if (Get(data, DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            Add(new ClipItem { Kind = ClipKind.Files, Files = [.. files], App = app, Hash = ClipHistory.HashOf("files", string.Join('\n', files)) });
            return;
        }

        if (Get(data, DataFormats.UnicodeText) is string text && !string.IsNullOrWhiteSpace(text))
        {
            if (text.Length > MaxText) { JobRunner.Log($"Clipboard: skipped a text of {text.Length:N0} characters (too big)"); return; }
            Add(new ClipItem
            {
                Kind = ClipKind.Text, Text = text, App = app,
                Rtf = Get(data, DataFormats.Rtf) is string { Length: <= MaxRich } rtf ? rtf : null,
                Html = Get(data, DataFormats.Html) is string { Length: <= MaxRich } html ? html : null,
                // Same words copied with other formatting count as the same entry (the newest formatting wins).
                Hash = ClipHistory.HashOf("text", text),
            });
            return;
        }

        CaptureImage(data, app);
    }

    /// <summary>Pixels are copied here (fast); hashing and PNG encoding run on the store's background chain.</summary>
    private void CaptureImage(IDataObject data, string? app)
    {
        BitmapSource? source = null;
        // Browsers and the Snipping Tool also offer PNG, which keeps transparency; the DIB is the fallback.
        if (Get(data, "PNG") is MemoryStream png)
            source = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        else if (data.GetDataPresent(DataFormats.Bitmap))
            source = WpfClipboard.GetImage();
        if (source is null || source.PixelWidth == 0 || source.PixelHeight == 0) return;
        if ((long)source.PixelWidth * source.PixelHeight > MaxPixels) { JobRunner.Log("Clipboard: skipped an image (too big)"); return; }

        int w = source.PixelWidth, h = source.PixelHeight, stride = w * 4;
        var pixels = new byte[stride * h];
        new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, stride, 0);

        _store.Enqueue(() =>
        {
            var hash = ClipHistory.HashOf("image", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels)), $"{w}x{h}");
            var name = hash[..24].ToLowerInvariant() + ".png";
            var path = _store.ImagePath(name);
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(_store.Images);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride)));
                using var file = File.Create(path);
                encoder.Save(file);
            }
            _dispatcher.BeginInvoke(() => Add(new ClipItem { Kind = ClipKind.Image, Image = name, Width = w, Height = h, App = app, Hash = hash }));
        });
    }

    private void Add(ClipItem item)
    {
        var gone = History.Add(item);
        Changed(gone);
    }

    /// <summary>Saves, deletes the images that left, and redraws an open list.</summary>
    private void Changed(IEnumerable<ClipItem>? gone = null)
    {
        if (gone is not null) _store.DeleteImages(gone, History.Items);
        _store.Save(History.Items);
        _window?.Refresh();
    }

    /// <summary>Password managers mark secrets so clipboard tools leave them out (the same flags Windows' own history obeys).</summary>
    private static bool IsPrivate(IDataObject data)
    {
        if (data.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") || data.GetDataPresent("Clipboard Viewer Ignore")) return true;
        // A DWORD 0 means "keep it out of any history".
        if (Get(data, "CanIncludeInClipboardHistory") is MemoryStream { Length: >= 4 } flag)
            return BitConverter.ToInt32(flag.ToArray(), 0) == 0;
        return false;
    }

    /// <summary>The clipboard can be held open by another app for a moment: a few short retries.</summary>
    private static IDataObject? Read()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return WpfClipboard.GetDataObject(); }
            catch (ExternalException) when (attempt < 4) { Thread.Sleep(15); }
            catch (ExternalException ex) { JobRunner.Log($"Clipboard: busy, skipped one copy: {ex.Message}"); return null; }
        }
    }

    /// <summary>One format, or null when it is missing or the app that offered it fails to render it.</summary>
    private static object? Get(IDataObject data, string format)
    {
        try { return data.GetDataPresent(format) ? data.GetData(format) : null; }
        catch (Exception) { return null; }
    }

    // ── Using an entry ────────────────────────────────────────────────────

    /// <summary>Puts the entry on the clipboard and, with <paramref name="paste"/>, pastes it (Ctrl+V) where the user was.</summary>
    public async void Use(ClipItem item, IntPtr target, bool paste)
    {
        try
        {
            var data = new DataObject();
            switch (item.Kind)
            {
                case ClipKind.Text:
                    data.SetData(DataFormats.UnicodeText, item.Text ?? "");
                    if (item.Rtf is not null) data.SetData(DataFormats.Rtf, item.Rtf);
                    if (item.Html is not null) data.SetData(DataFormats.Html, item.Html);
                    break;
                case ClipKind.Files:
                    var list = new StringCollection();
                    list.AddRange((item.Files ?? []).ToArray());
                    data.SetFileDropList(list);
                    break;
                case ClipKind.Image:
                    var bytes = File.ReadAllBytes(_store.ImagePath(item.Image ?? ""));
                    data.SetImage(BitmapFrame.Create(new MemoryStream(bytes), BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
                    data.SetData("PNG", new MemoryStream(bytes));
                    break;
            }
            if (!Write(data)) return;
            _ownSequence = GetClipboardSequenceNumber();
            if (History.Touch(item.Id)) Changed();

            _window?.Hide();
            if (!paste || target == IntPtr.Zero) return;
            SetForegroundWindow(target);
            await Task.Delay(60);   // let the target take the focus before the keys arrive
            keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
            keybd_event((byte)'V', 0, 0, UIntPtr.Zero);
            keybd_event((byte)'V', 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch (Exception ex)
        {
            JobRunner.Log($"Clipboard: could not paste an entry: {ex.Message}");
            App.Instance.Notify("Orange", Loc.T("Could not put that on the clipboard."), error: true);
        }
    }

    private static bool Write(DataObject data)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { WpfClipboard.SetDataObject(data, copy: true); return true; }
            catch (ExternalException) when (attempt < 4) { Thread.Sleep(15); }
            catch (ExternalException ex)
            {
                JobRunner.Log($"Clipboard: busy, could not write: {ex.Message}");
                App.Instance.Notify("Orange", Loc.T("Could not put that on the clipboard."), error: true);
                return false;
            }
        }
    }

    public void SetPinned(ClipItem item, bool pinned)
    {
        if (History.SetPinned(item.Id, pinned)) Changed();
    }

    public void Remove(ClipItem item)
    {
        if (History.Remove(item.Id) is { } gone) Changed([gone]);
    }

    /// <summary>Removes every unpinned entry.</summary>
    public void Clear() => Changed(History.Clear());

    public void Dispose()
    {
        _hotkey?.Dispose();
        _watcher?.Dispose();
        if (_window is not null) { _window.AllowClose = true; _window.Close(); }
        _store.Flush();
        (_hotkey, _watcher, _window) = (null, null, null);
    }
}
