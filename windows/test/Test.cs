// Drives the real window with clicks and keys, without a screen or a sound card.
// Usage: Test <output folder> [extra audio files to decode]
#pragma warning disable CS0618
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LoopKing;
using NAudio.Wave;

var dir = Path.GetFullPath(args[0]);
Directory.CreateDirectory(dir);
int failures = 0;
void Check(string what, bool ok, object? got = null)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}{(got != null ? $"  [{got}]" : "")}");
    if (!ok) failures++;
}

// a click on every beat with a tone under it
string Make(string name, double bpm, double seconds, int rate = 44100, int channels = 2)
{
    var path = Path.Combine(dir, name + ".wav");
    using var w = new WaveFileWriter(path, new WaveFormat(rate, 16, channels));
    for (int i = 0; i < seconds * rate; i++)
    {
        double t = (double)i / rate, beat = t % (60 / bpm);
        float v = (float)(0.1 * Math.Sin(2 * Math.PI * 220 * t) + 0.8 * Math.Exp(-beat / 0.03) * Math.Sin(2 * Math.PI * 90 * beat));
        for (int c = 0; c < channels; c++) w.WriteSample(v);
    }
    return path;
}
string a = Make("First 100", 100, 24), b = Make("Second 120", 120, 16, 48000, 1), big = Make("Long one", 110, 600), later = Make("Longer", 110, 900);
var broken = Path.Combine(dir, "Broken.wav"); File.WriteAllText(broken, "not audio");

foreach (var extra in args.Skip(1))
{
    var sw = Stopwatch.StartNew();
    try { var l = Decoder.Decode(extra, new(), _ => { }); Check("decode " + Path.GetFileName(extra), l.Left.Max() > 0.1 && l.Seconds > 20, $"{l.Seconds:0.00} s, {l.Detected:0.0} BPM, {sw.ElapsedMilliseconds} ms"); }
    catch (Exception e) { Check("decode " + Path.GetFileName(extra), false, e.Message); }
}

AppBuilder.Configure<App>().UseSkia().WithInterFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
var sound = new TestOutput();
var player = new Player(sound);
var w = new MainWindow(player);
w.Show();

// the real message loop, so the window's own timer runs too
void Run(double ms)
{
    Dispatcher.UIThread.RunJobs();
    var frame = new DispatcherFrame();
    using var stop = new Timer(_ => Dispatcher.UIThread.Post(() => frame.Continue = false, DispatcherPriority.Background), null, (int)ms, Timeout.Infinite);
    Dispatcher.UIThread.PushFrame(frame);
    Dispatcher.UIThread.RunJobs();
}
int ticks = 0; var probe = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => ticks++); probe.Start();
Dispatcher.UIThread.RunJobs(); Thread.Sleep(200); Dispatcher.UIThread.RunJobs(); int before0 = ticks; Run(500);
Check("timers run", ticks > before0, $"{before0} without the message loop, {ticks} with it"); probe.Stop();
bool Until(Func<bool> f, double s = 60) { var sw = Stopwatch.StartNew(); while (!f() && sw.Elapsed.TotalSeconds < s) Run(5); return f(); }
void Shot(string name) { Run(450); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); w.CaptureRenderedFrame()?.Save(Path.Combine(dir, name + ".png")); }
Control RowOf(string path) => w.GetVisualDescendants().OfType<Control>().First(c => c.GetType().Name == "Row" && (string)c.GetType().GetField("Path")!.GetValue(c)! == path);
Point At(Control c, double x, double y) => c.TranslatePoint(new Point(x, y), w)!.Value;
void Click(Point p, int times = 1)
{
    Run(600);       // apart from the last click
    for (int i = 0; i < times; i++) { w.MouseDown(p, MouseButton.Left); w.MouseUp(p, MouseButton.Left); }
    Run(30);
}
void Key(PhysicalKey k) { w.KeyPressQwerty(k, RawInputModifiers.None); w.KeyReleaseQwerty(k, RawInputModifiers.None); Run(10); }
void Button(string name) { var c = w.GetVisualDescendants().OfType<Button>().First(x => Avalonia.Automation.AutomationProperties.GetName(x) == name); Click(At(c, c.Bounds.Width / 2, c.Bounds.Height / 2)); }
double Bpm() => player.Current!.Target;

Shot("1-empty");
player.Add([a, big, later, b, broken]);
Run(20);
Click(At(RowOf(b), 60, 12), 2);
Check("double-click while loading waits", player.Waiting == b && !player.Playing);
Shot("2-loading");
Check("and plays when ready", Until(() => player.Playing && player.Selected == b));
Check("the picked file jumped the queue", !player.Loops.ContainsKey(later));
player.Remove(later);
Check("rest of the list loads", Until(() => player.Loops.Count == 3 && player.Failed.Count == 1), $"{player.Loops.Count} ok, {player.Failed.Count} failed");
Check("tempo read from the audio", Math.Abs(player.Loops[a].Detected - 100) < 1 && Math.Abs(player.Loops[b].Detected - 120) < 1, $"{player.Loops[a].Detected:0.0}, {player.Loops[b].Detected:0.0}");

w.Focus();
Key(PhysicalKey.Equal); Key(PhysicalKey.ArrowUp); Key(PhysicalKey.NumPadAdd); Check("plus, up, keypad plus", Bpm() == 123, Bpm());
Key(PhysicalKey.Minus); Key(PhysicalKey.ArrowDown); Check("minus, down", Bpm() == 121, Bpm());
Key(PhysicalKey.ArrowRight); Check("right", Bpm() == 126, Bpm());
Key(PhysicalKey.ArrowLeft); Key(PhysicalKey.ArrowLeft); Check("left", Bpm() == 116, Bpm());
Button("Faster by 5 BPM"); Button("Faster by 1 BPM"); Check("tempo buttons", Bpm() == 122, Bpm());
Shot("3-playing");
Key(PhysicalKey.Space); Check("space stops", !player.Playing);
w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None); w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None); w.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
Check("a held space counts once", player.Playing);
Button("Reset speed"); Check("reset speed", Math.Abs(Bpm() - player.Current!.Original) < 0.001);
Button("Play or stop"); Check("stop button", !player.Playing);
Button("Play or stop"); Check("play button", player.Playing);

// pause
player.Seek(5); Run(100); Key(PhysicalKey.P); Run(100); double held = player.Position;
Check("P holds the place", !player.Playing && player.Paused && !player.Sounding && held > 5 && held < 5.5, held); Shot("3-paused");
Run(300); Check("and stays there", player.Position == held);
Key(PhysicalKey.Space); Run(100); Check("play carries on from there", player.Playing && !player.Paused && player.Position > held && player.Position < held + 1, player.Position);
Button("Fade out"); Button("Pause or resume"); Check("pause cuts at once, even with a fade", player.Paused && !player.Sounding);
Button("Pause or resume"); Check("resume", player.Playing && !player.Paused && player.Position > held); Button("Fade out");
Key(PhysicalKey.P); player.Seek(9); Run(50); Key(PhysicalKey.P); Run(100); Check("a jump while paused", player.Playing && player.Position >= 9 && player.Position < 10, player.Position);
Key(PhysicalKey.P); Run(50); Click(At(RowOf(b), 60, 12)); Check("clicking a paused loop takes it back to the start", !player.Paused && !player.Playing && player.Position == 0, player.Position);
Key(PhysicalKey.P); Check("pause does nothing when stopped", !player.Paused && !player.Playing);
Key(PhysicalKey.Space); Run(100); Key(PhysicalKey.Space); Run(100); Check("stop still goes back to the start", player.Position == 0 && !player.Paused);
Key(PhysicalKey.Space); Run(50);
for (int i = 0; i < 4; i++) { Key(PhysicalKey.T); Run(590); } Check("T taps the tempo", Math.Abs(Bpm() - 98) < 5, Bpm());
Button("Reset speed");

if (player.Playing) Key(PhysicalKey.Space); Click(At(RowOf(a), 60, 12)); Check("a click gets the loop ready and waits", player.Selected == a && !player.Playing && player.Position == 0, player.Position);
Run(300); Check("and nothing sounds", !player.Sounding && player.Position == 0); Key(PhysicalKey.Space); Check("space starts it", player.Playing);
Button("Fade out"); Run(300); Click(At(RowOf(b), 60, 12)); Check("a click while playing only lines it up", player.Next == b && player.Selected == a && player.Playing); Key(PhysicalKey.Space); Check("with a fade it stops first", player.Waiting == b && !player.Playing && player.Sounding);
Check("then waits, ready", Until(() => player.Selected == b, 6) && !player.Playing && player.Position == 0 && player.Waiting == null);
Key(PhysicalKey.Space); Run(300); Click(At(RowOf(a), 60, 12)); Key(PhysicalKey.Space); Run(100); Key(PhysicalKey.Space); Check("play pressed during the fade", Until(() => player.Selected == a, 6) && player.Playing);
Run(100); Click(At(RowOf(b), 60, 12), 2); Check("double-click plays after the fade", Until(() => player.Selected == b, 6) && player.Playing);
Button("Fade out"); Click(At(RowOf(a), 60, 12), 2); Check("double-click plays at once", player.Selected == a && player.Playing);
player.Seek(3); Run(50); Click(At(RowOf(b), 60, 12)); Check("the music carries on", player.Playing && player.Selected == a && player.Next == b && player.Position > 3, player.Position);
Click(At(RowOf(a), 60, 12)); Check("clicking the playing loop forgets the next", player.Playing && player.Next == null && player.Position > 3);
Check("no headphone buttons at first", !Named("Preview Second 120").IsEffectivelyVisible);
player.ChoosePreview(""); player.SetNote(b, "Soft, build on the last chorus"); Run(50); Click(At(RowOf(b), 60, 12)); Button("Preview Second 120"); Run(300);
Check("a preview plays next to the loop", player.Previewing == b && player.PreviewPosition > 0.1 && sound.Cue > 0.2 && player.Playing && player.Selected == a && player.Next == b, player.PreviewPosition); Shot("3-next-preview");
Button("Preview Second 120"); Run(300); Check("the same button ends it", player.Previewing == null && player.Playing && sound.Previews == 0);
sound.Fire([new("x", "Headphones")]); Run(600); player.ChoosePreview("x"); Run(50); Button("Preview First 100"); Run(100); Check("on the chosen output", sound.CueOn == "x" && player.Previewing == a);
int starts = sound.Starts; sound.Fire([new("x", "Headphones"), new("y", "More")]); Run(600); Check("plugging something in does not restart the loop", sound.Starts == starts && player.Previewing == a);
sound.Fire([]); Run(800); Check("unplugged: the preview ends and stays out of the PA", player.PreviewId == null && player.Previewing == null && sound.Previews == 0 && player.Playing);
player.ChoosePreview(""); Click(At(RowOf(b), 60, 12)); Button("Preview Second 120"); Key(PhysicalKey.Space); Run(300); Check("stop opens the next, ready", player.Selected == b && !player.Playing && player.Next == null && player.Position == 0 && player.Previewing == null);
player.ChoosePreview(null); player.SetNote(b, ""); Click(At(RowOf(b), 60, 12)); Check("still off", !player.Playing); Button("Autoplay"); Click(At(RowOf(b), 60, 12)); Check("autoplay starts the open loop", player.Autoplay && player.Playing && player.Selected == b);
Click(At(RowOf(a), 60, 12)); Check("autoplay: click switches, keeps playing, at original speed", player.Selected == a && player.Playing && Bpm() == player.Current!.Detected);
sound.Level = 0; Run(800); Check("sound comes out", sound.Level > 0.2, sound.Level);

var bar = w.GetVisualDescendants().OfType<Control>().First(c => c.GetType().Name == "SeekBar");
Click(At(bar, bar.Bounds.Width * 0.5, 50)); Check("click the waveform to jump", Math.Abs(player.Position - 12) < 1.5, player.Position);

Click(At(RowOf(a), 80, 36)); w.KeyTextInput("drums + keys - soft"); Key(PhysicalKey.Space); Key(PhysicalKey.ArrowUp); Run(50);
Check("typing a note", player.Notes.GetValueOrDefault(a, "").StartsWith("drums + keys - soft"), player.Notes.GetValueOrDefault(a, ""));
Check("typing leaves playback alone", player.Playing && Bpm() == player.Current!.Detected);
Key(PhysicalKey.Enter); Key(PhysicalKey.ArrowUp); Check("enter hands the keys back", Bpm() == 101, Bpm());

void Type(string text) { Button("Type a tempo"); foreach (var c in text) w.KeyTextInput(c.ToString()); Run(30); }
Type("92.5"); Shot("5-typing"); Check("a typed tempo waits for enter", Bpm() == 101, Bpm());
Key(PhysicalKey.Enter); Check("enter applies it", Bpm() == 92.5 && player.Playing, Bpm());
Key(PhysicalKey.ArrowUp); Check("arrows work again after typing", Bpm() == 94, Bpm());
Type("120"); Key(PhysicalKey.Escape); Check("esc cancels", Bpm() == 94, Bpm());
Type("12"); Key(PhysicalKey.Enter); Check("out of range is refused", Bpm() == 94 && player.Status.StartsWith("Type a tempo"), player.Status);
Type("1"); Button("Play or stop"); Check("clicking away cancels", Bpm() == 94 && !player.Playing, Bpm()); Key(PhysicalKey.Space);
Type("a b7c5"); Key(PhysicalKey.Enter); Check("letters are ignored", Bpm() == 75, Bpm());

Click(At(RowOf(broken), 60, 12)); Check("a broken file says so and changes nothing", player.Status.StartsWith("Cannot open") && player.Playing && player.Selected == a, player.Status);
Shot("4-note");

Run(600);
Point from = At(RowOf(a), 60, 12), to = At(RowOf(b), 60, 20);
w.MouseDown(from, MouseButton.Left);
for (int i = 1; i <= 10; i++) { w.MouseMove(from + (to - from) * (i / 10.0)); Run(10); }
w.MouseUp(to, MouseButton.Left); Run(30);
Check("drag reorders without opening", player.Paths.SequenceEqual([big, b, a, broken]) && player.Selected == a && player.Playing, string.Join(", ", player.Paths.Select(Path.GetFileName)));

player.Seek(5); Run(60);
sound.Fire([new("usb", "USB interface")]); Run(500); player.ChooseDevice("usb");
double before = player.Position;
sound.Fire([]); Run(500);
Check("unplugging falls back and keeps its place", player.DeviceId == null && sound.Last == null && player.Playing && player.Position >= before && player.Position < before + 3, $"{before:0.0} -> {player.Position:0.0}");

var list = Path.Combine(dir, "set.looplist");
player.SaveList(list); player.Remove(a); player.Notes.Clear(); player.OpenList(list);
Check("list saves and opens with notes", player.Paths.Count == 4 && player.Notes[a].StartsWith("drums + keys"), File.ReadAllText(list).Replace('\n', '|'));

// MARK: fades, tap, metronome
Run(100);       // the list was just reopened
Click(At(RowOf(a), 60, 12)); if (!player.Playing) Key(PhysicalKey.Space);
Button("Fade out"); Button("Fade in"); Check("fade toggles", player.FadeIn && player.FadeOut);
Run(3200);
Click(At(RowOf(b), 60, 12)); Check("a switch waits for the fade", player.Selected == a && player.Waiting == b);
Shot("6-next");
Check("then the next loop starts", Until(() => player.Selected == b, 6) && player.Playing && player.Position < 1, player.Position);
Run(3200);      // faded in
Key(PhysicalKey.Space); Check("stop fades out", !player.Playing && player.Sounding);
Check("and ends", Until(() => !player.Sounding, 5));
Button("Fade out"); Button("Fade in");
double firstTap = 0, lastTap = 0; var watch = Stopwatch.StartNew();
for (int i = 0; i < 6; i++) { lastTap = watch.Elapsed.TotalSeconds; if (i == 0) firstTap = lastTap; Key(PhysicalKey.T); Run(490); }
double tapped = 60 * 5 / (lastTap - firstTap);
Check("tapping T sets the tempo", Math.Abs(Bpm() - tapped) <= 1.5 && Bpm() == Math.Round(Bpm()), Bpm());
w.KeyPressQwerty(PhysicalKey.T, RawInputModifiers.None); for (int i = 0; i < 8; i++) { Run(60); w.KeyPressQwerty(PhysicalKey.T, RawInputModifiers.None); } w.KeyReleaseQwerty(PhysicalKey.T, RawInputModifiers.None);
Check("a held T counts once", Math.Abs(Bpm() - tapped) < 10, Bpm());
Button("Reset speed");
Button("Metronome"); player.Meter = Meter.All.First(m => m.Name == "6/8"); Run(50);
Check("metronome on, 6/8", player.Metronome && player.Meter.PerBar == 6);
double read = player.Current!.Original;
Button("Half the detected tempo"); Check("misread tempo halves without changing speed", Math.Abs(player.Current.Original - read / 2) < 0.01 && Math.Abs(Bpm() - read / 2) < 0.01, Bpm());
Button("Double the detected tempo"); Check("and doubles back", Math.Abs(Bpm() - read) < 0.01, Bpm());
Shot("7-metronome");
Button("Metronome");
Click(At(RowOf(a), 60, 12)); Check("time signature belongs to the song", player.Meter == Meter.Common, player.Meter.Name);

// MARK: Multitrack
string Folder(string name, params (string File, double Bpm, double Seconds)[] files)
{
    var path = Path.Combine(dir, name); Directory.CreateDirectory(path);
    foreach (var f in files) Make(Path.Combine(name, f.File), f.Bpm, f.Seconds);
    return path;
}
string set1 = Folder("Sunday 1.5", ("10 Vocals", 100, 12), ("2 Bass", 100, 12), ("1 Drums", 100, 12)), mixed = Folder("Mixed", ("Bass", 100, 12), ("Drums", 120, 10)),
       many = Folder("Many", Enumerable.Range(1, 14).Select(i => ($"Stem {i}", 100.0, 5.0)).ToArray()), none = Folder("None");
foreach (var p in player.Paths.ToList()) if (p != a) player.Remove(p);
player.Add([set1]); Check("Simple refuses a folder and says why", player.Paths.Count == 1 && player.Status.StartsWith("Switch to Multitrack"), player.Status);
if (!player.Playing) Key(PhysicalKey.Space);
Button("Multitrack"); Check("switching mode keeps playing", player.Multitrack && player.Playing);
player.Add([set1 + Path.DirectorySeparatorChar, mixed, many, none]);
Check("folders load", Until(() => player.Loops.Count == 4 && player.Failed.ContainsKey(none)), $"{player.Loops.Count} ok, {player.Failed.Count} failed: {player.Failed.GetValueOrDefault(none)}");
Click(At(RowOf(set1), 60, 12), 2); Loop L() => player.Current!;
Check("folder plays, natural order, name keeps its dot", player.Playing && L().Name == "Sunday 1.5" && L().Stems!.Names.SequenceEqual(["1 Drums", "2 Bass", "10 Vocals"]), string.Join(", ", L().Stems!.Names));
Check("folder tempo", Math.Abs(L().Detected - 100) < 1, L().Detected);
bool[] H() => Enumerable.Range(0, L().Mix.Length).Select(L().Heard).ToArray();
Shot("8-buttons");
Button("2 Bass"); Check("button mutes one stem", H() is [true, false, true]);
Button("Simple"); Shot("9-simple"); Check("Simple keeps the mix", H() is [true, false, true] && player.Playing);
Button("Multitrack"); Button("Tracks"); Button("2 Bass".Insert(0, "Mute ")); Check("M brings it back", H() is [true, true, true]);
Button("Solo 1 Drums"); Check("solo", H() is [true, false, false]);
Button("Solo 10 Vocals"); Check("two solos", H() is [true, false, true]);
Button("Mute 1 Drums"); Check("solo beats mute", H() is [true, false, true]);
Control Named(string n) => w.GetVisualDescendants().OfType<Control>().First(c => Avalonia.Automation.AutomationProperties.GetName(c) == n);
var vol = Named("1 Drums volume"); Click(At(vol, vol.Bounds.Width / 2, 12)); Check("volume slider", Math.Abs(L().Mix[0].Level - 0.5) < 0.02, L().Mix[0].Level);
Shot("10-tracks");
var waves = w.GetVisualDescendants().OfType<Control>().Where(c => c.GetType().Name == "SeekBar" && c.IsEffectivelyVisible).ToList();
Click(At(waves[1], waves[1].Bounds.Width * 0.5, 26)); Check("click a track to jump", waves.Count == 3 && Math.Abs(player.Position - 6) < 1.5, player.Position);
sound.Level = 0; foreach (var i in new[] { 0, 1, 2 }) player.SetLevel(i, 0); Run(400); sound.Level = 0; Run(700); Check("all faders down is silent", sound.Level < 0.001, sound.Level);
Click(At(RowOf(a), 60, 12)); Click(At(RowOf(set1), 60, 12)); Check("every load starts with all stems on", H().All(x => x) && L().Mix.All(m => m.Level == 1));
sound.Level = 0; Run(800); Check("and sounds", sound.Level > 0.2, sound.Level);

Click(At(RowOf(mixed), 60, 12)); player.Seek(6); Run(50);
void TypeInto(string button, string text) { Button(button); foreach (var c in text) w.KeyTextInput(c.ToString()); Run(30); Key(PhysicalKey.Enter); }
TypeInto("Type the sync tempo", "110"); Check("sync is asked for and the old sound carries on", player.Sync == 110 && player.Playing && player.IsStale(mixed));
Check("synced", Until(() => !player.IsStale(mixed)) && player.Playing && L().Detected == 110 && Bpm() == 110, $"{player.StemTempo(0):0.0} and {player.StemTempo(1):0.0} to {L().Detected}");
Shot("11-synced");
double was = player.StemTempo(1);
Button("Half the tempo of Drums"); Check("one stem's tempo corrected", Until(() => !player.IsStale(mixed)) && Math.Abs(player.StemTempo(1) - was / 2) < 0.01, player.StemTempo(1));
Button("Turn sync off"); Check("sync off", Until(() => !player.IsStale(mixed)) && player.Sync == null && player.Playing);
Click(At(RowOf(many), 60, 12)); Shot("12-many-tracks"); Button("Buttons"); Shot("13-many-buttons");
player.SetNote(many, "Keys starts, drums in at bar 5\nsecond line\nthird line"); w.Height = 690; Run(50); Shot("14-low-window");
var times = w.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "0:05" && t.FontSize == 15); var slower = Named("Slower by 5 BPM");
Check("the times stay clear of the buttons", At(times, 0, times.Bounds.Height).Y <= At(slower, 0, 0).Y, $"{At(times, 0, times.Bounds.Height).Y:0} above {At(slower, 0, 0).Y:0}");
var last = Named("Fade out"); Check("everything fits a low window", At(last, 0, last.Bounds.Height).Y <= w.Bounds.Height, At(last, 0, last.Bounds.Height).Y);
var list2 = Path.Combine(dir, "stems.looplist"); player.SaveList(list2); player.Multitrack = false; player.OpenList(list2);
Check("a list with folders turns Multitrack on", player.Multitrack && player.Paths.Count == 5);


// the edge of the list
var edge = w.GetVisualDescendants().OfType<GridSplitter>().Single(); var halves = (Grid)edge.Parent!; double Side() => halves.ColumnDefinitions[0].ActualWidth;
void Drag(double by) { var p = At(edge, 4, 300); w.MouseDown(p, MouseButton.Left); for (int i = 1; i <= 10; i++) { w.MouseMove(p + new Point(by * i / 10, 0)); Run(10); } w.MouseUp(p + new Point(by, 0), MouseButton.Left); Run(50); }
w.Width = 1200; Run(100); Check("the list starts at 320", Side() == 320, Side());
Drag(130); Check("drag the edge to widen the list", Math.Abs(Side() - 450) < 3, Side());
Drag(600); Check("it stops at half the window", Math.Abs(Side() - 600) < 3, Side()); Shot("14-wide-list");
w.Width = 880; Run(100); Check("a smaller window leaves room for the player", w.Bounds.Width - Side() >= 559, Side()); Shot("15-narrow-window");
Drag(-400); Check("the list never gets too narrow", Side() == 240, Side());

// about
bool About() => w.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Made by Seyi Ogunjuyigbe" && t.IsEffectivelyVisible);
if (!player.Playing) { Key(PhysicalKey.Space); Run(50); }
Check("playing with About closed", player.Playing && !About());
Button("About LoopKing"); Check("About names the author and the loop plays on", About() && player.Playing); Shot("16-about");
Key(PhysicalKey.Space); Check("space still stops", !player.Playing && About());
Button("About LoopKing"); Check("the same button closes it", !About());
Button("About LoopKing"); Click(At(Named("Fade out"), 5, -8)); Check("a click elsewhere closes it", !About());
w.Close();
Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

sealed class TestOutput : IOutput
{
    public event Action? Changed;
    public float Level, Cue; public string? Last, CueOn; public int Starts, Previews;
    List<Device> devices = [];
    CoreSound? source, cue; readonly object gate = new();
    public TestOutput() => new Thread(() =>     // pulls 10 ms at a time, in real time
    {
        var buffer = new float[960]; var other = new float[960]; var sw = Stopwatch.StartNew(); long blocks = 0;
        while (true)
        {
            if (blocks * 10 > sw.ElapsedMilliseconds) { Thread.Sleep(1); continue; }
            blocks++;
            source?.Read(buffer, 0, buffer.Length);
            Level = Math.Max(Level, buffer.Max());
            lock (gate) if (cue != null) { cue.Read(other, 0, other.Length); Cue = Math.Max(Cue, other.Max()); }
        }
    }) { IsBackground = true }.Start();
    public List<Device> Devices() => devices;
    public void Start(string? id, Core core) { Last = id; Starts++; source ??= new CoreSound(core); }
    public bool IsOn(string? id) => Last == id;
    public IDisposable Preview(string? id, Core core, Action lost) { lock (gate) { cue = new CoreSound(core); CueOn = id; Cue = 0; Previews++; } return new End(this); }
    sealed class End(TestOutput o) : IDisposable { public void Dispose() { lock (o.gate) { o.cue = null; o.Previews--; } } }
    public void Fire(List<Device> now) { devices = now; Changed?.Invoke(); }
}
