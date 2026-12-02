# Fantec design

Windows fan controller. Reference: Fan Control (features only; its source is closed and its UI is not copied).
Goals: low resident footprint, clean, easy. UI language: English. Target: desktop PCs, Windows 10 1809+ / 11, x64.

## Hard constraints for this stage

- **No hardware access.** Nothing that is run, tested or started by default may read or write hardware: no
  LibreHardwareMonitor open, no PawnIO, no firmware variable call, no WMI sensor query. The default and only backend
  exercised is the simulator. Hardware backends are written and compiled but never executed.
- Keep the separate FanWorkbench project outside this work.
- Fantec.Hardware and firmware writes require an explicit opt-in at run time (`--hardware`), default off.

## Approaches considered

| Approach | Trade-off | Result |
|---|---|---|
| C# / .NET 10, AOT service + on-demand WinUI 3 UI | LHM reuse, UI costs nothing when closed; two processes | chosen |
| WPF single process | fastest to write, no official AOT, UI stays resident | rejected |
| Rust / C++ native | smallest, no mature hardware library in Rust | rejected |

Layout: design E (table + curve editor), chosen by the owner, plus left sidebar and profile slots. No preset profiles.

## Projects and ownership

| Project | Owner | Content |
|---|---|---|
| `src/Fantec.Contracts` | shared, changes need both sides | DTOs, IPC method names, JSON source generation |
| `src/Fantec.Core` | backend | curves, sensors, control engine, calibration, pairing, profiles, drafts, rules, simulator |
| `src/Fantec.Bios` | backend | pure-data HwmSetupData codec, curve fitting, export plan |
| `src/Fantec.Hardware` | backend | LHM backend, Win32 firmware variable store; compiled only |
| `src/Fantec.Service` | backend | host: Windows service or console; named pipe server |
| `src/Fantec.Client` | backend | pipe client |
| `src/Fantec.Cli` | backend | `fantec` CLI and `fantec mcp` stdio server |
| `src/Fantec.App` | frontend | WinUI 3 UI |
| `src/Fantec.Tray` | frontend | Win32 tray process |
| `tests/*` | same owner as the code | xUnit |

## Parity list (Fan Control V28x)

Controls: enable, curve or manual, manual pairing, automatic pairing, calibration (start, stop, min/max RPM, RPM-duty
graph), avoid regions, manual calibration edit, step up/down %/s, start %, stop %, offset % (decimal), minimum %,
maximum %, nickname, hide, progressive kick-start, drift detection between calibration and reality.
Curves: Linear, Graph (free points, configurable range), Mix (max, min, average, sum, subtract), Trigger
(response up/down), Flat, Sync (absolute/proportional offset, loop detection), Auto (idle/load, deadband, step), RPM
mode for every type, hysteresis up/down, response up/down, ignore hysteresis at min/max.
Custom sensors: time average (1-3600 s), mix, offset (absolute/proportional), file; nested; allow-missing option.
App: °C/°F, light/dark/system theme, accent colour, tray icons (several, temperature or fan %, colour), profile switch
from tray, start with Windows, start minimised, startup delay, service mode, sensor source switches, storage interval,
exclude USB storage, refresh, missing-sensor list, sleep/resume, assisted setup, keyboard shortcuts, plugins, import
from another config, save/load a file anywhere, CLI `-c -w -m -r -e -sc`.
A missing/NaN source drives the fan to 100 %.
Out of scope now: update checks and translations (no release channel, English only).

## Improvements and extensions

1. **Per-fan offset** on a shared curve. Fan Control has an absolute one; Fantec has absolute and proportional.
   Order: curve output → offset → avoid regions → min/max clamp → start/stop → step limit. Example: 50 % curve, −10 pp → 40 %.
2. **Batch calibration**, see below.
3. **Hidden group.** A fan with no paired RPM sensor, or hidden by the user, moves to a collapsed "Hidden" group below the
   main table. Setting `hideUnpaired`, default on. Off shows them in the main table. Nothing is lost by hiding.
4. **Draft recovery** ("Last unsaved"). Every edit is written to a draft journal within 2 s (atomic replace, one `.bak`).
   On start the draft is what runs, so an unsaved change survives a reboot or crash. UI offers Save / Discard.
   Undo/redo 50 steps.
   Loading a slot, importing or discarding while there are unsaved changes first keeps them as **Last unsaved**, a separate
   entry in the Profiles list that can be restored later and also survives a reboot. Only one is kept; restoring while the
   current state is unsaved swaps the two. Saving the current state clears nothing else.
5. **Profile slots**: 4 empty slots, up to 10, rename, save (confirm overwrite), load, clear. No presets. A
   used slot shows its save date. About lives inside Settings, not in the sidebar.
   A profile holds fans, curves and curve sources; custom sensors, pins and settings are global.
6. **CLI** and **MCP** for agents. Both are always available to users who can open the pipe. MCP never exposes
   firmware writes, settings, file transfers or shutdown.
7. **Critical temperature override**: any chosen sensor over its limit forces 100 % until it falls 5 °C below.
8. **Kick-start**: a stopped fan that should run gets a duty rising from its start duty.
9. **Automatic profile rules**: process running, time of day. Priority ordered; manual load suspends rules until cleared.
10. **Boost**: all fans to N % for M minutes; **temporary override** per fan with expiry.
11. **History** ring buffer (10 min at 1 Hz) and event log.
12. **Fan Control config import** (JSON), reporting anything it could not map.
13. **Curve evaluation**: "what would this curve output at T" for UI, CLI and MCP.
14. **BIOS export**, see below.

## Assisted setup

Shown on first launch (`Settings.SetupCompleted == false`), and from Settings later. Steps: welcome and safety note → sensor
sources → pair fans (automatic, editable) → identify and name each fan (spin one up briefly) and set its role → calibrate
(all paired fans selected) → done. Every step can be skipped; leaving half-way keeps what is already done.

## Calibration

Entry points: **Calibrate** and **Pair** buttons at the top right of Home, and assisted setup.


Goal: simple and lenient. RPM jitter never fails a fan.

- Select one or many paired fans. Every second fan starts at 100 % and sweeps down, the others start at 0 % and sweep
  up. Then each reverses, so every fan gets both directions (start and stop differ by hysteresis). The coarse steps
  move together, so the sum of duties stays about constant.
- Duty changes ramp at 20 %/s.
- Coarse 10 % steps, then 2 % steps between the last stopped and the first spinning duty in each direction.
- Each point waits a fixed 2 s, then records the median RPM of the next 3 s. It counts as spinning when the lowest
  sample is above 15 RPM and at least half the median. A fan that never spins gets an error, the others keep their results.
  The simulator refreshes once per second and reports integer RPM from two pulses per revolution, using a 1 MHz
  timer and small seeded timing jitter.
- A pump never goes below the configured floor (60 % by default).
- Each fan returns to its prior control when it finishes. Cancel restores every fan without results.
- Progress: per fan phase, duty, RPM, percent and remaining seconds.

## BIOS export: MSI MPG B850M EDGE TI MAX WIFI (MS-7E92), BIOS 1.A33

Established by offline static analysis. The checked-in field inventory records the source evidence:

- Fan settings live in NVRAM variable `HwmSetupData`, GUID `B4B6D1E7-039D-4CEF-8742-BA34DA443ECE`, size `0x3B4`.
  All 293 fields: `docs/research/msi-7e92-1a33-hwmsetupdata.json`.
- `HardwareMonitorCorePei` reads the variable at boot, so a write takes effect after a restart.
- Vendor `MsiApServiceSmi` saves it with attributes 7 (NV|BS|RT), so the firmware treats it as runtime accessible.
- 8 headers, **4 points each**. The variable has storage for 7 and a `level select` field (4-7, default 4), but the menu
  suppresses that field unconditionally, so 4 is what the board offers. Fantec never changes it. 0-100 °C, 0-100 %, sources CPU Core / System / MOS /
  Chipset A, step up/down time, PWM/DC mode, critical temperature, DC voltages in 1/100 V (0-1200).
- Not established: whether Windows may write it on the running board, whether anything else checks it, and whether a
  Rev 2 board uses the same BIOS and layout.

Design: `Fantec.Bios` turns a Fantec curve into at most 4 points, maps the source
(unsupported source, RPM mode, Auto, Trigger, Sync → refused with a reason; Mix → sampled only if all inputs share one BIOS
source), shows the maximum fitting error, and produces a patched copy of a supplied base buffer plus a field diff. Only known fan
fields may change. Fantec never writes the firmware variable.

## Runtime

Service (AOT) owns state, 1 Hz loop, named pipe `fantec-v1` (JSON lines), ACL: service account, SYSTEM, Administrators,
authenticated users. On exit, pause or sleep all outputs go back to firmware control.
Data: `%ProgramData%\Fantec` in service mode, `%LocalAppData%\Fantec` in console mode, or `--data-dir`.
