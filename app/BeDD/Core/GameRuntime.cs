namespace BeDD.Core;

// Target runtime backend for launching and preparing Minecraft instances.
// Currently Windows GDK (LeviLauncher clones) is implemented; this seam keeps launch
// orchestration decoupled so future backends (e.g. Android VM preview) can plug in cleanly.
public enum GamePlatform
{
    WindowsGdk,
}

public interface IGameRuntime
{
    GamePlatform Platform { get; }
    string Name { get; }
    InstanceInfo EnsureInstance(CloneOptions options);
    ModDeploy.EnsureResult EnsureMod(InstanceInfo instance, Action<string>? warn = null);
    LaunchResult Launch(LaunchOptions options, Action<string>? notice = null);
}

public sealed class WindowsGdkRuntime : IGameRuntime
{
    public static WindowsGdkRuntime Shared { get; } = new();

    public GamePlatform Platform => GamePlatform.WindowsGdk;
    public string Name => "windows-gdk";

    public InstanceInfo EnsureInstance(CloneOptions options) => InstanceStore.EnsureClone(options);

    public ModDeploy.EnsureResult EnsureMod(InstanceInfo instance, Action<string>? warn = null) =>
        ModDeploy.EnsureCurrent(instance, warn);

    public LaunchResult Launch(LaunchOptions options, Action<string>? notice = null) =>
        Launcher.Launch(options, notice);
}
