# Automation Contracts

Sussudio exposes a newline-delimited JSON automation protocol over a local
Windows named pipe.

## Transport and shared contract source

- Default pipe name: `SussudioAutomation`.
- Environment override: `SUSSUDIO_AUTOMATION_PIPE` (set on both app and client
  processes). Client flags (`ssctl --pipe`, `AutomationClient --pipe`/`-p`)
  override the environment variable.
- Source of truth: `Sussudio.Automation.Contracts/` owns numeric command IDs,
  manifest revision, protocol constants, payload keys, readiness gating,
  timeouts, path policy, CLI help text, MCP descriptions, and pipe security
  policy.
- `tools/Common/` holds shared helpers only (snapshot formatters, PresentMon,
  offline trace/experiment tools) — never put protocol or catalog contracts
  there.

When adding or changing a command, update `Sussudio.Automation.Contracts/` first
and keep every consumer in sync:

- `Sussudio/Services/Automation/AutomationCommandDispatcher*.cs`
- `Sussudio.Automation.Contracts/AutomationCommandCatalog.cs`
- `Sussudio.Automation.Contracts/AutomationPipeProtocol.cs`
- `tools/ssctl/`
- `tools/McpServer/`
- `tools/AutomationClient/`
- `tools/send-automation-command.ps1`
- `tests/Sussudio.Tests/`

Command IDs are append-only; never renumber or reuse an ID.

## Authentication and error codes

The app reads `SUSSUDIO_AUTOMATION_TOKEN` once at startup. When a nonblank token
is set, every command requires an exact, case-sensitive match — including
`GetAutomationManifest`.

- **Preferred location**: top-level `authToken` field on the request envelope.
- **Legacy fallback**: `payload.authToken` is accepted on all commands only when
  top-level `authToken` is null, empty, or whitespace. A wrong nonblank
  top-level token is never rescued by a matching payload token.
- **Client flags**:
  - `ssctl --token "<token>" <command>` or `ssctl -t "<token>" <command>` (global flag before the command).
  - `McpServer --token "<token>"` (configured once at server startup, not per MCP tool call).
  - `AutomationClient --token "<token>"` and `tools/send-automation-command.ps1` take explicit tokens directly.
  - When a client omits the token (or passes `null`), the shared request builder falls back to the client's `SUSSUDIO_AUTOMATION_TOKEN`. Passing an explicit empty or whitespace token disables that fallback.
- **Manifest metadata**: `GetAutomationManifest` includes an `Authentication`
  object documenting credential locations and precedence. It is static metadata
  only — it never exposes a token or reveals whether the running server has one
  configured.
- **Common rejection codes**:
  - `unauthorized` — missing or mismatched credentials.
  - `invalid-request` — malformed payload, unknown knob/command, out-of-range value, or an unresolvable UI target that the caller can fix by rewording.
  - `invalid-state` — valid request that cannot run in the current app state (e.g., changing Flashback settings during a Flashback recording, or mutating a knob held by a perf experiment lease).
  - `command-failed` — runtime or live-UI failure that rewording will not fix.

## Performance telemetry commands (IDs 58–64, 68)

Manifest revision 3 adds commands 58–64 (`GetPerfReport`, `PerfWindow`,
`AddPerfMarker`, `FrameTrace`, `GetTuningKnobs`, `SetTuningKnob`, `GetLogTail`)
and command 68 (`PerfExperimentLease`, appended later in revision 3).

- All are ready-independent (they work with no capture device attached) and
  return their payload in `Data` without an embedded automation snapshot.
- `FrameTrace dump` enforces the `WriteFile` path policy.
- `SetTuningKnob` rejects unknown names, wrong types, and out-of-range values
  with `invalid-request` (never clamping). `SUSSUDIO_AUTOMATION_TOKEN`, pipe
  name, storage roots, and fault-injection variables are excluded from runtime
  tuning.
- `GetLogTail` supports case-insensitive substring filters (`contains`,
  `exclude`); `maxEntries` counts kept lines after filtering.
- `PerfExperimentLease` (`status | acquire | renew | release`) grants one
  experiment exclusive ownership of the knobs it varies. While held,
  `SetTuningKnob` rejects changes to those knobs without the holder's `lease` ID
  (`invalid-state`), and expiry restores the baseline automatically.
- `ssctl` (`perf report|window|mark|trace|lease`, `knobs`, `knob`, `log`) and
  MCP (`get_perf_report`, `perf_window`, `add_perf_marker`, `frame_trace`,
  `get_tuning_knobs`, `set_tuning_knob`, `perf_experiment_lease`,
  `get_log_tail`) project these commands.
- **Tool-only surfaces** (no app command behind them): `ssctl perf trace analyze`
  / MCP `analyze_frame_trace` (offline trace analyzer) and
  `ssctl perf experiment` / MCP `run_perf_experiment` (shared runner in
  `tools/Common/Performance/` driving existing commands).

See [performance-telemetry.md](performance-telemetry.md#3-automation-commands)
for full request/response schemas.

## Agent sense commands (IDs 65–67)

Manifest revision 3 also adds three commands that let an agent inspect rendered
audio and interact with the live UI. All three are ready-independent, omit the
embedded automation snapshot, use the extended response timeout, and return full
diagnostic `Data` even on failure (including as structured content in MCP tools)
so callers can recover.

- **`CaptureAudioOutput` (65)** — `{ seconds?, outputPath?, measureLatency? }`
  Records this process's rendered audio via Windows process loopback (`seconds`:
  0.5–30, default 5; `outputPath`: `WriteFile` `.wav`). Silent or empty output
  (`no-audio-rendered`) returns `command-failed` with full analysis in `Data`.
  `measureLatency` measures capture-delivery-to-mixer latency only (excluding
  device input and endpoint output latency).
- **`GetUiTree` (66)** — `{ root?, maxDepth?, interactiveOnly? }`
  Reads the live WinUI visual tree (window content plus open popups) on the UI
  thread. `maxDepth` is 1–64 (default 10), output is capped, and truncation is
  explicitly reported.
- **`InvokeUiElement` (67)** — `{ target, action?, value?, force? }`
  Operates a control through its UI Automation peer. Rewordable issues
  (`not-found`, `ambiguous`, `invalid-action`, `invalid-value`,
  `action-unsupported`) return `invalid-request`; live UI state issues
  (`hidden`, `disabled`, `action-failed`, `window-unavailable`) return
  `command-failed`. `accelerator` is intentionally unsupported because WinUI has
  no public API to raise a `KeyboardAccelerator`; agents should invoke the
  owning element directly.

`ssctl` (`audio listen`, `ui tree`, `ui invoke`) and MCP (`listen_audio_output`,
`get_ui_tree`, `invoke_ui_element`) project these three commands directly. See
[performance-telemetry.md](performance-telemetry.md#29-ears-audio-output-probe)
for detailed behavior.
