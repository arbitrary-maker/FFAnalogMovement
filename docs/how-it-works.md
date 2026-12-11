# How it works

This document is for contributors. It explains how Analog Keyboard Movement turns analog key depth into FFXIV movement, and why it is built this way. User-facing behaviour is described in the [README](../README.md).

## Project layout

| Path | Contents |
|---|---|
| `AnalogKeyboardMovement/Plugin.cs` | Dalamud entry point: services, `/analogmovement` command, window registration, start retry, game gamepad setting. |
| `AnalogKeyboardMovement/Configuration.cs` | Saved settings: walk/run thresholds, pair range, SDK path. |
| `AnalogKeyboardMovement/Movement/AnalogMovementController.cs` | Game hooks and all movement logic. |
| `AnalogKeyboardMovement/Movement/WootingAnalogSdk.cs` | P/Invoke wrapper around the Wooting Analog SDK. |
| `AnalogKeyboardMovement/Windows/MainWindow.cs` | Settings and live visualisation (ImGui). |
| `AnalogKeyboardMovement/NativeLibraries/` | Bundled SDK DLL and its licence notice. |

## The core constraint

FFXIV has no analog movement speed: a character either walks or runs. A stick tilt picks a direction, and the Run/Walk toggle picks the speed. So key depth is used as a three-stage switch (stand, walk, run) and never as a stick length.

The plugin also must only produce movement that the player is actually trying to make **in the game**. The Wooting SDK reports physical key positions for the whole system, regardless of focus. Movement is therefore only produced while FFXIV is the foreground window, no game text field is active (`RaptureAtkModule.IsTextInputActive`), and no ImGui text box wants input.

## Hooks

Two native hooks are installed in the controller's constructor:

1. **`PadDevice.Update`** (gamepad poll, via its static vtable). Runs every frame. This is where all movement decisions are made and where the left stick is written. The original stick values are restored before the next poll, so the plugin never leaves its output in the game's state.
2. **`KeyboardDevice.ProcessKeyboardInputMessage`** (the game's handler for Windows `WM_KEYDOWN`/`WM_KEYUP`/`WM_SYSKEY*` messages). While the plugin is managing movement, real messages for analog movement keys are held back, and the plugin delivers key-down and key-up messages itself through the original function.

Editing the game's stored key state directly was tried and rejected: the keyboard device keeps held-key state across frames and only sets it again on a new key-down, so clearing it caused one-frame movement followed by no input at all. Filtering at the message level leaves the game's own state machine intact.

## Per-frame pipeline (gamepad poll)

1. **Gate.** Stop and release any plugin-held keys if the plugin is disabled, the game is not focused, or a text field is active.
2. **Read bindings.** For each movement binding (`MOVE_FORE`, `MOVE_BACK`, `MOVE_LEFT`, `MOVE_RIGHT`, `MOVE_STRIFE_L`, `MOVE_STRIFE_R`), read every keyboard setting (primary and secondary) and its key's analog depth over the full 0–1 range.
3. **Resolve modifiers.** A setting counts only while all of its modifiers are held (checked with `GetAsyncKeyState`). If one key has several settings, only the most specific match counts, so Alt+A goes to an Alt+A binding instead of a plain A binding. Extra held modifiers do not block a plain binding. Only keys with a matching setting are managed (filtered and delivered) by the plugin, so a key bound to movement only as Alt+Q keeps its plain Q press for other bindings.
4. **Resolve each axis** (`ResolveAxis`). Right = max(Right, Strafe right) and so on. When both keys of an axis have depth:
   * **Paired** if at least one is past walk and their depths differ by no more than the pair range. The axis value is 0 and both keys will be sent.
   * Otherwise the deeper key wins and the lighter key is excluded from that axis and from delivery.
5. **Stage.** Magnitude is the largest single-axis value; 0 is always Idle, and the walk threshold cannot be set to 0. A pair with no other active axis uses the deeper key of the pair. Below walk is *Idle*, then *Walk*, then *Run*.
6. **Output mode.**
   * *None*: Idle.
   * *OppositeKeys*: any axis is paired.
   * *Stick*: both axes active. The direction (`KeyDirection`) is not the angle of the (X, Y) depth vector: within each 45-degree sector, the angle away from the deeper axis is 45° × lighter / deeper, so X = Y/2 gives 22.5° and X = Y gives 45°. A full-length stick vector in that direction is written to the pad; FFXIV gives the stick priority over keyboard movement.
   * *Keys*: one axis active. FFXIV's own keyboard movement runs.
7. **Deliver keys** (`SyncDeliveredKeys`). Unless Idle, every analog movement key at or past walk, or paired, is pressed in the game; all others are released. Lighter keys still steer the stick direction but are not pressed, because a digital press would add a full-speed move or cancel its opposite. Synthesised messages use the key's scan code and become `WM_SYSKEY*` with the context bit when Alt is held, matching what Windows sends.
8. **Run/Walk toggle.** While moving, `Control.IsWalking` is set from the stage. The player's own value is saved when the plugin takes over and restored when movement stops. Pressing the game's Run/Walk keybind during that time flips the saved value.

## Safety and cleanup

* All state shared between the two hooks and the UI is guarded by one lock.
* Any exception in the poll stops movement, releases held keys, restores the Run/Walk toggle and shuts down the SDK.
* There is no separate on/off setting: loading the plugin in Dalamud turns it on. Whenever the controller is not running (SDK not ready at launch, an error, a lost SDK session), `Plugin` retries starting every 5 seconds. Repeated identical start errors are logged once.
* The window's *Game gamepad input* checkbox reads and writes FFXIV's `PadAvailable` system setting through `IGameConfig`. Stick output for diagonals is ignored by the game while it is off.
* A missing or disconnected keyboard (`NoDevices`, `DeviceDisconnected`) only pauses movement; it does not count as an error.
* Keys the plugin pressed are released as soon as they stop being movement keys (rebind, modifier change, unmapped), not only when the plugin stops.
* Disable and Dispose release every key the plugin pressed and restore the toggle.
* Keys the SDK cannot map are never filtered, so they keep working digitally.

## Known limitations

* While enabled, the plugin filters every message for its movement keys, so other bindings on the same physical key (for example Ctrl+W) do not fire.
* The plugin depends on FFXIVClientStructs signatures for `PadDevice`, `KeyboardDevice`, `Control` and `UIInputData`. Game updates can require a Dalamud/ClientStructs update before the hooks install again.

## Settings and the UI

The window reads a `MovementSnapshot` and a copy of the per-key `KeyReading`s from the controller every frame, both taken under the lock. The walk/run slider, pair range slider, direction circle and key bars all use the same colours: grey for stand, blue for walk, orange for run, purple for paired, green for keys being sent.
