using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Orange.Core;
using Orange.Desktop.Layout;
using Orange.Island;
using static Orange.Input.Native;

namespace Orange.UI.Island;

/// <summary>
/// The island on one monitor. A black shape hangs from the top edge: a notch whose concave "ears" melt into the
/// screen edge, or a floating pill. Collapsed it shows live activities (timer, song); pointing at it springs it
/// open into cards with buttons, checklists and media controls.
/// The window itself is a fixed, fully transparent area: only the black shape takes clicks (transparent pixels
/// of a layered window let clicks through), so the shape can grow and shrink smoothly without resizing the window.
/// Never takes focus (WS_EX_NOACTIVATE).
/// </summary>
internal sealed class IslandWindow : Window
{
    private static readonly Brush Black = Frozen(0, 0, 0), Card = Frozen(0x14, 0x14, 0x14), Text = Frozen(0xF2, 0xF2, 0xF2),
        Muted = Frozen(0x8C, 0x8C, 0x8C), Line = Frozen(0x2A, 0x2A, 0x2A), Track = Frozen(0x2A, 0x2A, 0x2A), BtnBg = Frozen(0x22, 0x22, 0x22),
        Red = Frozen(0xFF, 0x6B, 0x6B), Music = Frozen(0xFF, 0x4E, 0x45), Grey = Frozen(0x6E, 0x6E, 0x6E), Armed = Frozen(0x5A, 0x1E, 0x1E),
        Green = Frozen(0x6F, 0xCF, 0x8F), Blue = Frozen(0x4A, 0x8F, 0xE7);
    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private const double AreaW = 780, AreaH = 520;   // the transparent window: the most the island can open
    private const double Ear = 12;                     // notch: radius of the concave joins with the screen edge
    private const double CollapsedH = 34, CardW = 300, CardPad = 16, Gap = 12;
    private const double TabsH = 52;                 // the tab bar under the open island, with its gap
    private const double IdleW = 120, IdleH = 10;     // nothing to show but tabs to open: a thin bar to point at
    private const double Inner = CardW - 2 * CardPad;

    private readonly PixelRect _monitor;
    private readonly IslandModule _owner;
    private readonly bool _notch;
    private readonly double _scale, _speed; // size (1 = 100 %) and animation time factor (lower = faster)
    private readonly Grid _shape;
    private readonly Border _body;
    private readonly ContentControl _content;
    private readonly DispatcherTimer _tick, _closeDelay;
    private readonly List<Action<double>> _tickers = [];
    private IReadOnlyList<IslandActivity> _acts = [];
    private MediaInfo? _media;
    private IReadOnlyList<IslandNotice> _notices = [];
    private IReadOnlyList<IslandPanel> _panels = [];
    private readonly Border _tabsBar;
    private readonly StackPanel _tabsRow;
    private string _tab = "home";
    private bool _tabChanged;
    private List<string> _tabKeys = [];
    private readonly Dictionary<string, int> _monthShift = []; // months moved with ‹ › per calendar panel
    private int _wheelSum;
    private bool _open, _wasOpen, _suppressed, _shown;
    private Size _target;
    private string? _armed; // "app/activity/action" waiting for its confirming second click
    private DispatcherTimer? _armTimer;
    // A new notification first grows the collapsed island to show it whole, then it shrinks back to one line.
    private static readonly TimeSpan PeekLasts = TimeSpan.FromSeconds(3.5);
    private const double PeekW = 360;
    private readonly DispatcherTimer _peekEnd;
    private uint _peekId;
    private bool _peeking, _peekChanged;
    // A panel's text box: kept across rebuilds (the app re-sends its panel while you type) so text and focus survive.
    private TextBox? _inputBox;
    private string? _inputKey;
    private IslandPanel? _inputPanel;
    private bool _typing; // the window took keyboard focus for the text box

    public PixelRect Monitor => _monitor;
    public bool IsOpen => _open;

    public IslandWindow(IslandModule owner, PixelRect monitor, bool notch, double scale = 1, double speed = 1)
    {
        _owner = owner;
        _monitor = monitor;
        _notch = notch;
        _scale = scale;
        _speed = speed;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = AreaW * scale;
        Height = AreaH * scale;
        Title = "Orange Island";
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        _content = new ContentControl();
        _body = new Border { Background = Black, Child = _content, ClipToBounds = true, SnapsToDevicePixels = true };
        _shape = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Width = 0, Height = 0,
            Margin = new Thickness(0, notch ? 0 : 6, 0, 0) };
        _shape.Children.Add(_body);
        if (notch)
        {
            // Concave fillets on both sides of the top edge, so the shape grows out of the screen edge.
            _shape.Children.Add(EarPath(left: true));
            _shape.Children.Add(EarPath(left: false));
        }
        else _body.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.45 };
        // The tab bar floats under the open island (hidden while collapsed).
        _tabsRow = new StackPanel { Orientation = Orientation.Horizontal };
        _tabsBar = new Border
        {
            Background = Black, CornerRadius = new CornerRadius(20), Padding = new Thickness(5), Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, Child = _tabsRow, Visibility = Visibility.Collapsed,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.4 },
        };
        // No background on the root: everything outside the shape stays click-through.
        // Size option: everything is drawn at 100 % and scaled; the window grows with it.
        Content = new StackPanel { Children = { _shape, _tabsBar }, LayoutTransform = new ScaleTransform(scale, scale) };

        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _tick.Tick += (_, _) => RunTickers();
        _closeDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _closeDelay.Tick += (_, _) => { _closeDelay.Stop(); if (_typing) return; _open = false; _armed = null; Rebuild(); };
        // Clicking anywhere else ends typing: the island goes back to never taking focus, and closes if left.
        Deactivated += (_, _) => { if (_typing) { EndTyping(); if (!_shape.IsMouseOver && !_tabsBar.IsMouseOver) _closeDelay.Start(); } };
        _peekEnd = new DispatcherTimer { Interval = PeekLasts };
        _peekEnd.Tick += (_, _) => EndPeek();
        _shape.MouseEnter += (_, _) => { _closeDelay.Stop(); if (!_open) { _open = true; _peeking = false; _peekEnd.Stop(); Rebuild(); } };
        _shape.MouseLeave += (_, _) => _closeDelay.Start();
        // Moving from the island down to its tabs crosses a small gap: the close delay covers it.
        _tabsBar.MouseEnter += (_, _) => _closeDelay.Stop();
        _tabsBar.MouseLeave += (_, _) => { _closeDelay.Start(); _wheelSum = 0; };
        // The wheel anywhere on the open island (or its tab bar) moves between tabs.
        _tabsBar.PreviewMouseWheel += OnTabsWheel;
        _shape.PreviewMouseWheel += OnTabsWheel;

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            // Onto its monitor before the first layout, so WPF picks up that monitor's DPI; then centered.
            SetWindowPos(h, HWND_TOPMOST, _monitor.X + _monitor.W / 2, _monitor.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
            Reposition();
        };
        DpiChanged += (_, _) => Reposition();
        SizeChanged += (_, _) => Reposition();
    }

    private static Brush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    private static Brush Accent(string? hex, Brush fallback)
    {
        try { if (hex is { Length: 7 } && hex[0] == '#') { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; } }
        catch { }
        return fallback;
    }

    private static System.Windows.Shapes.Path EarPath(bool left) => new()
    {
        Fill = Black,
        Width = Ear, Height = Ear,
        HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = left ? new Thickness(-Ear + 0.5, 0, 0, 0) : new Thickness(0, 0, -Ear + 0.5, 0),
        Data = Geometry.Parse(left ? $"M0,0 L{Ear},0 L{Ear},{Ear} A{Ear},{Ear} 0 0 0 0,0 Z" : $"M{Ear},0 L0,0 L0,{Ear} A{Ear},{Ear} 0 0 1 {Ear},0 Z"),
    };

    /// <summary>Top center of its monitor, in physical pixels.</summary>
    private void Reposition()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        int w = h != IntPtr.Zero && GetWindowRect(h, out var r) && r.Right > r.Left ? r.Right - r.Left : (int)Math.Round(AreaW * _scale * VisualTreeHelper.GetDpi(this).DpiScaleX);
        SetWindowPos(h, HWND_TOPMOST, _monitor.X + (_monitor.W - w) / 2, _monitor.Y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void Update(IReadOnlyList<IslandActivity> acts, MediaInfo? media, IReadOnlyList<IslandNotice> notices, IReadOnlyList<IslandPanel> panels)
    {
        _acts = acts;
        _media = media;
        _notices = notices;
        _panels = panels;
        if (notices.Count == 0) { _peeking = false; _peekEnd.Stop(); }
        else if (notices[0].Id != _peekId)
        {
            _peekId = notices[0].Id;
            // Only a notice that just arrived (not one already listed when the window was made), and not while open.
            if (!_open && IslandTime.NowMs - notices[0].AtMs < 2000)
            {
                _peeking = _peekChanged = true;
                _peekEnd.Stop();
                _peekEnd.Interval = TimeSpan.FromMilliseconds(PeekLasts.TotalMilliseconds * Math.Max(1, _speed));
                _peekEnd.Start();
            }
        }
        Rebuild();
    }

    protected override void OnClosed(EventArgs e)
    {
        // Windows are remade when displays change: no timer may rebuild (and Show) a closed one.
        _peekEnd.Stop();
        _closeDelay.Stop();
        _tick.Stop();
        _armTimer?.Stop();
        base.OnClosed(e);
    }

    private void EndPeek()
    {
        _peekEnd.Stop();
        if (!_peeking) return;
        _peeking = false;
        _peekChanged = true;
        Rebuild();
    }

    /// <summary>A full-screen app on this monitor: get out of the way until it leaves.</summary>
    public void SetSuppressed(bool suppressed)
    {
        if (_suppressed == suppressed) return;
        _suppressed = suppressed;
        Rebuild();
    }

    // ── State & animation ────────────────────────────────────────────────

    private void Rebuild()
    {
        _tickers.Clear();
        var tabs = _owner.Tabs(_panels);
        bool any = _acts.Count > 0 || _media is not null || _notices.Count > 0 || _panels.Any(p => p.Live is not null);
        // Nothing live, but tabs to open (tasks, AI usage…): stay as a thin bar to point at.
        bool idle = !any && tabs.Count > 1;
        if ((!any && !idle) || _suppressed)
        {
            _open = false;
            _tick.Stop();
            _shown = false;
            _shape.BeginAnimation(WidthProperty, null);
            _shape.BeginAnimation(HeightProperty, null);
            _shape.Width = _shape.Height = 0;
            _target = default;
            _tabsBar.Visibility = Visibility.Collapsed;
            if (IsVisible) Hide();
            return;
        }
        if (!IsVisible) Show();

        if (!tabs.Any(t => t.Key == _tab)) _tab = "home"; // its app took the panel away, or it was hidden
        bool showTabs = _open && tabs.Count > 1;
        BuildTabs(showTabs ? tabs : []);

        bool peek = _peeking && !_open && _notices.Count > 0;
        FrameworkElement el = _open ? BuildOpen() : idle ? new Border { Width = IdleW, Height = IdleH } : peek ? BuildPeek(_notices[0]) : BuildCollapsed();
        RunTickers(); // clocks get their text before measuring, or the shape is sized without them
        el.Measure(new Size(AreaW - 2 * Ear, double.PositiveInfinity));
        var size = new Size(Math.Ceiling(el.DesiredSize.Width), Math.Max(_open ? 60 : idle ? IdleH : CollapsedH, Math.Ceiling(el.DesiredSize.Height)));
        size.Height = Math.Min(size.Height, AreaH - 12 - (showTabs ? TabsH : 0));

        bool stateChanged = _open != _wasOpen || !_shown || _tabChanged || _peekChanged;
        _tabChanged = _peekChanged = false;
        _content.Content = el;
        // Typing ends when its box is no longer shown (another tab, the app removed the box).
        if (_typing && (_inputBox is null || !_inputBox.IsDescendantOf(el))) EndTyping();
        double r = _open ? 30 : peek ? 22 : _notch ? 14 : size.Height / 2;
        _body.CornerRadius = _notch ? new CornerRadius(0, 0, r, r) : new CornerRadius(r);
        if (stateChanged)
        {
            // New content fades in while the shape springs to its size.
            el.Opacity = 0;
            el.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds((_open ? 200 : 140) * _speed)) { BeginTime = TimeSpan.FromMilliseconds((_open ? 110 : 60) * _speed) });
        }
        if (size != _target) AnimateTo(size, opening: ((_open || peek) && stateChanged) || !_shown);
        _wasOpen = _open;
        _shown = true;

        RunTickers();
        bool counting = _acts.Any(a => a.Timer?.Running == true) || (_open && _media?.Playing == true && _tab is "home" or "music");
        if (counting) _tick.Start(); else _tick.Stop();
    }

    private void AnimateTo(Size size, bool opening)
    {
        _target = size;
        IEasingFunction ease = opening ? new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.28 } : new CubicEase { EasingMode = EasingMode.EaseInOut };
        var dur = TimeSpan.FromMilliseconds((opening ? 420 : 260) * _speed);
        var w = new DoubleAnimation(size.Width, dur) { EasingFunction = ease };
        var h = new DoubleAnimation(size.Height, dur) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(w, 60);
        Timeline.SetDesiredFrameRate(h, 60);
        _shape.BeginAnimation(WidthProperty, w);
        _shape.BeginAnimation(HeightProperty, h);
    }

    private void RunTickers()
    {
        double now = IslandTime.NowMs;
        foreach (var t in _tickers) t(now);
    }

    // ── Collapsed: live activities ───────────────────────────────────────

    private FrameworkElement BuildCollapsed()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 0, 18, 0), Height = CollapsedH, VerticalAlignment = VerticalAlignment.Center };
        bool first = true;
        if (_notices.Count > 0)
        {
            // A fresh notification takes the song's place while it lasts.
            var n = _notices[0];
            row.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 13, Foreground = Blue, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) });
            if (n.App.Length > 0) row.Children.Add(Label(n.App, 12.5, Muted, maxWidth: 110, margin: new Thickness(0, 0, 8, 0)));
            row.Children.Add(Label(n.Title, 12.5, Text, maxWidth: _acts.Count > 0 ? 160 : 260));
            first = false;
        }
        bool both = _acts.Count > 0 && (_media is not null || _notices.Count > 0);
        foreach (var a in _acts)
        {
            if (!first) row.Children.Add(Spacer());
            first = false;
            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            // The app's own picture takes the dot's place, unless a timer ring does (below).
            var pic = a.Timer is { Total: > 0 } ? null : AppPicture(a.Image, 20, new Thickness(-3, 0, 8, 0));
            row.Children.Add(pic is null ? dot : pic);
            if (a.Title.Length > 0) row.Children.Add(Label(a.Title, 12.5, Text, maxWidth: both ? 150 : 220, margin: new Thickness(0, 0, 10, 0)));
            if (a.Timer is { Total: > 0 } rt)
            {
                // Timer with a length: a ring that empties as the time runs out replaces the dot.
                row.Children.Remove(dot);
                var (ring, set) = LiveRing(16, 2.5);
                ring.Margin = new Thickness(0, 0, 9, 0);
                row.Children.Insert(row.Children.Count - (a.Title.Length > 0 ? 1 : 0), ring);
                _tickers.Add(now => { double s = rt.SecondsAt(now); set(s < 0 ? 1 : LeftFraction(rt, now), RingBrush(a, s)); });
            }
            if (a.Timer is { } t)
            {
                var clock = Label("", 14, Text, bold: true);
                row.Children.Add(clock);
                _tickers.Add(now => { double s = t.SecondsAt(now); clock.Text = IslandTime.Format(s); clock.Foreground = s < 0 ? Red : Text; dot.Fill = DotBrush(a, s); });
            }
            else dot.Fill = Accent(a.Accent, Blue);
        }
        foreach (var p in _panels)
        {
            if (p.Live is not { } live) continue;
            if (!first) row.Children.Add(Spacer());
            first = false;
            var accent = Accent(p.Accent, Blue);
            if (p.Mascot is { } mood) row.Children.Add(Spaced(Mascot.Create(mood, 28), new Thickness(-4, 0, 6, 0)));
            else if (p.Icon == "claude") row.Children.Add(Spaced(Mascot.ClaudeMark(14, Text), new Thickness(0, 0, 8, 0)));
            else if (live.Progress is { } f) row.Children.Add(Ring(f, accent, 16, 2.5, null, Margin: new Thickness(0, 0, 8, 0)));
            else if (AppPicture(p.Image, 20, new Thickness(-3, 0, 8, 0)) is { } pic) row.Children.Add(pic);
            else row.Children.Add(new TextBlock { Text = IslandIcons.Glyph(p.Icon), FontFamily = Icons, FontSize = 13, Foreground = accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            row.Children.Add(Label(live.Text, 12.5, Text, maxWidth: 200));
            if (live.Progress is { } pf) row.Children.Add(Label($"{pf * 100:0} %", 12.5, Muted, margin: new Thickness(8, 0, 0, 0)));
        }
        if (_media is { } m && _notices.Count == 0)
        {
            if (!first) row.Children.Add(Spacer());
            row.Children.Add(Equalizer(m.Playing));
            row.Children.Add(Label(m.Title, 12.5, Text, maxWidth: both ? 140 : 240, margin: new Thickness(9, 0, 0, 0)));
        }
        return row;
    }

    /// <summary>The grown island for a notification that just arrived: app, title and up to two lines of text.</summary>
    private FrameworkElement BuildPeek(IslandNotice n)
    {
        var icon = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Background = Blue, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 12, 0),
            Child = new TextBlock { Text = "", FontFamily = Icons, FontSize = 15, Foreground = Text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        double textW = PeekW - 2 * 18 - 46;
        var text = new StackPanel { Width = textW };
        if (n.App.Length > 0) text.Children.Add(Label(n.App, 11, Muted, maxWidth: textW));
        text.Children.Add(Label(n.Title, 13.5, Text, bold: true, maxWidth: textW, margin: new Thickness(0, 1, 0, 0)));
        if (n.Body.Length > 0)
            text.Children.Add(new TextBlock { Text = n.Body, FontSize = 12, Foreground = Text, Opacity = 0.8, TextWrapping = TextWrapping.Wrap,
                MaxHeight = 34, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, _notch ? 10 : 12, 18, 12), Children = { icon, text } };
        if (n.OnClick is { } click)
        {
            // Clicking the grown island does what clicking the notice in the list does.
            row.Background = Brushes.Transparent;
            row.Cursor = Cursors.Hand;
            row.MouseLeftButtonUp += (_, _) => { _owner.RemoveNotice(n); click(); };
        }
        return row;
    }

    private static Brush DotBrush(IslandActivity a, double seconds) =>
        a.Timer is { Running: false } ? Grey : a.Timer is { Overtime: true, Mode: "countdown" } && seconds < 0 ? Red : Accent(a.Accent, Blue);

    // ── Open: the cards ──────────────────────────────────────────────────

    private FrameworkElement BuildOpen() => _tab switch
    {
        "music" => BuildMusicTab(),
        "ai" => BuildAiTab(),
        "home" => BuildHome(),
        _ => _panels.FirstOrDefault(p => p.Key == _tab) is { } panel ? BuildPanelTab(panel) : BuildHome(),
    };

    private FrameworkElement BuildHome()
    {
        var cards = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(Gap + 4, _notch ? 10 : 12, Gap + 4, Gap + 4) };
        if (_notices.Count > 0) cards.Children.Add(MakeCard(BuildNotices()));
        if (_panels.FirstOrDefault(p => p.IsClaude) is { } claude && claude.Sections?.Any(s => s.Rows is { Count: > 0 }) == true
            && _owner.Tabs(_panels).Any(t => t.Key == claude.Key))
        {
            if (cards.Children.Count > 0) cards.Children.Add(new Border { Width = Gap });
            cards.Children.Add(MakeCard(BuildClaudeCard(claude)));
        }
        // The island fits two cards side by side.
        foreach (var a in _acts.Take(Math.Max(0, 2 - CardCount(cards))))
        {
            if (cards.Children.Count > 0) cards.Children.Add(new Border { Width = Gap });
            cards.Children.Add(MakeCard(BuildActivity(a)));
        }
        if (_media is { } m && CardCount(cards) < 2)
        {
            if (cards.Children.Count > 0) cards.Children.Add(new Border { Width = Gap });
            cards.Children.Add(MakeCard(BuildMedia(m)));
        }
        if (cards.Children.Count == 0)
            cards.Children.Add(MakeCard(Label(Loc.T("Nothing right now"), 13, Muted)));
        return cards;
    }

    /// <summary>Home's Claude Code card: the mascot, what Claude is doing, and Allow / Deny for the first
    /// permission request. Clicking the card (not a button) opens the Claude Code tab.</summary>
    private FrameworkElement BuildClaudeCard(IslandPanel panel)
    {
        var accent = Accent(panel.Accent, Blue);
        var dock = new DockPanel { Width = Inner, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        var face = panel.Mascot is { } mood ? Mascot.Create(mood, 56) : Mascot.ClaudeMark(28, Text);
        face.Margin = new Thickness(-6, -4, 8, 0);
        face.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(face, Dock.Left);
        dock.Children.Add(face);

        var text = new StackPanel();
        text.Children.Add(Label("Claude Code", 13.5, Text, bold: true));
        text.Children.Add(Label(panel.Live?.Text ?? Loc.T("Waiting for your next message"), 11.5, Muted, margin: new Thickness(0, 1, 0, 4), wrap: true));
        var sections = panel.Sections ?? [];
        var ask = sections.Count > 1 ? sections[0].Rows?.FirstOrDefault() : null; // the "needs your permission" section comes first
        if (ask is not null)
        {
            text.Children.Add(Label(ask.Title, 12, Text, wrap: true, margin: new Thickness(0, 2, 0, 4)));
            var acts = new WrapPanel { Margin = new Thickness(-4, 0, 0, 0) };
            foreach (var a in ask.Actions ?? []) acts.Children.Add(ActionPill(panel, ask.Id, a, accent, small: true));
            text.Children.Add(acts);
        }
        else
            foreach (var r in sections.LastOrDefault()?.Rows?.Take(3) ?? [])
            {
                var line = Label(r.Title + " · " + r.Subtitle, 11.5, Muted, maxWidth: Inner - 60);
                if (r.Opens)
                {
                    var row = r;
                    line.ToolTip = Loc.T("Open its window");
                    line.MouseEnter += (_, _) => line.Foreground = Text;
                    line.MouseLeave += (_, _) => line.Foreground = Muted;
                    line.MouseLeftButtonUp += (_, e) => { e.Handled = true; _owner.Hub.Send(panel.App, panel.Id, "open", row.Id); };
                }
                text.Children.Add(line);
            }
        dock.Children.Add(text);
        dock.MouseLeftButtonUp += (_, e) => { e.Handled = true; SelectTab(panel.Key); };
        return dock;
    }

    // Decoded app pictures, by their data: URL: the island redraws often and apps resend the same picture.
    private static readonly Dictionary<string, ImageSource> Pictures = [];

    /// <summary>An app's own picture (see <see cref="IslandImage"/>) at the given size, or null to fall back.</summary>
    private static Image? AppPicture(string? data, double size, Thickness margin)
    {
        if (data is null) return null;
        if (!Pictures.TryGetValue(data, out var src))
        {
            if (IslandImage.Decode(data) is not { } bytes) return null;
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.StreamSource = new System.IO.MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                src = bmp;
            }
            catch (Exception ex)
            {
                JobRunner.Log($"Island: could not read an app picture: {ex.Message}");
                return null;
            }
            if (Pictures.Count >= 32) Pictures.Clear();
            Pictures[data] = src;
        }
        var img = new Image { Source = src, Width = size, Height = size, Margin = margin, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    private static T Spaced<T>(T e, Thickness margin) where T : FrameworkElement
    {
        e.Margin = margin;
        return e;
    }

    // ── Tabs ──────────────────────────────────────────────────────────────

    private void BuildTabs(IReadOnlyList<IslandModule.Tab> tabs)
    {
        _tabsRow.Children.Clear();
        _tabsBar.Visibility = tabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in tabs)
        {
            bool active = t.Key == _tab;
            var inner = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            inner.Children.Add(t.Icon == "claude" ? Mascot.ClaudeMark(15, active ? Text : Muted)
                : AppPicture(t.Image, 18, new Thickness(0)) is { } pic ? pic
                : new TextBlock { Text = t.Glyph, FontFamily = Icons, FontSize = 14, Foreground = active ? Text : Muted, VerticalAlignment = VerticalAlignment.Center });
            if (active) inner.Children.Add(Label(t.Label, 12.5, Text, bold: true, maxWidth: 120, margin: new Thickness(7, 0, 0, 0)));
            var grid = new Grid { Children = { inner } };
            if (t.Badge is { } n)
                grid.Children.Add(new Border
                {
                    Background = Blue, CornerRadius = new CornerRadius(7), MinWidth = 14, Height = 14, Padding = new Thickness(3, 0, 3, 0),
                    HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -9, -11, 0),
                    Child = new TextBlock { Text = n > 99 ? "99+" : n.ToString(), FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center },
                });
            var b = new Border
            {
                Child = grid, CornerRadius = new CornerRadius(15), Padding = new Thickness(active ? 14 : 11, 7, active ? 14 : 11, 7), Margin = new Thickness(1, 0, 1, 0),
                Background = active ? BtnBg : Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = active ? null : t.Label,
            };
            if (!active)
            {
                b.MouseEnter += (_, _) => b.Background = Card;
                b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
            }
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; SelectTab(t.Key); };
            _tabsRow.Children.Add(b);
        }
        _tabKeys = tabs.Select(t => t.Key).ToList();
    }

    private void SelectTab(string key)
    {
        if (_tab == key) return;
        _tab = key;
        _tabChanged = true;
        _armed = null;
        if (key == "ai" || (_panels.FirstOrDefault(p => p.Key == key)?.IsClaude == true && _owner.UsageShown)) _owner.RequestAiUsage();
        Rebuild();
    }

    /// <summary>Wheel over the open island or its tab bar: next tab down, previous tab up. Touchpads send small
    /// steps, so they add up to one notch (120) before moving; it stops at the ends instead of wrapping.
    /// Over a list taller than its box (many tasks…) the wheel scrolls the list instead.</summary>
    private void OnTabsWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_open || _tabKeys.Count < 2) return;
        if (ScrollableAncestor(e.OriginalSource as DependencyObject) is not null) return;
        e.Handled = true;
        _wheelSum += e.Delta;
        if (Math.Abs(_wheelSum) < 120) return;
        int step = _wheelSum < 0 ? 1 : -1;
        _wheelSum = 0;
        int i = _tabKeys.IndexOf(_tab);
        int next = Math.Clamp((i < 0 ? 0 : i) + step, 0, _tabKeys.Count - 1);
        if (_tabKeys.Count > 0) SelectTab(_tabKeys[next]);
    }

    /// <summary>The ScrollViewer around <paramref name="d"/> that has more to show than fits, or null.</summary>
    private static ScrollViewer? ScrollableAncestor(DependencyObject? d)
    {
        for (; d is not null && d is not IslandWindow; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ScrollViewer { ScrollableHeight: > 0 } sv) return sv;
        return null;
    }

    private FrameworkElement BuildMusicTab()
    {
        var cards = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(Gap + 4, _notch ? 10 : 12, Gap + 4, Gap + 4) };
        if (_media is not { } m)
        {
            cards.Children.Add(MakeCard(Label(Loc.T("Nothing is playing"), 13, Muted)));
            return cards;
        }
        cards.Children.Add(MakeCard(BuildMedia(m)));

        // Every audio source: click one to show and control it.
        var list = new StackPanel();
        list.Children.Add(Label(Loc.T("Audio sources").ToUpperInvariant(), 10.5, Muted, margin: new Thickness(0, 0, 0, 6)));
        var sources = _owner.Media?.Sources ?? [];
        for (int i = 0; i < sources.Count; i++)
        {
            var src = sources[i];
            int index = i;
            bool current = i == m.Index;
            var line = new DockPanel();
            var eq = Equalizer(src.Playing);
            ((FrameworkElement)eq).Margin = new Thickness(0, 0, 10, 0);
            line.Children.Add(eq);
            var text = new StackPanel();
            text.Children.Add(Label(src.Source.Length > 0 ? src.Source : Loc.T("Audio"), 11, Muted));
            text.Children.Add(Label(src.Title, 13, Text, bold: current, maxWidth: Inner - 30));
            line.Children.Add(text);
            var item = new Border { Child = line, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(-8, 0, -8, 2), CornerRadius = new CornerRadius(10),
                Background = current ? BtnBg : Brushes.Transparent, Cursor = Cursors.Hand };
            if (!current)
            {
                item.MouseEnter += (_, _) => item.Background = BtnBg;
                item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
                item.MouseLeftButtonUp += (_, _) => _ = _owner.Media?.SelectAsync(index);
            }
            list.Children.Add(item);
        }
        cards.Children.Add(new Border { Width = Gap });
        cards.Children.Add(MakeCard(new ScrollViewer { Content = list, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }));
        return cards;
    }

    private FrameworkElement BuildAiTab()
    {
        var wrap = new StackPanel { Margin = new Thickness(Gap + 4, _notch ? 10 : 12, Gap + 4, Gap + 4) };
        wrap.Children.Add(UsageCard());
        return wrap;
    }

    /// <summary>Claude plan usage: the 5-hour session and the week, as two gauges.</summary>
    private Border UsageCard()
    {
        var p = new StackPanel();
        var head = new DockPanel();
        var u = _owner.AiUsage;
        if (u?.Plan is { Length: > 0 } plan)
        {
            var planLabel = Label(char.ToUpperInvariant(plan[0]) + plan[1..], 11, Muted);
            DockPanel.SetDock(planLabel, Dock.Right);
            head.Children.Add(planLabel);
        }
        head.Children.Add(new TextBlock { Text = "Claude", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Text });
        p.Children.Add(head);
        if (u is null)
            p.Children.Add(Label(Loc.T("Loading…"), 12.5, Muted, margin: new Thickness(0, 10, 0, 0)));
        else if (u.Error is { } err)
            p.Children.Add(Label(err, 12.5, Muted, wrap: true, margin: new Thickness(0, 10, 0, 0)));
        else
        {
            var rings = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 4) };
            rings.Children.Add(UsageGauge(Loc.T("Session (5 h)"), u.SessionUsed, u.SessionResets));
            rings.Children.Add(new Border { Width = 26 });
            rings.Children.Add(UsageGauge(Loc.T("Week"), u.WeekUsed, u.WeekResets));
            p.Children.Add(rings);
            p.Children.Add(Label(Loc.F("Updated {0}", u.At.ToString("HH:mm")), 10.5, Muted, margin: new Thickness(0, 8, 0, 0)));
        }
        var card = MakeCard(p);
        card.Width = 540; // two gauges side by side
        return card;
    }

    private static UIElement UsageGauge(string title, double? used, DateTimeOffset? resets)
    {
        var col = new StackPanel { Orientation = Orientation.Horizontal };
        double left = used is { } x ? Math.Clamp(100 - x, 0, 100) : 0;
        var color = used is null ? Grey : left > 50 ? Green : left > 20 ? Frozen(0xF2, 0xB8, 0x4B) : Red;
        col.Children.Add(Ring(left / 100, color, 58, 6, used is null ? "–" : $"{left:0}"));
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        text.Children.Add(Label(title, 12.5, Text, bold: true));
        text.Children.Add(Label(Loc.F("{0} % left", $"{left:0}"), 11, Muted));
        if (resets is { } r) text.Children.Add(Label(Loc.F("Resets {0}", Until(r)), 11, Muted));
        col.Children.Add(text);
        return col;
    }

    /// <summary>"in 2 h 15 min", or a day and time when it is further than a day away.</summary>
    private static string Until(DateTimeOffset at)
    {
        var d = at - DateTimeOffset.Now;
        if (d <= TimeSpan.Zero) return Loc.T("now");
        if (d.TotalHours >= 24) return at.ToString("ddd HH:mm");
        return d.TotalHours >= 1 ? Loc.F("in {0} h {1} min", (int)d.TotalHours, d.Minutes) : Loc.F("in {0} min", Math.Max(1, (int)d.TotalMinutes));
    }

    /// <summary>A ring filled clockwise from the top by <paramref name="fraction"/>, with optional text inside.</summary>
    private static FrameworkElement Ring(double fraction, Brush color, double size, double thick, string? center, Thickness Margin = default)
    {
        var (g, set) = LiveRing(size, thick);
        g.Margin = Margin;
        set(fraction, color);
        if (center is not null)
            g.Children.Add(new TextBlock { Text = center, FontSize = size * 0.3, FontWeight = FontWeights.SemiBold, Foreground = Text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        return g;
    }

    /// <summary>A ring whose fill (0..1, clockwise from the top) and color can change on every tick.</summary>
    private static (Grid Ring, Action<double, Brush> Set) LiveRing(double size, double thick)
    {
        var g = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new Ellipse { Stroke = Track, StrokeThickness = thick });
        var arc = new System.Windows.Shapes.Path { StrokeThickness = thick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        var full = new Ellipse { StrokeThickness = thick, Visibility = Visibility.Collapsed };
        g.Children.Add(arc);
        g.Children.Add(full);
        double r = (size - thick) / 2, c = size / 2;
        return (g, (fraction, color) =>
        {
            fraction = Math.Clamp(fraction, 0, 1);
            arc.Stroke = full.Stroke = color;
            full.Visibility = fraction >= 0.999 ? Visibility.Visible : Visibility.Collapsed;
            if (fraction >= 0.999 || fraction <= 0.001) { arc.Data = null; return; }
            double a = fraction * 2 * Math.PI;
            var fig = new PathFigure { StartPoint = new Point(c, c - r), IsClosed = false };
            fig.Segments.Add(new ArcSegment(new Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), new Size(r, r), 0, fraction > 0.5, SweepDirection.Clockwise, true));
            arc.Data = new PathGeometry { Figures = { fig } };
        });
    }

    /// <summary>How much of a timer's time is left, 0..1 (full when it has no length; full red past zero is set by the caller).</summary>
    private static double LeftFraction(IslandTimer t, double now) => 1 - (t.ProgressAt(now) ?? 0);

    /// <summary>The ring's color: grey paused, red past the estimate, else the activity's color.</summary>
    private static Brush RingBrush(IslandActivity a, double seconds) =>
        a.Timer is { Running: false } ? Grey : seconds < 0 ? Red : Accent(a.Accent, Blue);

    private FrameworkElement BuildPanelTab(IslandPanel panel)
    {
        var wrap = new StackPanel { Margin = new Thickness(Gap + 4, _notch ? 10 : 12, Gap + 4, Gap + 4) };
        var accent = Accent(panel.Accent, Blue);
        if (panel.Mascot is { } mood)
        {
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            head.Children.Add(Spaced(Mascot.Create(mood, 40), new Thickness(-4, 0, 6, 0)));
            bool any = panel.Sections?.Any(s => s.Rows is { Count: > 0 }) == true;
            head.Children.Add(Label(panel.Live?.Text ?? (any ? Loc.T("Waiting for your next message") : "Claude Code"), 13, Text, bold: true));
            wrap.Children.Add(head);
        }
        else if (AppPicture(panel.Image, 36, new Thickness(-2, 0, 8, 0)) is { } pic)
        {
            // An app with its own picture gets a header like the Claude Code tab's: picture, then its live line or title.
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            head.Children.Add(pic);
            head.Children.Add(Label(panel.Live?.Text ?? (panel.Title.Length > 0 ? panel.Title : panel.App), 13, Text, bold: true, maxWidth: Inner - 50));
            wrap.Children.Add(head);
        }
        var sections = (panel.Sections ?? []).Where(s => s.Rows is { Count: > 0 }).ToList();
        var cards = new WrapPanel { MaxWidth = 2 * CardW + Gap };
        if (panel.Calendar is { } cal)
        {
            // Month on the left; every section stacked in one list on the right.
            var month = MakeCard(MonthView(panel, cal, accent));
            month.Margin = new Thickness(0, 0, Gap, Gap);
            cards.Children.Add(month);
            var list = new StackPanel();
            foreach (var s in sections)
            {
                if (!string.IsNullOrEmpty(s.Title)) list.Children.Add(Label(s.Title.ToUpperInvariant(), 10.5, Muted, margin: new Thickness(0, list.Children.Count > 0 ? 10 : 0, 0, 4)));
                foreach (var r in s.Rows!) list.Children.Add(PanelRow(panel, r, accent));
            }
            if (sections.Count == 0) list.Children.Add(Label(panel.Empty ?? Loc.T("Nothing right now"), 13, Muted, wrap: true));
            var side = MakeCard(new ScrollViewer { Content = list, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            side.Margin = new Thickness(0, 0, 0, Gap);
            cards.Children.Add(side);
        }
        else if (sections.Count == 0)
            cards.Children.Add(MakeCard(Label(panel.Empty ?? Loc.T("Nothing right now"), 13, Muted, wrap: true)));
        foreach (var s in panel.Calendar is null ? sections.Take(4) : [])
        {
            var list = new StackPanel();
            if (!string.IsNullOrEmpty(s.Title)) list.Children.Add(Label(s.Title.ToUpperInvariant(), 10.5, Muted, margin: new Thickness(0, 0, 0, 4)));
            foreach (var r in s.Rows!) list.Children.Add(PanelRow(panel, r, accent));
            var card = MakeCard(new ScrollViewer { Content = list, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            if (sections.Count == 1) card.Width = 2 * CardW + Gap; // a single list gets the full width
            card.Margin = new Thickness(0, 0, cards.Children.Count % 2 == 0 ? Gap : 0, Gap);
            cards.Children.Add(card);
        }
        wrap.Children.Add(cards);
        if (panel.IsClaude && _owner.UsageShown)
        {
            if (_owner.AiUsage is null) _owner.RequestAiUsage(); // opened straight on this tab
            var usage = UsageCard();
            usage.Width = 2 * CardW + Gap;
            usage.Margin = new Thickness(0, 0, 0, Gap);
            wrap.Children.Add(usage);
        }
        if (panel.Input is { } input) wrap.Children.Add(InputRow(panel, input, accent));
        if (panel.Actions is { Count: > 0 })
        {
            var bar = new WrapPanel { Margin = new Thickness(-3, -4, -3, 0) };
            foreach (var act in panel.Actions) bar.Children.Add(ActionPill(panel, null, act, accent));
            wrap.Children.Add(bar);
        }
        return wrap;
    }

    /// <summary>A small month: today filled, the selected day outlined, a dot under days with something.
    /// ‹ › move between months here in the island; clicking a day tells the app (action "day").</summary>
    private UIElement MonthView(IslandPanel panel, IslandCalendar cal, Brush accent)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var selected = DateOnly.TryParseExact(cal.Selected, "yyyy-MM-dd", out var sel) ? sel : today;
        _monthShift.TryGetValue(panel.Key, out int shift);
        var first = new DateOnly(selected.Year, selected.Month, 1).AddMonths(shift);
        var marks = new HashSet<string>(cal.Marks ?? []);

        var p = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var next = IconButton("", 10, () => { _monthShift[panel.Key] = shift + 1; Rebuild(); });
        var prev = IconButton("", 10, () => { _monthShift[panel.Key] = shift - 1; Rebuild(); });
        foreach (var b in new[] { next, prev }) { b.Width = b.Height = 24; b.Margin = new Thickness(2, 0, 0, 0); }
        DockPanel.SetDock(next, Dock.Right);
        DockPanel.SetDock(prev, Dock.Right);
        head.Children.Add(next);
        head.Children.Add(prev);
        var title = first.ToString("MMMM yyyy", culture);
        head.Children.Add(Label(char.ToUpper(title[0], culture) + title[1..], 13.5, Text, bold: true));
        p.Children.Add(head);

        const double cell = 38;
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 7, Width = 7 * cell };
        var firstDay = culture.DateTimeFormat.FirstDayOfWeek;
        for (int i = 0; i < 7; i++)
        {
            var name = culture.DateTimeFormat.GetShortestDayName((DayOfWeek)(((int)firstDay + i) % 7));
            grid.Children.Add(new TextBlock { Text = name.Length > 2 ? name[..2] : name, FontSize = 10.5, Foreground = Muted, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) });
        }
        int lead = ((int)first.DayOfWeek - (int)firstDay + 7) % 7;
        for (int i = 0; i < lead; i++) grid.Children.Add(new Border());
        for (var d = first; d.Month == first.Month; d = d.AddDays(1))
        {
            var day = d;
            string key = day.ToString("yyyy-MM-dd");
            bool isToday = day == today, isSel = day == selected && !isToday;
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock { Text = day.Day.ToString(), FontSize = 12, FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isToday ? Brushes.White : Text, HorizontalAlignment = HorizontalAlignment.Center });
            stack.Children.Add(new Ellipse { Width = 4, Height = 4, Margin = new Thickness(0, 2, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
                Fill = marks.Contains(key) ? (isToday ? Brushes.White : accent) : Brushes.Transparent });
            var b = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Margin = new Thickness(0, 1, 0, 1), Cursor = Cursors.Hand,
                Background = isToday ? accent : Brushes.Transparent, BorderBrush = accent, BorderThickness = new Thickness(isSel ? 1.5 : 0), Child = stack };
            if (!isToday)
            {
                b.MouseEnter += (_, _) => b.Background = BtnBg;
                b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
            }
            b.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _monthShift.Remove(panel.Key); // the app answers with this day selected: its month shows
                _owner.Hub.Send(panel.App, panel.Id, "day", key);
            };
            grid.Children.Add(b);
        }
        p.Children.Add(grid);
        return p;
    }

    private UIElement PanelRow(IslandPanel panel, IslandRow r, Brush panelAccent)
    {
        var accent = Accent(r.Accent, panelAccent);
        var line = new DockPanel();
        if (r.Done is { } done)
        {
            var box = new Border { Width = 15, Height = 15, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1.5), Margin = new Thickness(0, 2, 9, 0),
                BorderBrush = done ? Green : accent, Background = done ? Green : Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top, Cursor = Cursors.Hand,
                Child = done ? new TextBlock { Text = "\uE73E", FontFamily = Icons, FontSize = 9, Foreground = Black, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } : null };
            box.MouseLeftButtonUp += (_, e) => { e.Handled = true; _owner.Hub.Send(panel.App, panel.Id, null, r.Id, !done); };
            line.Children.Add(box);
        }
        if (r.Actions is { Count: > 0 })
        {
            var acts = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            foreach (var a in r.Actions) acts.Children.Add(ActionPill(panel, r.Id, a, accent, small: true));
            DockPanel.SetDock(acts, Dock.Right);
            line.Children.Add(acts);
        }
        var text = new StackPanel();
        var title = Label(r.Title, 13, r.Done == true ? Grey : Text, wrap: true);
        title.MaxHeight = 36;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        if (r.Done == true) title.TextDecorations = TextDecorations.Strikethrough;
        text.Children.Add(title);
        if (!string.IsNullOrEmpty(r.Subtitle)) text.Children.Add(Label(r.Subtitle, 11, Muted, margin: new Thickness(0, 1, 0, 0)));
        if (r.Progress is { } f)
            text.Children.Add(new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = Track, Margin = new Thickness(0, 5, 0, 1),
                Child = new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = accent, HorizontalAlignment = HorizontalAlignment.Left,
                    Width = Math.Max(0, (Inner - 40) * f) } });
        line.Children.Add(text);
        var rowBorder = new Border { Child = line, Padding = new Thickness(0, 5, 0, 5), BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) };
        if (r.Opens)
        {
            // Claude Code session: the row brings its window to the front.
            rowBorder.Background = Brushes.Transparent;
            rowBorder.Cursor = Cursors.Hand;
            rowBorder.ToolTip = Loc.T("Open its window");
            rowBorder.MouseEnter += (_, _) => title.TextDecorations = TextDecorations.Underline;
            rowBorder.MouseLeave += (_, _) => title.TextDecorations = null;
            rowBorder.MouseLeftButtonUp += (_, e) => { e.Handled = true; _owner.Hub.Send(panel.App, panel.Id, "open", r.Id); };
        }
        return rowBorder;
    }

    private Border ActionPill(IslandPanel panel, string? rowId, IslandAction act, Brush accent, bool small = false)
    {
        string key = panel.Key + "/" + rowId + "/" + act.Id;
        bool armed = _armed == key;
        var bg = armed ? Armed : act.Style == "primary" ? accent : BtnBg;
        var fg = armed ? Text : act.Style switch { "primary" => Brushes.White, "ok" => Green, "danger" => Red, _ => Text };
        var pill = Pill(armed ? Loc.T("Sure? Click again") : act.Label, bg, fg, () =>
        {
            if (act.Confirm && _armed != key) { Arm(key); return; }
            _armed = null;
            RunLocal(act);
            _owner.Hub.Send(panel.App, panel.Id, act.Id, rowId);
        });
        if (small)
        {
            pill.Padding = new Thickness(8, 3, 8, 4);
            pill.Margin = new Thickness(4, 0, 0, 0);
            ((TextBlock)pill.Child).FontSize = 11.5;
        }
        return pill;
    }

    /// <summary>
    /// The panel's text box and a send button. The island never takes focus, so a click on the box lets this window
    /// be activated until Enter, Esc or a click elsewhere; Enter sends action "input" with the text.
    /// </summary>
    private UIElement InputRow(IslandPanel panel, IslandInput input, Brush accent)
    {
        if (_inputBox is null || _inputKey != panel.Key)
        {
            _inputKey = panel.Key;
            var box = _inputBox = new TextBox
            {
                Background = BtnBg, Foreground = Text, CaretBrush = Text, BorderThickness = new Thickness(0),
                FontSize = 13, Padding = new Thickness(10, 7, 10, 7), MaxLength = 2000, TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = false, MaxHeight = 90, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            var hint = new TextBlock { Foreground = Muted, FontSize = 13, Margin = new Thickness(12, 7, 0, 0), IsHitTestVisible = false };
            box.Tag = hint;
            box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            box.PreviewMouseLeftButtonDown += (_, _) => StartTyping();
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; SubmitInput(); }
                else if (e.Key == Key.Escape) { e.Handled = true; EndTyping(); _closeDelay.Start(); }
            };
        }
        var tb = _inputBox;
        _inputPanel = panel;
        ((TextBlock)tb.Tag).Text = input.Placeholder ?? Loc.T("Type a message…");
        // Reused: take it out of the previous build's tree first.
        if (tb.Parent is Panel old) old.Children.Remove(tb);
        if (((TextBlock)tb.Tag).Parent is Panel oldHint) oldHint.Children.Remove((TextBlock)tb.Tag);
        var field = new Grid();
        field.Children.Add(tb);
        field.Children.Add((TextBlock)tb.Tag);
        var frame = new Border { CornerRadius = new CornerRadius(12), Background = BtnBg, Child = field, ClipToBounds = true };
        var send = Pill("➤", accent, Brushes.White, SubmitInput);
        send.Margin = new Thickness(6, 0, 0, 0);
        send.VerticalAlignment = VerticalAlignment.Bottom;
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, Gap), Width = 2 * CardW + Gap, HorizontalAlignment = HorizontalAlignment.Left };
        DockPanel.SetDock(send, Dock.Right);
        row.Children.Add(send);
        row.Children.Add(frame);
        if (_typing) Dispatcher.BeginInvoke(() => tb.Focus(), DispatcherPriority.Input);
        return row;
    }

    private void SubmitInput()
    {
        if (_inputBox is not { } tb || _inputPanel is not { } panel) return;
        var text = tb.Text.Trim();
        if (text.Length == 0) return;
        tb.Clear();
        _owner.Hub.Send(panel.App, panel.Id, "input", null, null, text);
    }

    private void StartTyping()
    {
        if (_typing) return;
        _typing = true;
        _closeDelay.Stop();
        var h = new WindowInteropHelper(this).Handle;
        SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) & ~WS_EX_NOACTIVATE);
        // The click on the box is the user's last input, so Windows lets this window come to the front.
        Activate();
        Dispatcher.BeginInvoke(() => _inputBox?.Focus(), DispatcherPriority.Input);
    }

    private void EndTyping()
    {
        if (!_typing) return;
        _typing = false;
        var h = new WindowInteropHelper(this).Handle;
        SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | WS_EX_NOACTIVATE);
        Keyboard.ClearFocus();
    }

    /// <summary>An action's "open" / "reveal" runs here, since the app that sent it may not be able to.</summary>
    private static void RunLocal(IslandAction act)
    {
        if (act.Run is null || act.Path is not { } path) return;
        try
        {
            if (!System.IO.File.Exists(path) && !System.IO.Directory.Exists(path)) return;
            if (act.Run == "reveal") JobRunner.Reveal(path);
            // Shell open, like a double-click in Explorer (downloaded files still get Windows' warning).
            else System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { JobRunner.Log("Island: could not open " + System.IO.Path.GetFileName(path) + ": " + ex.Message); }
    }

    private static int CardCount(Panel cards) => cards.Children.OfType<Border>().Count(b => b.Child is not null);

    private UIElement BuildNotices()
    {
        var p = new StackPanel();
        p.Children.Add(Label(Loc.T("Notifications").ToUpperInvariant(), 10.5, Muted, margin: new Thickness(0, 0, 0, 4)));
        foreach (var n in _notices)
        {
            var close = IconButton("", 10, () => _owner.RemoveNotice(n));
            close.Width = close.Height = 24;
            close.VerticalAlignment = VerticalAlignment.Top;
            close.ToolTip = Loc.T("Dismiss");
            DockPanel.SetDock(close, Dock.Right);
            var text = new StackPanel();
            text.Children.Add(Label(n.App.Length > 0 ? n.App : Loc.T("Notification"), 11, Muted));
            text.Children.Add(new TextBlock { Text = n.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = Text, TextWrapping = TextWrapping.Wrap,
                MaxHeight = 38, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) });
            if (n.Body.Length > 0)
                text.Children.Add(new TextBlock { Text = n.Body, FontSize = 12, Foreground = Text, Opacity = 0.8, TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 50, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
            var line = new DockPanel { Children = { close, text } };
            var item = new Border { Child = line, Padding = new Thickness(8, 6, 4, 6), Margin = new Thickness(-8, 0, -4, 2), CornerRadius = new CornerRadius(10), Background = Brushes.Transparent };
            if (n.OnClick is { } click)
            {
                // Orange's own notices keep their click (e.g. "Click here to update").
                item.Cursor = Cursors.Hand;
                item.MouseEnter += (_, _) => item.Background = BtnBg;
                item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
                item.MouseLeftButtonUp += (_, _) => { _owner.RemoveNotice(n); click(); };
            }
            p.Children.Add(item);
        }
        return p;
    }

    private static Border MakeCard(UIElement child) => new()
    {
        Width = CardW, Background = Card, CornerRadius = new CornerRadius(20), Padding = new Thickness(CardPad, 14, CardPad, 14),
        VerticalAlignment = VerticalAlignment.Top, Child = child,
    };

    private UIElement BuildActivity(IslandActivity a)
    {
        var p = new StackPanel();
        var head = new DockPanel();
        var dot = new Ellipse { Width = 7, Height = 7, Fill = Accent(a.Accent, Blue), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        var pic = AppPicture(a.Image, 24, new Thickness(-2, -2, 7, -2));
        head.Children.Add(pic is null ? dot : pic);
        head.Children.Add(Label(string.IsNullOrEmpty(a.Subtitle) ? a.App : a.App + " · " + a.Subtitle, 11.5, Muted));
        p.Children.Add(head);
        if (a.Title.Length > 0)
            p.Children.Add(new TextBlock { Text = a.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Text, TextWrapping = TextWrapping.Wrap,
                MaxHeight = 44, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 0) });
        if (a.Timer is { } t)
        {
            var clock = Label("", 36, Text, bold: true);
            Action<double, Brush>? setRing = null;
            if (t.Total is > 0)
            {
                // A ring that empties as the time runs out, beside the clock (full and red past the estimate).
                var (ring, set) = LiveRing(52, 6);
                ring.Margin = new Thickness(0, 0, 14, 0);
                setRing = set;
                p.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 10), Children = { ring, clock } });
            }
            else
            {
                clock.Margin = new Thickness(0, 2, 0, 0);
                p.Children.Add(clock);
            }
            _tickers.Add(now =>
            {
                double s = t.SecondsAt(now);
                clock.Text = IslandTime.Format(s);
                clock.Foreground = s < 0 ? Red : Text;
                clock.Opacity = t.Running ? 1 : 0.5;
                dot.Fill = DotBrush(a, s);
                setRing?.Invoke(s < 0 ? 1 : LeftFraction(t, now), RingBrush(a, s));
            });
        }
        if (a.Actions is { Count: > 0 })
        {
            var wrap = new WrapPanel { Margin = new Thickness(-3, 2, -3, 0) };
            foreach (var act in a.Actions)
            {
                string key = a.App + "/" + a.Id + "/" + act.Id;
                bool armed = _armed == key;
                var bg = armed ? Armed : act.Style == "primary" ? Accent(a.Accent, Blue) : BtnBg;
                var fg = armed ? Text : act.Style switch { "primary" => Brushes.White, "ok" => Green, "danger" => Red, _ => Text };
                wrap.Children.Add(Pill(armed ? Loc.T("Sure? Click again") : act.Label, bg, fg, () =>
                {
                    if (act.Confirm && _armed != key) { Arm(key); return; }
                    _armed = null;
                    _owner.Hub.Send(a, act.Id);
                }));
            }
            p.Children.Add(wrap);
        }
        var details = new StackPanel();
        if (a.Details is { Count: > 0 })
        {
            int total = a.Details.Count(d => d.Done is not null), done = a.Details.Count(d => d.Done == true);
            if (total > 0) details.Children.Add(Label($"{Loc.T("Checklist").ToUpperInvariant()}  {done}/{total}", 10.5, Muted, margin: new Thickness(0, 0, 0, 4)));
            foreach (var d in a.Details)
            {
                if (d.Done is not { } isDone) { details.Children.Add(Label(d.Text, 12.5, Text, wrap: true)); continue; }
                var line = new DockPanel();
                var box = new Border { Width = 15, Height = 15, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1.5), Margin = new Thickness(0, 1, 8, 0),
                    BorderBrush = isDone ? Green : Grey, Background = isDone ? Green : Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top,
                    Child = isDone ? new TextBlock { Text = "", FontFamily = Icons, FontSize = 9, Foreground = Black, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } : null };
                line.Children.Add(box);
                var txt = Label(d.Text, 12.5, isDone ? Grey : Text, wrap: true);
                if (isDone) txt.TextDecorations = TextDecorations.Strikethrough;
                line.Children.Add(txt);
                var item = new Border { Child = line, Padding = new Thickness(6, 4, 6, 4), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = Cursors.Hand };
                item.MouseEnter += (_, _) => item.Background = BtnBg;
                item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
                item.MouseLeftButtonUp += (_, _) => _owner.Hub.Send(a, null, d.Id, !isDone);
                details.Children.Add(item);
            }
        }
        if (!string.IsNullOrWhiteSpace(a.Notes))
            details.Children.Add(Label(a.Notes!, 12, Muted, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        if (details.Children.Count > 0)
            p.Children.Add(new Border
            {
                BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(0, 8, 0, 0),
                Child = new ScrollViewer { Content = details, MaxHeight = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            });
        return p;
    }

    private UIElement BuildMedia(MediaInfo m)
    {
        var p = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(Equalizer(m.Playing));
        var status = Loc.T(m.Playing ? "Now playing" : "Paused");
        head.Children.Add(Label(m.Source.Length > 0 ? status + " · " + m.Source : status, 11.5, Muted, maxWidth: Inner - 80, margin: new Thickness(8, 0, 0, 0)));
        var top = new DockPanel();
        if (m.Count > 1)
        {
            // One dot per source, the shown one lit: tells the user the wheel has more.
            var dots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < Math.Min(m.Count, 6); i++)
                dots.Children.Add(new Ellipse { Width = 5, Height = 5, Margin = new Thickness(3, 0, 0, 0), Fill = i == Math.Min(m.Index, 5) ? Text : Grey });
            DockPanel.SetDock(dots, Dock.Right);
            top.Children.Add(dots);
        }
        top.Children.Add(head);
        p.Children.Add(top);
        p.Children.Add(new TextBlock { Text = m.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Text, TextWrapping = TextWrapping.Wrap,
            MaxHeight = 44, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 10) });

        var fill = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Text, HorizontalAlignment = HorizontalAlignment.Left };
        var bar = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Track, Width = Inner, Child = fill };
        // A taller invisible hit area makes the thin bar easy to click.
        var hit = new Border { Background = Brushes.Transparent, Padding = new Thickness(0, 6, 0, 6), Child = bar, Cursor = Cursors.Hand, ToolTip = Loc.T("Jump to this point") };
        hit.MouseLeftButtonUp += (_, e) =>
        {
            if (m.Duration <= 0) return;
            _ = _owner.Media?.ControlAsync("seek", Math.Clamp(e.GetPosition(bar).X / Inner, 0, 1) * m.Duration);
        };
        p.Children.Add(hit);
        var times = new DockPanel();
        var cur = Label("", 10.5, Muted);
        var dur = Label(m.Duration > 0 ? IslandTime.Format(m.Duration) : "", 10.5, Muted);
        DockPanel.SetDock(dur, Dock.Right);
        times.Children.Add(dur);
        times.Children.Add(cur);
        p.Children.Add(times);
        _tickers.Add(now =>
        {
            double pos = m.Position + (m.Playing ? (now - m.AtMs) / 1000 : 0);
            if (m.Duration > 0) pos = Math.Min(pos, m.Duration);
            cur.Text = IslandTime.Format(pos);
            fill.Width = m.Duration > 0 ? Inner * pos / m.Duration : 0;
        });

        var ctl = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        ctl.Children.Add(IconButton("", 18, () => _ = _owner.Media?.ControlAsync("prev")));
        ctl.Children.Add(IconButton(m.Playing ? "" : "", 26, () => _ = _owner.Media?.ControlAsync("toggle")));
        ctl.Children.Add(IconButton("", 18, () => _ = _owner.Media?.ControlAsync("next")));
        p.Children.Add(ctl);
        return p;
    }

    // ── Small pieces ─────────────────────────────────────────────────────

    private void Arm(string key)
    {
        _armed = key;
        _armTimer?.Stop();
        _armTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _armTimer.Tick += (_, _) => { _armTimer?.Stop(); if (_armed == key) { _armed = null; Rebuild(); } };
        _armTimer.Start();
        Rebuild();
    }

    private static TextBlock Label(string text, double size, Brush color, bool bold = false, double maxWidth = double.PositiveInfinity,
        Thickness margin = default, bool wrap = false)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, Foreground = color, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, MaxWidth = maxWidth,
            Margin = margin, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        return t;
    }

    private static Border Spacer() => new() { Width = 1, Height = 14, Background = Line, Margin = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };

    private static Border Pill(string text, Brush bg, Brush fg, Action click)
    {
        var b = new Border
        {
            Background = bg, CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 5, 12, 6), Margin = new Thickness(3), Cursor = Cursors.Hand,
            Child = new TextBlock { Text = text, Foreground = fg, FontSize = 12.5, FontWeight = FontWeights.SemiBold },
        };
        b.MouseEnter += (_, _) => b.Opacity = 0.82;
        b.MouseLeave += (_, _) => b.Opacity = 1;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    private static Border IconButton(string glyph, double size, Action click)
    {
        var b = new Border
        {
            Width = size + 22, Height = size + 16, CornerRadius = new CornerRadius((size + 16) / 2), Background = Brushes.Transparent, Cursor = Cursors.Hand, Margin = new Thickness(4, 0, 4, 0),
            Child = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = size, Foreground = Text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        b.MouseEnter += (_, _) => b.Background = BtnBg;
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    /// <summary>Three bars: bouncing red while playing, still grey when paused. Capped at 20 fps.</summary>
    private static UIElement Equalizer(bool playing)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        double[] rest = [6, 10, 7];
        for (int i = 0; i < 3; i++)
        {
            var bar = new Rectangle { Width = 3, Height = rest[i], RadiusX = 1.5, RadiusY = 1.5, Fill = playing ? Music : Grey, Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Bottom };
            if (playing)
            {
                var anim = new DoubleAnimation(3, 12, TimeSpan.FromSeconds(0.42)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromSeconds(i * 0.14) };
                Timeline.SetDesiredFrameRate(anim, 20);
                bar.BeginAnimation(HeightProperty, anim);
            }
            panel.Children.Add(bar);
        }
        return panel;
    }
}
