using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace Orange.UI.Island;

/// <summary>
/// Orange's own mascot for the Claude Code tab: a flat orange with visor eyes and a status ring.
/// "working": an arc turns and the eyes scan; "waiting": amber ring that breathes, eyes up, "!" flag;
/// "done": green ring and a check; "idle": eyes closed, no ring. Only working and waiting animate, at a low
/// frame rate, so nothing moves (or costs CPU) while Claude is idle. Drawn on a 64×64 canvas and scaled.
/// </summary>
internal static class Mascot
{
    private static readonly Brush Peel = Frozen(0xF2, 0x82, 0x1A), Shine = Frozen(0xFF, 0xB1, 0x5C), Stem = Frozen(0x5A, 0x43, 0x30),
        Leaf = Frozen(0x3E, 0x8A, 0x4E), Ink = Frozen(0x1B, 0x12, 0x0A), Coral = Frozen(0xD9, 0x77, 0x57), Amber = Frozen(0xE8, 0xA3, 0x3D),
        Green = Frozen(0x6F, 0xBF, 0x73), BadgeInk = Frozen(0x1A, 0x12, 0x06), CheckInk = Frozen(0x0E, 0x2A, 0x12);

    // Animations restart whenever the island redraws; starting them "in the past" by the time since this
    // moment keeps the arc and the eyes moving smoothly across redraws.
    private static readonly DateTime Epoch = DateTime.UtcNow;
    private const int Fps = 30;

    public static FrameworkElement Create(string state, double size)
    {
        var c = new Canvas { Width = 64, Height = 64 };

        // Status ring around the body.
        if (state is "working" or "waiting" or "done")
        {
            var ring = new Ellipse { Width = 54, Height = 54, StrokeThickness = 2.4, RenderTransformOrigin = new Point(0.5, 0.5) };
            Canvas.SetLeft(ring, 5);
            Canvas.SetTop(ring, 7);
            switch (state)
            {
                case "working":
                    ring.Stroke = Coral;
                    ring.StrokeDashArray = [34 / 2.4, 150 / 2.4]; // a short arc (dashes are in stroke widths)
                    ring.StrokeDashCap = PenLineCap.Round;
                    var spin = new RotateTransform();
                    ring.RenderTransform = spin;
                    spin.BeginAnimation(RotateTransform.AngleProperty, Loop(new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.8))));
                    break;
                case "waiting":
                    ring.Stroke = Amber;
                    ring.BeginAnimation(UIElement.OpacityProperty, Loop(new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(0.9)) { AutoReverse = true }));
                    break;
                default:
                    ring.Stroke = Green;
                    break;
            }
            c.Children.Add(ring);
        }

        var body = new Canvas { Width = 64, Height = 64, Opacity = state == "idle" ? 0.75 : 1 };
        c.Children.Add(body);
        body.Children.Add(At(new Ellipse { Width = 40, Height = 40, Fill = Peel }, 12, 14));
        body.Children.Add(new Path
        {
            Data = Geometry.Parse("M18.5,24 A17,17 0 0 1 30,15.6"), Stroke = Shine, StrokeThickness = 2, Opacity = 0.7,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        });
        body.Children.Add(new Line { X1 = 32, Y1 = 14, X2 = 32, Y2 = 9.5, Stroke = Stem, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        body.Children.Add(new Polygon { Points = [new(32.5, 10), new(43, 6.5), new(40, 12.5)], Fill = Leaf });

        // Eyes: two visor bars, or two lines when idle.
        var eyes = new Canvas { Width = 64, Height = 64 };
        body.Children.Add(eyes);
        if (state == "idle")
        {
            foreach (double x in new[] { 23.8, 36.2 })
                eyes.Children.Add(new Line { X1 = x, Y1 = 35, X2 = x + 4, Y2 = 35, Stroke = Ink, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }
        else
        {
            foreach (double x in new[] { 24, 36.4 })
                eyes.Children.Add(At(new Rectangle { Width = 3.6, Height = 7.5, RadiusX = 1.6, RadiusY = 1.6, Fill = Ink }, x, 30));
            var move = new TranslateTransform();
            var squint = new ScaleTransform(1, 1, 32, 33.75);
            eyes.RenderTransform = new TransformGroup { Children = { squint, move } };
            switch (state)
            {
                case "working":
                    // Scan right, then a little left, then back.
                    var scan = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(3) };
                    foreach (var (t, x) in new[] { (0.0, 0.0), (0.35, 0.0), (0.45, 2.2), (0.65, 2.2), (0.75, -1.4), (1.0, -1.4) })
                        scan.KeyFrames.Add(new EasingDoubleKeyFrame(x, KeyTime.FromPercent(t), new SineEase()));
                    move.BeginAnimation(TranslateTransform.XProperty, Loop(scan));
                    var blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(4.5) };
                    blink.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.94)));
                    blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.15, KeyTime.FromPercent(0.97)));
                    blink.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(1)));
                    squint.BeginAnimation(ScaleTransform.ScaleYProperty, Loop(blink));
                    break;
                case "waiting": move.Y = -2; break;
                case "done": squint.ScaleY = 0.75; break;
            }
        }

        // Corner badge: "!" while waiting, a check when done.
        if (state is "waiting" or "done")
        {
            c.Children.Add(At(new Ellipse { Width = 13, Height = 13, Fill = state == "waiting" ? Amber : Green }, 46.5, 5.5));
            if (state == "waiting")
            {
                c.Children.Add(At(new Rectangle { Width = 2, Height = 5, RadiusX = 1, RadiusY = 1, Fill = BadgeInk }, 52, 8));
                c.Children.Add(At(new Ellipse { Width = 2.2, Height = 2.2, Fill = BadgeInk }, 51.9, 14.3));
            }
            else
                c.Children.Add(new Path
                {
                    Data = Geometry.Parse("M49.8,12.2 L52.2,14.6 L56.4,9.8"), Stroke = CheckInk, StrokeThickness = 2,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                });
        }

        return new Viewbox { Width = size, Height = size, Child = c, VerticalAlignment = VerticalAlignment.Center };
    }

    /// <summary>Claude's mark for the tab bar: a burst of rays in one color, like the other tab icons
    /// (drawn, so it stays sharp at any size).</summary>
    public static FrameworkElement ClaudeMark(double size, Brush color)
    {
        var c = new Canvas { Width = 16, Height = 16 };
        const int rays = 12;
        for (int i = 0; i < rays; i++)
        {
            double a = i * 2 * Math.PI / rays - Math.PI / 2, outer = i % 2 == 0 ? 7.4 : 5.8;
            c.Children.Add(new Line
            {
                X1 = 8 + 1.6 * Math.Cos(a), Y1 = 8 + 1.6 * Math.Sin(a), X2 = 8 + outer * Math.Cos(a), Y2 = 8 + outer * Math.Sin(a),
                Stroke = color, StrokeThickness = 1.7, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            });
        }
        return new Viewbox { Width = size, Height = size, Child = c, VerticalAlignment = VerticalAlignment.Center };
    }

    private static T Loop<T>(T a) where T : Timeline
    {
        a.RepeatBehavior = RepeatBehavior.Forever;
        // Continue from where the previous drawing was, instead of jumping back to the start.
        var cycle = a.Duration.HasTimeSpan ? a.Duration.TimeSpan * (a.AutoReverse ? 2 : 1) : TimeSpan.Zero;
        if (cycle > TimeSpan.Zero)
            a.BeginTime = -TimeSpan.FromTicks((DateTime.UtcNow - Epoch).Ticks % cycle.Ticks);
        Timeline.SetDesiredFrameRate(a, Fps);
        return a;
    }

    private static T At<T>(T e, double x, double y) where T : UIElement
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        return e;
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }
}
