using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
namespace LoopKing;

static class Look
{
    public static readonly Color Hot = Color.FromRgb(255, 148, 31);
    public static readonly IBrush HotBrush = new SolidColorBrush(Hot);
    public static readonly IBrush Stage = new SolidColorBrush(Color.FromRgb(14, 14, 17));
    public static readonly IBrush Side = new SolidColorBrush(Color.FromRgb(23, 23, 27));
    public static readonly IBrush Raised = White(0.08), Grey = White(0.58), Faint = White(0.15), Bad = new SolidColorBrush(Color.FromRgb(255, 90, 80));
    public static IBrush White(double a) => new SolidColorBrush(Colors.White, a);
    public static IBrush Warm(double a) => new SolidColorBrush(Hot, a);

    // Line drawings in a 24 x 24 box.
    public const string Note = "M 11,18 A 3,3 0 1 1 5,18 A 3,3 0 1 1 11,18 V 4 L 19,6 V 10 L 11,8";
    public const string Speaker = "M 3,9 H 7 L 12,5 V 19 L 7,15 H 3 Z M 16,9 A 4,4 0 0 1 16,15 M 18.5,6 A 8,8 0 0 1 18.5,18";
    public const string Pencil = "M 4,20 L 5,15 L 16,4 L 20,8 L 9,19 Z";
    public const string Folder = "M 3,6 H 9 L 11,8 H 21 V 19 H 3 Z";
    public const string Save = "M 12,3 V 14 M 7,10 L 12,15 L 17,10 M 4,20 H 20";
    public const string Plus = "M 12,4 V 20 M 4,12 H 20";
    public const string Back = "M 5,5 V 10 H 10 M 5.5,10 A 7.5,7.5 0 1 1 5,14";
    public const string Wave = "M 3,10 V 14 M 7.5,6 V 18 M 12,2 V 22 M 16.5,7 V 17 M 21,10 V 14";
    public const string Play = "M 8,4 L 20,12 L 8,20 Z", Stop = "M 5,5 H 19 V 19 H 5 Z";

    public static Viewbox Icon(string data, double size, IBrush color, bool solid = false) => new()
    {
        Width = size, Height = size,
        Child = new Canvas { Width = 24, Height = 24, Children = { new Avalonia.Controls.Shapes.Path {
            Data = Geometry.Parse(data), Stroke = color, StrokeThickness = 2, Fill = solid ? color : null,
            StrokeJoin = PenLineJoin.Round, StrokeLineCap = PenLineCap.Round } } },
    };
    public static void Set(Viewbox icon, string data, IBrush color, bool solid = false)
    {
        var p = (Avalonia.Controls.Shapes.Path)((Canvas)icon.Child!).Children[0];
        p.Data = Geometry.Parse(data); p.Stroke = color; p.Fill = solid ? color : null;
    }
    public static TextBlock Text(string s, double size, IBrush color, FontWeight weight = FontWeight.Medium) => new()
    {
        Text = s, FontSize = size, Foreground = color, FontWeight = weight,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
    };
    /// The theme paints text boxes on hover and focus; keep them plain.
    public static void Plain(TextBox box)
    {
        box.Background = Brushes.Transparent; box.Foreground = HotBrush;
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" }) box.Resources[key] = Brushes.Transparent;
        foreach (var key in new[] { "TextControlForegroundPointerOver", "TextControlForegroundFocused" }) box.Resources[key] = HotBrush;
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
    }
    public static string Bpm(double bpm) => bpm.ToString("0.#");
    public static string Clock(double s) { int t = (int)Math.Max(0, s); return $"{t / 60}:{t % 60:00}"; }
    public static string FileName(string path) => System.IO.Path.GetFileNameWithoutExtension(path);
}

/// A button that draws only its content, never takes the keys, and gives a little when pressed.
sealed class Press : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    public Press(string name, Control face, Action action)
    {
        Focusable = false;
        ClipToBounds = false;       // the glow reaches outside
        Padding = new Thickness(0);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Template = new FuncControlTemplate<Button>((_, _) => new ContentPresenter { Content = face, ClipToBounds = false });
        RenderTransformOrigin = RelativePoint.Center;
        Cursor = new Cursor(StandardCursorType.Hand);
        AutomationProperties.SetName(this, name);
        Click += (_, _) => action();
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsPressedProperty) RenderTransform = IsPressed ? new ScaleTransform(0.93, 0.93) : null;
    }
}

/// Waveform with the played part lit. Click or drag to jump.
/// Times are shown as you hear them, so they change with the tempo.
sealed class SeekBar : Control
{
    readonly Player player;
    readonly TextBlock now, end;
    double seconds;
    bool dragging;
    static readonly IBrush Unplayed = Look.White(0.22);

    public SeekBar(Player player, TextBlock now, TextBlock end)
    {
        this.player = player; this.now = now; this.end = end;
        Height = 100;
        Cursor = new Cursor(StandardCursorType.Hand);
    }
    public void Tick()
    {
        if (!dragging) seconds = player.Position;
        if (player.Current is { } l)
        {
            double speed = l.Target / l.Original;
            string a = Look.Clock(seconds / speed), b = Look.Clock(l.Seconds / speed);
            if (now.Text != a) now.Text = a;
            if (end.Text != b) end.Text = b;
        }
        InvalidateVisual();
    }
    public override void Render(DrawingContext g)
    {
        g.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));        // so clicks land between the bars
        if (player.Current is not { } loop) return;
        double w = Bounds.Width, h = Bounds.Height, played = Math.Min(seconds / loop.Seconds, 1) * w;
        int count = Math.Clamp((int)(w / 5), 1, loop.Peaks.Length);
        for (int i = 0; i < count; i++)
        {
            float top = 0;
            for (int k = i * loop.Peaks.Length / count; k < (i + 1) * loop.Peaks.Length / count; k++) top = Math.Max(top, loop.Peaks[k]);
            double x = i * w / count, bar = Math.Max(3, top * h);
            g.DrawRectangle(x < played ? Look.HotBrush : Unplayed, null, new RoundedRect(new Rect(x, (h - bar) / 2, 3, bar), 1.5));
        }
        g.FillRectangle(Brushes.White, new Rect(played - 1, 0, 2, h));
    }
    void Drag(PointerEventArgs e)
    {
        if (player.Current is { } l) seconds = l.Seconds * Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1);
        Tick();
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        dragging = true; e.Pointer.Capture(this); Drag(e);
    }
    protected override void OnPointerMoved(PointerEventArgs e) { if (dragging) Drag(e); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        if (player.Current is { } l) player.Seek(Math.Min(seconds, l.Seconds - 0.01));
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => dragging = false;
}

/// Progress of one file, or "Waiting" until its turn comes.
sealed class LoadingBar : Panel
{
    readonly ProgressBar bar = new() { Minimum = 0, Maximum = 1, MinWidth = 0, Height = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 40, 0) };
    readonly TextBlock percent = Look.Text("", 12, Look.Grey), waiting = Look.Text("Waiting", 13, Look.Grey);
    public LoadingBar()
    {
        percent.HorizontalAlignment = waiting.HorizontalAlignment = HorizontalAlignment.Right;
        Children.AddRange([bar, percent, waiting]);
    }
    public void Show(Player p, string path)
    {
        bool mine = Player.IsSame(p.Reading, path);
        bar.IsVisible = percent.IsVisible = mine; waiting.IsVisible = !mine;
        if (mine) { bar.Value = p.Fraction; percent.Text = $"{(int)(p.Fraction * 100)}%"; }
    }
}
