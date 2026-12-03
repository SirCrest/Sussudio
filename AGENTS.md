# Sussudio Agent Guide

WinUI 3 / .NET 8 Windows capture and recording app. App source lives under `Sussudio/`.

## Project Invariants & Safety Rails
- **UI bindings:** Manual code-behind binding (`PropertyChanged` switch + `SetupBindings`). No `x:Bind`.
- **HDR & codecs:** Never silently degrade from HDR / P010 (no 8-bit fallback) or selected recording codecs.
- **Hot paths:** Do not introduce blocking waits into source-reader hot paths.
- **Automation & IPC:** Preserve every `AutomationProperties.AutomationId` and wire contract. When changing named-pipe automation, check shared contracts, `ssctl`, MCP, `AutomationClient`, PowerShell helpers, and tests.
- **Exceptions:** `AccessViolationException` cannot be caught in .NET 8+ (corrupted-state exception)—do not wrap it in `try/catch`.
- **Working tree & worktrees:** Verify the active checkout with `git rev-parse --show-toplevel` (or `git worktree list --porcelain`) before editing; multiple sibling worktrees exist. Never stash, reset, clean, or discard changes as a debugging step, and do not edit files another active agent/Codex task is modifying.
- **Repo notes & ownership:** Check `.claude/napkin.md` for repo-specific traps before substantial work, and update `docs/architecture/AGENT_MAP.md` when moving behavior ownership.
- **Gotchas:** Search for type names (not only method calls) before trimming `using`s or dependencies, and preserve UTF-8 when rewriting files with PowerShell.

## App Interaction & MCP
- Prefer MCP tools (`get_app_state`, `capture_window_screenshot`, `window_action`, `control_preview`, `control_recording`, `get_diagnostics`, `run_diagnostic_session`, `wait_for_condition`, `verify_recording`, `assert_snapshot`) over hand-built pipe JSON—enum ordinals drift.
- Runtime log: `temp/logs/Sussudio_Debug.log`. Check recent entries after launching the app or diagnosing runtime/A-V failures (no need to read it after pure compiles/unit tests or sit in a 60-second `tail -f` loop).

## Build & Validation
Preferred validation entry point (builds, runs xUnit, assembly-load smoke check, and `git diff --check`, writing `artifacts/validation.json`):

```powershell
powershell -NoProfile -File scripts\validate.ps1
powershell -NoProfile -File scripts\validate.ps1 -ClearToolLocks
```

- **File locks (`MSB3027`/`MSB3026`):** Running `Sussudio.exe` or `McpServer.exe` (which Codex desktop relaunches automatically) locks `Sussudio.Automation.Contracts.dll`. Close an active preview via MCP `window_action(close, armClose=true)` or use `-ClearToolLocks` (check `lockClearing` in `artifacts/validation.json`; never interrupt an active recording session without checking first).
- **Restore & sandboxes:** `validate.ps1` defaults to `--no-restore` for sandbox compatibility (pass `-Restore` outside a confined sandbox; confined sandboxes also block MSBuild compiler pipes).
- **Direct build/test commands:**
  ```powershell
  dotnet build Sussudio/Sussudio.csproj -p:Platform=x64 -p:StageLatestBuild=true
  dotnet test tests/Sussudio.Tests/Sussudio.Tests.csproj -p:Platform=x64
  ```
- **Smoke check caveat:** `dotnet run --project tests/Sussudio.Tests/ -- <Sussudio.dll>` only loads the assembly and runs zero tests—never cite it as regression coverage.
- **Tools:** When changing shared automation/tool sources, rebuild affected tools (`ssctl`, `NativeXuAudioProbe`).
- **Live verification:** Automated checks do not prove live capture, audio, HDR display, or recording playback—report automated results and live observations separately.

## Testing, Debugging & Cleanup Guidance
- **Testing:** Prefer E2E tests via `ssctl`/MCP (leaving verifiable artifacts under `artifacts/`) for runtime, capture, and recording behavior. Use isolated unit tests for pure logic, wire contracts, cancellation, races, timeouts, shutdown, crash recovery, and malformed input. Do not write tests that assert on source text, file layout, or which file owns a method.
- **Debugging A/V & runtime bugs:** Symptoms in capture/encoder/playback paths often mislead. For non-obvious A/V bugs, trace the full path (`capture -> buffer -> encoder -> sink -> muxer`) and verify with logs or an MCP diagnostic probe before guessing; reconsider the design after 3 failed incremental attempts.
- **Dead-surface cleanup:** For dedicated cleanup slices, run `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\architecture\Report-DeadSurface.ps1` (`artifacts/dead-surface.json`) and either delete or annotate items in scope (fix false-positive classes in the script rather than ignoring reports).
