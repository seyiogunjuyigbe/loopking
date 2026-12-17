using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
namespace LoopKing;

/// The stems of the open loop, as buttons or as tracks. Rebuilt for a new loop, refreshed in place otherwise.
sealed class StemsView : ScrollViewer
{
    readonly Player player;
    readonly List<Action> updates = [];
    (Stems? Stems, bool Tracks, bool Synced) built;

    public StemsView(Player player) { this.player = player; Focusable = false; Margin = new Thickness(12, 0); }

    public void Refresh()
    {
        var stems = player.Multitrack ? player.Current?.Stems : null;
        IsVisible = stems != null;
        var wanted = (stems, player.Tracks, player.Sync != null);
        if (built != wanted)
        {
            built = wanted;
            updates.Clear();
            Content = stems == null ? null : player.Tracks ? Tracks(stems) : Buttons(stems);
        }
        foreach (var u in updates) u();
    }
    public void Tick() { if (Content is StackPanel rows) foreach (var row in rows.Children) ((Grid)row).Children[1].InvalidateVisual(); }

    bool Heard(int i) => player.Current is { } l && i < l.Mix.Length && l.Heard(i);

    /// Two rows show and a third peeks out, so it is clear there is more to scroll to.
    Control Buttons(Stems stems)
    {
        int count = stems.Names.Length, across = Math.Min(count, 4);
        double one = player.Sync == null ? 36 : 64;
        MaxHeight = count > 8 ? one * 2.4 + 16 : one * 2 + 8;
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int c = 0; c < across; c++) grid.ColumnDefinitions.Add(new(1, GridUnitType.Star));
        for (int i = 0; i < count; i++)
        {
            int k = i;
            if (i % across == 0) grid.RowDefinitions.Add(new(GridLength.Auto));
            var text = Look.Text(stems.Names[i], 14, Look.Grey, FontWeight.SemiBold);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            var face = new Border { Height = 36, CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 0), Child = text };
            var press = new Press(stems.Names[i], face, () => player.ToggleStem(k));
            ToolTip.SetTip(press, stems.Names[i]);
            updates.Add(() => { face.Background = Heard(k) ? Look.HotBrush : Look.Raised; text.Foreground = Heard(k) ? Brushes.Black : Look.Grey; });
            var cell = new StackPanel { Spacing = 4, Children = { press } };
            if (player.Sync != null) cell.Children.Add(Fix(k, stems.Names[i]));
            Grid.SetColumn(cell, i % across); Grid.SetRow(cell, i / across);
            grid.Children.Add(cell);
        }
        return grid;
    }

    Control Tracks(Stems stems)
    {
        MaxHeight = 4.4 * 60 - 8;
        var rows = new StackPanel { Spacing = 8 };
        for (int i = 0; i < stems.Names.Length; i++)
        {
            int k = i;
            var name = stems.Names[i];
            var title = Look.Text(name, 14, Brushes.White, FontWeight.SemiBold);
            ToolTip.SetTip(title, name);
            updates.Add(() => title.Foreground = Heard(k) ? Brushes.White : Look.Grey);
            var top = new Grid { Height = 24, ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, Children = { title } };
            if (player.Sync != null) { var fix = Fix(k, name); Grid.SetColumn(fix, 1); top.Children.Add(fix); }
            var level = new Level($"{name} volume", () => player.Current is { } l && k < l.Mix.Length ? l.Mix[k].Level : 1, v => player.SetLevel(k, v));
            updates.Add(level.Refresh);
            var bottom = new Grid { Height = 24, ColumnDefinitions = new("30,30,*"), ColumnSpacing = 6, Children = {
                Key("M", $"Mute {name}", Brushes.White, m => !m.On, k, player.Mute), Key("S", $"Solo {name}", Look.HotBrush, m => m.Solo, k, player.Solo), level } };
            for (int c = 0; c < 3; c++) Grid.SetColumn(bottom.Children[c], c);
            var wave = new SeekBar(player, () => stems.Peaks[k], () => Heard(k)) { Height = 52 };
            Grid.SetColumn(wave, 1);
            rows.Children.Add(new Grid { Height = 52, ColumnSpacing = 12, ColumnDefinitions = new(player.Sync == null ? "170,*" : "230,*"),
                                         Children = { new StackPanel { Spacing = 4, Children = { top, bottom } }, wave } });
        }
        return rows;
    }

    Press Key(string letter, string name, IBrush lit, Func<Mix, bool> on, int i, Action<int> action)
    {
        var text = Look.Text(letter, 12, Look.Grey, FontWeight.Bold); text.HorizontalAlignment = HorizontalAlignment.Center;
        var face = new Border { Height = 24, CornerRadius = new CornerRadius(6), Child = text };
        updates.Add(() =>
        {
            bool now = player.Current is { } l && i < l.Mix.Length && on(l.Mix[i]);
            face.Background = now ? lit : Look.Raised; text.Foreground = now ? Brushes.Black : Look.Grey;
        });
        var press = new Press(name, face, () => action(i));
        ToolTip.SetTip(press, name);
        return press;
    }

    TempoFix Fix(int i, string name)
    {
        var fix = new TempoFix(player, $"tempo of {name}", () => player.StemTempo(i), v => player.CorrectStem(i, v)) { HorizontalAlignment = HorizontalAlignment.Center };
        updates.Add(fix.Refresh);
        return fix;
    }
}

/// A small tempo you can click and type over. The window applies what was typed, through Tag.
sealed class SmallTempo : Border
{
    readonly TextBlock text = Look.Text("", 13, Brushes.White);
    readonly TextBox box = new() { FontSize = 13, Width = 52, MinWidth = 0, MinHeight = 0, MaxLength = 5, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                                   TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, PlaceholderText = "BPM", IsVisible = false };
    public SmallTempo(Player player, string name, Action<double> set)
    {
        Height = 24; CornerRadius = new CornerRadius(6); Background = Look.Raised;
        text.HorizontalAlignment = HorizontalAlignment.Center;
        Press press = null!;
        press = new Press("Type the " + name, new Panel { Width = 52, Background = Brushes.Transparent, Children = { text } }, () =>
        {
            box.Text = ""; box.IsVisible = true; press.IsVisible = false; box.Focus();
        });
        ToolTip.SetTip(press, "Click to type a tempo");
        Look.Plain(box); Look.Digits(box);
        box.Tag = (Action<string>)(t => player.Typed(t, set));
        box.LostFocus += (_, _) => { box.IsVisible = false; press.IsVisible = true; };
        Child = new Panel { Children = { press, box } };
    }
    public void Show(string s) => text.Text = s;
}

/// A tempo read from the audio, with ways to put it right.
sealed class TempoFix : StackPanel
{
    readonly SmallTempo middle;
    readonly Func<double> bpm;
    public TempoFix(Player player, string name, Func<double> bpm, Action<double> set)
    {
        this.bpm = bpm;
        Orientation = Orientation.Horizontal; Spacing = 4;
        middle = new SmallTempo(player, name, set);
        Children.AddRange([Button("÷2", "Half the " + name, () => set(bpm() / 2)), middle, Button("×2", "Double the " + name, () => set(bpm() * 2))]);
    }
    public void Refresh() => middle.Show(Look.Bpm(bpm()));
    static Press Button(string text, string name, Action action)
    {
        var t = Look.Text(text, 13, Look.Grey); t.HorizontalAlignment = HorizontalAlignment.Center;
        return new Press(name, new Border { Width = 26, Height = 24, CornerRadius = new CornerRadius(6), Background = Look.Raised, Child = t }, action);
    }
}

/// A slim volume slider that never takes the keys.
sealed class Level : Control
{
    readonly Func<double> get;
    readonly Action<double> set;
    bool dragging;
    const double Knob = 7;
    public Level(string name, Func<double> get, Action<double> set)
    {
        this.get = get; this.set = set;
        Cursor = new Cursor(StandardCursorType.Hand);
        AutomationProperties.SetName(this, name);
    }
    public void Refresh() { ToolTip.SetTip(this, $"Volume {get() * 100:0}%"); InvalidateVisual(); }
    public override void Render(DrawingContext g)
    {
        g.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        double y = Bounds.Height / 2, x = Knob + get() * (Bounds.Width - 2 * Knob);
        g.DrawRectangle(Look.White(0.2), null, new RoundedRect(new Rect(Knob, y - 2, Bounds.Width - 2 * Knob, 4), 2));
        g.DrawRectangle(Look.HotBrush, null, new RoundedRect(new Rect(Knob, y - 2, x - Knob, 4), 2));
        g.DrawEllipse(Brushes.White, null, new Point(x, y), Knob, Knob);
    }
    void Drag(PointerEventArgs e) => set((e.GetPosition(this).X - Knob) / (Bounds.Width - 2 * Knob));
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        dragging = true; e.Pointer.Capture(this); Drag(e);
    }
    protected override void OnPointerMoved(PointerEventArgs e) { if (dragging) Drag(e); }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) => dragging = false;
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => dragging = false;
}

/// A centred column. One child gives way (and scrolls) when the window is too low for everything.
sealed class Column(Control flexible) : Panel
{
    const double Gap = 12;
    protected override Size MeasureOverride(Size room)
    {
        double used = 0, width = 0; int shown = 0;
        foreach (var c in Children)
        {
            if (!c.IsVisible) continue;
            shown++;
            if (c == flexible) continue;
            c.Measure(room.WithHeight(double.PositiveInfinity));
            used += c.DesiredSize.Height; width = Math.Max(width, c.DesiredSize.Width);
        }
        used += Gap * Math.Max(0, shown - 1);
        if (flexible.IsVisible) { flexible.Measure(room.WithHeight(Math.Max(44, room.Height - used))); used += flexible.DesiredSize.Height; width = Math.Max(width, flexible.DesiredSize.Width); }
        return new Size(width, used);
    }
    protected override Size ArrangeOverride(Size room)
    {
        var shown = Children.Where(c => c.IsVisible).ToList();
        double y = Math.Max(0, (room.Height - shown.Sum(c => c.DesiredSize.Height) - Gap * Math.Max(0, shown.Count - 1)) / 2);
        foreach (var c in shown) { c.Arrange(new Rect(0, y, room.Width, c.DesiredSize.Height)); y += c.DesiredSize.Height + Gap; }
        return room;
    }
}
