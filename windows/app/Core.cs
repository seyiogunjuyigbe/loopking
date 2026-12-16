using System.Runtime.InteropServices;
namespace LoopKing;

/// The same audio core as the Mac app (core.h).
public sealed unsafe class Core
{
    const string Lib = "loopcore";
    [DllImport(Lib)] static extern IntPtr lp_create(int sampleRate);
    [DllImport(Lib)] static extern void lp_load(IntPtr c, float* left, float* right, CLong frames);
    [DllImport(Lib)] static extern void lp_set_tempo(IntPtr c, double original, double target);
    [DllImport(Lib)] static extern void lp_play(IntPtr c);
    [DllImport(Lib)] static extern void lp_stop(IntPtr c);
    [DllImport(Lib)] static extern void lp_seek(IntPtr c, CLong frame);
    [DllImport(Lib)] static extern CLong lp_position(IntPtr c);
    [DllImport(Lib)] static extern void lp_render(IntPtr c, float* left, float* right, int frames);
    [DllImport(Lib)] static extern double lp_detect_bpm(float* left, float* right, CLong frames, int sampleRate);

    public const int SampleRate = 48000;
    readonly IntPtr core = lp_create(SampleRate);

    public void Load(float[] l, float[] r) { fixed (float* a = l, b = r) lp_load(core, a, b, new CLong(l.Length)); }
    public void SetTempo(double original, double target) => lp_set_tempo(core, original, target);
    public void Play() => lp_play(core);
    public void Stop() => lp_stop(core);
    public void Seek(int frame) => lp_seek(core, new CLong(frame));
    public long Position => lp_position(core).Value;
    public void Render(float[] l, float[] r, int frames) { fixed (float* a = l, b = r) lp_render(core, a, b, frames); }
    public static double DetectBpm(float[] l, float[] r)
    {
        fixed (float* a = l, b = r) return lp_detect_bpm(a, b, new CLong(l.Length), SampleRate);
    }
}
