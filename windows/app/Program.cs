using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
namespace LoopKing;

public sealed class App : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        var fluent = new FluentTheme();
        fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Look.Hot };
        Styles.Add(fluent);
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(new Player(OperatingSystem.IsWindows() ? new WindowsOutput() : new NoOutput()));
        base.OnFrameworkInitializationCompleted();
    }
}

/// Lets the screen run on other systems while developing. Makes no sound.
public sealed class NoOutput : IOutput
{
    public bool IsOn(string? id) => true;
    public IDisposable Preview(string? id, Core core, Action lost) => throw new NotSupportedException("no sound here");
    public event Action? Changed { add { } remove { } }
    public List<Device> Devices() => [];
    public void Start(string? id, Core core) { }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}
