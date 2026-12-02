# Verbose Log Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An opt-in log that shows where time goes between a click in the window and a fan following the change.

**Architecture:** The service formats its own trace lines and pushes them as a `trace` pipe event to UI sessions while `Settings.VerboseLog` is on. The app writes those lines and its own lines (request round trips, UI thread stalls, snapshot gaps, connection changes, service events) to one rolling file through `TraceFile` in Fantec.Client.

**Tech Stack:** .NET 10, WinUI 3, System.Text.Json source generation, xUnit.

**Spec:** docs/superpowers/specs/2026-12-02-verbose-log-design.md

## Global Constraints

- Off by default. While off, the service builds no trace lines and pushes nothing extra.
- File `%LocalAppData%\Fantec\logs\verbose.log`; at 1 MB it becomes `verbose.1.log`, replacing the old one. Never more than 2 MB.
- Line format: `yyyy-MM-ddTHH:mm:ss.fffZ [ui] text` or `[svc]`.
- Thresholds: UI stall 250 ms, snapshot gap 2.5 × update interval, fast reads under 50 ms skipped, follow window 10 s, slow control tick over 200 ms or over the update interval.
- No AI attribution in commits. Keep code plain: no guards or recovery machinery beyond what the spec asks.

## Review Focus

- A settings edit names no fan: the follow window must only report fans whose status or target changed, so typing in Settings does not flood the log.
- A curve-following fan's target moves every tick: its window must still close once applied meets target.
- The log file is locked or the folder is missing: writing must not throw into the UI or the pipe reader.
- Several UI windows connected: each gets the trace lines once.
- VerboseLog turned off mid-window: lines stop at once.

---

### Task 1: Setting, line format, file and client events

**Files:**
- Modify: `src/Fantec.Contracts/Model.cs` (Settings), `src/Fantec.Contracts/FantecJsonContext.cs`
- Create: `src/Fantec.Contracts/TraceText.cs`, `src/Fantec.Client/TraceFile.cs`
- Modify: `src/Fantec.Client/FantecClient.cs`
- Test: `tests/Fantec.Backend.Tests/VerboseLogTests.cs`

**Interfaces:**
- Produces: `Settings.VerboseLog` (bool, default false); `[JsonSerializable(typeof(string))]`;
  `static string TraceText.Arguments(PipeArguments? args)` — short summary, e.g. `fan cpu enabled manual 60 curve -`, `fan cpu duty 60 for 30 s`, `duty 100 for 900 s`, empty for none;
  `static bool TraceText.IsRead(string method)`;
  `sealed class TraceFile(string directory, long maxBytes = 1_048_576)` with `void Write(string source, string text)` (thread-safe, swallows IO errors) and `string Directory`;
  `FantecClient.TraceReceived` (`Action<string>`, raised for `trace` events) and `FantecClient.CallTraced` (`Action<string>`, raised after every call with `method summary N ms ok|Code`).

- [ ] **Step 1: Tests** — `TraceFileRollsOverAtTheLimit` (maxBytes 200, write 10 lines of 40 chars → `verbose.log` and `verbose.1.log` exist, each ≤ 200 bytes, newest line in `verbose.log`, lines match `^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z \[ui\] `); `ArgumentsDescribeFanChanges` (`new PipeArguments { FanId = "cpu", Duty = 60, Seconds = 30 }` → contains `cpu` and `60`).
- [ ] **Step 2: Run** `dotnet test tests/Fantec.Backend.Tests --filter VerboseLogTests` — fails to compile.
- [ ] **Step 3: Implement** the interfaces above.
- [ ] **Step 4: Run** the filter — PASS.

### Task 2: Service trace

**Files:**
- Create: `src/Fantec.Service/ServiceTrace.cs`
- Modify: `src/Fantec.Service/ServiceHost.cs`
- Test: `tests/Fantec.Backend.Tests/VerboseLogTests.cs`

**Interfaces:**
- Consumes: Task 1.
- Produces: `sealed class ServiceTrace(Action<string> send, TimeProvider clock)` with
  `void Request(ClientKind kind, string method, PipeArguments? args, TimeSpan waited, TimeSpan handled, string? error, Snapshot before)` — skips reads under 50 ms; opens follow windows (named fans from `args.Fan`/`args.FanId`, otherwise every fan, remembering each fan's status and target from `before`);
  `void Snapshot(Snapshot snapshot)` — logs status changes, and one line per open window fan (`fan cpu Manual target 60 applied 52 actual 50 rpm 1200 +0.25 s`) while it changed from its baseline or was named, closing when applied is within 0.5 of target and actual (if known) within 1 of applied, or with `not settled after 10 s`;
  `void Tick(TimeSpan took, int intervalMs)` — logs a tick over 200 ms or over the interval.
- ServiceHost creates it with a sender that pushes `trace` only to UI sessions, and calls it only while `engine.Document.Settings.VerboseLog` is on: waiting time measured before `lock (gate)` in RunSessionAsync, handling time around `Handle`, `Snapshot` from `engine.SnapshotReceived`, `Tick` around `engine.Tick`. Service events still arrive through `eventLogged`.

- [ ] **Step 1: Test** `VerboseServiceTracesAFanChangeToTheUi` — simulator ServiceHost (`--fast 4`), UI client subscribed to `TraceReceived`; with VerboseLog off, `OverrideFanAsync("cpu", 60, 30)` yields no lines within 1 s; after `UpdateSettingsAsync(VerboseLog = true)` the same call yields a line containing `overrideFan` and a line starting `fan cpu Override` with `target 60`.
- [ ] **Step 2: Run** — fails.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the filter — PASS; then the full suite.
- [ ] **Step 5: Commit** tasks 1 and 2.

### Task 3: App wiring and the Settings switch

**Files:**
- Modify: `src/Fantec.App/Services/Session.cs`, `src/Fantec.App/Views/SettingsView.cs`

**Interfaces:**
- Consumes: Task 1. Session owns one `TraceFile` at `%LocalAppData%\Fantec\logs`, enabled while `Document.Settings.VerboseLog` is true.
- Session, when `Client is FantecClient`: writes `[svc]` lines from `TraceReceived` and `EventLogged` (`event Warning message (id)`), `[ui]` lines from `CallTraced`, connection lost/restored, snapshot gaps over 2.5 × `UpdateIntervalMilliseconds` (measured on arrival), snapshot waits over 250 ms between arrival and the UI handler, and UI thread stalls from a 100 ms `DispatcherQueueTimer` heartbeat whose gap exceeds 350 ms (`UI thread blocked N ms`). The timer runs only while enabled.
- Settings page: section "Diagnostics" with toggle "Verbose log", note "Records slow responses and how fans follow your changes, for bug reports. Up to 2 MB.", and row "Log folder" with button "Open" (creates the folder, opens Explorer).

- [ ] **Step 1: Implement.**
- [ ] **Step 2: Build** `dotnet build src/Fantec.App/Fantec.App.csproj` — 0 errors.
- [ ] **Step 3: Check** with the demo service: turn the switch on, change a fan, see `[ui]` and `[svc]` lines in the file; turn it off, nothing more is written.
- [ ] **Step 4: Commit**, merge into main.
