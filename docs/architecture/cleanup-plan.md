# Architecture Cleanup Plan

This document tracks refactoring guardrails, remaining structural priorities,
and the rationale for large files intentionally kept whole. For current file
ownership, always consult [AGENT_MAP.md](AGENT_MAP.md). For measured file and
line counts, use
[Sussudio-Defragmentation-Baseline.generated.md](Sussudio-Defragmentation-Baseline.generated.md).

## Principles and guardrails

- **Optimize for behavioral locality, not file count.** Do not split a cohesive
  file just to shrink line count, and do not merge unrelated code just to shrink
  file count.
- **Justify small files.** Keep sub-100-line files only when they represent a
  real standalone boundary (contract, leaf model/policy, adapter, or test seam).
  Fold private helper/DTO files back into their single owner.
- **Preserve runtime contracts.** Keep automation command names/IDs, manifest
  revision rules, XAML bindings, HDR/codec safety rails, Flashback lockouts, and
  preview/recording no-restart behavior intact unless a task explicitly changes
  them.
- **Use typed automation routes.** Fixed `ssctl` and MCP routes call typed
  `AutomationCommandKind` overloads; keep string command names only for labels,
  catalog-driven dynamic batches, and diagnostic-session command delegates.
- **Validate every slice.** Run `powershell -NoProfile -File scripts\validate.ps1`
  and `scripts\architecture\Report-DeadSurface.ps1`, and update
  [AGENT_MAP.md](AGENT_MAP.md) in the same commit when ownership moves.

## Open structural priorities

The large defragmentation campaign from mid-2026 consolidated the repo's partial
sprawl into named controllers, facades, and service families. Remaining
structural work is incremental and opportunistic:

1. **Test suite cleanup.** Finish retiring the legacy `Program` helper namespace
   and the remaining source-text / reflection-shape tests identified in
   [test-suite-audit-2026-10-02.md](../research/test-suite-audit-2026-10-02.md)
   (see also [tests/Sussudio.Tests/MIGRATION.md](../../tests/Sussudio.Tests/MIGRATION.md)).
2. **MainWindow and MainViewModel seams.** Keep `MainWindow.xaml.cs` as a thin
   XAML composition adapter and `MainViewModel.cs` as the binding facade. Move
   new UI/ViewModel behavior into named controllers or pure policy/builder types
   rather than growing the root files.
3. **DiagnosticSession and tools.** Keep `DiagnosticSessionRunner` focused on
   phase orchestration, `DiagnosticSessionRunContext` on mutable run state, and
   `DiagnosticSessionResultBuilder` on summary projection without changing
   `summary.json` shapes.
4. **Capture and Flashback boundaries.** Keep `CaptureService` lifecycle
   legality in `CaptureSessionTransitionPolicy` and concrete backend lifetimes
   in `FlashbackBackendResources` / resource aggregates. Only extract a new
   collaborator when it gains a clear, independently testable seam.

## Retained large files

Per [Sussudio-Defragmentation-Goal.md](Sussudio-Defragmentation-Goal.md), files
over ~1,200 non-blank lines are kept whole only with an explicit locality or
lifetime rationale:

| File | Why it stays whole |
| --- | --- |
| `Sussudio/Services/Automation/AutomationDiagnosticsHub.SnapshotProjection.cs` | Single `BuildAutomationSnapshot` initializer projecting the ~800-field wire contract asserted field-by-field; scattering it hides the schema. |
| `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` | Owns snapshot refresh orchestration, recent-counter baselines, alerts, and verification scheduling around shared hub state. |
| `Sussudio/Services/Automation/AutomationCommandDispatcher.cs` | Central command dispatch table and shared payload/path helpers; telemetry and agent senses are already split into dedicated partials. |
| `Sussudio/ViewModels/MainViewModel.cs` | Manual code-behind binding facade (`PropertyChanged` + `SetupBindings`); keeping the bound property surface in one place makes bindings auditable. |
| `Sussudio/MainWindow.xaml.cs` | XAML companion and controller composition root; every `AutomationId`-bearing control is wired here. |
| `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` | Cohesive Flashback UI controller family (timeline, scrubbing, markers, playback presentation). |
| `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` | Cohesive stats dock and compact overlay composition/refresh controllers. |
| `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs` | Named device discovery, format-probe, option-rebuild, and source-telemetry controllers. |
| `Sussudio/Controllers/ViewModel/MainViewModelLifecycleController.cs` | Ordered preview/recording/disposal lifecycle admission (debounce, Flashback cycle wait, reinit gate). |
| `Sussudio/ViewModels/ViewModelSelectionPolicies.cs` | Pure capture/audio/resolution/FPS selection policies read and compared as one set. |
| `Sussudio/Services/Capture/CaptureService.cs` (+ `.Flashback.cs`, `.RecordingLifecycle.cs`, `.RuntimeSnapshots.cs`, `.HealthSnapshots.cs`) | Deliberate six-file family separating transition serialization, preview, recording, Flashback, runtime snapshots, and health snapshots. |
| `Sussudio/Services/Capture/MfSourceReaderVideoCapture.cs` | Single Media Foundation source-reader and COM lifetime; splitting separates acquisition from release. |
| `Sussudio/Services/Capture/UnifiedVideoCapture.cs` | Single capture fan-out lifetime whose stop and disposal ordering is a core invariant. |
| `Sussudio/Services/Capture/Mjpeg/ParallelMjpegDecodePipeline.cs` | Decode workers, reorder buffer, and emit loop share one `_reorderLock`-guarded sequencing invariant. |
| `Sussudio/Services/Capture/MjpegPreviewJitterBuffer.cs` | Self-contained adaptive jitter buffer, pacing clock, and lease lifetime. |
| `Sussudio/Services/Preview/D3D11PreviewRenderer.cs` (+ `.Resources.cs`) | Deliberate four-file split (`Facade`, `RenderPasses`, `Resources`, `GpuTiming`); each file owns a distinct GPU/thread lifetime. |
| `Sussudio/Services/Flashback/FlashbackExporter.cs` | End-to-end FFmpeg stream-copy remux (packet copy, PTS rebasing, edit lists) across one unmanaged lifetime. |
| `Sussudio/Services/Flashback/FlashbackEncoderSink.cs` | Single hot-path owner for the Flashback encoder lifetime, queues, and force-rotate state machine. |
| `Sussudio/Services/Flashback/FlashbackPlaybackController.cs` | Public playback state, admission, audio prebuffering, and markers in a deliberate four-file split. |
| `Sussudio/Services/Flashback/FlashbackDecoder.cs` | Shared D3D11VA and software decode lifetime, buffer ownership, and keyframe/exact seek engine. |
| `Sussudio/Services/Flashback/FlashbackBufferManager.cs` | Active/completed segment inventory, retention policy, keyframe index, and recovery markers as one policy. |
| `Sussudio/Services/Recording/LibAvRecordingSink.cs` | Single hot-path owner for standard recording queues, encode loop, and drain lifecycle. |
| `Sussudio/Services/Recording/LibAvEncoder.cs` | Core encoder lifecycle spanning configuration, rotation, and teardown (video and audio submission are in dedicated partials). |
| `Sussudio/Services/Audio/WasapiAudioPlayback.cs` | Single WASAPI render lifetime where worker, queue depth, and quarantine share disposal ordering. |
| `Sussudio/Services/Telemetry/NativeXuAtCommandProvider.cs` | Single Native XU/AT protocol command table and marshalling surface. |
