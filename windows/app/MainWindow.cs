using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
namespace LoopKing;

public sealed class MainWindow : Window
{
    readonly Player player;
    readonly Dictionary<string, Row> rows = new(StringComparer.OrdinalIgnoreCase);
    readonly StackPanel list = new() { Spacing = 2, Background = Brushes.Transparent };
    readonly ScrollViewer scroll;
    readonly Control empty;
    readonly Press save;
    readonly Border glow, dropFrame, noteBox;
    readonly ComboBox outputs = new() { Focusable = false, Width = 240, Background = Look.Raised, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8) };
    readonly ComboBox previews = new() { Focusable = false, MinHeight = 0, Height = 30, Padding = new Thickness(12, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch, Background = Look.Raised,
                                         BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8) };
    readonly Viewbox previewIcon = Look.Icon(Look.Head, 16, Look.Grey);
    readonly TextBlock name = Look.Text("", 28, Brushes.White, FontWeight.Bold), note = Look.Text("", 21, Look.HotBrush, FontWeight.SemiBold);
    readonly TextBlock tempo = Look.Text("", 88, Brushes.White, FontWeight.ExtraBold), detected = Look.Text("", 14, Look.Grey);
    readonly TextBox typed = new() { FontSize = 88, FontWeight = FontWeight.ExtraBold, Width = 270, MaxLength = 5, Padding = new Thickness(0), MinHeight = 0,
                                     TextAlignment = TextAlignment.Right, BorderThickness = new Thickness(0), IsVisible = false };
    readonly Viewbox typeHint = Look.Icon(Look.Pencil, 17, Look.Grey);
    readonly Press typeTempo;
    readonly TextBlock pauseWord = Look.Text("Pause", 13, Brushes.White, FontWeight.SemiBold), pauseKey = Look.Text("P", 13, Look.Grey, FontWeight.SemiBold), status = Look.Text("", 14, Look.Bad), loadingName = Look.Text("", 13, Look.Grey);
    readonly LoadingBar loading = new() { Width = 160 };
    readonly TextBlock nextText = Look.Text("", 13, Brushes.White, FontWeight.SemiBold);
    readonly Grid nextLine = new() { ColumnDefinitions = new("Auto,Auto"), ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
    readonly StackPanel loadingLine = new() { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
    readonly Viewbox playIcon = Look.Icon(Look.Play, 46, Brushes.Black, true);
    readonly Border playFace, pauseFace;
    readonly Press reset, pause;
    readonly Control seekArea, buttons;
    readonly Column middle;
    readonly SeekBar seek;
    readonly TextBlock now = Look.Text("0:00", 15, Look.Grey, FontWeight.SemiBold), end = Look.Text("0:00", 15, Look.Grey, FontWeight.SemiBold);
    readonly StemsView stems;
    readonly TextBlock hint = Look.Text("", 16, Look.Grey, FontWeight.SemiBold), stemNote = Look.Text("", 14, Look.HotBrush), syncWord = Look.Text("", 14, Look.Grey);
    readonly TempoFix fix;
    readonly SmallTempo sync;
    readonly Press syncOff, tap, addFolder;
    readonly Control views;
    readonly Grid adds;
    readonly ComboBox meter = new() { Focusable = false, Width = 84, MinHeight = 0, Height = 28, Padding = new Thickness(12, 0, 0, 0), Background = Look.Raised, BorderThickness = new Thickness(0),
                                      CornerRadius = new CornerRadius(8), ItemsSource = Meter.All.Select(m => m.Name).ToArray() };
    readonly DoubleTransition glowing = new() { Property = OpacityProperty, Duration = TimeSpan.FromSeconds(0.35) };
    readonly List<Action> switches = [];        // repaint the toggles
    readonly HashSet<Key> held = [];
    bool filling;

    public MainWindow(Player player)
    {
        this.player = player;
        Title = "LoopKing";
        Width = 980; Height = 740; MinWidth = 880; MinHeight = 690;
        Background = Look.Stage;
        Focusable = true;
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LoopKing/icon.ico"))); } catch { }

        // MARK: left side
        var wave = Look.Icon(Look.Wave, 48, Look.HotBrush);
        hint.TextAlignment = TextAlignment.Center;
        empty = new StackPanel { Spacing = 12, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Children = { wave, hint } };
        scroll = new ScrollViewer { Content = list, Focusable = false };
        save = Small("Save list", Look.Save, SaveList);
        var top = new Grid { ColumnDefinitions = new("*,8,*"), Children = { Small("Open list", Look.Folder, OpenList), save } };
        Grid.SetColumn(save, 2);
        var add = new Press("Add loops", Face(Look.Plus, "Add loops", 15, Look.HotBrush, Look.Warm(0.15), 42, 10), AddFiles);
        addFolder = new Press("Add folder", Face(Look.Layers, "Add folder", 15, Look.HotBrush, Look.Warm(0.15), 42, 10), AddFolder);
        adds = new Grid { Children = { add, addFolder } };
        var previewWord = Look.Text("Preview", 13, Look.Grey);
        var previewLine = new Grid { ColumnDefinitions = new("Auto,Auto,*"), ColumnSpacing = 8, Margin = new Thickness(4, 0, 0, 0), Children = { previewIcon, previewWord, previews } };
        Grid.SetColumn(previewWord, 1); Grid.SetColumn(previews, 2);
        ToolTip.SetTip(previewLine, "Where to listen to a loop before it goes live. Adds a headphone button to every loop in the list");
        previews.SelectionChanged += (_, _) =>
        {
            if (filling || previews.SelectedIndex < 0) return;
            player.ChoosePreview(previews.SelectedIndex switch { 0 => null, 1 => "", var i => player.Devices[i - 2].Id });
            Focus();
        };
        var side = new Grid { RowDefinitions = new("Auto,*,Auto,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(12, 12, 12, 8), Children = { top, empty, scroll, previewLine, adds } };
        Grid.SetRow(empty, 1); Grid.SetRow(scroll, 1); Grid.SetRow(previewLine, 2); Grid.SetRow(adds, 3);
        // Drawn in the window, not a window of its own, so playback keeps the keys.
        var about = new Border { IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 0, 34),
                                 Padding = new Thickness(18, 14), CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Color.FromRgb(44, 44, 50)), BorderBrush = Look.Faint, BorderThickness = new Thickness(1),
                                 Child = new StackPanel { Spacing = 5, Children = {
            Look.Text($"LoopKing {typeof(MainWindow).Assembly.GetName().Version?.ToString(2)}", 17, Brushes.White, FontWeight.Bold),
            Look.Text("Made by Seyi Ogunjuyigbe", 14, Look.HotBrush, FontWeight.SemiBold),
            Look.Text("© 2026 Seyi Ogunjuyigbe", 12, Look.Grey),
            Look.Text("GPL v2 or later, no warranty", 12, Look.Grey),
            Look.Text("Uses the Rubber Band Library", 12, Look.Grey) } } };
        var aboutButton = new Press("About LoopKing", new Border { Background = Brushes.Transparent, Padding = new Thickness(10, 2), Child = Look.Text("About", 12, Look.Grey) },
                                    () => about.IsVisible = !about.IsVisible) { HorizontalAlignment = HorizontalAlignment.Center };
        side.Children.Add(aboutButton); Grid.SetRow(aboutButton, 4);

        // MARK: right side
        outputs.SelectionChanged += (_, _) =>
        {
            if (filling || outputs.SelectedIndex < 0) return;
            player.ChooseDevice(outputs.SelectedIndex == 0 ? null : player.Devices[outputs.SelectedIndex - 1].Id);
            Focus();
        };
        var output = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                                      Children = { Look.Icon(Look.Speaker, 18, Look.Grey), outputs } };
        views = Switch(34, ("Buttons", Symbol(Look.Squares), () => !player.Tracks, () => player.Tracks = false), ("Tracks", Symbol(Look.Rows), () => player.Tracks, () => player.Tracks = true));
        var modes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Children = {
            Switch(90, ("Simple", Word("Simple"), () => !player.Multitrack, () => player.Multitrack = false), ("Multitrack", Word("Multitrack"), () => player.Multitrack, () => { player.Multitrack = true; MakeRoom(); })), views } };
        name.HorizontalAlignment = HorizontalAlignment.Center;
        note.TextWrapping = TextWrapping.Wrap; note.TextAlignment = TextAlignment.Center; note.MaxLines = 3;
        noteBox = new Border { Child = note, Padding = new Thickness(18, 10), CornerRadius = new CornerRadius(12), Background = Look.Warm(0.14),
                               BorderBrush = Look.Warm(0.45), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center };
        var unit = Look.Text("BPM", 18, Look.Grey, FontWeight.Bold);
        unit.VerticalAlignment = VerticalAlignment.Bottom; unit.Margin = new Thickness(0, 0, 0, 18);
        tempo.LineHeight = 92;
        typeHint.VerticalAlignment = VerticalAlignment.Bottom; typeHint.Margin = new Thickness(0, 0, 0, 20);
        typeTempo = new Press("Type a tempo", new Panel { Background = Brushes.Transparent, Children = { tempo } }, StartTyping);
        ToolTip.SetTip(typeTempo, "Click to type a tempo");
        Look.Plain(typed);
        typed.LostFocus += (_, _) => StopTyping();      // only Enter applies it
        typed.Tag = (Action<string>)player.TypeTempo;
        Look.Digits(typed);
        var tapWord = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
                                       Children = { Look.Text("Tap", 15, Brushes.White, FontWeight.Bold), Look.Text("T", 15, Look.Grey, FontWeight.Bold) } };
        tap = new Press("Tap tempo", new Border { Width = 68, Height = 40, CornerRadius = new CornerRadius(10), Background = Look.Raised, Child = tapWord }, player.TapNow)
            { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 12) };
        ToolTip.SetTip(tap, "Tap the beat to set the tempo, or press T");
        var tempoRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Height = 92, HorizontalAlignment = HorizontalAlignment.Center, Children = { typeTempo, typed, unit, typeHint, tap } };
        reset = new Press("Reset speed", Face(Look.Back, "Reset speed", 14, Look.HotBrush, Look.Warm(0.15), 28, 14, 12), player.ResetTempo);
        fix = new TempoFix(player, "detected tempo", () => player.Current?.Original ?? 0, player.Correct);
        sync = new SmallTempo(player, "sync tempo", v => player.Sync = v);
        syncOff = new Press("Turn sync off", Face("×", 18, Look.Grey, Brushes.Transparent, 24, 0, 2), () => player.Sync = null);
        ToolTip.SetTip(syncOff, "Turn sync off");
        var tempoLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Height = 30, HorizontalAlignment = HorizontalAlignment.Center, Children = { detected, fix, syncWord, sync, syncOff, reset } };
        end.HorizontalAlignment = HorizontalAlignment.Right;
        seek = new SeekBar(player, () => player.Current!.Peaks, () => true);
        seekArea = new Panel { Margin = new Thickness(12, -8, 12, 0), Children = { now, end } };
        seek.Margin = new Thickness(12, 0);
        stems = new StemsView(player);
        stemNote.HorizontalAlignment = HorizontalAlignment.Center;

        playFace = new Border { Width = 108, Height = 108, CornerRadius = new CornerRadius(54), Child = playIcon, Background = new LinearGradientBrush {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromRgb(255, 184, 64), 0), new GradientStop(Look.Hot, 1) } } };
        pauseFace = new Border { Width = 96, Height = 28, CornerRadius = new CornerRadius(14), Child = new StackPanel {
            Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Children = { pauseWord, pauseKey } } };
        pause = new Press("Pause or resume", pauseFace, player.Pause) { HorizontalAlignment = HorizontalAlignment.Center };
        ToolTip.SetTip(pause, "Hold your place in the loop, or press P");
        var play = new StackPanel { Spacing = 6, Margin = new Thickness(8, 0), Children = { new Press("Play or stop", playFace, player.Toggle), pause } };
        buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, HorizontalAlignment = HorizontalAlignment.Center,
                                   Children = { Step("−5", -5), Step("−1", -1), play, Step("+1", 1), Step("+5", 5) } };
        status.HorizontalAlignment = HorizontalAlignment.Center;
        loadingLine.Children.AddRange([loadingName, loading]);
        nextText.MaxWidth = 460; Grid.SetColumn(nextText, 1);
        nextLine.Children.AddRange([Look.Text("Next:", 13, Look.HotBrush, FontWeight.SemiBold), nextText]);

        meter.SelectionChanged += (_, _) => { if (!filling && meter.SelectedIndex >= 0) { player.Meter = Meter.All[meter.SelectedIndex]; Focus(); } };
        ToolTip.SetTip(meter, "Time signature");
        var extras = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, Children = {
            Pill("Metronome", "Click along with the loop, in the same output", () => player.Metronome, v => player.Metronome = v), meter,
            Pill("Autoplay", "Clicking a loop starts it. Off: it waits for play", () => player.Autoplay, v => player.Autoplay = v),
            Pill("Fade in", $"Fade in over {Player.FadeSeconds} seconds", () => player.FadeIn, v => player.FadeIn = v),
            Pill("Fade out", $"Fade out over {Player.FadeSeconds} seconds", () => player.FadeOut, v => player.FadeOut = v) } };
        middle = new Column(stems) { Children = { name, noteBox, tempoRow, tempoLine, seek, stems, seekArea, stemNote } };
        var main = new Grid { RowDefinitions = new("Auto,*,Auto,Auto,20"), RowSpacing = 12, Margin = new Thickness(16),
                              Children = { modes, output, middle, buttons, extras, status, loadingLine, nextLine } };
        Grid.SetRow(middle, 1); Grid.SetRow(buttons, 2); Grid.SetRow(extras, 3); Grid.SetRow(status, 4); Grid.SetRow(loadingLine, 4); Grid.SetRow(nextLine, 4);

        // Glows while playing, so the state reads at a glance.
        glow = new Border { Opacity = 0, IsHitTestVisible = false, Background = new RadialGradientBrush {
                RadiusX = new RelativeScalar(460, RelativeUnit.Absolute), RadiusY = new RelativeScalar(460, RelativeUnit.Absolute),
                GradientStops = { new GradientStop(Color.FromArgb(46, 255, 148, 31), 0), new GradientStop(Color.FromArgb(0, 255, 148, 31), 1) } },
            Transitions = [glowing] };
        var left = new Border { Background = Look.Side, Child = side };
        var right = new Panel { Children = { glow, main } };
        Grid.SetColumn(right, 1);
        dropFrame = new Border { BorderBrush = Look.HotBrush, BorderThickness = new Thickness(3), IsVisible = false, IsHitTestVisible = false };
        // The edge of the list can be dragged. The player side never gets narrower than its buttons.
        var edge = new GridSplitter { Width = 8, MinWidth = 0, Margin = new Thickness(-4, 0, 0, 0), Background = Brushes.Transparent, Focusable = false, HorizontalAlignment = HorizontalAlignment.Left,
                                      ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndCurrent };
        Grid.SetColumn(edge, 1);
        var halves = new Grid { ColumnDefinitions = new("320,*"), Children = { left, right, edge } };
        halves.ColumnDefinitions[0].MinWidth = 240;
        halves.SizeChanged += (_, e) => halves.ColumnDefinitions[0].MaxWidth = Math.Max(240, Math.Min(e.NewSize.Width / 2, e.NewSize.Width - 560));
        Content = new Panel { Background = Brushes.Transparent, Children = { halves, about, dropFrame } };

        // MARK: input
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => held.Remove(e.Key), RoutingStrategies.Tunnel);
        Deactivated += (_, _) => held.Clear();
        // a click anywhere but a note hands the keys back to playback
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (Inside<TextBox>(e.Source) == null) Focus();
            if (e.Source is Visual v && v != about && !about.IsVisualAncestorOf(v) && Inside<Press>(v) != aboutButton) about.IsVisible = false;
        }, RoutingStrategies.Tunnel);
        list.PointerPressed += ListPressed;
        list.PointerMoved += ListMoved;
        list.PointerReleased += ListReleased;
        list.PointerCaptureLost += (_, _) => EndDrag();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            bool files = e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
            dropFrame.IsVisible = files;
        });
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => dropFrame.IsVisible = false);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            dropFrame.IsVisible = false;
            player.Add(Local(e.DataTransfer.TryGetFiles() ?? []));
        });

        SizeChanged += (_, _) => FitNote();
        player.Changed += Refresh;
        player.Progress += ShowProgress;
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) =>
        {
            player.FinishSwitch();
            if (player.Playing || player.Sounding || player.Dragging != null) Tick();
        });
        timer.Start();
        Closed += (_, _) => timer.Stop();
        Opened += (_, _) => Focus();
        Refresh();
    }

    static T? Inside<T>(object? source) where T : Visual => (source as Visual)?.FindAncestorOfType<T>(true);
    static IEnumerable<string> Local(IEnumerable<IStorageItem> items) => items.Select(f => f.TryGetLocalPath()).OfType<string>();

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (Inside<TextBox>(FocusManager?.GetFocusedElement()) is { } box)
        {
            if (e.Key is Key.Enter or Key.Escape)
            {
                var text = box.Text ?? "";
                Focus();
                if (e.Key == Key.Enter && box.Tag is Action<string> apply) apply(text);
                e.Handled = true;
            }
            return;
        }
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0) return;
        if (e.Key is Key.Space or Key.T or Key.P && !held.Add(e.Key)) { e.Handled = true; return; }     // a held pedal must not flutter
        if (player.Press(e.Key, e.KeySymbol)) e.Handled = true;
    }

    void StartTyping()
    {
        if (player.Current is not { } loop) return;
        typed.Text = ""; typed.PlaceholderText = Look.Bpm(loop.Target);
        typed.IsVisible = true; typeTempo.IsVisible = false;
        typed.Focus();
    }
    void StopTyping() { typed.IsVisible = false; typeTempo.IsVisible = true; }

    // MARK: files

    static readonly FilePickerFileType Audio = new("Audio") { Patterns = ["*.wav", "*.mp3", "*.m4a", "*.aac", "*.flac", "*.wma", "*.aif", "*.aiff"] };
    static readonly FilePickerFileType Lists = new("LoopKing list") { Patterns = ["*.looplist"] };
    async void AddFiles() =>
        player.Add(Local(await StorageProvider.OpenFilePickerAsync(new() { AllowMultiple = true, FileTypeFilter = [Audio, FilePickerFileTypes.All] })));
    async void AddFolder() =>
        player.Add(Local(await StorageProvider.OpenFolderPickerAsync(new() { AllowMultiple = true })));
    async void OpenList()
    {
        var f = Local(await StorageProvider.OpenFilePickerAsync(new() { FileTypeFilter = [Lists] })).FirstOrDefault();
        if (f != null) player.OpenList(f);
    }
    async void SaveList()
    {
        var f = await StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = "Set list", DefaultExtension = "looplist", FileTypeChoices = [Lists] });
        if (f?.TryGetLocalPath() is { } path) player.SaveList(path);
    }

    // MARK: list. Click opens (and plays with Autoplay on) or lines up the next loop, double-click plays, dragging reorders.

    string? pressed;
    Point pressedAt;
    bool moving;

    void ListPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(list).Properties.IsLeftButtonPressed || Inside<TextBox>(e.Source) != null) return;
        if (Inside<Row>(e.Source) is not { } row) return;
        if (e.ClickCount == 2) { pressed = null; player.Open(row.Path, true); return; }
        pressed = row.Path; pressedAt = e.GetPosition(list); moving = false;
        e.Pointer.Capture(list);
    }
    void ListMoved(object? sender, PointerEventArgs e)
    {
        if (pressed == null || !rows.TryGetValue(pressed, out var row)) return;
        var p = e.GetPosition(list);
        if (!moving && Math.Abs(p.Y - pressedAt.Y) < 8) return;
        moving = true;
        row.Opacity = 0.6;
        int from = player.Paths.FindIndex(x => Player.IsSame(x, pressed));
        int to = Math.Clamp((int)(p.Y / (row.Bounds.Height + list.Spacing)), 0, player.Paths.Count - 1);
        if (from >= 0 && from != to) player.Move(from, to);
    }
    void ListReleased(object? sender, PointerReleasedEventArgs e)
    {
        var path = pressed; bool moved = moving;
        EndDrag();
        e.Pointer.Capture(null);
        if (path != null && !moved) player.Open(path, player.Autoplay);
    }
    void EndDrag()
    {
        if (pressed != null && rows.TryGetValue(pressed, out var row)) row.Opacity = 1;
        pressed = null; moving = false;
    }

    // MARK: showing the state

    void ShowProgress()
    {
        foreach (var r in rows.Values) if (r.Loading.IsVisible) r.Loading.Show(player, r.Path);
        if (player.Waiting != null) loading.Show(player, player.Waiting);
    }

    void Tick()
    {
        if (player.Current is { } l)
        {
            // as you hear them, so they change with the tempo
            double speed = l.Target / l.Original;
            string a = Look.Clock((player.Dragging ?? player.Position) / speed), b = Look.Clock(l.Seconds / speed);
            if (now.Text != a) now.Text = a;
            if (end.Text != b) end.Text = b;
        }
        seek.InvalidateVisual();
        stems.Tick();
    }

    /// A low window cannot hold a long note and the stems.
    void FitNote() => note.MaxLines = stems.IsVisible && ClientSize.Height < 780 ? 1 : 3;

    /// Stems need some height, as far as the screen has it.
    void MakeRoom()
    {
        if (WindowState != WindowState.Normal || Height >= 840) return;
        double screen = Screens.ScreenFromWindow(this) is { } s ? s.WorkingArea.Height / s.Scaling - 40 : 840;
        Height = Math.Max(Height, Math.Min(840, screen));
    }

    void Refresh()
    {
        foreach (var gone in rows.Keys.Where(k => !player.Paths.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            list.Children.Remove(rows[gone]); rows.Remove(gone);
        }
        for (int i = 0; i < player.Paths.Count; i++)
        {
            if (!rows.TryGetValue(player.Paths[i], out var row)) rows[player.Paths[i]] = row = new Row(player, player.Paths[i]);
            int at = list.Children.IndexOf(row);
            if (at < 0) list.Children.Insert(i, row); else if (at != i) list.Children.Move(at, i);
            row.Refresh();
        }
        bool any = player.Paths.Count > 0;
        empty.IsVisible = !any; scroll.IsVisible = any;
        save.IsEnabled = any; save.Opacity = any ? 1 : 0.4;

        filling = true;
        string[] names = ["System default", .. player.Devices.Select(d => d.Name)];
        if (outputs.ItemsSource is not string[] old || !old.SequenceEqual(names)) outputs.ItemsSource = names;
        outputs.SelectedIndex = player.DeviceId == null ? 0 : 1 + player.Devices.FindIndex(d => d.Id == player.DeviceId);
        names = ["Off", "Same as output", .. player.Devices.Select(d => d.Name)];
        if (previews.ItemsSource is not string[] was || !was.SequenceEqual(names)) previews.ItemsSource = names;
        previews.SelectedIndex = player.PreviewId switch { null => 0, "" => 1, var id => 2 + player.Devices.FindIndex(d => d.Id == id) };
        Look.Set(previewIcon, Look.Head, player.PreviewId == null ? Look.Grey : Look.HotBrush);
        filling = false;

        var loop = player.Current;
        name.Text = loop?.Name ?? (player.Waiting != null ? Look.FileName(player.Waiting) : "Pick a loop");
        name.Foreground = loop == null ? Look.Grey : Brushes.White;
        note.Text = player.Selected != null ? player.Notes.GetValueOrDefault(player.Selected, "") : "";
        noteBox.IsVisible = note.Text != "";
        tempo.Text = loop != null ? Look.Bpm(loop.Target) : "–";
        tempo.Foreground = loop == null ? Look.Faint : Brushes.White;
        bool multi = player.Multitrack, fixable = loop != null && player.Sync == null && (multi || player.Metronome);
        detected.Text = loop == null || (multi && player.Sync != null) ? "" : fixable ? "Detected" : "Detected tempo " + Look.Bpm(loop.Original);
        detected.IsVisible = detected.Text != "";
        fix.IsVisible = fixable; fix.Refresh();
        syncWord.IsVisible = sync.IsVisible = multi && loop?.Stems != null;
        syncOff.IsVisible = syncWord.IsVisible && player.Sync != null;
        syncWord.Text = player.Sync == null ? "Sync to" : "Synced to";
        sync.Show(player.Sync is { } to ? Look.Bpm(to) : "Off");
        tap.IsEnabled = meter.IsEnabled = loop != null; tap.Opacity = loop != null ? 1 : 0.4;
        filling = true; meter.SelectedIndex = Array.IndexOf(Meter.All, player.Meter); filling = false;
        foreach (var paint in switches) paint();
        views.IsVisible = addFolder.IsVisible = multi;
        adds.ColumnDefinitions = new(multi ? "*,8,*" : "*"); Grid.SetColumn(addFolder, multi ? 2 : 0);
        hint.Text = multi ? "Drop audio files or\nfolders of stems here" : "Drop audio files here";
        stems.Refresh();
        int muted = loop?.Stems == null ? 0 : Enumerable.Range(0, loop.Mix.Length).Count(i => !loop.Heard(i));
        stemNote.Text = loop?.Stems is not { } folder ? "" : multi ? (folder.Uneven ? "Stems have different lengths" : "") : muted == 0 ? "" : $"{muted} stem{(muted == 1 ? "" : "s")} muted";
        stemNote.IsVisible = stemNote.Text != "";
        typeTempo.IsEnabled = typeHint.IsVisible = loop != null;
        reset.IsVisible = loop != null && Math.Abs(loop.Target - loop.Original) > 0.001;
        seekArea.IsVisible = loop != null;
        seek.IsVisible = loop != null && !(stems.IsVisible && player.Tracks);
        seek.Height = stems.IsVisible ? 64 : 100;
        // the times go right under whatever shows the playhead
        int under = middle.Children.IndexOf(seek) + (seek.IsVisible ? 1 : 2);
        if (middle.Children.IndexOf(seekArea) != under) middle.Children.Move(middle.Children.IndexOf(seekArea), under);
        FitNote();
        middle.InvalidateMeasure();
        Tick();
        glowing.Duration = TimeSpan.FromSeconds((player.Playing ? player.FadeIn : player.FadeOut) ? Player.FadeSeconds : 0.35);
        glow.Opacity = player.Playing ? 1 : 0;
        Look.Set(playIcon, player.Playing ? Look.Stop : Look.Play, Brushes.Black, true);
        playFace.BoxShadow = player.Playing ? new BoxShadows(new BoxShadow { Blur = 44, Color = Color.FromArgb(153, 255, 148, 31) }) : default;
        pauseWord.Text = player.Paused ? "Resume" : "Pause";
        pauseWord.Foreground = player.Paused ? Brushes.Black : Brushes.White; pauseKey.Foreground = player.Paused ? Brushes.Black : Look.Grey; pauseKey.Opacity = player.Paused ? 0.55 : 1;
        pauseFace.Background = player.Paused ? Look.HotBrush : Look.Raised;
        pause.IsEnabled = player.Playing || player.Paused; pause.Opacity = pause.IsEnabled ? 1 : 0.4;
        buttons.Opacity = loop == null && player.Waiting == null ? 0.35 : 1;
        bool lined = player.Waiting == null && player.Next != null && player.Status == "";
        nextLine.IsVisible = lined;
        if (lined) nextText.Text = NextText(player.Next!);
        status.Text = player.Status;
        status.IsVisible = player.Waiting == null && !lined;
        loadingLine.IsVisible = player.Waiting != null;
        if (player.Waiting != null) { bool ready = player.Loops.ContainsKey(player.Waiting);
            loadingName.Text = (ready ? "Next: " : "Loading ") + Look.FileName(player.Waiting);
            loading.IsVisible = !ready;
            loading.Show(player, player.Waiting); }
    }

    string NextText(string path)
    {
        var parts = new List<string> { Look.FileName(path) };
        if (player.Loops.GetValueOrDefault(path) is { } l) { parts.Add(Look.Bpm(l.Target) + " BPM"); parts.Add(Look.Clock(l.Seconds * l.Original / l.Target)); } else parts.Add("loading");
        if (player.Notes.GetValueOrDefault(path, "") is { Length: > 0 } words) parts.Add(words.ReplaceLineEndings(" "));
        return string.Join(" · ", parts);
    }

    // MARK: pieces

    static Control Symbol(string icon) => Look.Icon(icon, 15, Brushes.White);
    static Control Word(string text) => Look.Text(text, 13, Brushes.White);
    /// Two choices side by side, the chosen one raised.
    Control Switch(double width, params (string Name, Control Face, Func<bool> On, Action Choose)[] choices)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var c in choices)
        {
            c.Face.HorizontalAlignment = HorizontalAlignment.Center; c.Face.VerticalAlignment = VerticalAlignment.Center;
            var back = new Border { Width = width, Height = 28, CornerRadius = new CornerRadius(7), Child = c.Face };
            switches.Add(() => { back.Background = c.On() ? Look.White(0.2) : Brushes.Transparent; c.Face.Opacity = c.On() ? 1 : 0.6; });
            row.Children.Add(new Press(c.Name, back, c.Choose));
        }
        return new Border { CornerRadius = new CornerRadius(8), Background = Look.Raised, Padding = new Thickness(1), Child = row };
    }
    Press Pill(string text, string tip, Func<bool> on, Action<bool> set)
    {
        var word = Look.Text(text, 13, Look.Grey, FontWeight.SemiBold);
        var face = new Border { Height = 28, CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 0), Child = word };
        switches.Add(() => { face.Background = on() ? Look.HotBrush : Look.Raised; word.Foreground = on() ? Brushes.Black : Look.Grey; });
        var press = new Press(text, face, () => set(!on()));
        ToolTip.SetTip(press, tip);
        return press;
    }
    static Border Face(string text, double size, IBrush color, IBrush back, double height, double radius, double pad) => new()
    {
        Height = height, CornerRadius = new CornerRadius(radius), Background = back, Padding = new Thickness(pad, 0), Child = Look.Text(text, size, color, FontWeight.SemiBold),
    };

    static Border Face(string icon, string text, double size, IBrush color, IBrush back, double height, double radius, double pad = 0) => new()
    {
        Height = height, CornerRadius = new CornerRadius(radius), Background = back, Padding = new Thickness(pad, 0),
        Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center,
                                 Children = { Look.Icon(icon, size, color), Look.Text(text, size, color, FontWeight.SemiBold) } },
    };
    static Press Small(string text, string icon, Action action) => new(text, Face(icon, text, 13, Brushes.White, Look.Raised, 30, 8), action);

    Control Step(string text, double delta)
    {
        var number = Look.Text(text, 26, Brushes.White, FontWeight.Bold); number.LineHeight = 30;
        var unit = Look.Text("BPM", 11, Look.Grey, FontWeight.Bold);
        number.HorizontalAlignment = unit.HorizontalAlignment = HorizontalAlignment.Center;
        var face = new Border { Width = 76, Height = 76, CornerRadius = new CornerRadius(38), Background = Look.Raised, BorderBrush = Look.White(0.1), BorderThickness = new Thickness(1),
                                Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { number, unit } } };
        string word = delta > 0 ? "Faster" : "Slower";
        var caption = Look.Text(word, 13, Look.Grey); caption.HorizontalAlignment = HorizontalAlignment.Center;
        return new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
                                Children = { new Press($"{word} by {Math.Abs(delta)} BPM", face, () => player.Step(delta)), caption } };
    }
}

sealed class Row : Border
{
    public readonly string Path;
    public readonly LoadingBar Loading = new() { Width = 110 };
    readonly Player player;
    readonly Viewbox icon = Look.Icon(Look.Note, 16, Look.Grey), pencil = Look.Icon(Look.Pencil, 13, Look.Grey);
    readonly TextBlock info = Look.Text("", 13, Look.Grey);
    readonly Border next = new() { Background = Look.HotBrush, CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 1), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                                   Child = Look.Text("NEXT", 10, Brushes.Black, FontWeight.ExtraBold) };
    readonly Viewbox head = Look.Icon(Look.Head, 15, Look.Grey);
    readonly Press listen;
    readonly TextBox note = new() { PlaceholderText = "Add note", FontSize = 13, FontWeight = FontWeight.Medium, MinHeight = 0, Padding = new Thickness(4, 2),
                                    BorderThickness = new Thickness(0), Background = Brushes.Transparent, AcceptsReturn = false };

    public Row(Player player, string path)
    {
        this.player = player; Path = path;
        Padding = new Thickness(10, 6); CornerRadius = new CornerRadius(10); BorderThickness = new Thickness(1);
        var title = Look.Text(Look.FileName(path), 14, Brushes.White, FontWeight.SemiBold);
        title.Margin = new Thickness(4, 0, 8, 0);
        listen = new Press("Preview " + Look.FileName(path), new Border { Background = Brushes.Transparent, Width = 28, Height = 22, Child = head }, () => player.TogglePreview(path));
        ToolTip.SetTip(listen, "Listen to this loop in the preview output");
        var grid = new Grid { ColumnDefinitions = new("20,*,Auto,Auto,Auto"), RowDefinitions = new("22,24"), Children = { icon, title, next, info, Loading, listen, pencil, note } };
        Grid.SetColumn(title, 1); Grid.SetColumn(next, 2); Grid.SetColumn(info, 3); Grid.SetColumn(Loading, 3); Grid.SetColumn(listen, 4);
        Grid.SetRow(pencil, 1); Grid.SetRow(note, 1); Grid.SetColumn(note, 1); Grid.SetColumnSpan(note, 4);
        Look.Plain(note);
        Child = grid;
        note.TextChanged += (_, _) => { if ((note.Text ?? "") != player.Notes.GetValueOrDefault(path, "")) player.SetNote(path, note.Text ?? ""); };
        var remove = new MenuItem { Header = "Remove from list" };
        remove.Click += (_, _) => player.Remove(path);
        ContextMenu = new ContextMenu { Items = { remove } };
    }

    public void Refresh()
    {
        bool open = Player.IsSame(player.Selected, Path), on = Player.IsSame(player.Waiting ?? player.Selected, Path);
        Background = on ? Look.Warm(0.18) : Brushes.Transparent;
        BorderBrush = on ? Look.Warm(0.7) : Brushes.Transparent;
        Look.Set(icon, open && player.Playing ? Look.Speaker : player.Loops.GetValueOrDefault(Path)?.Stems != null ? Look.Layers : Look.Note, open ? Look.HotBrush : Look.Grey);
        var text = player.Notes.GetValueOrDefault(Path, "");
        if ((note.Text ?? "") != text) note.Text = text;
        note.Foreground = text != "" ? Look.HotBrush : Look.Grey;
        Look.Set(pencil, Look.Pencil, text != "" ? Look.HotBrush : Look.Grey);
        var loop = player.Loops.GetValueOrDefault(Path);
        bool failed = player.Failed.ContainsKey(Path);
        Loading.IsVisible = (loop == null || player.IsStale(Path)) && !failed;
        info.IsVisible = !Loading.IsVisible;
        if (loop != null) info.Text = $"{loop.Target:0} · {Look.Clock(loop.Seconds * loop.Original / loop.Target)}";
        else if (failed) info.Text = "can't open";
        else Loading.Show(player, Path);
        next.IsVisible = Player.IsSame(player.Next, Path);
        bool heard = Player.IsSame(player.Previewing, Path);
        listen.IsVisible = player.PreviewId != null; listen.IsEnabled = loop != null; listen.Opacity = loop != null ? 1 : 0.3;
        Look.Set(head, heard ? Look.Stop : Look.Head, heard ? Look.HotBrush : Look.Grey, heard);
        info.Foreground = failed ? Look.Bad : open ? Look.HotBrush : Look.Grey;
    }
}
