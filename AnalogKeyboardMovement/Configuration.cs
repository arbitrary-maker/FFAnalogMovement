using Dalamud.Configuration;
using System;

namespace AnalogKeyboardMovement;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public string WootingSdkLibraryPath { get; set; } = "wooting_analog_sdk_dist.dll";
    // Key travel (0..1) of the strongest movement key at which walking and running start.
    public float WalkThreshold { get; set; } = 0.24f;
    public float RunThreshold { get; set; } = 0.66f;

    // Largest depth difference between two opposite keys at which both are sent to FFXIV (the
    // axis cancels). Beyond it the deeper key wins and only its direction is sent.
    public float OppositeKeysRange { get; set; } = 0.24f;

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
