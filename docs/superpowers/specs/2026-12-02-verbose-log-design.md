# Verbose log

## Why

The user hunts two kinds of bugs: the window not keeping up with input, and fans that respond slowly after a change. Today nothing records what happens between a click and the fan: events live only in memory, `service-error.log` holds crashes, and the hardware process writes to stderr.

## Goals

- One file with one timeline that shows a change from the click, through the pipe and the service, to the duty written to the hardware and the fan following it.
- Show where time goes: the UI thread, the pipe round trip, the service queue, the hardware call, or the curve's own smoothing.

## Non-goals and anti-goals

- No per-second dumps of sensors or curve output. History already holds those.
- No log levels or filters to configure.
- The log must not grow large or fill with routine lines. Off by default; when off, the service produces nothing and the pipe carries nothing extra.

## Approaches

1. **One file written by the app (chosen).** The service pushes its lines to UI clients over the pipe and the app writes them with its own lines into one file in the user's profile. One timeline, readable without elevation. No service lines while no window is open, which is fine for UI-driven bugs.
2. Two files, one per process. The service file would sit in the admin-only data directory and the two would have to be merged by time stamp.
3. A service-only log. It would miss UI thread stalls and the pipe round trip as the app sees it.

## Design

- **Switch.** Settings gains `VerboseLog` (default false, a `set` property so older files keep the default). The Settings page shows a "Verbose log" toggle and an "Open log folder" button.
- **File.** `%LocalAppData%\Fantec\logs\verbose.log`, one line per entry: UTC time with milliseconds, `[ui]` or `[svc]`, then the message. At 1 MB the file is renamed to `verbose.1.log` (replacing the old one), so the log never takes more than 2 MB.
- **Service lines** travel as a pipe push event `trace` with a text payload, sent only to UI sessions and only while the setting is on.
- **App lines**
  - Every request: method, round trip in ms, result. Fan changes include the fan ID and the requested value.
  - UI thread stall over 250 ms, measured with a dispatcher heartbeat.
  - Snapshot push gap over 2.5 times the update interval.
  - Connection lost and restored.
- **Service lines**
  - Every request except fast reads (read methods under 50 ms are skipped): client kind, time waiting for the gate, time handling.
  - Fan status changes (Following, Manual, Override, Boost, Critical and so on).
  - Follow window: after a request changes a fan (or all fans, for boost), one line per control tick for that fan with target, applied and read-back duty, until applied reaches target or 10 s pass. This shows whether slowness comes from the curve's response time, the hardware, or a bug.
  - Hardware calls over 200 ms, control ticks that overrun the update interval, and hardware errors.

## Left to the builder

Exact line wording, where the heartbeat lives in the app, and how the service names the fans a request touched.
