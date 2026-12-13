# Architecture

SonicSwitch is a WPF application with a native-style tray icon. The audio logic lives in `src/Core`; windows, theme and tray live in `src/UI`.

## Threading model

- **One audio worker thread** (`AudioEngine`) performs every Windows audio (COM) call, one operation at a time. This serialises switching by construction.
- The UI never calls COM and never waits for the worker. It edits configuration under a short lock and posts a message.
- Windows notification callbacks (`IMMNotificationClient`, `IAudioEndpointVolumeCallback`) only post a message. The config lock is never held across a COM call, so a slow device cannot freeze the UI or deadlock.
- The worker sleeps in `Monitor.Wait` while idle. Debouncing uses a deadline, not a polling timer.

## Switching

Outputs and microphones use the same code (`FlowCtx`, `PlanFlow`, `ApplyFlow`) with separate priority lists and separate state. Each switch is verified by re-reading the default device. Manual requests are latest-wins and an in-flight switch abandons itself between roles when a newer request arrives. Failures use bounded exponential back-off, and a circuit breaker pauses automatic processing during event storms.

## Volume lock (`VolumeGuard`)

Every device has its own lock and level. Windows reports every volume change on the watched devices; the guard writes the target (tagged with a private context GUID so its own writes are ignored), reads it back, and retries a few times with short back-off if the device applied it late. There is no cool-down; under constant interference checks are coalesced to 250 ms but the lock stays enforced.

## Configuration

`%AppData%\SonicSwitch\config.json`, written atomically and coalesced (one write about a second after the last change). A backup is made before import, reset and clean-up actions.

## Theme

All colours live in `src/UI/Theme.xaml`; nothing else may hard-code a colour. `tools/check_contrast.py` verifies the contrast of the colour pairs the UI uses. Source files are ASCII-only (`tools/check_encoding.py`).
