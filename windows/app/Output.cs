using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
namespace LoopKing;

public sealed record Device(string Id, string Name);

public interface IOutput
{
    /// Raised on any thread when outputs come, go or stop.
    event Action? Changed;
    List<Device> Devices();
    /// Null means the system default. Throws if the output cannot be opened.
    void Start(string? id, Core core);
    /// Already playing there, so there is nothing to restart.
    bool IsOn(string? id);
    /// A second sound, on this output or none. Lost is raised on any thread if the output goes away. Dispose to end it.
    IDisposable Preview(string? id, Core core, Action lost);
}

public sealed class WindowsOutput : IOutput, IMMNotificationClient
{
    readonly MMDeviceEnumerator outputs = new();
    WasapiOut? current;
    string? currentId;
    public event Action? Changed;

    public WindowsOutput() => outputs.RegisterEndpointNotificationCallback(this);

    public List<Device> Devices()
    {
        var list = new List<Device>();
        foreach (var d in outputs.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (d) list.Add(new Device(d.ID, d.FriendlyName));
        return list;
    }

    public void Start(string? id, Core core)
    {
        var old = current;
        current = null;
        try { old?.Dispose(); } catch { }          // it may already be unplugged
        var device = Find(id);
        var next = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
        next.PlaybackStopped += (_, e) => { if (e.Exception != null && current == next) Changed?.Invoke(); };
        next.Init(new SampleToWaveProvider(new CoreSound(core)));
        next.Play();
        current = next;
        currentId = device.ID;
    }
    MMDevice Find(string? id) => id == null ? outputs.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : outputs.GetDevice(id);

    public bool IsOn(string? id)
    {
        try
        {
            if (current?.PlaybackState != PlaybackState.Playing) return false;
            using var device = Find(id);
            return device.ID == currentId;
        }
        catch { return false; }
    }

    public IDisposable Preview(string? id, Core core, Action lost)
    {
        var sound = new WasapiOut(Find(id), AudioClientShareMode.Shared, true, 50);
        try
        {
            sound.PlaybackStopped += (_, e) => { if (e.Exception != null) lost(); };
            sound.Init(new SampleToWaveProvider(new CoreSound(core)));
            sound.Play();
            return sound;
        }
        catch { sound.Dispose(); throw; }
    }

    void IMMNotificationClient.OnDeviceStateChanged(string id, DeviceState state) => Changed?.Invoke();
    void IMMNotificationClient.OnDeviceAdded(string id) => Changed?.Invoke();
    void IMMNotificationClient.OnDeviceRemoved(string id) => Changed?.Invoke();
    void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string id)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia) Changed?.Invoke();
    }
    void IMMNotificationClient.OnPropertyValueChanged(string id, PropertyKey key) { }
}

/// Audio thread: pulls from the core. Allocates nothing once running.
public sealed class CoreSound(Core core) : ISampleProvider
{
    float[] l = new float[8192], r = new float[8192];
    bool raised;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Core.SampleRate, 2);

    public int Read(float[] buffer, int offset, int count)
    {
        if (!raised)
        {
            raised = true;
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            if (OperatingSystem.IsWindows()) { uint task = 0; AvSetMmThreadCharacteristicsW("Pro Audio", ref task); }
        }
        int frames = count / 2;
        if (frames > l.Length) { l = new float[frames]; r = new float[frames]; }
        core.Render(l, r, frames);
        for (int i = 0; i < frames; i++) { buffer[offset + 2 * i] = l[i]; buffer[offset + 2 * i + 1] = r[i]; }
        return count;
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr AvSetMmThreadCharacteristicsW(string name, ref uint index);
}
