using System;
using Dalamud.Game.Command;
using Dalamud.Game.Config;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Interface.Windowing;
using AnalogKeyboardMovement.Movement;
using AnalogKeyboardMovement.Windows;

namespace AnalogKeyboardMovement;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;

    // Loading the plugin in Dalamud is the only on/off switch. Whenever movement is not running
    // (the Wooting SDK service is not ready yet, or an error stopped it), start is retried this often.
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private DateTime nextRetry = DateTime.MinValue;

    private const string CommandName = "/analogmovement";

    public Configuration Configuration { get; }
    public AnalogMovementController Movement { get; }

    private readonly WindowSystem windowSystem = new("AnalogKeyboardMovement");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        var pluginDirectory = PluginInterface.AssemblyLocation.Directory?.FullName
                              ?? throw new InvalidOperationException("Could not locate the plugin directory.");

        Movement = new AnalogMovementController(GameInteropProvider, ClientState, Log, Configuration, pluginDirectory);
        mainWindow = new MainWindow(this);
        windowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open Analog Keyboard Movement settings."
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        Movement.TryEnable(Configuration.WootingSdkLibraryPath);
        nextRetry = DateTime.UtcNow + RetryInterval;
        Framework.Update += OnFrameworkUpdate;

        Log.Information($"Loaded {PluginInterface.Manifest.Name}.");
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);

        Movement.Dispose();
        windowSystem.RemoveAllWindows();
    }

    // FFXIV's own "enable gamepad" system setting. Diagonal movement is sent as left-stick input,
    // which the game ignores while it is off.
    public bool? GameGamepadEnabled
    {
        get => GameConfig.TryGet(SystemConfigOption.PadAvailable, out uint value) ? value != 0 : null;
        set
        {
            if (value.HasValue)
                GameConfig.Set(SystemConfigOption.PadAvailable, value.Value ? 1u : 0u);
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (Movement.IsEnabled || DateTime.UtcNow < nextRetry)
            return;

        nextRetry = DateTime.UtcNow + RetryInterval;
        Movement.TryEnable(Configuration.WootingSdkLibraryPath);
    }

    public void SetWootingSdkLibraryPath(string path)
    {
        Movement.Disable();

        Configuration.WootingSdkLibraryPath = path.Trim();
        Configuration.Save();

        Movement.TryEnable(Configuration.WootingSdkLibraryPath);
        nextRetry = DateTime.UtcNow + RetryInterval;
    }

    private void OnCommand(string command, string args) => ToggleMainUi();

    private void ToggleMainUi() => mainWindow.Toggle();
}
