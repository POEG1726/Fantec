<p align="center"><img src="assets/fantec.png" width="96" alt="Fantec icon"></p>

<h1 align="center">Fantec</h1>

<p align="center">An open source alternative to Fan Control for Windows desktop PCs.</p>

![Fantec home screen](docs/images/home.png)

Fantec controls your fans from temperature curves. A small native service does the work, so the window can stay closed.

> **Beta.** Tested with the built-in simulator and on one board (MSI MS-7E92, BIOS 5.A12, Nuvoton NCT6687DR), where sensors, fan duty, hand-back to the BIOS and service stop worked. Calibration has been simplified since and has only run against simulated fans. Pairing and other boards have not been tried. Keep an eye on temperatures and speeds the first time you enable a fan.

## Features

- **Everything on one screen.** Fans and curves as cards with live values. Each curve opens in its own editor.
- **Your own order.** Arrange fan and curve cards on Home by dragging them. The order is saved and one drag is one undo step.
- **Every curve type you know.** Linear, graph, mix, trigger, flat, sync and auto, in percent or RPM, with hysteresis and response time.
- **Per-fan offset.** Share one curve and shift a single fan. A 50 % curve with an offset of −10 runs that fan at 40 %. Offsets can also be proportional.
- **Calibration.** Select several fans at once. Fantec measures them together in both directions and finds where each fan starts and stops.
- **Automatic pairing.** Fantec finds out which speed sensor belongs to which fan. Fans without a sensor move to a hidden group.
- **Custom sensors.** Mix, time average, offset and file sensors, which can be nested.
- **Profile slots and recovery.** Empty slots you fill yourself, plus a *Last unsaved* entry that survives a crash or a reboot.
- **Safety.** A missing temperature source or a critical temperature means 100 %. A stopped fan is kicked with a rising duty. Pausing or stopping Fantec returns every fan to the BIOS.
- **Control before sign-in.** With *Start with Windows* on, the service runs from boot, so your curves apply before anyone signs in.
- **Quick start.** Fans are under control about a second after the service starts. Memory sensors take a few seconds to read, so they join later. Until then, fans that follow them stay on the BIOS curve instead of jumping to 100 %.
- **Automatic profile switching.** Rules load a profile slot when a chosen program runs.
- **Pause and boost.** Hand every fan back to the BIOS until you resume, or run all fans at 100 % for 15 minutes.
- **Tray icons** that show a temperature or fan speed next to the clock.
- **Assisted setup** on first launch: sensors, pairing, naming and calibration.
- **CLI and MCP** so that scripts and agents can read and control Fantec, locally or over SSH.
- **Fan Control import.** Reads existing configurations and lists anything it could not map.
- **BIOS curve plan** for the MSI MPG B850M EDGE TI MAX WIFI (BIOS 1.A33 and 5.A12). It fits a curve to the board's four points and patches an offline dump. It does not write to firmware.

## Install

1. Install the [PawnIO](https://pawnio.eu/) driver. Motherboard and CPU access needs it.
2. Download the installer from [Releases](../../releases) and run it. It is not signed, so Windows SmartScreen may warn you.
3. Close other fan software, open Fantec and follow the assisted setup.

Fantec needs Windows 10 version 1809 or later, 64 bit.

**Start with Windows** is off by default. After a reboot the BIOS controls the fans until you open Fantec, which starts the installed service without administrator privileges. Turn on **Start with Windows** in Settings to launch the service at boot, before sign-in, and the tray icon at sign-in. Closing the window keeps fan control running. Choose **Quit** in the tray to return the fans to the BIOS and stop the service completely. Open Fantec again to resume control; the fans are back under control within about a second.

To look around without touching any hardware, run `Fantec.App.exe --demo`. It uses simulated fans.

## How it works

| Process | Job | Runs |
| --- | --- | --- |
| `Fantec.Service` | Control loop, profiles, calibration | When you open Fantec, or at boot if enabled |
| `Fantec.Hardware` | Sensor and fan access through LibreHardwareMonitor | Started by the installed service |
| `Fantec.Tray` | Tray icon and Quit menu | When you open Fantec, or at sign-in if enabled |
| `Fantec.App` | Window | Only while open |
| `fantec` | CLI and MCP server | On demand |

The service, tray, window and CLI are compiled ahead of time to native code. They talk over a local named pipe.

Guides: [CLI and MCP](docs/agents.md) and [hardware and BIOS export](docs/hardware-and-bios.md).

## Build

You need the .NET 10 SDK and the Visual Studio 2022 C++ build tools.

```powershell
dotnet test Fantec.slnx
```

```powershell
./build/package.ps1
```

The second command publishes every component and builds the installer.

## License

[MIT](LICENSE). Fantec uses [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0). PawnIO is installed separately. Third-party notices are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Fantec is not affiliated with Fan Control, MSI or any other vendor.
