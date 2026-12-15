using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Orange.Core;
using Orange.Core.Clips;
using static Orange.Input.Native;
using Forms = System.Windows.Forms;

namespace Orange.UI.Clips;

/// <summary>The list that opens with the clipboard shortcut. Kept hidden between uses; rows (and their
/// thumbnails) are dropped on hide so nothing stays in memory but the history itself.</summary>
public partial class ClipboardWindow : Window
{
    private readonly ClipboardModule _module;
    private IntPtr _target;

    /// <summary>Only Orange quitting really closes it; Alt+F4 just hides it.</summary>
    internal bool AllowClose { get; set; }

    internal ClipboardWindow(ClipboardModule module)
    {
        InitializeComponent();
        _module = module;
        Search.TextChanged += (_, _) => { Placeholder.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Fill(); };
        PreviewKeyDown += OnKey;
        Deactivated += (_, _) => Hide();
        IsVisibleChanged += (_, _) => { if (!IsVisible) List.ItemsSource = null; };
        Closing += (_, e) => { if (!AllowClose) { e.Cancel = true; Hide(); } };
        List.PreviewMouseLeftButtonUp += (_, e) => { if (RowAt(e) is { } row) _module.Use(row.Item, _target, paste: true); };
        List.PreviewMouseRightButtonUp += (_, e) =>
        {
            if (RowAt(e) is not { } row) return;
            List.SelectedItem = row;
            Menu(row).IsOpen = true;
            e.Handled = true;
        };
    }

    internal void ShowFor(IntPtr target)
    {
        _target = target;
        Placeholder.Text = Loc.T("Search the clipboard");
        Hint.Text = Loc.T("Enter paste · Shift+Enter copy only · Ctrl+P pin · Shift+Del delete");
        Search.Text = "";
        Fill();
        // Placed before showing (no jump), and again after: on another monitor WPF only applies its DPI once shown.
        new WindowInteropHelper(this).EnsureHandle();
        PlaceNearCursor();
        Show();
        PlaceNearCursor();
        Activate();
        Search.Focus();
        Keyboard.Focus(Search);
    }

    /// <summary>Redraws after the history changed (a copy while the list is open, a pin, a delete).</summary>
    internal void Refresh()
    {
        if (!IsVisible) return;
        var selected = (List.SelectedItem as ClipRow)?.Item.Id;
        Fill(selected);
    }

    private void Fill(string? keepId = null)
    {
        var rows = _module.History.View(Search.Text).Select(i => new ClipRow(i, _module.Store)).ToList();
        List.ItemsSource = rows;
        int index = keepId is null ? 0 : Math.Max(0, rows.FindIndex(r => r.Item.Id == keepId));
        List.SelectedIndex = rows.Count > 0 ? index : -1;
        if (List.SelectedItem is not null) List.ScrollIntoView(List.SelectedItem);
        Empty.Text = _module.History.Items.Count == 0 ? Loc.T("Copy something and it will show up here.") : Loc.T("Nothing matches.");
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private ClipRow? Selected => List.SelectedItem as ClipRow;

    private void OnKey(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (e.Key)
        {
            case Key.Escape: Hide(); break;
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.PageDown: Move(8); break;
            case Key.PageUp: Move(-8); break;
            case Key.Enter when Selected is { } row: _module.Use(row.Item, _target, paste: !shift); break;
            case Key.P when ctrl && Selected is { } row: _module.SetPinned(row.Item, !row.Item.Pinned); break;
            case Key.Delete when shift && Selected is { } row: _module.Remove(row.Item); break;
            default: return;   // everything else types into the search box
        }
        e.Handled = true;
    }

    private void Move(int by)
    {
        if (List.Items.Count == 0) return;
        List.SelectedIndex = Math.Clamp(List.SelectedIndex + by, 0, List.Items.Count - 1);
        List.ScrollIntoView(List.SelectedItem);
    }

    private static ClipRow? RowAt(MouseButtonEventArgs e) =>
        (e.OriginalSource as FrameworkElement)?.DataContext as ClipRow;

    private ContextMenu Menu(ClipRow row)
    {
        var menu = new ContextMenu();
        void Add(string text, Action action)
        {
            var item = new MenuItem { Header = Loc.T(text) };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Paste", () => _module.Use(row.Item, _target, paste: true));
        Add("Copy only", () => _module.Use(row.Item, _target, paste: false));
        Add(row.Item.Pinned ? "Unpin" : "Pin", () => _module.SetPinned(row.Item, !row.Item.Pinned));
        Add("Delete", () => _module.Remove(row.Item));
        menu.Items.Add(new Separator());
        Add("Clear history (pinned stay)", _module.Clear);
        return menu;
    }

    /// <summary>Opens at the mouse, kept inside the work area of that monitor (pixels, so mixed DPI is fine).</summary>
    private void PlaceNearCursor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        GetCursorPos(out var p);
        GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var area = Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y)).WorkingArea;
        int x = Math.Clamp(p.X - w / 2, area.Left, Math.Max(area.Left, area.Right - w));
        int y = Math.Clamp(p.Y + 12, area.Top, Math.Max(area.Top, area.Bottom - h));
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

/// <summary>One row of the list. The thumbnail is decoded small and only when the row is on screen.</summary>
public sealed class ClipRow(ClipItem item, ClipStore store)
{
    private ImageSource? _thumb;
    private bool _thumbTried;

    public ClipItem Item { get; } = item;
    public string Title => Item.Kind == ClipKind.Image ? Loc.T("Image") : ClipHistory.Preview(Item);
    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (Item.Kind == ClipKind.Image) parts.Add($"{Item.Width} × {Item.Height}");
            if (Item.Kind == ClipKind.Files && Item.Files is { Count: > 1 } f) parts.Add(Loc.F("{0} files", f.Count));
            if (!string.IsNullOrEmpty(Item.App)) parts.Add(Item.App);
            parts.Add(When(Item.Time));
            return string.Join(" · ", parts);
        }
    }

    public string Glyph => Item.Kind switch
    {
        ClipKind.Files => Item.Files is { Count: 1 } one && Directory.Exists(one[0]) ? "" : "",
        ClipKind.Image => "",
        _ => "",
    };

    public double ThumbWidth => Item.Kind == ClipKind.Image ? 72 : 32;
    public double ThumbHeight => Item.Kind == ClipKind.Image ? 48 : 32;
    public Visibility PinVisibility => Item.Pinned ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Thumb
    {
        get
        {
            if (Item.Kind != ClipKind.Image || Item.Image is null || _thumbTried) return _thumb;
            _thumbTried = true;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(store.ImagePath(Item.Image));
                bmp.DecodePixelWidth = 144;   // 2× the box, sharp on high-DPI screens
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.EndInit();
                bmp.Freeze();
                _thumb = bmp;
            }
            catch (Exception ex) { JobRunner.Log($"Clipboard: thumbnail failed: {ex.Message}"); }
            return _thumb;
        }
    }

    private static string When(DateTime utc)
    {
        var local = utc.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("HH:mm") : local.ToString("d MMM");
    }
}
