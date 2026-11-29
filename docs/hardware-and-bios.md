# Hardware host and BIOS export

The console service defaults to the simulator. The installed Windows service explicitly opts into hardware with `--hardware`. The package places the managed, self-contained Windows x64 hardware host under `Hardware/` beside the service. LibreHardwareMonitorLib and its dependencies run in that child process. The Native AOT service communicates with it over redirected streams.

The hardware host releases its controls on shutdown, pipe EOF, or an eight-second heartbeat timeout. It releases controls before suspend and resumes heartbeat monitoring after wake. If communication fails after controls were acquired, the service closes the original pipe and waits for the child to exit. It can then use a fresh hardware host to request firmware defaults only for the acquired controls. A failed recovery is logged. Restoration depends on the driver and device accepting the command. The hardware and firmware paths were verified by compilation.

The installer uses the standard Unicode NSIS bootstrap and installs the x64 payload using the 64-bit registry and Program Files directory. A normal installation or upgrade registers and starts the service. If it cannot start, setup preserves the installation and shows the failure. The finish page links to the separate PawnIO driver and offers to open Fantec as the desktop user. Build with `build/package.ps1`. Use `-SkipInstaller` for a portable-only build or `/NOSERVICE` when installing without service and tray startup registration. [PawnIO](https://pawnio.eu/)

Calibration and pairing refuse to start when a visible CPU or GPU sensor is already at the temperature limit. They ignore hidden sensors and log initially hot inputs from other groups. If an expected tachometer reading goes missing during either operation, duty holds while the operation waits up to three seconds for the signal.

Fan labels come from LibreHardwareMonitor's control sensors. Fantec strips a trailing “Control”, uses a more specific tachometer label when the device and sensor index match, and qualifies generic or duplicate labels with the device name. A nickname can replace the label in the app and CLI. These labels do not establish a hardware channel mapping to MS-7E92 BIOS headers.

The Pump role imposes the configured minimum duty when Fantec controls the output. A fan attached to a pump header can use the Case role to remove that protection. Switching to or from Pump clears the prior calibration and start and stop thresholds.

Hardware storage sensors update at the configured interval. The host excludes USB and UASP storage from periodic reads when `ExcludeUsbStorage` is enabled, and skips periodic storage reads when the Storage source group is disabled. LibreHardwareMonitor still discovers storage devices to classify them.

## MS-7E92 BIOS 1.A33

The exporter works from the [offline HwmSetupData field inventory](research/msi-7e92-1a33-hwmsetupdata.json). Provide the 948-byte variable buffer as Base64 to receive a patched copy and per-field diff. The preview can run without a buffer using the field inventory defaults.

A plan can change Smart Fan Control, the BIOS source, and the first four temperature and duty points of each assigned header. In DC mode it updates the corresponding first four voltage fields. The setup firmware rounds in increments of 12 units of 1/100 V and corresponds one integer duty percent to 0.12 V. Encoding `voltage = duty × 12` matches that relationship, including both endpoints. Mode, level select, critical temperature, step times, and all inactive points retain their original bytes. A base buffer whose active level count differs from four is refused for that header.

The fitter searches the integer temperature and duty grid jointly for four strictly ascending points. It rounds the requested duty up at each source breakpoint and fitted knot. Meeting those bounds also keeps the fit at or above the unrounded request between samples over 0–100 °C. If the board's point rules prevent that, the fitter minimizes the largest shortfall first and reports its size and temperature range. Among fits with the smallest shortfall, it minimizes the largest overshoot of the unrounded static request. The plan reports that overshoot as `MaxError`, in percentage points. Firmware step times and critical behavior are independent of the static fit.

A dynamic program treats each possible temperature and duty pair as a node. At each of the four points it keeps the least prefix error for that node because subsequent choices depend only on that point. Each segment's error is its worst source breakpoint or endpoint error. An upper envelope computes these segment costs across the integer duty rises. A reachability pass tightens the search bound before the dynamic program compares the exact candidate costs.

The request includes the fan's absolute or proportional offset and duty clamps. A pump role also applies `PumpMinimumDuty` as a floor. The supported sources are CPU Core, System, MOS and Chipset A. All temperature-dependent inputs of a mixed curve must use the same supported source. Flat inputs contribute constants.

The compile-only Win32 firmware store requires the hardware flag, the exact supported board and full BIOS identity, and the correct variable length. It validates the allowed byte ranges and values, saves and verifies the original buffer plus its attributes, requests explicit confirmation, and compares the payload with a read-back. The backup starts with the original attributes as a little-endian 32-bit value followed by the raw buffer. A read-back mismatch reports the failure and leaves the verified backup available. The service, CLI, and MCP expose offline export only.
