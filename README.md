# V3PowerMode

A lightweight replacement for **Minisforum Space**: it switches the power mode (Silent / Balanced / Performance) of the **Minisforum V3** tablet (Ryzen 7 8840U).

It's a ~20 KB system tray app instead of the 150 MB Electron app. It exists because Minisforum Space stopped working on recent Windows 11 builds (see [Why Minisforum Space broke](#why-minisforum-space-broke)).

## Features

- **Tray icon:** an icon shows the current mode: a dim moon for Silent, a level seesaw (green) for Balanced, a lightning bolt (red) for Performance. Left or right click opens a touch-friendly menu.
- **Verified switching:** after applying a mode, the app reads it back from the EC and retries up to 3 times.
- **Fan speed** shown in the menu and tooltip.
- **Mode persistence:** your mode is re-applied at startup and after resume from sleep.
- **Optional "Auto AC / battery":** pick a mode for each power source.
- **Starts with Windows** through a scheduled task, so there's no UAC prompt at every logon.
- **Command line:** `V3PowerMode.exe silent|balanced|performance|status`
- **"Restart into BIOS"** menu item, with a confirmation prompt.
- **CPU and system temperatures and both fan speeds** in the menu (read from the EC, refreshed every 5 s).
- **"Screen: low Hz on battery"** (optional): switches the panel to 60 Hz when unplugged and back to 165 Hz on AC. This is the single biggest battery saver on the V3. It uses the standard Windows display API, so no driver is needed. The switch never happens while the screen is off (modern standby): it waits until the screen is back on.
- **Log** in `%APPDATA%\V3PowerMode\V3PowerMode.log`: startup, sleep/wake, screen on/off, power source changes and every refresh-rate switch.
- **No mode lock:** unlike Minisforum Space, Performance mode is not blocked on battery.
- **Languages:** English UI, French when Windows is in French.

## Why Minisforum Space broke

Minisforum Space talks to the embedded controller (EC) through the **WinRing0** kernel driver. Recent Windows 11 updates add WinRing0 to the **Microsoft Vulnerable Driver Blocklist** because of [CVE-2020-14979](https://nvd.nist.gov/vuln/detail/CVE-2020-14979). The driver no longer loads, so Minisforum Space fails silently or does not start at all.

**Work in progress, no security trade-off needed:** a [PawnIO module for the V3](https://github.com/namazso/PawnIO.Modules/pull/181) has been submitted upstream. PawnIO is the signed WinRing0 replacement used by LibreHardwareMonitor and FanControl. V3PowerMode already supports it: once the module is released and signed, putting `MinisforumV3EC.bin` next to the exe makes the app use PawnIO instead of WinRing0, with Memory integrity and the driver blocklist left **on**.

Until then, there is no alternative path. There's no vendor WMI interface, and no AMD PMF driver that would tie the Windows power slider to the firmware modes. The EC channel the V3 uses (ports `0x68/0x6C`) is not covered by [PawnIO](https://github.com/namazso/PawnIO.Modules)'s signed EC module, which only allows the standard `0x62/0x66` ports.

## ⚠️ Requirements and security trade-off

To let WinRing0 load, turn off **both** of these in **Windows Security > Device security > Core isolation**, then reboot:

1. **Memory integrity**
2. **Microsoft Vulnerable Driver Blocklist** (often greyed out until memory integrity is off and you have rebooted once)

**This lowers your system's security.** While the driver is loaded, any process on the machine can abuse it to read and write physical memory. V3PowerMode unloads the driver when you exit it, but it is normally running all the time. Only do this if you understand and accept the risk.

## Install (easy way)

1. Make sure **Minisforum Space is installed**: V3PowerMode uses its signed WinRing0 driver, which is not redistributed here. You can uninstall Minisforum Space afterwards.
2. Download `V3PowerMode-vX.Y.Z.zip` from the [latest release](https://github.com/atrapet/V3PowerMode/releases/latest) and extract it.
3. Double-click **`Install.cmd`** and accept the admin prompt.
4. If the installer reports that Windows will block the driver, it opens the Core isolation page for you. Turn off the two settings described above, then reboot.

The app starts automatically after logon. Look for the colored badge in the system tray; it may be hidden under the `^` arrow.

To uninstall, double-click `Uninstall.cmd`. A copy is also kept in `C:\Program Files\V3PowerMode`.

The exe isn't code-signed, so Windows SmartScreen may say *"Windows protected your PC"*. Click **More info → Run anyway**, or build it yourself from source (see below).

## Build from source

You don't need to install anything. The build uses `csc.exe` from .NET Framework 4.x, which ships with Windows.

Minisforum Space must be installed: `build.cmd` copies Minisforum's signed `WinRing0x64.dll` / `WinRing0x64.sys` from `C:\Program Files\Minisforum Space\resources\assets\dll\`. They are not redistributed in this repository.

```bat
build.cmd
```

This produces `bin\V3PowerMode.exe` and copies the driver files next to it.

Then double-click `Install.cmd`, or run `install.ps1` from an elevated PowerShell. The installer:

- copies the app to `C:\Program Files\V3PowerMode`;
- disables Minisforum Space autostart (without uninstalling it);
- registers a `V3PowerMode` logon task with highest privileges;
- starts the app.

Settings are stored in `%APPDATA%\V3PowerMode\settings.ini`.

## EC protocol

Reverse-engineered from `minisforum.dll` (Minisforum Space 1.0.4, BIOS 1.05).

| Action | Command port `0x6C` | Data port `0x68` | Reply (read from `0x68`) |
|---|---|---|---|
| Set mode | `0xDE` | `1` Silent / `2` Balanced / `3` Performance | — |
| Get mode | `0xDE` | `0x04` | `0xB0` / `0xB1` / `0xB2` → 1 / 2 / 3 |
| Fan speed | `0xD5` | `0x18` (low byte), `0x19` (high byte) | RPM |

- Before each write, wait until **IBF** (bit 1 of the status port `0x6C`) is clear.
- Before reading a reply, wait until **OBF** (bit 0) is set.

Note: Minisforum's build of WinRing0 differs from upstream. `InitializeOls(char* driverDir)` takes the folder that contains `WinRing0x64.sys`, and NULL means the folder of the executable.

## Disclaimer

This project is unofficial and not affiliated with Minisforum. It writes directly to the embedded controller, and you use it at your own risk. It has only been tested on a Minisforum V3 with BIOS 1.05.

## License

MIT
