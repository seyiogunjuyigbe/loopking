using System.Text.RegularExpressions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
namespace LoopKing;

public sealed class Loop
{
    public required string Name;
    public float[] Left = [], Right = [];
    public Stems? Stems;                    // instead of Left and Right
    public Mix[] Mix = [];
    public required int Frames;
    public required float[] Peaks;          // waveform outline, 0...1
    public required double Detected { get; set; }
    public double Original, Target;
    public double Seconds => (double)Frames / Core.SampleRate;

    /// While any stem is soloed, only soloed ones sound.
    public bool Heard(int stem) => Mix.Any(m => m.Solo) ? Mix[stem].Solo : Mix[stem].On;
}

/// How one stem is heard.
public sealed class Mix { public bool On = true, Solo; public double Level = 1; }

/// What was asked of one entry: a corrected tempo, and for stems a tempo to bring them all to.
public sealed class Setup
{
    public double? Tempo, Sync;
    public Dictionary<string, double> Own = [];     // corrected tempo of one stem, by name
    public int Version;
    public Setup Copy() => new() { Tempo = Tempo, Sync = Sync, Own = new(Own), Version = Version };
}

public static class Decoder
{
    static WaveStream Open(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".wav")
        {
            var wav = new WaveFileReader(path);
            if (wav.WaveFormat.Encoding is WaveFormatEncoding.Pcm or WaveFormatEncoding.IeeeFloat) return wav;
            wav.Dispose();                  // Windows reads the unusual kinds
        }
        if (ext is ".aif" or ".aiff") return new AiffFileReader(path);
        return new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true });
    }

    public static readonly string[] Extensions = [".wav", ".mp3", ".m4a", ".aac", ".flac", ".wma", ".aif", ".aiff"];
    static bool HasExtension(string path, params string[] any) => any.Contains(Path.GetExtension(path).ToLowerInvariant());
    /// Only these carry encoder padding. Silence in a WAV is part of the loop.
    static bool Padded(string path) => HasExtension(path, ".mp3", ".m4a", ".aac", ".wma");
    /// "2 Bass" before "10 Keys".
    static string Natural(string name) => Regex.Replace(name.ToLowerInvariant(), "[0-9]+", m => m.Value.PadLeft(12, '0'));

    static (float[] L, float[] R, int Frames) Read(string path, Action<double> progress)
    {
        const int rate = Core.SampleRate;
        using var file = Open(path);
        ISampleProvider source = file.ToSampleProvider();
        int channels = source.WaveFormat.Channels;
        if (source.WaveFormat.SampleRate != rate) source = new WdlResamplingSampleProvider(source, rate);

        var l = new float[(long)(file.TotalTime.TotalSeconds * rate) + rate];
        var r = new float[l.Length];
        var chunk = new float[16384 * channels];
        int n = 0, got;
        double shown = 0;
        while ((got = source.Read(chunk, 0, chunk.Length)) > 0)
        {
            int frames = got / channels;
            if (n + frames > l.Length)      // the stated length was too short
            {
                int size = (int)Math.Min(Array.MaxLength, (long)l.Length * 3 / 2 + frames);
                Array.Resize(ref l, size); Array.Resize(ref r, size);
            }
            for (int i = 0; i < frames; i++, n++)
            {
                l[n] = chunk[i * channels];
                r[n] = channels > 1 ? chunk[i * channels + 1] : l[n];
            }
            double now = Math.Min(1, file.Position / Math.Max(1.0, file.Length));
            if (now - shown >= 0.01) { shown = now; progress(now); }
        }
        return (l, r, n);
    }

    static Loop DecodeFolder(string path, Setup setup, Action<double> progress)
    {
        var files = new DirectoryInfo(path).GetFiles()
            .Where(f => HasExtension(f.Name, Extensions) && (f.Attributes & FileAttributes.Hidden) == 0 && !f.Name.StartsWith('.'))
            .OrderBy(f => Natural(f.Name), StringComparer.Ordinal).ToArray();
        if (files.Length == 0) throw new InvalidDataException("no audio files in this folder");
        if (files.Length > Stems.Most) throw new InvalidDataException($"more than {Stems.Most} stems");
        var stems = new Stems(files.Select(f => Path.GetFileNameWithoutExtension(f.Name)).ToArray());
        double reading = setup.Sync == null ? 0.9 : 0.3;
        for (int i = 0; i < files.Length; i++)
        {
            try
            {
                var (l, r, n) = Read(files[i].FullName, f => progress(reading * (i + f) / files.Length));
                if (!stems.Add(l, r, n)) throw new InvalidDataException("empty file");
            }
            catch (Exception e) { throw new InvalidDataException($"{files[i].Name}: {e.Message}"); }
        }
        var own = stems.Names.Select(n => setup.Own.GetValueOrDefault(n)).ToArray();
        if (!stems.Finish(files.All(f => Padded(f.Name)), setup.Sync ?? 0, own, f => progress(reading + (1 - reading) * f)))
            throw new InvalidDataException("shorter than one second");
        var peaks = stems.MixPeaks(600);
        stems.Peaks = files.Select((_, i) => stems.StemPeaks(i, 600)).ToArray();
        float top = Math.Max(stems.Peaks.Max(p => p.Max()), 0.001f);
        foreach (var p in stems.Peaks) for (int k = 0; k < p.Length; k++) p[k] /= top;
        double bpm = setup.Sync ?? setup.Tempo ?? stems.Bpm;
        return new Loop { Name = new DirectoryInfo(path).Name, Stems = stems, Mix = files.Select(_ => new Mix()).ToArray(),
                          Frames = stems.Frames, Peaks = peaks, Detected = bpm, Original = bpm, Target = bpm };
    }

    public static Loop Decode(string path, Setup setup, Action<double> progress)
    {
        if (Directory.Exists(path)) return DecodeFolder(path, setup, progress);
        const int rate = Core.SampleRate;
        // the last quarter is tempo detection and the waveform
        var (l, r, n) = Read(path, f => progress(0.75 * f));

        // Trim encoder padding only: near-silence, at most 100 ms per end.
        int limit = Padded(path) ? rate / 10 : 0, start = 0, end = n;
        bool Quiet(int i) => Math.Abs(l[i]) < 0.001f && Math.Abs(r[i]) < 0.001f;
        while (start < Math.Min(limit, n) && Quiet(start)) start++;
        while (n - end < limit && end > start && Quiet(end - 1)) end--;
        if (end - start < rate) throw new InvalidDataException("shorter than one second");
        l = l[start..end]; r = r[start..end];

        double bpm = Core.DetectBpm(l, r);
        if (bpm <= 0) bpm = 100;
        // loudest sample in each of 600 slices, for the waveform
        var peaks = new float[600];
        for (int k = 0; k < 600; k++)
            for (int i = (int)((long)k * l.Length / 600), to = (int)((k + 1L) * l.Length / 600); i < to; i++)
                peaks[k] = Math.Max(peaks[k], Math.Max(Math.Abs(l[i]), Math.Abs(r[i])));
        float loudest = Math.Max(peaks.Max(), 0.001f);
        for (int k = 0; k < 600; k++) peaks[k] /= loudest;
        return new Loop { Name = Path.GetFileNameWithoutExtension(path), Left = l, Right = r, Frames = l.Length, Peaks = peaks,
                          Detected = bpm, Original = bpm, Target = bpm };
    }
}
