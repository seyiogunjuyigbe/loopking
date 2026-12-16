using NAudio.Wave;
using NAudio.Wave.SampleProviders;
namespace LoopKing;

public sealed class Loop
{
    public required string Name;
    public required float[] Left, Right;
    public required float[] Peaks;          // waveform outline, 0...1
    public required double Detected;
    public double Original, Target;
    public double Seconds => (double)Left.Length / Core.SampleRate;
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

    public static Loop Decode(string path, Action<double> progress)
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
            // the last quarter is tempo detection and the waveform
            double now = 0.75 * Math.Min(1, file.Position / Math.Max(1.0, file.Length));
            if (now - shown >= 0.01) { shown = now; progress(now); }
        }

        // Trim encoder padding only: near-silence, at most 100 ms per end.
        int limit = rate / 10, start = 0, end = n;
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
        return new Loop { Name = Path.GetFileNameWithoutExtension(path), Left = l, Right = r, Peaks = peaks,
                          Detected = bpm, Original = bpm, Target = bpm };
    }
}
