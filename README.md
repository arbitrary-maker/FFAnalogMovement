# Analog Keyboard Movement

A Dalamud plugin for Final Fantasy XIV that lets an analog keyboard control movement. How far you press your movement keys decides whether you stand, walk or run, and the balance between two keys steers the diagonal. It uses your own in-game movement bindings, so there is nothing to rebind.

It reads keys through the [Wooting Analog SDK](https://github.com/WootingKb/wooting-analog-sdk), so it works with any keyboard the SDK supports.

## Requirements

* Windows with XIVLauncher and Dalamud.
* An analog keyboard supported by the Wooting Analog SDK. For Wooting keyboards, installing Wootility sets this up.
* **FFXIV's gamepad input turned on.** Diagonal movement is sent as left-stick input, so the game must accept a gamepad. You do not need a controller. The plugin window has a **Game gamepad input** checkbox that switches this game setting for you.

The plugin ships with the 64-bit Wooting Analog SDK library (v0.9.1), so nothing else needs to be downloaded.

## Installing

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this URL into an empty row, click **+**, make sure it is ticked, then click **Save**:

   ```
   https://raw.githubusercontent.com/arbitrary-maker/FFAnalogMovement/main/repo.json
   ```

3. Open `/xlplugins`, search for **Analog Keyboard Movement** and install it. Dalamud keeps it updated from then on.

## Getting started

1. Install and enable the plugin in Dalamud. It is active as soon as it is loaded; to turn it off, disable it in Dalamud.
2. Type `/analogmovement` to open its window.
3. Make sure **Game gamepad input** is ticked.
4. Press your movement keys and watch the sliders and the direction circle respond. Adjust to taste.

## Settings

All settings are on the main window and take effect immediately.

| Setting | Default | What it does |
|---|---|---|
| **Game gamepad input** | (game setting) | FFXIV's own gamepad setting. Needed for diagonal movement. |
| **Walk** (blue handle) | 24% | Key depth at which you start walking. Below it you stand still. |
| **Run** (orange handle) | 66% | Key depth at which you start running. |
| **Pair range** (purple) | 24% | How close in depth two opposite keys (for example A and D) must be to count as *paired*. When paired, both keys are pressed. At least one of them must be past walk. |

The markers on the walk/run slider show each key you are pressing, and the purple band shows where the opposite key would pair. The circle shows the direction and depth of your input, with rings at the walk and run thresholds.

**Advanced** (collapsed by default) shows a live bar for every movement key, including whether the plugin is currently pressing it in the game (*sent*), whether it is *paired*, and the path to the Wooting SDK library.

## How movement works

* **Direction** comes from every movement key at its full depth, including keys pressed less than walk or the keyboard's actuation point. The angle away from the deeper key is 45 degrees times the lighter key's depth divided by the deeper key's: W fully with D halfway is 22.5 degrees, both equally deep is exactly 45.
* **Speed** comes from the deepest key: below walk you stand, then you walk, then you run. The plugin sets FFXIV's Run/Walk toggle for you while you move, and puts your own setting back when you let go.
* **One direction** (for example only W, or only A): your keys are pressed in the game as normal keyboard movement.
* **Diagonals** (for example W and D): sent as a full left-stick tilt in that direction.
* **Opposite keys** (for example A and D): if they are paired, both are pressed. If one is much deeper than the other, only the deeper one counts.

Bindings with modifiers are matched the way the game matches them: with Alt held, A counts for an Alt+A binding rather than a plain A binding.

## Good to know

* **Only the game window counts.** Keys pressed while another window is focused, while typing in chat or any game text field, or while typing in a Dalamud window never move your character.
* **Movement keys are handled by the plugin while it is loaded.** Other actions bound to the same keys with a modifier (for example Ctrl+W on a hotbar) will not trigger while the plugin is on.
* **Keys the SDK cannot read** keep working as normal keyboard movement. The Advanced section marks them *no mapping*.
* **A physical controller still works.** During diagonal movement, its left stick is added to the plugin's direction.
* Disabling the plugin in Dalamud releases any key it was holding and restores your Run/Walk toggle.

## Troubleshooting

| Status | Meaning |
|---|---|
| *Waiting for an analog keyboard.* | The SDK found no supported keyboard, or it was unplugged. Movement resumes when it is connected again. |
| *Active. Some movement keys can't be read as analog.* | At least one bound key is unknown to the SDK. Those keys keep working digitally. |
| *Paused: the game is not focused.* / *Paused: typing.* | Expected; movement resumes when the game has keyboard focus again. |
| *Could not initialize Wooting Analog SDK … Retrying.* | The SDK is not available yet. The plugin keeps retrying every few seconds, so this clears by itself once Wootility's SDK is running. If it does not, check the path under Advanced or reinstall Wootility. |
| *Unavailable: the game input hooks could not be installed.* | The game was likely updated and the plugin needs an update. |

Diagonals do nothing? Tick **Game gamepad input** in the plugin window.

## Building

Requires the .NET 10 SDK and a local Dalamud development environment (XIVLauncher with Dalamud installed).

```
dotnet build AnalogKeyboardMovement.slnx -c Release
```

The packaged plugin is written to `AnalogKeyboardMovement/bin/x64/Release/AnalogKeyboardMovement/latest.zip`. To test a local build, add `AnalogKeyboardMovement/bin/x64/Release/AnalogKeyboardMovement.dll` under *Dev Plugin Locations* in `/xlsettings`, then enable it in `/xlplugins`.

See [docs/how-it-works.md](docs/how-it-works.md) for the technical design.

## Releasing

Push a version tag:

```
git tag v1.0.1
git push origin v1.0.1
```

The [Release workflow](.github/workflows/release.yml) builds the plugin with that version, attaches `latest.zip` to a GitHub release, and commits an updated `repo.json` to `main`. Dalamud picks the new version up from the custom repository URL above. Don't edit `repo.json` by hand.

## License

Copyright (C) 2026 arbitrary-maker

The plugin is licensed under the [GNU AGPL v3](LICENSE). The bundled `wooting_analog_sdk_dist.dll` is an unmodified Wooting Analog SDK v0.9.1 binary under the [Mozilla Public License 2.0](https://www.mozilla.org/MPL/2.0/); see [THIRD-PARTY-NOTICES.txt](AnalogKeyboardMovement/NativeLibraries/THIRD-PARTY-NOTICES.txt).
