using System.Diagnostics;
using System.Text;
using Avalonia.Input;
using Avalonia.Threading;
namespace LoopKing;

/// A time signature. In 6/8 and 12/8 the tempo counts dotted quarters, so three clicks make a beat.
public sealed record Meter(string Name, int PerBeat, int PerBar)
{
    public static readonly Meter Common = new("4/4", 1, 4);
    public static readonly Meter[] All = [new("2/4", 1, 2), new("3/4", 1, 3), Common, new("5/4", 1, 5), new("6/8", 3, 6), new("7/8", 2, 7), new("12/8", 3, 12)];
}

/// Mirrors Player in App.swift. Everything here runs on the UI thread except decoding.
public sealed class Player
{
    static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;   // Windows paths
    public readonly List<string> Paths = [];
    public readonly Dictionary<string, string> Notes = new(Same);
    public readonly Dictionary<string, Loop> Loops = new(Same);
    public readonly Dictionary<string, string> Failed = new(Same);
    public string? Selected, Waiting, Reading;      // Waiting: picked while still loading, opens when ready
    public string? Next;                            // clicked while another loop plays: opens when that one stops
    public double Fraction;
    public bool Playing;
    public bool Paused;                             // holding its place: play carries on from there
    public string Status = "";
    public List<Device> Devices = [];
    public string? DeviceId { get; private set; }   // null = system default
    public event Action? Changed;                   // anything but loading progress
    public event Action? Progress;

    public const double FadeSeconds = 3;
    readonly Dictionary<string, Setup> setups = new(Same);      // by path, forgotten on quit
    readonly Dictionary<string, Meter> meters = new(Same);
    readonly HashSet<string> stale = new(Same);                 // to be read again with a new setup
    DateTime? switchBy;                                         // set while the old loop fades out before the next one
    List<double> taps = [];
    bool multitrack, tracks, fadeIn, fadeOut, metronome, autoplay;

    public bool Multitrack { get => multitrack; set { multitrack = value; Tell(); } }
    public bool Tracks { get => tracks; set { tracks = value; Tell(); } }       // rows with waveforms instead of buttons
    public bool FadeIn { get => fadeIn; set { fadeIn = value; SetFades(); } }
    public bool FadeOut { get => fadeOut; set { fadeOut = value; SetFades(); } }
    void SetFades() { core.SetFades(fadeIn ? FadeSeconds : 0, fadeOut ? FadeSeconds : 0); Tell(); }
    public bool Metronome { get => metronome; set { metronome = value; SendClick(); Tell(); } }
    public Meter Meter
    {
        get => Selected != null ? meters.GetValueOrDefault(Selected, Meter.Common) : Meter.Common;
        set { if (Selected != null) { meters[Selected] = value; SendClick(); Tell(); } }
    }
    void SendClick() => core.SetClick(Meter.PerBeat, metronome ? Meter.PerBar : 0);
    public double? Dragging;                        // seconds, while the waveform is being dragged
    public bool Sounding => core.Sounding;
    public bool IsStale(string path) => stale.Contains(path);

    readonly Core core = new();
    readonly IOutput output;
    bool playWhenReady, refreshing;

    public Player(IOutput output)
    {
        this.output = output;
        output.Changed += () => Dispatcher.UIThread.Post(OutputsChanged);
        ReadDevices();
        RestartOutput();
    }

    public Loop? Current => Selected != null ? Loops.GetValueOrDefault(Selected) : null;
    public double Position => (double)core.Position / Core.SampleRate;
    public static bool IsSame(string? a, string? b) => a != null && Same.Equals(a, b);
    void Tell() => Changed?.Invoke();

    // MARK: output

    void ReadDevices() { try { Devices = output.Devices(); } catch { Devices = []; } }

    /// Windows sends several notices per change; act once, after they settle.
    async void OutputsChanged()
    {
        if (refreshing) return;
        refreshing = true;
        await Task.Delay(300);
        refreshing = false;
        ReadDevices();
        if (DeviceId != null && Devices.All(d => d.Id != DeviceId)) DeviceId = null;    // unplugged
        if (PreviewId is { Length: > 0 } p && Devices.All(d => d.Id != p)) ChoosePreview(null);
        if (output.IsOn(DeviceId)) Tell();      // plugging in headphones must not interrupt the loop
        else RestartOutput();
    }

    /// The core keeps its place in the loop.
    void RestartOutput()
    {
        if (PreviewId == "") StopPreview();
        try { output.Start(DeviceId, core); Status = ""; }
        catch (Exception e) { Status = "Audio output failed: " + e.Message; }
        Tell();
    }
    public void ChooseDevice(string? id) { if (id != DeviceId) { DeviceId = id; RestartOutput(); } }

    // MARK: preview. One loop on an output of its own, for a listen before it goes live.

    public string? PreviewId { get; private set; }  // null = off, "" = same as the output
    public string? Previewing { get; private set; }
    (Core Core, IDisposable Sound)? preview;

    public void ChoosePreview(string? id) { if (id != PreviewId) { StopPreview(); PreviewId = id; Tell(); } }
    public void TogglePreview(string path)
    {
        bool stopping = IsSame(Previewing, path);
        StopPreview();
        if (!stopping && PreviewId != null && Loops.TryGetValue(path, out var loop))
        {
            var c = new Core();
            try
            {
                if (loop.Stems != null) c.Load(loop.Stems); else c.Load(loop.Left, loop.Right);
                c.SetTempo(loop.Original, loop.Target);
                c.Play();
                // this output or none: a preview must never turn up in the PA by itself
                var sound = output.Preview(PreviewId == "" ? DeviceId : PreviewId, c, () => Dispatcher.UIThread.Post(() => { if (preview?.Core == c) { StopPreview(); Tell(); } }));
                preview = (c, sound);
                Previewing = path;
                Status = "";
            }
            catch (Exception e) { c.Dispose(); Status = "Preview failed: " + e.Message; }
        }
        Tell();
    }
    /// Ends without a click, then lets go of the audio.
    async void StopPreview()
    {
        if (preview is not { } old) return;
        preview = null; Previewing = null;
        old.Core.Pause();
        await Task.Delay(150);
        try { old.Sound.Dispose(); } catch { }      // it may already be unplugged
        old.Core.Dispose();
    }
    public double PreviewPosition => preview is { } p ? (double)p.Core.Position / Core.SampleRate : 0;

    // MARK: list

    public void Add(IEnumerable<string> files)
    {
        foreach (var f in files.Select(Path.TrimEndingDirectorySeparator))
        {
            if (!multitrack && Directory.Exists(f)) { Status = "Switch to Multitrack to add a folder of stems"; continue; }
            if (!Paths.Contains(f, Same)) Paths.Add(f);
            Failed.Remove(f);
        }
        Preload();
        Tell();
    }
    public void Remove(string path)
    {
        Paths.RemoveAll(p => IsSame(p, path));
        Notes.Remove(path); setups.Remove(path); meters.Remove(path); stale.Remove(path);
        if (IsSame(Waiting, path)) Waiting = null;
        if (IsSame(Next, path)) Next = null;
        if (IsSame(Previewing, path)) StopPreview();
        Release();
        Tell();
    }
    public void Move(int from, int to)
    {
        var p = Paths[from];
        Paths.RemoveAt(from);
        Paths.Insert(to, p);
        Tell();
    }
    public void SetNote(string path, string note) { Notes[path] = note; Tell(); }

    /// One file per line: location, then a tab and the note if there is one.
    public string ListText() => string.Join("\n", Paths.Select(p =>
    {
        var note = Notes.GetValueOrDefault(p, "").Replace('\t', ' ').Replace("\r", "").Replace('\n', ' ');
        return note == "" ? p : p + "\t" + note;
    }));
    public void SaveList(string file)
    {
        try { File.WriteAllText(file, ListText(), new UTF8Encoding(false)); Status = ""; }
        catch (Exception e) { Status = "Could not save the list: " + e.Message; }
        Tell();
    }
    public void OpenList(string file)
    {
        string text;
        try
        {
            if (!file.EndsWith(".looplist", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            text = File.ReadAllText(file);
        }
        catch { Status = "That is not a saved list"; Tell(); return; }
        Paths.Clear(); Notes.Clear(); setups.Clear(); meters.Clear(); stale.Clear(); Waiting = Next = null; Status = ""; StopPreview();
        var entries = text.Split('\n').Select(x => x.TrimEnd('\r').Split('\t', 2)).Where(e => e[0] != "").ToList();
        foreach (var e in entries) if (e.Length == 2) Notes[e[0]] = e[1];
        if (entries.Any(e => Directory.Exists(e[0]))) multitrack = true;
        Add(entries.Select(e => e[0]));
    }

    // MARK: loading

    /// Holds audio only for the files in the list, plus whatever is loaded in the player.
    void Release()
    {
        foreach (var k in Loops.Keys.Where(k => !Paths.Contains(k, Same) && !IsSame(k, Selected)).ToList()) Loops.Remove(k);
    }

    /// Reads the listed files in the background, one at a time. A file picked before it is ready goes next.
    async void Preload()
    {
        Release();
        if (Reading != null) return;
        bool Unread(string p) => (!Loops.ContainsKey(p) && !Failed.ContainsKey(p)) || stale.Contains(p);
        while ((Waiting != null && Unread(Waiting) ? Waiting : Selected != null && stale.Contains(Selected) ? Selected : Next != null && Unread(Next) ? Next : Paths.FirstOrDefault(Unread)) is { } path)
        {
            Reading = path; Fraction = 0;
            Tell();
            Loop? loop = null; string? error = null;
            var setup = setups.GetValueOrDefault(path)?.Copy() ?? new();
            try
            {
                loop = await Task.Run(() => Decoder.Decode(path, setup, f => Dispatcher.UIThread.Post(() =>
                {
                    if (IsSame(Reading, path)) { Fraction = f; Progress?.Invoke(); }
                })));
            }
            catch (Exception e) { error = e.Message; }
            Reading = null;
            if (Paths.Contains(path, Same))         // the list may have changed while reading
            {
                if (setup.Version == (setups.GetValueOrDefault(path)?.Version ?? 0)) stale.Remove(path);
                var old = Loops.GetValueOrDefault(path);
                if (loop != null) { if (old != null) Replace(old, loop, path); else Loops[path] = loop; }
                else if (old != null) { stale.Remove(path); Status = "Could not read it again: " + error; }
                else Failed[path] = error!;
                if (IsSame(Waiting, path)) Go(path, playWhenReady);
                if (IsSame(Next, path) && Failed.ContainsKey(path)) Next = null;
            }
            Release();
            Tell();
        }
    }

    /// Same loop with a new setup: keeps its place, its mix and, if the tempo is the same, its speed.
    void Replace(Loop old, Loop loop, string path)
    {
        if (old.Mix.Length == loop.Mix.Length) loop.Mix = old.Mix;
        if (loop.Detected == old.Detected) loop.Target = old.Target;
        Loops[path] = loop;
        if (!IsSame(path, Selected)) return;
        double place = (double)core.Position / old.Frames;
        Load(loop);
        core.Seek((int)(place * loop.Frames));
        if (Playing && switchBy == null) core.Resume();
    }
    void Load(Loop loop)
    {
        if (loop.Stems != null) core.Load(loop.Stems); else core.Load(loop.Left, loop.Right);
        SendMix(loop);
        SendClick();
        core.SetTempo(loop.Original, loop.Target);
    }
    /// The slider is squared so that half way sounds about half as loud.
    void SendMix(Loop loop)
    {
        for (int i = 0; i < loop.Mix.Length; i++) core.SetStem(i, loop.Heard(i) ? loop.Mix[i].Level * loop.Mix[i].Level : 0);
    }

    // MARK: playing

    /// A click on a loop also starts it.
    public bool Autoplay { get => autoplay; set { autoplay = value; Tell(); } }

    /// Click gets a loop ready at 0:00, double-click (or Autoplay) also plays it.
    /// While another loop plays, a click only lines it up: the music carries on.
    public void Open(string path, bool play)
    {
        if (play || !Playing || IsSame(path, Selected) || IsSame(path, Waiting)) { Go(path, play || (IsSame(path, Waiting) && playWhenReady)); return; }
        if (Failed.TryGetValue(path, out var reason)) Status = "Cannot open this file: " + reason;
        else { Status = ""; Next = path; }
        Tell();
    }

    /// If the file is still loading this happens when it is ready, and whatever is playing carries on until then.
    void Go(string path, bool play)
    {
        Waiting = Next = null;
        if (!Loops.TryGetValue(path, out var loop))
        {
            if (Failed.TryGetValue(path, out var reason)) Status = "Cannot open this file: " + reason;
            else { Status = ""; Waiting = path; playWhenReady = play; }
            Tell();
            return;
        }
        if (IsSame(path, Selected))
        {
            if (switchBy != null) { switchBy = null; if (Playing) core.Resume(); }      // changed your mind: stay
            if (Paused) { Paused = false; Seek(0); }
        }
        else if (switchBy != null || (fadeOut && Selected != null && core.Sounding))
        {
            Waiting = path; playWhenReady = play;
            if (!play) Playing = false;
            if (switchBy == null) { switchBy = DateTime.UtcNow.AddSeconds(FadeSeconds + 1); core.Stop(); }
            Tell();
            return;
        }
        else { if (!play) Playing = false; Select(path, loop); }
        if (play && !Playing) Toggle();
        Tell();
    }

    /// Call often. Once the old loop has faded out, the one that was picked can start.
    public void FinishSwitch()
    {
        if (switchBy is not { } by || (core.Sounding && DateTime.UtcNow < by)) return;
        switchBy = null;
        if (Waiting == null) Playing = false;
        else if (Loops.TryGetValue(Waiting, out var loop))      // otherwise it opens when it has loaded
        {
            var path = Waiting;
            Waiting = null;
            Select(path, loop);
            if (playWhenReady && !Playing) Toggle();
        }
        Tell();
    }

    void Select(string path, Loop loop)
    {
        // every load starts fresh: detected tempo, normal speed, from the top, all stems on
        foreach (var l in Loops.Values) { l.Original = l.Target = l.Detected; l.Mix = l.Mix.Select(_ => new Mix()).ToArray(); }
        Status = "";
        Paused = false;
        if (IsSame(Previewing, path)) StopPreview();        // it is live now
        Selected = path;
        Release();
        Load(loop);
        if (Playing) core.Play();
    }

    public void Toggle()
    {
        if (Current == null) { if (Waiting != null) playWhenReady = true; return; }
        var after = Playing ? Next : null;
        Next = null;
        if (after != null && Loops.ContainsKey(after)) { Go(after, false); return; }
        Playing = !Playing;
        playWhenReady = Playing;            // also for a loop still loading or waiting for a fade
        if (switchBy == null) { if (!Playing) core.Stop(); else if (Paused) core.Resume(); else core.Play(); }
        Paused = false;
        if (after != null) Waiting = after;     // still loading
        Tell();
    }

    /// Holds the place in the loop. Again, or play, carries on from there.
    public void Pause()
    {
        if (!Playing || switchBy != null) { if (Paused) Toggle(); return; }
        Playing = playWhenReady = false;
        Paused = true;
        core.Pause();
        Tell();
    }
    public void Seek(double seconds) => core.Seek((int)(seconds * Core.SampleRate));

    /// Live tempo step. Lands on whole BPM numbers.
    public void Step(double delta)
    {
        if (Current is { } l) SetTarget(Math.Clamp(Math.Round(l.Target + delta, MidpointRounding.AwayFromZero), 40, 240));
    }
    /// Sets the tempo from the third tap on. A pause of two seconds starts a new count.
    public void Tap(double seconds)
    {
        if (taps.Count > 0 && (seconds - taps[^1] > 2 || seconds <= taps[^1])) taps = [];
        taps = [.. taps.TakeLast(7), seconds];
        if (taps.Count > 2 && Current != null)
            SetTarget(Math.Clamp(Math.Round(60 * (taps.Count - 1) / (seconds - taps[0]), MidpointRounding.AwayFromZero), 40, 240));
    }
    public void TapNow() => Tap(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    public void TypeTempo(string text) => Typed(text, SetTarget);
    /// Return applies what was typed. Anything out of range leaves the tempo alone.
    public void Typed(string text, Action<double> set)
    {
        if (Current == null || text.Trim() == "") return;
        if (double.TryParse(text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint,
                            System.Globalization.CultureInfo.InvariantCulture, out var bpm) && bpm is >= 40 and <= 240)
        {
            Status = "";
            set(Math.Round(bpm, 1));
        }
        else { Status = "Type a tempo from 40 to 240"; Tell(); }
    }
    public void ResetTempo() { if (Current is { } l) SetTarget(l.Original); }
    void SetTarget(double bpm)
    {
        Current!.Target = bpm;
        core.SetTempo(Current.Original, bpm);
        Tell();
    }

    // MARK: Multitrack

    void Remix(Action<Mix[]> change)
    {
        if (Current is not { } l) return;
        change(l.Mix);
        SendMix(l);
        Tell();
    }
    /// Turns this stem on or off as heard and leaves the rest alone, so a solo becomes plain mutes first.
    public void ToggleStem(int i) => Remix(mix =>
    {
        var heard = mix.Select((_, k) => Current!.Heard(k)).ToArray();
        for (int k = 0; k < mix.Length; k++) { mix[k].On = heard[k]; mix[k].Solo = false; }
        mix[i].On = !mix[i].On;
    });
    public void Mute(int i) => Remix(m => m[i].On = !m[i].On);
    public void Solo(int i) => Remix(m => m[i].Solo = !m[i].Solo);
    public void SetLevel(int i, double level) => Remix(m => m[i].Level = Math.Clamp(level, 0, 1));

    Setup SetupOf(string path) => setups.TryGetValue(path, out var s) ? s : setups[path] = new();
    /// The tempo was misread. The sound does not change, only the numbers.
    public void Correct(double bpm)
    {
        if (Current is not { } l || bpm is < 30 or > 300) return;
        SetupOf(Selected!).Tempo = bpm;
        double target = l.Target * bpm / l.Original;
        l.Original = l.Detected = bpm;
        SetTarget(target);
    }
    public void CorrectStem(int i, double bpm)
    {
        if (Current?.Stems is { } s && bpm is >= 30 and <= 300) SetUp(x => x.Own[s.Names[i]] = bpm);
    }
    public double StemTempo(int i) => Current?.Stems is not { } s ? 0
        : setups.GetValueOrDefault(Selected!)?.Own.TryGetValue(s.Names[i], out var own) == true ? own : s.OwnBpm(i);
    public double? Sync { get => Selected != null ? setups.GetValueOrDefault(Selected)?.Sync : null; set => SetUp(x => x.Sync = value); }
    /// Stretches the stems again in the background. What is playing carries on until that is ready.
    void SetUp(Action<Setup> change)
    {
        if (Current?.Stems == null || !Paths.Contains(Selected!, Same)) return;
        var setup = SetupOf(Selected!);
        change(setup);
        setup.Version++;
        stale.Add(Selected!);
        Preload();
        Tell();
    }

    /// Arrow keys and space, so a page-turner pedal works. Plus and minus need no shift.
    public bool Press(Key key, string? symbol = null)
    {
        // by symbol first: the keys sit elsewhere on other layouts
        if (symbol is "=" or "+") { Step(1); return true; }
        if (symbol is "-" or "_") { Step(-1); return true; }
        switch (key)
        {
            case Key.Space: Toggle(); break;
            case Key.Up or Key.OemPlus or Key.Add: Step(1); break;
            case Key.Down or Key.OemMinus or Key.Subtract: Step(-1); break;
            case Key.T: TapNow(); break;
            case Key.P: Pause(); break;
            case Key.Right: Step(5); break;
            case Key.Left: Step(-5); break;
            default: return false;
        }
        return true;
    }
}
