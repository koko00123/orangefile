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
    private bool _open, _wasOpen, _suppressed, _shown;
    private Size _target;
    private string? _armed; // "app/activity/action" waiting for its confirming second click
    private DispatcherTimer? _armTimer;

    public PixelRect Monitor => _monitor;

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
        // No background on the root: everything outside the shape stays click-through.
        // Size option: everything is drawn at 100 % and scaled; the window grows with it.
        Content = new Grid { Children = { _shape }, LayoutTransform = new ScaleTransform(scale, scale) };

        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _tick.Tick += (_, _) => RunTickers();
        _closeDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _closeDelay.Tick += (_, _) => { _closeDelay.Stop(); _open = false; _armed = null; Rebuild(); };
        _shape.MouseEnter += (_, _) => { _closeDelay.Stop(); if (!_open) { _open = true; Rebuild(); } };
        _shape.MouseLeave += (_, _) => _closeDelay.Start();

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

    public void Update(IReadOnlyList<IslandActivity> acts, MediaInfo? media)
    {
        _acts = acts;
        _media = media;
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
        bool any = _acts.Count > 0 || _media is not null;
        if (!any || _suppressed)
        {
            _open = false;
            _tick.Stop();
            _shown = false;
            _shape.BeginAnimation(WidthProperty, null);
            _shape.BeginAnimation(HeightProperty, null);
            _shape.Width = _shape.Height = 0;
            _target = default;
            if (IsVisible) Hide();
            return;
        }
        if (!IsVisible) Show();

        var el = _open ? BuildOpen() : BuildCollapsed();
        el.Measure(new Size(AreaW - 2 * Ear, double.PositiveInfinity));
        var size = new Size(Math.Ceiling(el.DesiredSize.Width), Math.Max(_open ? 60 : CollapsedH, Math.Ceiling(el.DesiredSize.Height)));
        size.Height = Math.Min(size.Height, AreaH - 12);

        bool stateChanged = _open != _wasOpen || !_shown;
        _content.Content = el;
        double r = _open ? 30 : _notch ? 14 : size.Height / 2;
        _body.CornerRadius = _notch ? new CornerRadius(0, 0, r, r) : new CornerRadius(r);
        if (stateChanged)
        {
            // New content fades in while the shape springs to its size.
            el.Opacity = 0;
            el.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds((_open ? 200 : 140) * _speed)) { BeginTime = TimeSpan.FromMilliseconds((_open ? 110 : 60) * _speed) });
        }
        if (size != _target) AnimateTo(size, opening: (_open && stateChanged) || !_shown);
        _wasOpen = _open;
        _shown = true;

        RunTickers();
        bool counting = _acts.Any(a => a.Timer?.Running == true) || (_open && _media?.Playing == true);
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
        bool both = _acts.Count > 0 && _media is not null;
        foreach (var a in _acts)
        {
            if (!first) row.Children.Add(Spacer());
            first = false;
            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(dot);
            if (a.Title.Length > 0) row.Children.Add(Label(a.Title, 12.5, Text, maxWidth: both ? 150 : 220, margin: new Thickness(0, 0, 10, 0)));
            if (a.Timer is { } t)
            {
                var clock = Label("", 14, Text, bold: true);
                row.Children.Add(clock);
                _tickers.Add(now => { double s = t.SecondsAt(now); clock.Text = IslandTime.Format(s); clock.Foreground = s < 0 ? Red : Text; dot.Fill = DotBrush(a, s); });
            }
            else dot.Fill = Accent(a.Accent, Blue);
        }
        if (_media is { } m)
        {
            if (!first) row.Children.Add(Spacer());
            row.Children.Add(Equalizer(m.Playing));
            row.Children.Add(Label(m.Title, 12.5, Text, maxWidth: both ? 140 : 240, margin: new Thickness(9, 0, 0, 0)));
        }
        return row;
    }

    private static Brush DotBrush(IslandActivity a, double seconds) =>
        a.Timer is { Running: false } ? Grey : a.Timer is { Overtime: true, Mode: "countdown" } && seconds < 0 ? Red : Accent(a.Accent, Blue);

    // ── Open: the cards ──────────────────────────────────────────────────

    private FrameworkElement BuildOpen()
    {
        var cards = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(Gap + 4, _notch ? 10 : 12, Gap + 4, Gap + 4) };
        foreach (var a in _acts.Take(2))
        {
            if (cards.Children.Count > 0) cards.Children.Add(new Border { Width = Gap });
            cards.Children.Add(MakeCard(BuildActivity(a)));
        }
        if (_media is { } m)
        {
            if (cards.Children.Count > 0) cards.Children.Add(new Border { Width = Gap });
            cards.Children.Add(MakeCard(BuildMedia(m)));
        }
        return cards;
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
        head.Children.Add(dot);
        head.Children.Add(Label(string.IsNullOrEmpty(a.Subtitle) ? a.App : a.App + " · " + a.Subtitle, 11.5, Muted));
        p.Children.Add(head);
        if (a.Title.Length > 0)
            p.Children.Add(new TextBlock { Text = a.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Text, TextWrapping = TextWrapping.Wrap,
                MaxHeight = 44, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 0) });
        if (a.Timer is { } t)
        {
            var clock = Label("", 36, Text, bold: true, margin: new Thickness(0, 2, 0, 0));
            p.Children.Add(clock);
            Border? fill = null;
            if (t.Total is > 0)
            {
                fill = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Accent(a.Accent, Blue), HorizontalAlignment = HorizontalAlignment.Left };
                p.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Track, Width = Inner, Margin = new Thickness(0, 4, 0, 10), Child = fill });
            }
            _tickers.Add(now =>
            {
                double s = t.SecondsAt(now);
                clock.Text = IslandTime.Format(s);
                clock.Foreground = s < 0 ? Red : Text;
                clock.Opacity = t.Running ? 1 : 0.5;
                dot.Fill = DotBrush(a, s);
                if (fill is not null) fill.Width = Inner * (t.ProgressAt(now) ?? 0);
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
        head.Children.Add(Label(Loc.T(m.Playing ? "Now playing" : "Paused"), 11.5, Muted, margin: new Thickness(8, 0, 0, 0)));
        p.Children.Add(head);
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
