# Sussudio.Tests Structure and Migration Guide

Regression tests run exclusively through xUnit (`dotnet test`). `Program.Main`
in `HarnessCore.cs` now performs only the offline assembly-load smoke check
(zero test cases) and no longer runs a legacy check catalog.

## How to run

Use the single validation entry point from the repository root:

```powershell
powershell -NoProfile -File scripts\validate.ps1
```

Or run the stages directly:

- **xUnit suite:** `dotnet test tests/Sussudio.Tests/Sussudio.Tests.csproj --no-restore`
- **Assembly-load smoke check:** `dotnet exec tests\Sussudio.Tests\bin\Debug\net8.0\Sussudio.Tests.dll "<path-to-Sussudio.dll>"`

> Always let `dotnet test` compile the test project rather than running
> `dotnet test --no-build` after `dotnet build Sussudio.slnx -p:Platform=x64`,
> because AnyCPU and x64 output paths can diverge.

## Suite layout

- **Direct linked unit tests** (compiled via `<Compile Include>` in
  `Sussudio.Tests.csproj` with no WinUI dependency): pure policies, math,
  histograms, frame-trace ring/analyzer, UI automation planners, audio signal
  and latency analysis, experiment lease/runner, and recording-structure
  verification against committed fixtures (`Fixtures/RecordingStructure/`).
- **Isolated behavior & failure-mode tests**: logger saturation/I/O, settings
  persistence, WASAPI transition failures, Flashback cleanup/rotation/export
  planning, capture cleanup barrier, diagnostic-session cancellation and
  restoration, Native XU / KS probe I/O, PresentMon and MCP cancellation.
- **Wire-contract & golden-fixture tests**: `AutomationCommandCatalogTests.cs`,
  `FailureCodeRegistryContractsTests.cs`, `AutomationSnapshotRegressionTests.cs`,
  `XUnit.DiagnosticCompositionTests.cs`, `SenseFormatterContractsTests.cs`, and
  the `Fixtures/{AutomationSnapshot,DiagnosticComposition,PerformanceTimeline}/`
  golden JSON sets.
- **Consolidated `XUnit.*ContractsTests.cs` files**: `XUnit.AutomationContractsTests.cs`,
  `XUnit.CoreRuntimeContractsTests.cs`, `XUnit.FlashbackContractsTests.cs`,
  `XUnit.ModelContractsTests.cs`, `XUnit.PresentationPreviewContractsTests.cs`,
  `XUnit.RecordingContractsTests.cs`, and `XUnit.ToolContractsTests.cs`. These
  hold ported xUnit wrappers (plus remaining backing helpers in the `Program`
  partial namespace).

## Targeting constraint (`net8.0` vs. WinUI)

`Sussudio.Tests.csproj` targets `net8.0`, whereas `Sussudio.csproj` targets
`net8.0-windows10.0.19041.0`. Adding a direct `<ProjectReference>` would pull
WinUI / Windows App SDK dependencies into VSTest discovery.

Until shared models and pure services move into a neutral `net8.0` library:

- Pure, dependency-free files are linked directly with `<Compile Include>`.
- Tests against app-only types load the staged `Sussudio.dll` via
  `Assembly.LoadFrom` and use `[assembly: InternalsVisibleTo("Sussudio.Tests")]`
  (configured on `Sussudio` and `tools/ssctl`) to invoke internal APIs cleanly.

## Conventions

- Follow `AGENTS.md` Testing Policy: prefer live E2E verification (`ssctl` / MCP)
  for happy paths, and write isolated tests only for wire contracts, exact
  logic, and failure modes E2E cannot reach.
- Do not add source-text, file-layout, or reflection-shape assertions.
- Put new isolated tests in a focused `<Area>Tests.cs` file rather than adding
  to the legacy `Program` partial namespace.

## Remaining cleanup

See [test-suite-audit-2026-10-02.md](../../docs/research/test-suite-audit-2026-10-02.md)
for the full audit and the October 2026 pruning pass. Remaining items:

1. **Retire remaining source-text / shape tests (~4,700 lines)** in
   `XUnit.PresentationPreviewContractsTests.cs`, `MainWindowControllerOwnershipTests.cs`,
   `CaptureServiceOwnershipTests.cs`, `ArchitectureGuardrailsTests.cs` (decide on
   the native RTK shim guard first), `XUnit.CoreRuntimeContractsTests.cs`,
   `XUnit.ModelContractsTests.cs`, and `MjpegPipelineTests.cs`, then delete the
   orphaned `Program` helper namespace in `HarnessCore.cs`.
2. **Replace fake-WinUI happy paths with live E2E** (especially control-to-ViewModel
   click routing) before deleting those unit tests.
3. **Link pure policies directly** via `<Compile Include>` instead of
   `Assembly.LoadFrom` + `SetPrivateField`.
4. **Wall-clock absence waits:** `XUnit.McpCancellationTests.cs` uses a finite
   wait (`NoConnectionWindowMs`) to prove no pipe connection arrives; extract a
   shared helper if other IPC tests adopt the same pattern.
