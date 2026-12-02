# CLI and MCP

Start the simulator and use the same pipe name on the server and clients.

```powershell
Fantec.Service.exe --simulate --demo --data-dir .\fantec-data --pipe fantec-demo
fantec --pipe fantec-demo get-snapshot
fantec --pipe fantec-demo --json get-document
```

The default pipe is `fantec-v1`. Omit `--demo` for a fresh document with unpaired fans under firmware control. The CLI shows a human-readable result by default. Use `--json` for a single camel-case JSON result on stdout. Errors go to stderr with an exit code of 1 for service or command errors and 2 for invalid inputs.

## CLI commands

Run `fantec --help` for command arguments. Document objects use the same shape as `get-document --json`. Commands that accept a curve or custom sensor object take a JSON file containing one object with its `type` discriminator. Use IDs from the document or snapshot and slot indexes as reported by the document.

| Task | Commands |
| --- | --- |
| Inspect state | `get-document`, `get-snapshot`, `get-history [ids...]`, `get-events [max]` |
| Edit state | `upsert-fan <fan.json>`, `upsert-curve <curve.json>`, `delete-curve <id>`, `upsert-custom-sensor <sensor.json>`, `delete-custom-sensor <id>`, `update-settings <settings.json>`, `evaluate-curve <curve.json> <temperature>` |
| Recover edits | `undo`, `redo`, `discard-draft`, `restore-last-unsaved`, `dismiss-draft-notice` |
| Manage profiles | `save-slot <index> [--overwrite]`, `load-slot <index>`, `rename-slot <index> <name>`, `clear-slot <index>`, `add-slot` |
| Transfer files | `export-file <path>`, `import-file <path>`, `import-fan-control <path>` |
| Control the service | `set-paused <true or false>`, `boost <duty> <seconds>`, `override-fan <fanId> <duty> <seconds>`, `refresh-sensors`, `shutdown` |
| Assist setup | `start-pairing <fanIds...>`, `cancel-pairing`, `start-calibration <fanIds...>`, `cancel-calibration` |
| Plan a BIOS export | `get-bios-targets`, `plan-bios-export <targetId> [assignments.json] [base-image.bin]` |

Temperatures are in Celsius, duties are percentages and durations are in seconds. Pass zero seconds to clear a boost or a fan override. Use `get-snapshot` to monitor calibration and pairing after starting either operation. A BIOS plan accepts an optional raw `HwmSetupData` buffer and returns the patched copy as `patchedBase64` in JSON. Assignments are optional: without them the plan maps the board's fans to their headers and takes each source from the fan's curve. Arguments are positional, so a base image needs an assignments argument before it. MCP takes named arguments and can pass the base image alone.

| Compatibility switch | Behavior |
| --- | --- |
| `-c`, `--config <file.json>` | Load a Fantec or Fan Control configuration into the running service. |
| `-w`, `--window` | Launch the sibling `Fantec.App.exe` with a window request. |
| `-m`, `--minimized` | Launch the sibling `Fantec.App.exe` with a minimized startup request. |
| `-r`, `--refresh` | Refresh sensors. |
| `-e`, `--exit` | Return fan outputs to firmware and stop the running service. |
| `-sc`, `--service-client` | Show status over the selected pipe when used alone. Forward the service-client request when opening the app. |

Compatibility switch meanings follow the public [Fan Control command-line documentation](https://getfancontrol.com/docs/#command-line-arguments).

## MCP over stdio

MCP is always available to anyone who can use the CLI. Configure the MCP client to launch the CLI as a subprocess with the arguments below.

```json
{
  "command": "C:\\Path\\To\\fantec.exe",
  "args": ["--pipe", "fantec-demo", "mcp"]
}
```

Use `tools/list` to discover the camel-case tools and their schemas. `getDocument` returns object IDs and `getSnapshot` returns current readings. For example, call `getHistory` with `{"ids":["temp.cpu.package"]}`, or call `boost` with `{"duty":80,"seconds":120}`. For a populated slot, `saveSlot` also requires `"overwrite":true`.

MCP does not offer settings changes, configuration file transfers or service shutdown. Use the CLI for those. The MCP BIOS operation is a dry run against a supplied buffer. Stdout carries only MCP protocol messages.

## Service and profile behavior

Console mode uses `%LocalAppData%\Fantec`. The installed service uses `%ProgramData%\Fantec`, which the installer restricts to SYSTEM and Administrators. `--data-dir` overrides the directory in both modes.

The installed service runs under LocalSystem. Administrators, SYSTEM, the service account and any signed-in user can use the named pipe, including users connected over SSH. File import and export use the caller's Windows permissions. The service records startup and runtime failures in `service-error.log` in its data directory.

Use `--fast <factor>` for simulator time scaling. `Fantec.Service.exe --demo` seeds a fresh data directory and recovers its journal on subsequent runs. `Fantec.App.exe --demo` starts a separate simulated service on a private pipe. [Hardware packaging and offline BIOS export](hardware-and-bios.md)

Manually loading a slot suspends automatic profile rules. Use `set-paused false` to resume the rules. Smaller rule priority numbers run first. Profile operations keep settings and custom sensors global. Fantec file import loads both the profile and global settings from the file.
