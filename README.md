# M933 Configurator

This is an unofficial Windows app for setting up the **Redragon M933-ULT** wireless gaming mouse. It's written from scratch in one C# file and talks to the mouse directly over USB HID, so you don't need Redragon's software.

> Not affiliated with or endorsed by Redragon. The protocol was worked out by reading the mouse's settings memory while changing one setting at a time in Redragon's app. Use at your own risk: the app backs up your settings before big changes, but you are writing to your mouse's memory.

![The DPI & Rate tab: DPI stages, polling rate, quick presets and sensor settings](docs/dpi.png)

| Buttons | Auto rate |
|---|---|
| [![The Buttons tab: a function for each of the 5 buttons, numbered on a photo of the mouse](docs/buttons.png)](docs/buttons.png) | [![The Auto rate tab: polling rates for games, everything else and the USB cable](docs/auto-rate.png)](docs/auto-rate.png) |

| Live test | Settings |
|---|---|
| [![The Live test tab: the current polling rate and a chart of the last 20 seconds](docs/live-test.png)](docs/live-test.png) | [![The Settings tab: backup, battery, debounce, sleep time and factory reset](docs/settings.png)](docs/settings.png) |

Everything in these screenshots is sample data, including the Live test readings.

## Install

You need the Redragon M933-ULT and 64-bit Windows 10 or 11. You don't have to install anything else.

1. If Redragon's own app is running, close it. Otherwise the two could write to the mouse at the same time.
2. Download `M933-Setup-<version>.exe` from the [latest release](https://github.com/ladishash/m933-configurator/releases/latest).
3. Run it, choose Install and approve the Windows administrator prompt.

After that you can open M933 from the Desktop or the Start menu, and Windows won't ask again. The app runs as administrator because that's the only way Windows gives the Live test enough priority to count a full 8000 Hz.

Windows may warn you about an unknown publisher. The [code signing policy](#code-signing-policy) explains why.

To update, run the new version's Setup, and your settings are kept. To uninstall, remove M933 in Windows Settings > Apps > Installed apps. Your settings, battery log and backups stay in `%APPDATA%\M933`.

## Features

### DPI, polling rate and sensor

You can set up to 8 DPI stages from 100 to 45,000 DPI, each with its own colour, and a polling rate from 125 to 8000 Hz. For the sensor you can change the mode, lift-off distance, High Performance mode, ripple control, angle snap, motion sync, debounce time and sleep time.

If you don't want to go through all of that, there are three quick presets that set the rate, mode, motion sync and sleep in one click. The gear button next to a preset lets you change it.

### Buttons and macros

Each of the 5 buttons can be a mouse button, a keyboard shortcut, a media key, a macro or a fire key (rapid left click). A button can also scroll up, down, left or right, change the DPI (loop, up, down or lock), switch the polling rate, or do nothing. The app won't let you remove left click from every button, so you can't lock yourself out.

Macros can have up to 70 steps, with a fixed delay or your real timing. You can play one once, a set number of times, while you hold the button, or until you press it again.

### Auto rate

To save battery, the app uses your gaming rate while a fullscreen game is in front and a lower rate the rest of the time. The USB cable has its own rate.

It switches to the gaming rate within about 4 seconds. If you alt-tab, it doesn't switch back right away, because that would mean needless writes to the mouse's memory. It waits until the game closes or you've used the mouse for 15 seconds in another app. In a chat app like Discord or WhatsApp you get a minute, and you can change which apps count with `chatApps=` in `settings.ini`. Typing doesn't count, because a still mouse uses little battery.

There's also a low battery saver. Once the battery drops below a level you choose, it holds the rate at 1000 Hz or less until you charge the mouse.

### Battery

The app works out the battery percent from the voltage, the same way Redragon's driver does it (a 21-point table plus smoothing). It only reads it right after the mouse moves, so it never wakes an idle mouse. You can see the percent in the tray, and you get a warning when it's low. The app also keeps a battery log and uses it to estimate how many hours you have left.

### Everything else

- The Live test measures your polling rate using raw input.
- You can back up and restore your settings, including the macros and shortcuts your buttons use, or reset the mouse to factory defaults. Older backups that only hold settings still work.
- If you want to script it, use `M933cli.exe`.

## Files

| Path | What it is |
|---|---|
| `configurator/M933.cs` | The whole app, with the WinForms GUI and the CLI in one file. |
| `configurator/Setup.cs` | The installer. It carries the built app and runs `install-m933.ps1`. |
| `configurator/install-m933.ps1` | Installs to Program Files and registers scheduled tasks, so the app runs as admin without a prompt. |
| `configurator/setup-8k-meter.ps1` | Sets up the separate accurate 8 kHz meter for Windows accounts that aren't administrators. |
| `build.ps1` | Builds everything. |
| `tests/setup.ps1` | Installs, starts, updates and removes M933 on a clean machine. GitHub runs it on every change. |
| `art/` | The script that draws the icon. |
| `configurator/dumps/` | Memory dumps taken while changing one setting at a time. That's how the protocol was decoded. |
| `native/` | Small tools that count HID and raw-input reports. `RawRate.cs` is also the app's accurate meter, `M933Meter.exe`. |
| `docs/` | The screenshots on this page. |
| `index.html` | A mouse polling-rate tester that runs in your browser. |
| `backup/` | Scripts that add the OM76 sensor to the Mode Select and LOD lists in Redragon's app. |

## Build

All you need is the .NET Framework 4 compiler that comes with Windows:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

You'll find `M933.exe`, `M933cli.exe` and `M933Meter.exe` in `configurator`, and the installer in `build`.

If you want your own icon or mouse picture, put a `redragon.ico` (icon) or `redragon.png` (mouse picture, 205x383) next to `M933.exe`. The app uses those over the built-in ones.

## CLI

```
M933cli.exe list              # find the mouse
M933cli.exe info              # connection, rate and sensor settings
M933cli.exe rate [hz]         # read or set the polling rate
M933cli.exe battery           # raw battery reply, plus the percent from the voltage
M933cli.exe dump [file] [len] # dump settings memory (len in hex)
```

On wireless, the mouse only answers for about 10 seconds after it last moved, so keep moving it while you run commands.

## Protocol notes

The USB vendor ID is VID `3554`. PID `FB35` is the 2.4 GHz receiver and `FB36` is the USB cable.

Packets are 17 bytes on the vendor HID collection:

```
08 cmd 00 addrHi addrLo len data[10] check
```

The check byte makes the 16 bytes before it add up to `0x55`.

| Command | Meaning |
|---|---|
| `0x08` | Read memory. |
| `0x07` | Write memory. |
| `0x04` | Read the battery. The reply data is percent, a charging flag and the voltage in mV. |

| Address | Contents |
|---|---|
| `0x000–0x0C0` | Settings. Most values are stored as `[value, 0x55 − value]` pairs. |
| `0x060–0x073` | Button slots, 4 bytes each: `[type, a, b, check]`. |
| `0x100–0x2FF` | Key-combo and media-key blocks, `0x20` bytes per button. |
| `0x300–0x1AFF` | Macros, `0x180` bytes per button. |

The comments in `M933.cs` have the full encodings.

## Code signing policy

Releases aren't code-signed, so Windows shows an unknown publisher and may warn you before the first start. [SignPath Foundation](https://signpath.org/) signs open-source projects for free, but they didn't accept my first application. I may reapply later.

- **Where releases come from:** from version 1.1.0, GitHub builds every release from the source in this repo ([workflow](.github/workflows/build.yml)). You can check a download with `gh attestation verify M933-Setup-<version>.exe --repo ladishash/m933-configurator`.
- **Committers and reviewers:** [ladishash](https://github.com/ladishash)
- **Approvers:** [ladishash](https://github.com/ladishash)
- **Privacy policy:** this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it. It has no network code at all; settings and logs stay on your PC.

## Licence

[MIT](LICENSE). Redragon and M933 are names of their owner. This project isn't affiliated with or endorsed by Redragon, and the licence covers only what is in this repo.

The product photo of the mouse (`configurator/mouse.png`, also visible in the screenshots in `docs/`) belongs to its owner and isn't covered by the MIT licence.
