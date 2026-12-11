using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace AnalogKeyboardMovement.Movement;

public enum MovementStage
{
    Idle,
    Walk,
    Run,
}

public enum MovementOutput
{
    // Nothing is sent: below the walk threshold, or the game is not taking input.
    None,

    // One axis: the real keys are sent and FFXIV's own keyboard movement runs.
    Keys,

    // Opposite keys held together: the real keys are sent, because only FFXIV's keyboard
    // movement keeps the character facing the camera while it cancels that axis.
    OppositeKeys,

    // Both axes: a full analog stick tilt, which FFXIV lets overpower the keyboard.
    Stick,
}

public readonly record struct MovementSnapshot(
    float KeyX,
    float KeyY,
    float KeyMagnitude,
    float OutputX,
    float OutputY,
    MovementStage Stage,
    MovementOutput Output = MovementOutput.None);

public readonly record struct KeyReading(
    InputId Binding,
    SeVirtualKey Key,
    KeyModifierFlag Modifiers,
    float Depth,
    bool Unmapped,
    bool ModifiersMatch,
    bool SentToGame);

public sealed unsafe class AnalogMovementController : IDisposable
{
    private const float FfxivStickRange = 99f;

    private readonly object gate = new();
    private readonly IClientState clientState;
    private readonly IPluginLog log;
    private readonly Configuration configuration;
    private readonly string pluginDirectory;
    private Hook<PadDevice.Delegates.Update>? gamepadPollHook;
    private Hook<KeyboardDevice.Delegates.ProcessKeyboardInputMessage>? keyboardMessageHook;
    private WootingAnalogSdk? sdk;
    private bool enabled;
    private bool disposed;
    private string status = "Disabled.";
    private int currentX;
    private int currentY;
    private bool noMappingWarningLogged;
    private string? lastStartError;
    private bool injectedMovement;
    private nint lastPadDevice;
    private int originalLeftStickX;
    private int originalLeftStickY;
    private MovementSnapshot snapshot;

    // While analog keys are moving the character, the plugin drives FFXIV's own Run/Walk toggle
    // and always sends a full stick tilt. The player's toggle is saved here and put back as soon
    // as the analog keys stop driving movement.
    private bool walkOverrideActive;
    private bool savedIsWalking;

    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysKeyUp = 0x0105;

    // What FFXIV has been told about each key, and which of those the plugin itself delivered.
    private readonly bool[] deliveredKeyDown = new bool[256];
    private readonly bool[] pluginDeliveredKeyDown = new bool[256];
    private nint gameKeyboardWindow;

    // Movement-bound keys that the Wooting SDK can read, and the deepest reading of each this poll.
    // While suppression is on, the plugin alone decides what FFXIV hears about these keys: their
    // real key-down and key-up messages are held back, and the plugin presses and releases them
    // itself from their analog depth, including below the keyboard's actuation point.
    private readonly bool[] analogMovementKeys = new bool[256];
    private readonly float[] analogKeyDepth = new float[256];

    // Keys in a pair (both opposite keys sent so the axis cancels). A paired key is sent even
    // below the walk threshold, as long as its partner is past it.
    private readonly bool[] analogKeyPaired = new bool[256];
    private bool suppressDigitalMovement;

    private readonly KeyReading[] keyReadings = new KeyReading[12];
    private int keyReadingCount;

    public AnalogMovementController(
        IGameInteropProvider interop,
        IClientState clientState,
        IPluginLog log,
        Configuration configuration,
        string pluginDirectory)
    {
        this.clientState = clientState;
        this.log = log;
        this.configuration = configuration;
        this.pluginDirectory = pluginDirectory;

        try
        {
            var table = PadDevice.StaticVirtualTablePointer;
            var address = table == null ? 0 : (nint)table->Update;
            if (address == 0)
                throw new InvalidOperationException("The gamepad poll was not found. Dalamud may need an update for this game version.");

            gamepadPollHook = interop.HookFromAddress<PadDevice.Delegates.Update>(address, GamepadPollDetour);

            var keyboardMessage = (nint)KeyboardDevice.MemberFunctionPointers.ProcessKeyboardInputMessage;
            if (keyboardMessage == 0)
                throw new InvalidOperationException("The keyboard message handler was not found. Dalamud may need an update for this game version.");

            keyboardMessageHook = interop.HookFromAddress<KeyboardDevice.Delegates.ProcessKeyboardInputMessage>(keyboardMessage, KeyboardMessageDetour);
            keyboardMessageHook.Enable();
            gamepadPollHook.Enable();
            status = "Ready.";
        }
        catch (Exception ex)
        {
            gamepadPollHook?.Dispose();
            gamepadPollHook = null;
            keyboardMessageHook?.Dispose();
            keyboardMessageHook = null;
            status = $"Could not install the native input hooks: {ex.Message}";
            log.Error(ex, "Analog Keyboard Movement could not install its input hooks.");
        }
    }

    public bool IsEnabled
    {
        get
        {
            lock (gate)
                return enabled;
        }
    }

    public string Status => Volatile.Read(ref status);
    public float CurrentX => Volatile.Read(ref currentX) / 100f;
    public float CurrentY => Volatile.Read(ref currentY) / 100f;

    public MovementSnapshot Snapshot
    {
        get
        {
            lock (gate)
                return snapshot;
        }
    }

    public void CopyKeyReadings(List<KeyReading> destination)
    {
        destination.Clear();
        lock (gate)
        {
            for (var i = 0; i < keyReadingCount; i++)
                destination.Add(keyReadings[i]);
        }
    }

    public bool TryEnable(string libraryPath)
    {
        lock (gate)
        {
            if (disposed)
            {
                status = "Shutting down.";
                return false;
            }

            if (gamepadPollHook is not { IsDisposed: false, IsEnabled: true }
                || keyboardMessageHook is not { IsDisposed: false, IsEnabled: true })
            {
                status = "Unavailable: the game input hooks could not be installed.";
                return false;
            }

            if (enabled)
                return true;

            try
            {
                var resolvedPath = Path.IsPathRooted(libraryPath)
                    ? libraryPath
                    : Path.Combine(pluginDirectory, libraryPath);
                sdk = WootingAnalogSdk.Initialize(resolvedPath);
                enabled = true;
                noMappingWarningLogged = false;
                lastStartError = null;
                status = "Active.";
                log.Information($"Wooting Analog SDK initialized from {resolvedPath}.");
                return true;
            }
            catch (Exception ex)
            {
                enabled = false;
                status = $"Could not initialize Wooting Analog SDK: {ex.Message} Retrying.";
                if (lastStartError != ex.Message)
                {
                    lastStartError = ex.Message;
                    log.Error(ex, "Analog Keyboard Movement could not initialize the Wooting Analog SDK. Retrying in the background.");
                }
                DisposeSdk();
                return false;
            }
        }
    }

    public void Disable()
    {
        lock (gate)
        {
            enabled = false;
            currentX = 0;
            snapshot = default;
            currentY = 0;
            ReleaseWalkOverride();
            ReleasePluginKeys();
            keyReadingCount = 0;
            suppressDigitalMovement = false;
            status = disposed ? "Disposed." : "Disabled.";
            DisposeSdk();
        }
    }

    public string GetBindingLabel(InputId inputId)
    {
        var inputData = UIInputData.Instance();
        if (inputData == null || inputData->Keybinds == null || inputData->NumKeybinds <= (int)inputId)
            return "Unavailable";

        var keybind = inputData->GetKeybind(inputId);
        if (keybind == null)
            return "Unavailable";

        var keys = new List<string>(2);
        foreach (var setting in keybind->KeySettings)
        {
            if ((ushort)setting.Key == 0)
                continue;

            var modifiers = new List<string>(3);
            if ((setting.KeyModifier & KeyModifierFlag.Ctrl) != 0)
                modifiers.Add("Ctrl");
            if ((setting.KeyModifier & KeyModifierFlag.Shift) != 0)
                modifiers.Add("Shift");
            if ((setting.KeyModifier & KeyModifierFlag.Alt) != 0)
                modifiers.Add("Alt");
            modifiers.Add(setting.Key.ToString());
            keys.Add(string.Join("+", modifiers));
        }

        return keys.Count == 0 ? "Unbound" : string.Join(" / ", keys);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            enabled = false;
            status = "Disposed.";
        }

        gamepadPollHook?.Disable();
        keyboardMessageHook?.Disable();
        lock (gate)
        {
            suppressDigitalMovement = false;
            ReleasePluginKeys();
            ReleaseWalkOverride();
            DisposeSdk();
        }
        gamepadPollHook?.Dispose();
        gamepadPollHook = null;
        keyboardMessageHook?.Dispose();
        keyboardMessageHook = null;
    }

    private void KeyboardMessageDetour(nint hwnd, uint message, nint wParam, nint lParam)
    {
        var isDown = message is WmKeyDown or WmSysKeyDown;
        var isUp = message is WmKeyUp or WmSysKeyUp;
        var key = (int)(wParam & 0xFF);
        if (!isDown && !isUp)
        {
            keyboardMessageHook!.Original(hwnd, message, wParam, lParam);
            return;
        }

        var block = false;
        lock (gate)
        {
            gameKeyboardWindow = hwnd;
            if (enabled && suppressDigitalMovement && analogMovementKeys[key])
            {
                block = true;
            }
            else
            {
                deliveredKeyDown[key] = isDown;
                pluginDeliveredKeyDown[key] = false;
            }
        }

        if (!block)
            keyboardMessageHook!.Original(hwnd, message, wParam, lParam);
    }

    // Presses every analog movement key that is at or past the walk threshold, or paired, and
    // releases the rest. A lighter key still steers the direction, but pressing it in FFXIV would add a full
    // digital move (or cancel its opposite), so it is not sent.
    private void SyncDeliveredKeys(bool deliver, float walkThreshold)
    {
        for (var key = 0; key < analogMovementKeys.Length; key++)
        {
            if (analogMovementKeys[key])
                SendKeyToGame(key, deliver && analogKeyDepth[key] > 0f && (analogKeyDepth[key] >= walkThreshold || analogKeyPaired[key]));
            else if (pluginDeliveredKeyDown[key])
                SendKeyToGame(key, false); // No longer a movement key (rebound, modifier changed, unmapped).
        }
    }

    // Releases every key the plugin pressed, for when it stops managing the movement keys.
    private void ReleasePluginKeys()
    {
        for (var key = 0; key < pluginDeliveredKeyDown.Length; key++)
        {
            if (pluginDeliveredKeyDown[key])
                SendKeyToGame(key, false);
        }
    }

    private void SendKeyToGame(int key, bool down)
    {
        if (deliveredKeyDown[key] == down)
            return;

        if (gameKeyboardWindow == 0 || keyboardMessageHook == null)
        {
            // FFXIV has not received a keyboard message yet, so there is nothing to undo.
            if (!down)
            {
                deliveredKeyDown[key] = false;
                pluginDeliveredKeyDown[key] = false;
            }

            return;
        }

        // With Alt held Windows reports keys as system keys (Alt+A arrives as WM_SYSKEYDOWN with
        // the context bit set), so the plugin's presses look the same as the real ones.
        var altHeld = GetAsyncKeyState(0x12) < 0;
        var scanCode = (nint)(MapVirtualKeyW((uint)key, 0) & 0xFF) << 16;
        var lParam = (down ? 1 : unchecked((nint)0xC0000001L)) | scanCode | (altHeld ? 1 << 29 : 0);
        var message = altHeld
            ? down ? WmSysKeyDown : WmSysKeyUp
            : down ? WmKeyDown : WmKeyUp;
        keyboardMessageHook.Original(gameKeyboardWindow, message, key, lParam);
        deliveredKeyDown[key] = down;
        pluginDeliveredKeyDown[key] = down;
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    // Keys only count as movement while FFXIV is the window receiving the keyboard: a key press
    // meant for another program, or typed into a text field, is not a movement attempt.
    private static bool IsGameTakingKeyboardInput()
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0
            || GetWindowThreadProcessId(foreground, out var processId) == 0
            || processId != (uint)Environment.ProcessId)
            return false;

        try
        {
            return !ImGui.GetIO().WantTextInput;
        }
        catch
        {
            return true;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    private void GamepadPollDetour(PadDevice* device)
    {
        if (device != null)
        {
            lock (gate)
            {
                if (injectedMovement && lastPadDevice == (nint)device)
                {
                    device->GamepadInputData.LeftStickX = originalLeftStickX;
                    device->GamepadInputData.LeftStickY = originalLeftStickY;
                }

                injectedMovement = false;
            }
        }

        gamepadPollHook!.Original(device);
        if (device == null)
            return;

        lock (gate)
        {
            var drivingWalkState = false;
            suppressDigitalMovement = false;
            if (!enabled || sdk == null)
            {
                ReleaseWalkOverride();
                ReleasePluginKeys();
                return;
            }

            try
            {
                if (!clientState.IsLoggedIn)
                {
                    currentX = 0;
                    snapshot = default;
                    currentY = 0;
                    keyReadingCount = 0;
                    status = "Waiting for login.";
                    return;
                }

                var uiModule = RaptureAtkModule.Instance();
                if (uiModule == null)
                {
                    currentX = 0;
                    snapshot = default;
                    currentY = 0;
                    keyReadingCount = 0;
                    status = "Waiting for the game.";
                    return;
                }

                if (!IsGameTakingKeyboardInput())
                {
                    snapshot = default;
                    keyReadingCount = 0;
                    currentX = (int)MathF.Round(device->GamepadInputData.LeftStickX / FfxivStickRange * 100f);
                    currentY = (int)MathF.Round(device->GamepadInputData.LeftStickY / FfxivStickRange * 100f);
                    status = "Paused: the game is not focused.";
                    return;
                }

                if (uiModule->IsTextInputActive())
                {
                    keyReadingCount = 0;
                    snapshot = default;
                    currentX = (int)MathF.Round(device->GamepadInputData.LeftStickX / FfxivStickRange * 100f);
                    currentY = (int)MathF.Round(device->GamepadInputData.LeftStickY / FfxivStickRange * 100f);
                    status = "Paused: typing.";
                    return;
                }

                var inputData = UIInputData.Instance();
                if (inputData == null
                    || inputData->Keybinds == null
                    || inputData->NumKeybinds <= (int)InputId.MOVE_STRIFE_R)
                {
                    currentX = 0;
                    snapshot = default;
                    currentY = 0;
                    keyReadingCount = 0;
                    status = "Waiting for the game.";
                    return;
                }

                var hasUnmappedBinding = false;
                var noDevices = false;
                Array.Clear(analogMovementKeys);
                Array.Clear(analogKeyDepth);
                Array.Clear(analogKeyPaired);
                keyReadingCount = 0;
                foreach (var binding in MovementBindings)
                    ReadBinding(inputData, binding, ref hasUnmappedBinding, ref noDevices);
                noDevicesThisPoll = noDevices;
                ResolveModifiers(GetHeldModifiers());

                if (hasUnmappedBinding && !noMappingWarningLogged)
                {
                    noMappingWarningLogged = true;
                    log.Warning("One or more FFXIV movement bindings are not readable through the Wooting Analog SDK.");
                }

                var forward = BindingValue(InputId.MOVE_FORE);
                var backward = BindingValue(InputId.MOVE_BACK);
                var rightward = MathF.Max(BindingValue(InputId.MOVE_RIGHT), BindingValue(InputId.MOVE_STRIFE_R));
                var leftward = MathF.Max(BindingValue(InputId.MOVE_LEFT), BindingValue(InputId.MOVE_STRIFE_L));

                // Stick space: +X is right, +Y is forward. When both keys of an axis are pressed:
                // within the opposite-keys range (and both at least at walk) both go to FFXIV and
                // the axis cancels like its digital movement; beyond it the deeper key wins and the
                // lighter one is left out of that axis entirely.
                var walkThreshold = configuration.WalkThreshold;
                var oppositeRange = Math.Clamp(configuration.OppositeKeysRange, 0f, 1f);
                var (keyX, xPair) = ResolveAxis(rightward, leftward, walkThreshold, oppositeRange, out var leftOut, out var rightOut);
                var (keyY, yPair) = ResolveAxis(forward, backward, walkThreshold, oppositeRange, out var backOut, out var forwardOut);
                var oppositeKeysHeld = xPair || yPair;
                var keyMagnitude = MathF.Max(MathF.Abs(keyX), MathF.Abs(keyY));

                // A pair with no other axis in use still moves: both keys go to FFXIV, and the
                // deeper key of the pair sets walk or run.
                if (yPair && MathF.Abs(keyX) < walkThreshold)
                    keyMagnitude = MathF.Max(keyMagnitude, MathF.Max(forward, backward));
                if (xPair && MathF.Abs(keyY) < walkThreshold)
                    keyMagnitude = MathF.Max(keyMagnitude, MathF.Max(rightward, leftward));
                var stage = GetStage(keyMagnitude, configuration.WalkThreshold, configuration.RunThreshold);

                // The direction angle is linear in the ratio of the two axis depths (see
                // KeyDirection), not the angle of a depth vector: W 1.0 with D 0.5 is 22.5 degrees.
                var (dirX, dirY) = KeyDirection(keyX, keyY);
                var (x, y) = BuildMovementVector(dirX, dirY, stage);
                TrackPlayerWalkToggle(inputData);
                var physicalX = device->GamepadInputData.LeftStickX / FfxivStickRange;
                var physicalY = device->GamepadInputData.LeftStickY / FfxivStickRange;

                // From here on the analog keys own movement, including staying still below the walk
                // threshold, so the game's digital reading of those keys is hidden.
                suppressDigitalMovement = !noDevices;

                if (noDevices)
                {
                    snapshot = new MovementSnapshot(0f, 0f, 0f, physicalX, physicalY, MovementStage.Idle);
                    currentX = (int)MathF.Round(physicalX * 100f);
                    currentY = (int)MathF.Round(physicalY * 100f);
                    status = "Waiting for an analog keyboard.";
                    return;
                }

                // The stick cannot hold opposite directions, so whenever opposite keys are held the
                // real keys go to FFXIV, whose keyboard movement keeps the character facing the
                // camera. A single axis also uses the real keys. Only a direction on both axes is
                // sent as stick output, which FFXIV lets overpower the keys that stay pressed.
                var activeAxes = (keyX != 0f ? 1 : 0) + (keyY != 0f ? 1 : 0);
                var output = stage == MovementStage.Idle
                    ? MovementOutput.None
                    : oppositeKeysHeld
                        ? MovementOutput.OppositeKeys
                        : activeAxes == 2 ? MovementOutput.Stick : MovementOutput.Keys;
                ExcludeLosingKeys(leftOut, rightOut, backOut, forwardOut);
                MarkPairedKeys(xPair, yPair);
                SyncDeliveredKeys(output != MovementOutput.None, walkThreshold);
                MarkKeysSentToGame();

                if (output is MovementOutput.Keys or MovementOutput.OppositeKeys)
                {
                    drivingWalkState = ApplyWalkOverride(stage == MovementStage.Walk);
                    snapshot = new MovementSnapshot(dirX, dirY, keyMagnitude, physicalX, physicalY, stage, output);
                    currentX = (int)MathF.Round(physicalX * 100f);
                    currentY = (int)MathF.Round(physicalY * 100f);
                    status = hasUnmappedBinding
                        ? "Active. Some movement keys can't be read as analog."
                        : output == MovementOutput.OppositeKeys
                            ? "Active. Paired."
                            : "Active.";
                    return;
                }

                if (stage == MovementStage.Idle)
                {
                    snapshot = new MovementSnapshot(dirX, dirY, keyMagnitude, physicalX, physicalY, stage);
                    currentX = (int)MathF.Round(physicalX * 100f);
                    currentY = (int)MathF.Round(physicalY * 100f);
                    status = hasUnmappedBinding
                        ? "Active. Some movement keys can't be read as analog."
                        : "Active.";
                    return;
                }

                x += physicalX;
                y += physicalY;
                var lengthSquared = (x * x) + (y * y);
                if (lengthSquared > 1f)
                {
                    var scale = 1f / MathF.Sqrt(lengthSquared);
                    x *= scale;
                    y *= scale;
                }

                originalLeftStickX = device->GamepadInputData.LeftStickX;
                originalLeftStickY = device->GamepadInputData.LeftStickY;
                lastPadDevice = (nint)device;
                device->GamepadInputData.LeftStickX = ToFfxivAxis(x);
                device->GamepadInputData.LeftStickY = ToFfxivAxis(y);
                injectedMovement = true;
                drivingWalkState = ApplyWalkOverride(stage == MovementStage.Walk);
                snapshot = new MovementSnapshot(dirX, dirY, keyMagnitude, x, y, stage, output);
                currentX = (int)MathF.Round(x * 100f);
                currentY = (int)MathF.Round(y * 100f);

                if (hasUnmappedBinding)
                {
                    status = "Active. Some movement keys can't be read as analog.";
                }
                else
                {
                    status = "Active.";
                }
            }
            catch (Exception ex)
            {
                enabled = false;
                suppressDigitalMovement = false;
                currentX = 0;
                snapshot = default;
                currentY = 0;
                status = $"Movement was disabled after an input error: {ex.Message}";
                log.Error(ex, "Analog Keyboard Movement disabled after an error in the gamepad poll.");
                DisposeSdk();
            }
            finally
            {
                if (!drivingWalkState)
                    ReleaseWalkOverride();
                if (!suppressDigitalMovement)
                    ReleasePluginKeys();
            }
        }
    }

    private static readonly InputId[] MovementBindings =
    {
        InputId.MOVE_FORE,
        InputId.MOVE_BACK,
        InputId.MOVE_LEFT,
        InputId.MOVE_RIGHT,
        InputId.MOVE_STRIFE_L,
        InputId.MOVE_STRIFE_R,
    };

    private const KeyModifierFlag ModifierMask = KeyModifierFlag.Shift | KeyModifierFlag.Ctrl | KeyModifierFlag.Alt;

    // Records every keyboard setting of one movement binding with its key's full analog depth.
    // Every bound key is read over its full range, also below the keyboard's actuation point:
    // a key at rest reads 0 and adds nothing to the direction.
    private void ReadBinding(UIInputData* inputData, InputId inputId, ref bool hasUnmappedBinding, ref bool noDevices)
    {
        if (inputData->Keybinds == null || inputData->NumKeybinds <= (int)inputId)
            return;

        var keybind = inputData->GetKeybind(inputId);
        if (keybind == null)
            return;

        foreach (var setting in keybind->KeySettings)
        {
            var key = (ushort)setting.Key;
            if (key == 0 || keyReadingCount >= keyReadings.Length)
                continue;

            var keyUnmapped = false;
            var value = ReadAnalog(key, ref keyUnmapped, ref noDevices);
            hasUnmappedBinding |= keyUnmapped;

            keyReadings[keyReadingCount++] = new KeyReading(
                inputId, setting.Key, setting.KeyModifier & ModifierMask, value, keyUnmapped, false, false);
        }
    }

    // Matches each bound key to its binding the way FFXIV does: a setting only counts while all of
    // its modifiers are held, and when one key has several settings (A for Left and Alt+A for
    // Strafe left), only the most specific one whose modifiers are held counts. Extra modifiers
    // held for something else (Ctrl for a hotbar) do not stop a plain movement key.
    private bool noDevicesThisPoll;

    private void ResolveModifiers(KeyModifierFlag held)
    {
        for (var i = 0; i < keyReadingCount; i++)
        {
            var reading = keyReadings[i];
            var matches = (reading.Modifiers & held) == reading.Modifiers;
            if (matches)
            {
                var specificity = BitOperations.PopCount((uint)reading.Modifiers);
                for (var j = 0; j < keyReadingCount && matches; j++)
                {
                    var other = keyReadings[j];
                    if (j != i
                        && other.Key == reading.Key
                        && (other.Modifiers & held) == other.Modifiers
                        && BitOperations.PopCount((uint)other.Modifiers) > specificity)
                        matches = false;
                }
            }

            keyReadings[i] = reading with { ModifiersMatch = matches };

            // Only a key that counts for a movement binding right now is managed by the plugin.
            // A key bound to movement only with a modifier (Alt+Q) keeps its plain press (Q)
            // for whatever else it is bound to.
            var key = (int)reading.Key;
            if (matches && !reading.Unmapped && !noDevicesThisPoll && key < analogMovementKeys.Length)
            {
                analogMovementKeys[key] = true;
                analogKeyDepth[key] = MathF.Max(analogKeyDepth[key], reading.Depth);
            }
        }
    }

    private float BindingValue(InputId binding)
    {
        var maximum = 0f;
        for (var i = 0; i < keyReadingCount; i++)
        {
            var reading = keyReadings[i];
            if (reading.Binding == binding && reading.ModifiersMatch)
                maximum = MathF.Max(maximum, reading.Depth);
        }

        return maximum;
    }

    private static KeyModifierFlag GetHeldModifiers()
    {
        var held = KeyModifierFlag.None;
        if (GetAsyncKeyState(0x10) < 0)
            held |= KeyModifierFlag.Shift;
        if (GetAsyncKeyState(0x11) < 0)
            held |= KeyModifierFlag.Ctrl;
        if (GetAsyncKeyState(0x12) < 0)
            held |= KeyModifierFlag.Alt;
        return held;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private void MarkKeysSentToGame()
    {
        for (var i = 0; i < keyReadingCount; i++)
        {
            var key = (int)keyReadings[i].Key;
            if (key < deliveredKeyDown.Length)
                keyReadings[i] = keyReadings[i] with { SentToGame = deliveredKeyDown[key] };
        }
    }

    private float ReadAnalog(ushort key, ref bool hasUnmappedBinding, ref bool noDevices)
    {
        if (noDevices)
            return 0f;

        var value = sdk!.ReadAnalog(key);
        if (value >= 0f)
            return Math.Clamp(value, 0f, 1f);

        var errorCode = (int)MathF.Round(value);
        if (errorCode == WootingAnalogSdk.NoMappingResult)
        {
            hasUnmappedBinding = true;
            return 0f;
        }

        // No keyboard, or one that was just unplugged: wait for it instead of failing.
        if (errorCode is WootingAnalogSdk.NoDevicesResult or WootingAnalogSdk.DeviceDisconnectedResult)
        {
            noDevices = true;
            return 0f;
        }

        throw new InvalidOperationException($"Wooting Analog SDK read failed: {WootingAnalogSdk.DescribeError(errorCode)}.");
    }

    // An analog key is not a joystick: FFXIV only knows walking and running, so the key travel
    // picks a stage. The strongest single key decides the stage, and the thresholds never touch
    // the direction, which always comes from every key at its full reading (see KeyDirection).
    public static MovementStage GetStage(float keyMagnitude, float walkThreshold, float runThreshold)
    {
        if (keyMagnitude <= 0f)
            return MovementStage.Idle;
        if (keyMagnitude >= runThreshold)
            return MovementStage.Run;
        return keyMagnitude >= walkThreshold ? MovementStage.Walk : MovementStage.Idle;
    }

    // Resolves one axis from its two opposite readings. Returns the axis value and whether both
    // keys form a cancelling pair; reports which side, if any, lost to the deeper opposite key.
    private static (float Value, bool Pair) ResolveAxis(
        float positive, float negative, float walkThreshold, float oppositeRange, out bool negativeLost, out bool positiveLost)
    {
        negativeLost = false;
        positiveLost = false;
        if (positive <= 0f || negative <= 0f)
            return (positive - negative, false);

        // A pair needs at least one of the two keys past the walk threshold; the other may be
        // lighter, as long as their depths are within the pair range of each other.
        if (MathF.Max(positive, negative) >= walkThreshold && MathF.Abs(positive - negative) <= oppositeRange)
            return (0f, true);

        if (positive >= negative)
        {
            negativeLost = true;
            return (positive, false);
        }

        positiveLost = true;
        return (-negative, false);
    }

    private void MarkPairedKeys(bool xPair, bool yPair)
    {
        for (var i = 0; i < keyReadingCount; i++)
        {
            var reading = keyReadings[i];
            var paired = reading.Binding switch
            {
                InputId.MOVE_FORE or InputId.MOVE_BACK => yPair,
                _ => xPair,
            };
            var key = (int)reading.Key;
            if (paired && reading.ModifiersMatch && reading.Depth > 0f && key < analogKeyPaired.Length)
                analogKeyPaired[key] = true;
        }
    }

    // A key that lost to its deeper opposite key is not sent to FFXIV, so only one direction is.
    private void ExcludeLosingKeys(bool leftLost, bool rightLost, bool backLost, bool forwardLost)
    {
        for (var i = 0; i < keyReadingCount; i++)
        {
            var reading = keyReadings[i];
            var lost = reading.Binding switch
            {
                InputId.MOVE_LEFT or InputId.MOVE_STRIFE_L => leftLost,
                InputId.MOVE_RIGHT or InputId.MOVE_STRIFE_R => rightLost,
                InputId.MOVE_BACK => backLost,
                InputId.MOVE_FORE => forwardLost,
                _ => false,
            };
            var key = (int)reading.Key;
            if (lost && reading.ModifiersMatch && key < analogKeyDepth.Length)
                analogKeyDepth[key] = 0f;
        }
    }

    // Unit direction (+X right, +Y forward) from the two axis depths. Within each 45-degree
    // sector the angle away from the deeper key's axis is 45 degrees times lighter / deeper:
    // equal depths give exactly 45, half depth gives 22.5, and a key at rest adds nothing.
    public static (float X, float Y) KeyDirection(float keyX, float keyY)
    {
        var ax = MathF.Abs(keyX);
        var ay = MathF.Abs(keyY);
        if (ax == 0f && ay == 0f)
            return (0f, 0f);

        var degreesFromForward = ax <= ay ? 45f * (ax / ay) : 90f - (45f * (ay / ax));
        var radians = degreesFromForward * (MathF.PI / 180f);
        return (MathF.Sign(keyX) * MathF.Sin(radians), MathF.Sign(keyY) * MathF.Cos(radians));
    }

    // The stick always gets a full tilt in the key direction; walking or running is chosen
    // through FFXIV's Run/Walk toggle instead of the stick length.
    public static (float X, float Y) BuildMovementVector(float dirX, float dirY, MovementStage stage)
    {
        var length = MathF.Sqrt((dirX * dirX) + (dirY * dirY));
        if (stage == MovementStage.Idle || length == 0f)
            return (0f, 0f);

        return (dirX / length, dirY / length);
    }

    private bool ApplyWalkOverride(bool walk)
    {
        var control = Control.Instance();
        if (control == null)
            return false;

        if (!walkOverrideActive)
        {
            savedIsWalking = control->IsWalking;
            walkOverrideActive = true;
        }

        control->IsWalking = walk;
        return true;
    }

    private void ReleaseWalkOverride()
    {
        if (!walkOverrideActive)
            return;

        walkOverrideActive = false;
        var control = Control.Instance();
        if (control != null)
            control->IsWalking = savedIsWalking;
    }

    // If the player presses "Toggle between Run/Walk" while the plugin is driving the toggle,
    // flip the saved state so their choice is what comes back afterwards.
    private void TrackPlayerWalkToggle(UIInputData* inputData)
    {
        if (walkOverrideActive && inputData->IsInputIdPressed(InputId.WALK))
            savedIsWalking = !savedIsWalking;
    }

    private static int ToFfxivAxis(float value)
    {
        return Math.Clamp((int)MathF.Round(value * FfxivStickRange), -99, 99);
    }

    private void DisposeSdk()
    {
        if (sdk == null)
            return;

        try
        {
            sdk.Dispose();
        }
        catch (Exception ex)
        {
            log.Error(ex, "Could not uninitialize the Wooting Analog SDK cleanly.");
        }
        finally
        {
            sdk = null;
        }
    }
}
