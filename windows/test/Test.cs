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
    try { var l = Decoder.Decode(extra, _ => { }); Check("decode " + Path.GetFileName(extra), l.Left.Max() > 0.1 && l.Seconds > 20, $"{l.Seconds:0.00} s, {l.Detected:0.0} BPM, {sw.ElapsedMilliseconds} ms"); }
    catch (Exception e) { Check("decode " + Path.GetFileName(extra), false, e.Message); }
}

AppBuilder.Configure<App>().UseSkia().WithInterFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
var sound = new TestOutput();
var player = new Player(sound);
var w = new MainWindow(player);
w.Show();

void Run(double ms) { var sw = Stopwatch.StartNew(); do { Dispatcher.UIThread.RunJobs(); Thread.Sleep(2); } while (sw.ElapsedMilliseconds < ms); }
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

Click(At(RowOf(a), 60, 12)); Check("click switches, keeps playing, at original speed", player.Selected == a && player.Playing && Bpm() == player.Current!.Detected);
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

w.Close();
Console.WriteLine(failures == 0 ? "ALL OK" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

sealed class TestOutput : IOutput
{
    public event Action? Changed;
    public float Level; public string? Last;
    List<Device> devices = [];
    CoreSound? source;
    public TestOutput() => new Thread(() =>     // pulls 10 ms at a time, in real time
    {
        var buffer = new float[960]; var sw = Stopwatch.StartNew(); long blocks = 0;
        while (true)
        {
            if (blocks * 10 > sw.ElapsedMilliseconds) { Thread.Sleep(1); continue; }
            blocks++;
            source?.Read(buffer, 0, buffer.Length);
            Level = Math.Max(Level, buffer.Max());
        }
    }) { IsBackground = true }.Start();
    public List<Device> Devices() => devices;
    public void Start(string? id, Core core) { Last = id; source ??= new CoreSound(core); }
    public void Fire(List<Device> now) { devices = now; Changed?.Invoke(); }
}
