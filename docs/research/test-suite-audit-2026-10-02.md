# Test Suite Audit (2026-10-02)

> **Dated audit & pruning summary.** Audited 2026-10-02; first pruning pass
> applied 2026-10-03. For current test organization, see
> [tests/Sussudio.Tests/MIGRATION.md](../../tests/Sussudio.Tests/MIGRATION.md).

## Key takeaway

Roughly three quarters of the xUnit suite earns its keep under `AGENTS.md`'s
testing policy (wire contracts, isolated failure modes, and exact logic). About
one quarter (~15,000 of 64,900 lines at audit time) pinned source text, DTO
shape, or live-observable happy paths and created heavy refactor drag (0.77 test
lines changed per production line across `refactor:` commits, vs. 0.05 on `fix:`
commits).

## Audit method and baseline cost

All 115 test files (64,862 lines; 1,359 test methods; 2,321 cases) were
classified into keep buckets (**A** wire contracts, **B** failure-mode isolation,
**G** exact logic) and removal/conversion buckets (**C** source-text/layout
greps, **D** internal DTO shape loops, **E** tautologies/duplicates, **F** happy
paths better verified E2E).

| Measure (at 2026-10-02) | Value |
| --- | --- |
| Test code vs. production code | 64,862 lines (115 files) vs. 128,888 lines |
| Cases and run time | 2,321 cases; ~21–32 s build + ~20–28 s test run |
| Refactor tax (last 200 `refactor:` commits) | 0.77 test lines per production line (2,765 of 2,809 refactor commits touched `tests/`) |
| Source-text assertions | ~1,900 calls across the suite |

### Bucket breakdown

| Bucket | Approx. methods | Approx. lines | Share | Disposition |
| --- | --- | --- | --- | --- |
| A — Wire contracts | ~160 | ~6,900 | 11% | Keep |
| B — Failure-mode isolation | ~450 | ~19,300 | 30% | Keep |
| G — Exact logic | ~415 | ~15,800 | 24% | Keep |
| C — Source text / layout / reflection shape | ~105 | ~6,800 | 10% | Delete |
| D — Internal DTO shape loops | ~35 | ~1,700 | 3% | Delete |
| E — Tautologies / duplicates | ~130 | ~3,100 | 5% | Delete |
| F — Live-observable happy paths | ~90 | ~4,200 | 6% | Convert to E2E or delete |
| Wrappers, harness, fixtures | — | ~7,000 | 11% | Shrinks with above |

## Mutation spot-check (13 injected mistakes)

Each single-line agent-style mistake was applied alone to a clean tree, built,
tested, and reverted:

- **Caught (10 / 13):**
  - M01: Disabled P010 guard in `MfSourceReaderVideoCapture` (caught by `MjpegPipelineContractsTests`).
  - M02: Swapped numeric command IDs for `SetRecordingFormat`/`SetQuality` (caught by dispatcher + MCP tests).
  - M03: Changed wire string `recording-final-output-invalid` (caught by `RecordingFinalizationTruthTests`, which was a source-text test — converted to reflection value pin during pruning).
  - M04: Renamed payload key `deviceId` -> `device_id` (caught by dispatcher + MCP tests).
  - M06: Off-by-one in `PreviewOutputSizePolicy.ShouldResize` (caught by unit theory).
  - M07: Export out-point eviction boundary `<=` -> `<` (caught by `FlashbackExportPlannerTests`).
  - M08: Changed `StatusMessages.PreviewStarted` text (caught by UI copy pin).
  - M09: Allowed Recording transition from any session state (caught by `CaptureSessionTransitionPolicy`).
  - M10: Changed pacing classifier `P99OverBudgetRatio` 1.08 -> 1.8 (caught by `AutomationContractsTests`).
  - M11: Inverted `HdrOutputPolicy` HDR-requested check (caught by 6 tests).
- **Escaped (3 / 13):**
  - M05: Removed `ThrowIfCancellationRequested` in `FlashbackEncoderSink.StartAsync` (closable with one pre-cancelled start test).
  - M12: Inserted `Thread.Sleep(20)` in WASAPI `WriteAudioAsync` hot path (requires live pacing checks).
  - M13: Removed `lock` around encoder sink's started flag (requires concurrent stress testing).

> **Build trap discovered:** `dotnet build Sussudio.slnx -p:Platform=x64` writes
> AnyCPU test binaries under `bin/Debug/net8.0`, leaving `bin/x64/Debug/net8.0`
> stale if a script runs `dotnet test --no-build`. Always let `dotnet test`
> compile the project (as `scripts/validate.ps1` does).

## Pruning applied on 2026-10-03

Steps 1 and 2 (deleting buckets C, D, and E) were applied across automation,
tool, recording, Flashback, diagnostic, native, and controller test files:

- **Result:** Test source dropped from 64,862 lines (102 files) to 56,232 lines
  (98 files); cases went from 2,321 to 2,023 (after review restored key
  silent-failure guards for `HevcP010Capability`, `TryMapSplitEncodeMode`,
  bundled NVENC catalog checks, stop-ramp tokens, and settings round-trips).
- **Files removed:** `XUnit.FlashbackSinkHardeningTests.cs`,
  `XUnit.FlashbackUiHealthTests.cs`, `FlashbackFailureIdentityTests.cs`, and
  `XUnit.PreviewRendererPerformanceTests.cs` (distinct assertions folded into
  surviving files). `HarnessCore.cs` shed 322 lines of dead source readers.
- **Converted instead of deleted:** Failure-code and automation error-code pins
  now read constant values by reflection instead of grepping source files.

## Remaining work and known risks

1. **Unpruned C/D/E files (~4,700 lines):**
   `XUnit.PresentationPreviewContractsTests.cs`, `MainWindowControllerOwnershipTests.cs`,
   `CaptureServiceOwnershipTests.cs`, `ArchitectureGuardrailsTests.cs`,
   `XUnit.CoreRuntimeContractsTests.cs`, `XUnit.ModelContractsTests.cs`, and
   `MjpegPipelineTests.cs`.
2. **E2E conversion (bucket F, ~4,200 lines):** Replace fake-WinUI happy paths
   (especially control-to-ViewModel click routing) with `ssctl` / MCP E2E checks
   before deleting them.
3. **Direct `<Compile Include>` links:** Replace `Assembly.LoadFrom` +
   `SetPrivateField` reflection in pure policy tests with linked compilation and
   `InternalsVisibleTo`.
4. **Guards needing deliberate decisions before removal:**
   - `ArchitectureGuardrailsTests` greps `tools/RtkIoShim/rtk_io_shim.cpp` for
     `MUTATING_UNVERIFIED_FORWARD(rtk_burnToFlash)` — the sole automated check
     blocking destructive firmware/EDID writes.
   - Hot-path `Thread.Sleep` checks were removed with source greps; live pacing
     checks (`Measure-PreviewScenario.ps1`, `get_frame_pacing_verdict`) now own
     that rail.
