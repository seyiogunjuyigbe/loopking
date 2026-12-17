using System.Runtime.InteropServices;
namespace LoopKing;

/// The same audio core as the Mac app (core.h).
public sealed unsafe class Core : IDisposable
{
    const string Lib = "loopcore";
    [DllImport(Lib)] static extern IntPtr lp_create(int sampleRate);
    [DllImport(Lib)] static extern void lp_destroy(IntPtr c);
    [DllImport(Lib)] static extern void lp_load(IntPtr c, float* left, float* right, CLong frames);
    [DllImport(Lib)] static extern void lp_set_tempo(IntPtr c, double original, double target);
    [DllImport(Lib)] static extern void lp_load_stems(IntPtr c, IntPtr stems);
    [DllImport(Lib)] static extern void lp_set_stem(IntPtr c, int stem, float level);
    [DllImport(Lib)] static extern void lp_set_click(IntPtr c, int perBeat, int perBar);
    [DllImport(Lib)] static extern void lp_set_fades(IntPtr c, double fadeIn, double fadeOut);
    [DllImport(Lib)] static extern void lp_resume(IntPtr c);
    [DllImport(Lib)] static extern int lp_is_sounding(IntPtr c);
    [DllImport(Lib)] static extern void lp_play(IntPtr c);
    [DllImport(Lib)] static extern void lp_stop(IntPtr c);
    [DllImport(Lib)] static extern void lp_pause(IntPtr c);
    [DllImport(Lib)] static extern void lp_seek(IntPtr c, CLong frame);
    [DllImport(Lib)] static extern CLong lp_position(IntPtr c);
    [DllImport(Lib)] static extern void lp_render(IntPtr c, float* left, float* right, int frames);
    [DllImport(Lib)] static extern double lp_detect_bpm(float* left, float* right, CLong frames, int sampleRate);

    public const int SampleRate = 48000;
    readonly IntPtr core = lp_create(SampleRate);

    bool gone;
    /// Only once nothing plays it any more.
    public void Dispose() { if (!gone) { gone = true; lp_destroy(core); } }

    public void Load(float[] l, float[] r) { fixed (float* a = l, b = r) lp_load(core, a, b, new CLong(l.Length)); }
    public void Load(Stems s) { lp_load_stems(core, s.Raw); GC.KeepAlive(s); }
    public void SetStem(int stem, double level) => lp_set_stem(core, stem, (float)level);
    public void SetClick(int perBeat, int perBar) => lp_set_click(core, perBeat, perBar);
    public void SetFades(double fadeIn, double fadeOut) => lp_set_fades(core, fadeIn, fadeOut);
    /// Plays without fading in.
    public void Resume() => lp_resume(core);
    /// Playing or still fading out.
    public bool Sounding => lp_is_sounding(core) != 0;
    public void SetTempo(double original, double target) => lp_set_tempo(core, original, target);
    public void Play() => lp_play(core);
    public void Stop() => lp_stop(core);
    /// Cuts at once and keeps its place. Resume carries on from there.
    public void Pause() => lp_pause(core);
    public void Seek(int frame) => lp_seek(core, new CLong(frame));
    public long Position => lp_position(core).Value;
    public void Render(float[] l, float[] r, int frames) { fixed (float* a = l, b = r) lp_render(core, a, b, frames); }
    public static double DetectBpm(float[] l, float[] r)
    {
        fixed (float* a = l, b = r) return lp_detect_bpm(a, b, new CLong(l.Length), SampleRate);
    }
}

/// A folder of files that play as one loop. The audio itself lives in the core.
public sealed unsafe class Stems
{
    const string Lib = "loopcore";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Report(IntPtr context, double fraction);
    [DllImport(Lib)] static extern IntPtr lp_stems_create(int sampleRate);
    [DllImport(Lib)] static extern void lp_stems_destroy(IntPtr s);
    [DllImport(Lib)] static extern int lp_stems_add(IntPtr s, float* left, float* right, CLong frames);
    [DllImport(Lib)] static extern int lp_stems_finish(IntPtr s, int trim, double sync, double* own, Report progress, IntPtr context);
    [DllImport(Lib)] static extern CLong lp_stems_frames(IntPtr s);
    [DllImport(Lib)] static extern double lp_stems_bpm(IntPtr s);
    [DllImport(Lib)] static extern double lp_stems_own_bpm(IntPtr s, int stem);
    [DllImport(Lib)] static extern int lp_stems_uneven(IntPtr s);
    [DllImport(Lib)] static extern void lp_stems_peaks(IntPtr s, float* peaks, int count);
    [DllImport(Lib)] static extern void lp_stems_stem_peaks(IntPtr s, int stem, float* peaks, int count);

    public const int Most = 32;
    internal readonly IntPtr Raw = lp_stems_create(Core.SampleRate);
    public readonly string[] Names;
    public float[][] Peaks = [];            // one waveform per stem, on a common scale
    public Stems(string[] names) => Names = names;
    ~Stems() => lp_stems_destroy(Raw);

    public bool Add(float[] l, float[] r, int frames) { fixed (float* a = l, b = r) return lp_stems_add(Raw, a, b, new CLong(frames)) != 0; }
    public bool Finish(bool trim, double sync, double[] own, Action<double> progress)
    {
        double last = 0;
        Report report = (_, f) => { if (f - last >= 0.01) { last = f; progress(f); } };
        int fine;
        fixed (double* o = own) fine = lp_stems_finish(Raw, trim ? 1 : 0, sync, o, report, 0);
        GC.KeepAlive(report);
        return fine != 0;
    }
    public int Frames => (int)lp_stems_frames(Raw).Value;
    public double Bpm => lp_stems_bpm(Raw);
    public double OwnBpm(int stem) => lp_stems_own_bpm(Raw, stem);
    public bool Uneven => lp_stems_uneven(Raw) != 0;
    public float[] MixPeaks(int count) { var p = new float[count]; fixed (float* a = p) lp_stems_peaks(Raw, a, count); return p; }
    public float[] StemPeaks(int stem, int count) { var p = new float[count]; fixed (float* a = p) lp_stems_stem_peaks(Raw, stem, a, count); return p; }
}
