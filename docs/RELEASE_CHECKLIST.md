# Release checklist (maintainers)

Run on a clean Windows 10/11 machine with real audio devices, using the packaged build (not a debug build).

## Before tagging
- [ ] `python tools/check_encoding.py`, `check_ui.py`, `check_contrast.py` pass.
- [ ] `dotnet test tests/SonicSwitch.Tests.csproj` passes.
- [ ] `pwsh tools/Package-Release.ps1` succeeds; the portable exe starts on a machine without the .NET SDK.
- [ ] Version shows 1.0.0 in: About page, exe properties (Details tab), installer, `RELEASE_NOTES.md`, `CHANGELOG.md`.
- [ ] Add screenshots of Devices, Volume, Tools, Settings and About to `docs/screenshots/` and reference them from the README.

## Functional
- [ ] Output: unplug/replug the top device; rapid clicks across 3+ devices; sleep/resume; `net stop audiosrv && net start audiosrv`.
- [ ] Input: reorder microphones (order persists after restart); unplug/replug the top one; the default follows the list.
- [ ] Volume lock: lock a playback device and a microphone with the padlock; drag the Windows slider fast and use volume keys; each settles on its locked level. Lock two devices at once; confirm they stay independent.
- [ ] Taskbar, tray, title bar and exe icons all show the SonicSwitch logo (unpin and re-pin any old shortcut first).
- [ ] Tray: open/close the menu repeatedly, also while devices connect/disconnect and while switching.
- [ ] Tools: every button (profiles, hotkeys, tone, microphone meter, export/import, restore defaults, diagnostics).
- [ ] Settings persist across restart; Start with Windows starts hidden in the tray.
- [ ] Text, contrast and clipping at 100/125/150% scaling and at the minimum window size.

## Resource measurements (`tools/Measure-Resources.ps1`)
| State | CPU (avg) | Working set | Threads | Handles |
|---|---|---|---|---|
| Tray, idle 10 min | | | | |
| Window open, idle | | | | |
| During rapid switching | | | | |
| After 1 h of use | | | | |

## Publishing
- [ ] Tag `v1.0.0`; the workflow attaches the packages and `SHA256SUMS.txt` to the release.
