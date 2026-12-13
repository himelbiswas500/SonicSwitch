# Changelog

All notable changes to SonicSwitch are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/).

## [Unreleased]

- Fixed: Bluetooth earphones that Windows re-added under a new endpoint ID (after re-pairing) showed up twice, the old copy staying behind as "Not detected". The earphones now take over the old entry's place and settings.
- Tab switching is smooth: every tab and sub-tab uses one light slide-in (no per-item fading, nothing disappears), and heavy page refreshes wait until it has finished.
- Removed leftover text about the virtual-device setting that no longer exists, and unused code and theme entries.
- **Priority list is the only rule.** Removed "Use this device now", the tray "Switch output / Switch microphone" menus and the next/previous-device shortcuts: manual picks could hold a device against your list. The default device is always the highest-priority available one (drag to change it).
- Your priority order is written to disk right after every change, and a last-good copy (`config.json.bak`) is used if the main file is ever damaged, so the order is never lost.
- Fixed: a pause caused by another app fighting the default could be forgotten when a retry for the other direction was scheduled; the wake-up timer now keeps the earliest due time and re-arms until every pause has ended.
- Settings simplified: the priority list decides everything, so these options are gone and always behave the way you would want: automatic switching starts on at every launch (the on/off switches stay on the Devices tab), another app's change is always undone, a better device always wins when it returns, virtual devices are normal devices (their list position decides), and all three Windows roles (games and system sounds, media, calls) follow the list. Bluetooth microphones are skipped by default. On the very first scan, physical devices start above virtual ones.
- Removed redundant buttons: Duplicate profile, Refresh usage (Diagnostics > Refresh does both), Tools > Refresh devices (use the refresh button on Devices), and in Settings > Logging "Apply limits now" and "Export log" (limits apply automatically; Tools > Export diagnostics includes the log).
- Smooth scrolling: wheel and touchpad scroll by the real amount (touchpads were far too fast); device lists scroll per pixel.
- Added a maximize / restore button to the title bar.
- The release script also leaves the ready-to-run exe in an `exe` folder.
- Tab animations (quick, about 0.15 s): every tab slides in a little from the direction you are moving and fades in, its cards follow almost at once, the selected-tab underline glides in, and the Output/Input and Playback/Microphone switches animate the same way.
- Refined interface: flat graphite theme, underline navigation, compact device rows, quieter labels.
- Removed the "Preferred" label from the device list.
- Log files: one file per day, with Settings > Log files to choose how many days to keep, the maximum total size, and to turn logging off. Old oversized logs are cleaned up at startup.
- Tray menu: matches the new theme and all text is readable.
- Every device row has a Test button: playback devices play the test tone on that device, microphones have Listen (hear it live through your output; stops on click, when the window closes or when the device disconnects).
- Disconnected devices: pin a device (or let Bluetooth earphones pin themselves) so it stays in its slot, dimmed and labelled "Disconnected"; per-device Remove button; "Forget disconnected" keeps pinned devices and now sticks.
- Hides the extra Bluetooth "Hands-Free" playback entries; optional "don't switch the microphone to Bluetooth automatically".
- Safety switch (Tools and tray): pause all automation and volume locks in one click.
- A persistent warning when another app keeps changing your default device.
- Fewer interruptions to playing audio: SonicSwitch ignores the notification for its own default-device change, reacts to a microphone change only for the microphone (and to an output change only for the output), and pauses much sooner (3 switches in 10 s, or 4 in 30 s) when another app or a flapping Bluetooth device keeps undoing its switches.
- Sleep and resume: after waking, SonicSwitch refreshes its volume-lock and notification connections, re-reads the devices, and takes one more look 12 s later for slow Bluetooth reconnects.
- Health check in Tools > Diagnostics.
- Settings and Tools reorganized: shortcuts and all logging controls are in Settings; safety, device maintenance, usage and version are in Tools.
- Tab switching is instant (no fade/flash) and page data loads after the page is drawn; notifications show the app name "SonicSwitch".
- Output/Input and Playback/Microphone switches no longer flash; the tray menu is painted by the app itself (dark rows, light text, subtle hover).
- Microphone test: also measures the captured audio directly and explains why it cannot start or hears nothing.

## [1.0.0]

First public release. See `RELEASE_NOTES.md`.
