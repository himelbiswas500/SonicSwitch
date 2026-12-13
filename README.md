<p align="center"><img src="docs/sonicswitch-logo.png" width="140" alt="SonicSwitch logo"></p>

<h1 align="center">SonicSwitch</h1>
<p align="center"><b>Smart audio device switching for Windows</b></p>

SonicSwitch keeps the right speakers, headphones and microphone selected for you. Put your devices in priority order and it switches automatically as they connect and disconnect, and switches back when your preferred device returns. It runs quietly in the system tray, can lock volume levels, and works with virtual audio devices too.

## Features

- **Priority lists for outputs and microphones.** Drag devices into order, exclude any device from automatic selection, or pick one manually. Outputs and microphones are completely independent.
- **System tray control.** See the current output and microphone, switch either with one click, apply a profile, and toggle automatic switching.
- **Per-device volume lock.** Press the padlock on any playback device or microphone to keep its volume at the level you set, even when another app or device changes it. Each device has its own lock and level. You can also restore a device's level when it becomes the default, or unlock everything temporarily.
- **Profiles.** Save a device arrangement (desk, gaming, travel) and switch between them in one click.
- **Global hotkey** for toggling automatic switching (off by default).
- **Device tests.** Play a test tone on the current output, and see a live level meter for the current microphone.
- **Configuration tools.** Export and import settings, restore defaults, and automatic backups before any destructive action.
- **Diagnostics.** See detected devices, their state and the current defaults, with an exportable log.
- **Virtual device support.** Virtual audio devices are listed and manageable. They take part in automatic selection like any other device, in the position you give them, and they cannot be renamed.
- **Lightweight.** Everything is driven by Windows audio events; nothing polls while idle.

## Requirements

Windows 10 or Windows 11, 64-bit. The portable and installer builds include everything they need. The "lite" build is smaller but requires the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0).

## Installation

Download the latest files from the [Releases](https://github.com/himelbiswas500/SonicSwitch/releases) page.

| File | Use it if |
|---|---|
| `SonicSwitch-<version>-Setup.exe` | You want a normal installer. It installs for the current user and needs no administrator rights. |
| `SonicSwitch-<version>-win-x64-portable.zip` | You want a single exe that runs without installing anything. |
| `SonicSwitch-<version>-win-x64-lite.zip` | You already have the .NET 8 Desktop Runtime and want a smaller download. |

Check a download against `SHA256SUMS.txt` if you like.

## Using SonicSwitch

1. Open SonicSwitch. The **Devices** tab shows your outputs and, under **Input devices**, your microphones, in priority order.
2. **Drag** a card to change its priority. The top of the list is used first. Use the switch on a card to leave a device out of automatic selection.
3. Leave **Automatic switching** on. SonicSwitch now follows your list as devices come and go. The play button on a card selects that device immediately and keeps it until its device disappears or a new device arrives.
4. Closing the window keeps SonicSwitch running in the system tray. Right-click the tray icon for quick switching, profiles and **Exit**.
5. **Volume** has a padlock and level slider for every playback device and microphone. **Tools** has profiles, shortcuts, tests, settings export/import and diagnostics. **Settings** controls startup, switching behavior, notifications and more.

To start SonicSwitch with Windows, turn on **Start with Windows** in Settings. It then starts hidden in the tray.

## Command line

| Option | Effect |
|---|---|
| `--tray` | Start hidden in the system tray (used by "Start with Windows"). |
| `--selftest` | Write a list of every audio endpoint in every state to `%AppData%\SonicSwitch\selftest.txt`. |
| `--dump` | Write a read-only dump of endpoint properties to `%AppData%\SonicSwitch\endpoint-dump.txt`, for troubleshooting. |

## Your data

SonicSwitch stores its settings, backups and log in `%AppData%\SonicSwitch`. It does not collect or send any data, and has no network features: "Check for updates" simply opens this repository's releases page in your browser.

## Building from source

You need Windows 10/11 and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet run --project src                  # run from source
dotnet test tests\SonicSwitch.Tests.csproj  # unit tests
pwsh tools\Package-Release.ps1            # release packages in dist\release
```

`Package-Release.ps1` builds the portable and lite zips, and the installer if [Inno Setup 6](https://jrsoftware.org/isinfo.php) is installed. Pushing a tag such as `v1.0.0` makes the included GitHub workflow build and attach them to a release.

### Project layout

```
src/            application source (Core = audio engine, UI = windows, theme, tray)
src/Assets/     icons and logos (embedded)
tests/          unit tests for the priority logic
installer/      Inno Setup script
tools/          packaging script and static checks (encoding, UI wiring, contrast)
docs/           logos and architecture notes
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for how the audio engine is structured.

## Known limitations

- Default devices are switched with a Windows interface (`IPolicyConfig`) that Microsoft does not document, although it has been stable for many Windows versions.
- SonicSwitch cannot hide a device from Windows' own Sound Output list. The only Windows call that removes a device from that list disables it, which can break software that needs the device.
- The microphone level meter briefly opens a capture stream (audio is measured, never recorded). A microphone in exclusive use by another app may refuse it.
- Device type and "virtual device" detection use heuristics (connection type, form factor, name). Devices that cannot be classified with confidence cannot be renamed.
- Some devices, notably Bluetooth ones, report volume in coarse steps, so the volume lock accepts a difference of up to half a step.

## License

Released under the [MIT License](LICENSE).

<p align="center">Designed and built by <b>Himel Biswas</b> &middot; <a href="https://github.com/himelbiswas500">github.com/himelbiswas500</a></p>
