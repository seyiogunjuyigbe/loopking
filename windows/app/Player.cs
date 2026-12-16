using System.Text;
using Avalonia.Input;
using Avalonia.Threading;
namespace LoopKing;

/// Mirrors Player in App.swift. Everything here runs on the UI thread except decoding.
public sealed class Player
{
    static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;   // Windows paths
    public readonly List<string> Paths = [];
    public readonly Dictionary<string, string> Notes = new(Same);
    public readonly Dictionary<string, Loop> Loops = new(Same);
    public readonly Dictionary<string, string> Failed = new(Same);
    public string? Selected, Waiting, Reading;      // Waiting: picked while still loading, opens when ready
    public double Fraction;
    public bool Playing;
    public string Status = "";
    public List<Device> Devices = [];
    public string? DeviceId { get; private set; }   // null = system default
    public event Action? Changed;                   // anything but loading progress
    public event Action? Progress;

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
        RestartOutput();
    }

    /// The core keeps its place in the loop.
    void RestartOutput()
    {
        try { output.Start(DeviceId, core); Status = ""; }
        catch (Exception e) { Status = "Audio output failed: " + e.Message; }
        Tell();
    }
    public void ChooseDevice(string? id) { if (id != DeviceId) { DeviceId = id; RestartOutput(); } }

    // MARK: list

    public void Add(IEnumerable<string> files)
    {
        foreach (var f in files)
        {
            if (Directory.Exists(f)) continue;
            if (!Paths.Contains(f, Same)) Paths.Add(f);
            Failed.Remove(f);
        }
        Preload();
        Tell();
    }
    public void Remove(string path)
    {
        Paths.RemoveAll(p => IsSame(p, path));
        Notes.Remove(path);
        if (IsSame(Waiting, path)) Waiting = null;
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
        Paths.Clear(); Notes.Clear(); Waiting = null; Status = "";
        var entries = text.Split('\n').Select(x => x.TrimEnd('\r').Split('\t', 2)).Where(e => e[0] != "").ToList();
        foreach (var e in entries) if (e.Length == 2) Notes[e[0]] = e[1];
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
        bool Unread(string p) => !Loops.ContainsKey(p) && !Failed.ContainsKey(p);
        while ((Waiting != null && Unread(Waiting) ? Waiting : Paths.FirstOrDefault(Unread)) is { } path)
        {
            Reading = path; Fraction = 0;
            Tell();
            Loop? loop = null; string? error = null;
            try
            {
                loop = await Task.Run(() => Decoder.Decode(path, f => Dispatcher.UIThread.Post(() =>
                {
                    if (IsSame(Reading, path)) { Fraction = f; Progress?.Invoke(); }
                })));
            }
            catch (Exception e) { error = e.Message; }
            Reading = null;
            if (Paths.Contains(path, Same))         // the list may have changed while reading
            {
                if (loop != null) Loops[path] = loop; else Failed[path] = error!;
                if (IsSame(Waiting, path)) Open(path, playWhenReady);
            }
            Release();
            Tell();
        }
    }

    // MARK: playing

    /// Click opens, double-click also plays. If the file is still loading this happens when it is ready,
    /// and whatever is playing carries on until then.
    public void Open(string path, bool play)
    {
        Waiting = null;
        if (!Loops.TryGetValue(path, out var loop))
        {
            if (Failed.TryGetValue(path, out var reason)) Status = "Cannot open this file: " + reason;
            else { Status = ""; Waiting = path; playWhenReady = play; }
            Tell();
            return;
        }
        if (!IsSame(path, Selected))
        {
            // every load starts fresh: detected tempo, normal speed, from the top
            foreach (var l in Loops.Values) l.Original = l.Target = l.Detected;
            Status = "";
            Selected = path;
            Release();
            core.Load(loop.Left, loop.Right);
            core.SetTempo(loop.Original, loop.Target);
            if (Playing) core.Play();
        }
        if (play && !Playing) Toggle();
        Tell();
    }

    public void Toggle()
    {
        if (Current == null) { if (Waiting != null) playWhenReady = true; return; }
        Playing = !Playing;
        if (Playing) core.Play();
        else { playWhenReady = false; core.Stop(); }    // stop means stop, also for a loop still loading
        Tell();
    }
    public void Seek(double seconds) => core.Seek((int)(seconds * Core.SampleRate));

    /// Live tempo step. Lands on whole BPM numbers.
    public void Step(double delta)
    {
        if (Current is { } l) SetTarget(Math.Clamp(Math.Round(l.Target + delta, MidpointRounding.AwayFromZero), 40, 240));
    }
    /// Return applies what was typed. Anything out of range leaves the tempo alone.
    public void TypeTempo(string text)
    {
        if (Current == null || text.Trim() == "") return;
        if (double.TryParse(text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint,
                            System.Globalization.CultureInfo.InvariantCulture, out var bpm) && bpm is >= 40 and <= 240)
        {
            Status = "";
            SetTarget(Math.Round(bpm, 1));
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
            case Key.Right: Step(5); break;
            case Key.Left: Step(-5); break;
            default: return false;
        }
        return true;
    }
}
