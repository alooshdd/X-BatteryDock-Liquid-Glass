# X-BatteryDock

A very light Windows 10/11 taskbar app: battery of wireless devices, volume/media strip, EQ profiles,
mic boost, phone battery over home Wi-Fi, a Bluetooth audio receiver, and Android screen mirroring. C# 5 / WinForms.

## Build
    build.bat
Uses the `csc.exe` that ships with Windows. The combined build downloads the official scrcpy v5.1 archive,
checks its pinned SHA-256, and embeds it in BatteryDock.exe. `BatteryDock.exe --exit` closes a running copy before rebuilding.

Details: `README.txt`. Phone battery setup (Arabic): `PHONE.txt`.

Run `update.bat` from a Git checkout to update the installed copy in `%LOCALAPPDATA%\Programs\BatteryDock`. It fetches `origin/main` and builds a separate temporary snapshot, leaving local edits untouched. The existing executable and settings are backed up before installation; incomplete builds are rejected. Git discovery can be checked without updating with `update.bat --check-git`.

## Custom taskbar

Enable **Custom taskbar** under **General** to use the floating BatteryDock bar. The bar contracts when nothing is playing, and expands to show media controls when playback starts. Pinned apps and app order are retained. The notification arrow and the sound and network buttons open BatteryDock panels; actions that require Windows Settings are labeled accordingly.

Click Start or tap either Windows key on its own for the Liquid Glass launcher. Windows key shortcuts still go to Windows; right-click Start for the native Start menu. The launcher has searchable apps and recent files, categories, a strip for open apps and apps launched from the launcher during the current session, a local clock, a calendar, and quick actions. The Baghdad weather card uses [Open-Meteo](https://open-meteo.com/) for personal use, sends only the fixed city's coordinates, and shows an unavailable state when it cannot fetch a reading. See [the optical glass notes](LIQUID-GLASS.md) for rendering details.

Choose **Restore Windows taskbar** from the bar's context menu to switch back. A separate recovery process restores Explorer after a crash. Use a bottom taskbar with auto-hide disabled. This branch is a standalone tested build; use its own build script for this version, because the standard updater fetches origin/main.

## Open items
- [ ] Island: guard Tick/Render with try/catch; skip Render while hidden; refresh battery chips while open
- [ ] `sound-build/DockTest.cs`: 8 checks still expect the old default phone name
- [ ] Intermittent ObjectDisposedException in the "Arabic UI" test
- [ ] Receiver tab: turning auto-reconnect off while waiting does not release the connection until Close
- [ ] Mic boost does not take effect on some headsets (suspected: Windows Voice Clarity)
- [ ] Real-device testing: Bluetooth audio receiver, phone charging flag
- [ ] No battery for some 2.4 GHz receivers (e.g. 25A7:FA17)

## Rules
Device access is read-only: do not send HID output/feature reports. Never commit `.ini` files (they hold the phone token).
Phone Mirror is an owner-approved exception: after the user selects a phone and clicks Connect, scrcpy opens a separate window and forwards mouse and keyboard input to that phone, with audio disabled. It installs scrcpy's temporary server on the selected Android phone through ADB. The control panel automatically discovers USB devices and previously paired Wireless debugging devices; the user selects a device by model name without entering an address. The compact Phone taskbar button uses the Liquid Glass theme and a phone-touch control glyph; it toggles the blurred, translucent panel, and hiding it keeps the mirror window running. The mirror has a black background and a maximize/restore control that preserves the phone's aspect ratio. Bluetooth PAN can carry ADB only when Android exposes a paired, discoverable network debugging connection; it is not direct Bluetooth video. Device addresses stay in memory only and are not written to diagnostics.

Source filenames are case-sensitive in Git. Edit `BatteryDock.cs`, `CustomTaskbar.cs` and `SoundModule.cs` with these exact names; lowercase duplicates overwrite the same files on Windows. The updater prefers these canonical names when reading older archives containing duplicates.
