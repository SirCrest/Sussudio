# Sussudio Agent Map

Last reviewed: 2026-10-18.

This file maps the current repo shape to named owners, entry points, invariants,
and fast checks. It is intentionally mechanical so future agents can find the
right file without guessing from old chat transcripts. This is the authoritative
current ownership map; update it when ownership changes.

Use [the cleanup plan](cleanup-plan.md#next-slices) for pending work.
[The generated baseline](Sussudio-Defragmentation-Baseline.generated.md)
records measured counts at its stated checkpoint. Dated slice validation
evidence lives in git history, not in a document.

Architecture tests protect behavior, ownership, and compilation boundaries.
Retired-filename absence assertions were removed on 2026-09-23; historical
filenames do not reserve or prohibit future responsibility boundaries. A move
still requires matching ownership checks and a regenerated architecture baseline.

## Architecture Ownership Entry Points

Service dependencies flow from Automation to Capture to Flashback. Capture owns
integration with concrete video and audio producers. Audio and Telemetry are
consumed services alongside Contracts, Runtime, Gpu, Preview, Recording, and
NativeXu; these services may consume each other but must not depend on Capture,
Flashback, or Automation.

Preview performance regression coverage includes
`tests/Sussudio.Tests/PreviewFrameTimeHistoryTests.cs` (history and geometry),
`tests/Sussudio.Tests/XUnit.StatsUiSamplerTests.cs` (fanout, cadence, and demand),
`tests/Sussudio.Tests/StatsPresentationPolishTests.cs` (dock motion and labels),
`tests/Sussudio.Tests/PreviewInputViewCacheTests.cs` (bounded cache and warm-lookup allocation),
and `tests/Sussudio.Tests/XUnit.PreviewRendererLifecycleTests.cs` (queue/reset and
native handle/resource lifetime).
`scripts/performance/Measure-PreviewScenario.ps1` records comparable observation
runs through existing ssctl diagnostics; it does not reconfigure capture or
start recording.
`tests/Sussudio.Tests/XUnit.PreviewRendererSharedDeviceRaceTests.cs` injects the
capture-device hand-over into the renderer's device-selection window.
`scripts/performance/Test-PreviewFrameRateRestarts.ps1` is its live counterpart:
it launches the app and checks that every `set fps` restart renders on the
capture-shared device and reaches first visual.

`Sussudio/Services/Preview/PreviewInputViewCache.cs` owns the eight-entry texture
identity/subresource lookup and disposable-entry eviction policy. The renderer's
render-pass owner wraps each entry's retained texture and input-view references;
its resource owner clears the cache before releasing the video-processor
enumerator on reconfiguration/reset/shutdown. Entries never retain capture
samples or pending-frame leases. The cache can retain whole texture arrays;
bounded entry count is not a measured GPU-byte budget.

These rows are the first places to look when changing a subsystem. Some entries
are still genuinely large; others are small roots for split families. Prefer
extracting new behavior into a named collaborator or feature folder instead of
expanding these ownership roots.

When splitting or moving code, update this map in the same commit. Do not add
tests that pin which file owns a symbol; see AGENTS.md § Testing Policy.

| Area | Current owners / split families | Responsibility / details |
|------|---------------------|----------------------|
| Diagnostic sessions | `tools/DiagnosticSession/DiagnosticSessionRunner.cs`, `tools/DiagnosticSession/DiagnosticSessionRunContext.cs`, `tools/DiagnosticSession/DiagnosticSessionResult.cs` | Run phases, mutable session context, and result handoffs. See [tooling](#tooling-and-diagnostics) for scenario owners. |
| Offline regression harness | `tests/Sussudio.Tests/HarnessCore.cs`, focused `tests/Sussudio.Tests/XUnit.*.cs` slices | Assembly-load smoke entry point and shared test helpers; xUnit slices and focused contract tests own regression execution. |
| Capture runtime | `Sussudio/Services/Capture/CaptureService.cs`, `CaptureService.PreviewLifecycle.cs`, `CaptureService.Flashback.cs`, `CaptureService.HealthSnapshots.cs`, `CaptureService.RecordingLifecycle.cs`, `CaptureService.RuntimeSnapshots.cs` | Lifecycle transitions, resource ownership, recording/Flashback orchestration, and snapshots. See [capture](#capture-runtime) for the responsibility split. |
| App shell | `Sussudio/Program.cs`, `Sussudio/Services/Runtime/AppProcessStartup.cs`, `Sussudio/App.xaml.cs` | Private native probe routing, single-instance admission before explicit app logging initialization, WinUI startup, and recoverable/fatal exception policy. |
| App surface helpers | `Sussudio/AppSurface.cs` | Display formatters and XAML converters; preserve public binding type names. |
| App runtime | `Sussudio/AppRuntime.cs`, `Sussudio/Services/Runtime/LogWriterBatch.cs` | Repository/log paths and an explicit idempotent Logger.Initialize(logRoot) lifetime; getters and early diagnostics do not start shared-file logging. The admitted App and validated private probe select their own roots before bounded asynchronous logging, rotation, fatal breadcrumbs, and best-effort system diagnostics. `LogWriterBatch` is one pass of the writer task: a bounded drain into the file text that hands the log tap every line the file gets, the dropped-lines warning included. |
| App project build workflow | `Sussudio/Sussudio.csproj`, `Sussudio/Sussudio.Build.targets` | Project identity and dependencies in the project; publish/staging policy and deferred Windows App SDK initialization in imported targets. The SDK initializer body is retained in an obj copy, with its module hook removed so `Program` invokes it only after normal process admission. |
| Device discovery | `Sussudio/Services/Capture/DeviceService.cs`, `Sussudio/Services/Capture/MfInterop.cs`, `Sussudio/Services/Capture/MfDeviceEnumerator.cs` | Enumeration, capability/format probing, endpoint association, and shared Media Foundation helpers. |
| Native XU KS bridge | `Sussudio/Services/NativeXu/KsExtensionUnitNative.cs` | KS interface discovery, topology parsing, native transfers, and transport gates. |
| Device audio control | `Sussudio/Services/Audio/NativeXuAudioControlService.cs` | Single app-facing mode/gain write boundary and gain conversion through the production AT provider, raw-payload readback, and explicitly named probe-only payload mutation experiments. |
| Device audio mode validation | `Sussudio/Models/Audio/DeviceAudioModeParser.cs` | Validate and canonicalize HDMI/Analog automation values before mutation. |
| Capture source reader | `Sussudio/Services/Capture/MfSourceReaderVideoCapture.cs`, `MfInterop.cs` | Media Foundation reader lifecycle and nonblocking sample-to-frame delivery. |
| Capture fan-out | `Sussudio/Services/Capture/UnifiedVideoCapture.cs` | Source/decoder lifecycle, preview ingress, and recording/Flashback sink delivery. MJPEG above 60 fps defaults to parallel decode; native MF conversion remains available at lower rates and through its environment override. Uncompressed inputs never enter JPEG decode fallback. |
| Capture cadence trackers | `Sussudio/Services/Capture/CaptureCadenceTrackers.cs` | Decoded-frame visual cadence and luma sampling. Source-packet hashing belongs to the MJPEG decoder below. |
| Audio capture | `Sussudio/Services/Audio/WasapiAudioCapture.cs` | WASAPI capture lifecycle, conversion/resampling, pooled packets, and sink fan-out. |
| Audio playback | `Sussudio/Services/Audio/WasapiAudioPlayback.cs` | WASAPI render lifecycle, retained transition failures and bounded acknowledgements, bounded sample buffering, PTS advancement, and volume ramps. |
| WASAPI interop | `Sussudio/Services/Audio/WasapiComInterop.cs` | Core Audio COM contracts, native formats, endpoint helpers, and device-change notification. |
| Shared COM release | `Sussudio/Services/Interop/ComObjectReleaser.cs` | Common best-effort COM release behavior used through domain-local Audio and Media Foundation forwarding helpers. |
| WASAPI worker quarantine | `Sussudio/Services/Audio/WasapiWorkerQuarantine.cs` | Retain native resources for late-exiting workers and block unsafe restart until they exit. |
| MJPEG preview pacing | `Sussudio/Services/Capture/MjpegPreviewJitterBuffer.cs` | Paced frame emission anchored to capture cadence, optional display-clock alignment, adaptive depth, and lease ownership. |
| MJPEG decode pipeline | `Sussudio/Services/Capture/Mjpeg/ParallelMjpegDecodePipeline.cs`, `Sussudio/Services/Capture/Mjpeg/FrameFingerprintCadenceTracker.cs` | Bounded compressed input, CPU decode workers, output ordering, and source-packet cadence metrics. |
| GPU telemetry | `Sussudio/Services/Gpu/NvmlMonitor.cs`, `NvmlDemandSensor.cs` | Optional NVML sampling and graceful unavailable telemetry; polling follows the stats dock and the telemetry sensor demand. |
| Capture-shared D3D device | `Sussudio/Services/Gpu/SharedD3DDeviceManager.cs` | Capture-owned D3D device/context and Media Foundation manager lifetime, reset, and COM reference handoff. `ILiveVideoSource` in `Services/Contracts/ServiceContracts.cs` exposes the live-source handoff used by preview and Flashback. |
| FFmpeg D3D11 ownership | `Sussudio/Services/Gpu/FfmpegD3D11Ownership.cs` | Atomic device/context reference transfer to FFmpeg with rollback before publication. |
| Automation diagnostics | `Sussudio/Services/Automation/AutomationDiagnosticsHub.cs`, `AutomationDiagnosticsHub.Evaluation.cs`, `AutomationDiagnosticsHub.FlashbackEvaluation.cs`, `AutomationDiagnosticsHub.Snapshots.cs`, `AutomationDiagnosticsHub.SnapshotProjection.cs`, `HubProcessCounters.cs` | Snapshot assembly and health evaluation. See [automation](#automation) for collector/assembly boundaries. |
| Automation snapshot models | `Sussudio/Models/Automation/AutomationSnapshot.cs`, `AutomationModels.cs` | Flattened evidence snapshots and command/runtime DTOs; preserve wire shape. |
| UI automation models | `Sussudio/Models/Automation/UiAutomationModels.cs` | Plain tree/invoke DTOs and wire status vocabulary shared by window contracts and automation consumers. Traversal caps and invoke-settle timing remain service policy in `Services/Automation/UiTreeLimits.cs`. |
| Capture models | `Sussudio/Models/Capture/CaptureModels.cs` | Capture configuration, input media formats, health, cadence, and runtime DTOs. `MediaFormat` owns input frame-rate and pixel-format behavior beside `CaptureDevice`. |
| Recording models | `Sussudio/Models/Recording/RecordingModels.cs` | Encoder capabilities, recording statistics, and integrity DTOs. `RecordingIntegrityStatus` and `RecordingIntegrityAudioStatus` define the typed integrity vocabulary; only the `AutomationSnapshot` projection turns these values into wire text. `EncoderSupport` owns recording-format-to-NVENC codec-name mapping. |
| Flashback models | `Sussudio/Models/Flashback/FlashbackModels.cs` | Buffer options, session context, playback state, export progress/segments/requests, and force-rotation results. These types retain the `Sussudio.Models` namespace. |
| Status messages | `Sussudio/Models/StatusMessages.cs` | Owns footer status-line wording (`MainViewModel.StatusText`) and the `CaptureService.StatusChanged` text that feeds it, plus the style rules: sentence-case fragments without a trailing period, `...` only for work in flight, `{Subject} failed: {reason}`, `; ` before a consequence, ASCII only. Notice-banner sentences (`*Notice`) also live here and, unlike footer fragments, are full sentences ending in a period. `Failed` does not double a `{Subject} failed` prefix; `Detail` collapses whitespace and drops trailing periods from exception and service text; `OperationFailed` maps internal UI operation names (log tokens) to readable subjects. Service result messages (`FinalizeResult.StatusMessage`, Flashback export results) are data read by automation and diagnostics tools and stay with their producers. Add a new footer message here rather than inline. |
| Notice banners | `Sussudio/Themes/AppResources.xaml` (`NoticeBannerStyle`, severity palette), `Sussudio/MainWindow.xaml` (`NoticeStack`) | The app's InfoBar look: dark acrylic glass, per-severity wash, rail and glyph, an uppercase eyebrow `Title`, and the entrance animation in the `InfoBarVisible` state. `NoticeStack` stacks open banners, so none needs a hand-placed margin. `RecordingStatePresentationController` opens `RecordingUnavailableInfoBar` from `IsFfmpegMissing` (the loaded FFmpeg has no NVENC encoder, so the record button is disabled and cannot show a tooltip) and owns its Open FFmpeg folder action. Add a new warning as an InfoBar in `NoticeStack` with `NoticeBannerStyle`, not a stock InfoBar. The severity colors are repeated in code by `StatsOverlayCompositionController` and `FrameTimeGraphController`; change them together. |
| Source telemetry | `Sussudio/Services/Telemetry/NativeXuAtCommandProvider.cs`, `NativeXuAtProtocol.cs` | Native XU AT-command transport and source-signal protocol parsing. `LogAtResponse` and `LogTopology` log an AT answer or a node layout on first sight and on change only (plus a 30 s heartbeat per command under verbose logging), so the rolling poll does not flood the log tap. |
| Performance telemetry | `Sussudio/Services/Performance/` (histograms, windows, frame trace, tuning knobs, hot threads, process sensors, log tap, report builder), `Sussudio/Services/Automation/AutomationCommandDispatcher.PerfTelemetry.cs` | Agent-facing latency/CPU/GC/trace telemetry and runtime tuning knobs. See [performance telemetry](#performance-telemetry) and `docs/architecture/performance-telemetry.md`. |
| Agent senses (ears and fingers) | `Sussudio/Services/Performance/AudioOutputProbe.cs`, `Sussudio/Services/Automation/UiTargetResolver.cs`, `Sussudio/Controllers/Window/UiAutomationBridge.cs` | Hearing the app's own audio output (process loopback plus the capture-delivery tap) and reading and operating live UI controls through automation peers. See [agent senses](#agent-senses-ears-and-fingers) and `docs/architecture/performance-telemetry.md` sections 2.9 and 2.10. |
| App service contracts | `Sussudio/Services/Contracts/ServiceContracts.cs`, `Sussudio/Services/Contracts/ISourceSignalTelemetryProvider.cs` | Shared source, recording, preview, and telemetry interfaces, separate from `Sussudio.Automation.Contracts` wire/protocol contracts. |
| Recording | `Sussudio/Services/Recording/LibAvEncoder.cs`, `LibAvEncoder.Audio.cs`, `LibAvEncoder.VideoFrames.cs`, `LibAvRecordingSink.cs`, `Sussudio/Services/Recording/Verification/RecordingVerifier.cs`, `InProcessRecordingStructureVerifier.cs` | Encoder lifecycle, audio/video input, sink queues, and verification. See [recording](#recording). |
| Portable release tooling | `tools/reliability-gates.ps1`, `tools/package-github-release.ps1`, `tools/release/release-helpers.ps1`, `Sussudio/ffmpeg/manifest.json` | Reliability gates, package assembly, shared release helpers, and native-runtime manifest. |
| Flashback | `FlashbackDecoder.cs`, `FlashbackPlaybackController.cs`, `FlashbackPlaybackCommandMailbox.cs`, `FlashbackPlaybackController.PlaybackFrames.cs`, `FlashbackPlaybackController.ThreadCommands.cs`, `FlashbackEncoderSink.cs`, `FlashbackBufferManager.cs`, `FlashbackStartupCacheCleanup.cs`, `FlashbackExporter.cs`, `FlashbackExportOutputTransaction.cs`, `FlashbackExportPlanner.cs`, `FlashbackThumbnailStrip.cs` | Buffer retention, encoding, playback, transactional export, and bounded live filmstrip thumbnail sampling/projection (`FlashbackThumbnailStrip.cs`, UI rendering in `Sussudio/Controllers/Flashback/FlashbackFilmstripController.cs`). See [Flashback](#flashback) for per-owner lifetimes and invariants. |
| Flashback playback command handlers | `FlashbackPlaybackController.ThreadCommands.cs` | Playback-thread dispatch, seek/scrub transitions, frame stepping, and terminal live restore. |
| Preview rendering | `D3D11PreviewRenderer.cs`, `D3D11PreviewRenderer.RenderPasses.cs`, `D3D11PreviewRenderer.Resources.cs`, `D3D11PreviewRenderer.GpuTiming.cs`, `D3D11PreviewRenderer.Thumbnails.cs`, `PreviewOutputSizePolicy.cs`, `PreviewRefreshCadencePolicy.cs`, `PreviewScreenshotCapture.cs` | Render-thread scheduling with waitable presentation, render passes, GPU resource lifetime, GPU render timing, non-blocking Flashback filmstrip thumbnail tap (`D3D11PreviewRenderer.Thumbnails.cs`), trailing-debounce output sizing (`PreviewOutputSizePolicy.cs`), missed refreshes against the source cadence, and screenshots. See [UI and presentation](#ui-shell-and-presentation). |
| UI shell | `Sussudio/MainWindow.xaml.cs` composition root and XAML adapter; feature behavior lives in controllers under `Sussudio/Controllers/` (including `Shell/PreviewLayoutMotionController.cs` + `Shell/PreviewLayoutFlipMath.cs` for GPU-composited FLIP layout transitions and `Flashback/FlashbackFilmstripController.cs` for NLE filmstrip + timecode ruler rendering) | The single code-behind file wires XAML to feature controllers. See [UI and presentation](#ui-shell-and-presentation). |
| Presentation | `MainViewModel.*.cs` facade/feature partial family, `Sussudio/ViewModels/MainViewModel.cs`, plus focused `Sussudio/ViewModels` policy/presentation helpers | View-model facade, feature state, and presentation policies. See [UI and presentation](#ui-shell-and-presentation). |

### Flashback export output transaction

- `Sussudio/Services/Flashback/FlashbackExportOutputTransaction.cs` owns each
  export's reserved temporary file, file-identity verification, safe failure or
  cancellation cleanup, stale `.mp4.tmp` cleanup in the Flashback temp root,
  and no-replace handle-based publication. `FlashbackExporter.cs` owns FFmpeg
  trailer writing and output-IO closure, then hands the completed temporary file
  to that transaction for validation and publication. The automation dispatcher
  consumes the legacy `force` payload for compatibility; internal export
  requests have no overwrite option. All exports keep no-replace publication.

## Major Runtime Closure Status

These classifications are the current closure guide for the remaining large
runtime systems. Reclassify only from live source, tests, and baseline evidence;
do not use these rows as permission for cosmetic file-count churn.

| System | Status | Current evidence | Closure guidance |
|--------|--------|------------------|------------------|
| CaptureService | Leave As-Is For Now | `Sussudio/Services/Capture/CaptureService.cs`, `Sussudio/Services/Capture/CaptureService.PreviewLifecycle.cs`, `Sussudio/Services/Capture/CaptureService.Flashback.cs`, `Sussudio/Services/Capture/CaptureService.HealthSnapshots.cs`, `Sussudio/Services/Capture/CaptureService.RecordingLifecycle.cs`, and `Sussudio/Services/Capture/CaptureService.RuntimeSnapshots.cs` form a six-file family in the generated baseline. The files now map to transition serialization/root state, preview lifecycle, Flashback backend/export/recording, health snapshots, recording lifecycle, and runtime snapshots. | Do not merge this family just to reduce partial count. A future boundary pass should happen only if one named behavior, such as Flashback export or snapshot assembly, can move behind an independently testable collaborator without changing capture/preview/recording hot-path ordering. |
| AutomationDiagnosticsHub | Ready | `Sussudio/Services/Automation/AutomationDiagnosticsHub.SnapshotProjection.cs` owns the single `BuildAutomationSnapshot` initializer: captured domain inputs supply copy-only fields directly, while twelve computed/stateful projection helpers preserve normalization and sampling order. Flashback export, recording and playback fields share that initializer, including runtime-first null fallback for backend diagnostics. `Sussudio/Services/Automation/AutomationDiagnosticsHub.cs`, `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs`, and `Sussudio/Services/Automation/AutomationDiagnosticsHub.Evaluation.cs` remain the polling/timeline, stateful refresh/alerts, and diagnostic verdict owners. The preview runtime fragment is one provider call with no producer-epoch bracket: its epoch tracks only the UI-thread signature, which one UI work item reads once, so the hub pays one UI dispatch and one build per tick instead of three. The renderer metrics in it are per-window copies taken while the render thread runs; no epoch covers them. `tests/Sussudio.Tests/AutomationSnapshotRegressionTests.cs` protects every serialized field against populated/default input fixtures; ownership tests protect the collector/initializer boundary. | Preserve the 18 captured inputs, computation/sampling order, JSON field names and CLI/MCP/tool contracts. Keep raw mapping in the existing initializer and retain helpers only for computation or state sampling. |
| FlashbackPlaybackController | Ready | `Sussudio/Services/Flashback/FlashbackPlaybackController.cs`, `Sussudio/Services/Flashback/FlashbackPlaybackCommandMailbox.cs`, `Sussudio/Services/Flashback/FlashbackPlaybackController.ThreadCommands.cs`, and `Sussudio/Services/Flashback/FlashbackPlaybackController.PlaybackFrames.cs` align to public playback state/command admission/metrics, a per-generation bounded command mailbox, playback-thread command execution, and frame decode/submit pacing. Existing Flashback contract tests and this map document command, frame, audio-master, marker, and lifecycle ownership. | Treat the mailbox and three controller partials as intentional. Keep the mailbox bounded and state-free: it owns queue admission, drop/coalescing, generation completion, yield, and queue telemetry; the controller owns public command/state admission; `ThreadCommands` owns decoder/state execution. Preserve playback command names, capacity, queue telemetry, live-restore behavior, A/V drift policy, and segment-edge recovery. |
| D3D11PreviewRenderer | Ready | `Sussudio/Services/Preview/D3D11PreviewRenderer.cs`, `Sussudio/Services/Preview/D3D11PreviewRenderer.RenderPasses.cs`, and `Sussudio/Services/Preview/D3D11PreviewRenderer.Resources.cs` now align to renderer facade/thread/submission/metrics, render-pass execution plus screenshot staging, and D3D resource/device/swap-chain/shader ownership; `D3D11PreviewRenderer.GpuTiming.cs` adds GPU render timing and the perf display-statistics hook. Presentation preview tests guard removed renderer shards, diagnostics contracts, device-lost recovery, present accounting, screenshots, and frame-ready signaling. | Treat the four-file split as intentional. Reopen only if a named resource/pass collaborator gains an independent test seam. Preserve preview pacing, swap-chain binding, device-lost recovery, screenshot capture, HDR pass behavior, and GPU synchronization boundaries. |

Preview renderer notes:

- `Sussudio/Services/Preview/D3D11PreviewRenderer.cs` owns the renderer public
  facade plus render-thread startup state, startup reset, renderer disposal,
  public stop/reinit stop, the shared UI-unbind request and acknowledgement,
  unbind-before-join ordering, retained render-thread cleanup, native-call drain
  fencing, render-pass native-call entry/exit guards, pending-frame shutdown
  cleanup, render-thread loop shell, MMCSS registration, frame-ready wait,
  dispatch ordering, shared-device reset consumption/rebind,
  composition-transform wake handling, pending-frame consumption/render
  dispatch, frame-latency waitable swap-chain pacing, raw/lease/single-texture
  and dual-plane NV12 submission entry points, pending-frame lifetime,
  queue/signaling state, explicit pending-frame drain control, final drain, and
  renderer mode reset. It also owns renderer metrics and diagnostics:
  render-thread failure counters, latest failure fields, UI failure
  notification, first-frame reset/UI notification, present cadence, latency,
  render CPU timing, frame-latency wait metric state, DXGI frame statistics,
  optional DWM flush, opt-in composition-mode tracing
  (`SUSSUDIO_PREVIEW_COMPOSITION_MODE_PROBE=1`), display-clock projection, slow-frame diagnostic
  ring/projection, and slow-frame reason classification. DXGI frame-statistics
  sampling is tuned by `SUSSUDIO_PREVIEW_DXGI_FRAME_STATS_SAMPLE_INTERVAL` (poll
  interval in milliseconds) and `SUSSUDIO_PREVIEW_DXGI_FRAME_STATS_DWM_FLUSH`
  (non-zero forces a DWM flush inside the pacing path). Both are operator knobs
  that nothing in the repository sets; they are read with defaults and exist for
  live pacing investigation.
- `Sussudio/Services/Preview/D3D11PreviewRenderer.RenderPasses.cs` owns
  render-pass selection plus VideoProcessor, NV12 shader, and HDR shader pass
  execution. Keep pass precedence, timing bucket attribution, viewport and
  letterbox helpers, present accounting, preview-frame capture request state,
  timeout/cancellation, pending-request cleanup, render-thread request exchange,
  GPU readback before present, BMP/PNG dispatch, error result construction,
  capture-result logging, off-thread PNG completion/encode-gate state, staging
  texture reuse/teardown, HDR fallback logging, native-call guard consumption,
  shader-resource binding, draw calls, and shader-mode present messages there.
- `Sussudio/Services/Preview/D3D11PreviewRenderer.Resources.cs` owns D3D
  device/swap-chain/video-processor fields and `InitializeD3D` orchestration,
  shared-vs-owned device setup, shared-device COM reference handoff/reinit
  retirement/reset scheduling, the removed-shared-device fallback to an owned device,
  device-lost classification (every removed-state DXGI HRESULT; failed `Present`,
  `VideoProcessorBlt` and `ResizeBuffers` results keep their HRESULT through
  `NativeCallFailed`) and recovery, video
  interface acquisition, media present duration setup, composition swap-chain
  creation, startup dimensions, HDR swap-chain capability probing, SDR
  swap-chain fallback, initial color-space selection, configured output size
  publication, initial panel binding, shader compilation handoff,
  renderer-owned device fallback, shader resource/cache state, NV12 SRV reuse,
  shader bytecode compilation orchestration, `D3DCompileNative` invocation plus
  `ID3DBlob` byte/error-string extraction, shader/sampler/viewport
  constant-buffer creation, compile-fallback logging, HLSL source strings,
  renderer mode labels, VideoProcessor input texture resources, HDR shader
  input resources, top-level cleanup orchestration after acknowledged UI unbind,
  video-processor recreation
  orchestration, processor-resource teardown, output-view/RTV reuse, and
  VideoProcessor input/output color-space updates.
  Family-specific teardown stays next to creation: input texture cleanup in
  `D3D11PreviewRenderer.Resources.cs` and preview-frame capture staging cleanup
  in `D3D11PreviewRenderer.RenderPasses.cs`.
- `Sussudio/Services/Preview/D3D11PreviewRenderer.GpuTiming.cs` owns when the renderer
  creates, uses, blocks and releases the GPU timestamp queries behind
  `preview.gpu_render` (`BeginGpuTiming`/`EndGpuTiming` around the draw or video-processor
  blit, the WARP/software-adapter policy, the once-a-second cached demand check, and release
  before the immediate context is disposed in `CleanupD3DResources`) and
  `ReadPerfDisplayCounters`, which hands the swap chain's DXGI frame statistics to the perf
  report. `Sussudio/Services/Preview/D3D11TimestampQueries.cs` owns the D3D11 query objects
  behind `IGpuTimestampBackend`; the ring policy (skip, never wait, disjoint, stale) is
  `Sussudio/Services/Performance/GpuTimestampRing.cs`.
- `Sussudio/Services/Preview/D3D11PreviewRenderer.cs` owns native
  SwapChainPanel COM interface, bind/unbind dispatch, stale-chain guards, panel size,
  rasterization scale, dirty-transform signaling, and swap-chain composition
  matrix updates. One pending unbind request retains the exact chain identity
  across caller timeouts. UI stop completes queued unbind work inline before
  joining; unavailable or failed UI work retains bound state and native owners.
  Late callbacks cannot detach a replacement chain or signal a disposed wait object.
- `Sussudio/Services/Preview/D3D11PreviewRenderer.cs` owns present
  cadence, pipeline latency, render CPU timing, frame-latency wait metric state,
  sample tracking, expected-frame-rate window resizing, metric reset/clear
  lifecycle, read-only projections, recent sample copies, renderer metric record
  structs, shared ring-copy, timing-summary (pipeline latency, render CPU and
  frame-latency wait read their windows into pooled scratch under each ring lock
  and sort it outside; only the present-cadence window is a fresh copy, because
  it is published as `RecentIntervalsMs`), tick-to-ms, render-stage validation
  helpers, recent slow-frame snapshot access, thresholding, sample assembly, the
  slow-frame ring writer, slow-frame reason token classification, render-thread
  failure notification state, first-frame notification state, DXGI
  `GetFrameStatistics` sampling, optional DWM flush, counter deltas,
  missed-refresh accounting (the raw refreshes-minus-presents count and the
  cadence count), visible-frame tick estimation,
  `IPreviewDisplayClock` snapshot projection, and the DXGI refresh-slip snapshot
  used by slow-frame diagnostics (a slip is a cadence miss, not a raw one).
- `Sussudio/Services/Preview/PreviewRefreshCadencePolicy.cs` owns the pure rule
  that turns one DXGI sample's present and refresh deltas into refreshes where a
  new source frame was due but not shown: refreshes per source frame from the
  source fps and the measured refresh interval, snapping within 1 % of a whole
  number, and the floor-or-ceiling on-time span for fractional ratios.
- `Sussudio/Services/Preview/PreviewScreenshotCapture.cs` owns preview-frame
  screenshot pixel analysis, mapped-frame buffer copying, BMP capture/header
  writing, 16-bit PNG frame capture, and the PNG container/chunk/CRC helpers.

## Automation

Primary owner: `Sussudio.Automation.Contracts/`

Entry points:

- `Sussudio/Services/Flashback/FlashbackExportFailureCodes.cs` owns export failure
  codes, native export exceptions carrying those codes, and the mapping to
  existing automation `FailureKind` values. Export validation and native I/O
  assign the cause at the failure site. CaptureService and the dispatcher read
  `FinalizeResult.FailureCode`; messages and filenames do not determine causes.
- `Sussudio/Services/Automation/AutomationErrorCodes.cs` owns stable error
  strings returned over the named automation pipe. Change codes only alongside
  their producers and consumers because the values are part of the wire contract.
- `AutomationCommandCatalog.cs` owns numeric command IDs, strict ID ordering
  rules, command lookup, canonical name resolution, default metadata helpers,
  path-policy types/validation, manifest DTO projection, stable manifest JSON
  serialization, and command metadata table registration orchestration plus
  grouped core, capture, UI, Flashback, and verification metadata rows; append
  command IDs only and never renumber or reuse values. Keep payload shape,
  readiness gating, timeout policy, CLI help, MCP descriptions, and path-policy
  assignments beside the command family they describe.
  Its public `AutomationPayloadKeys` vocabulary covers the 49 catalog fields (`Value` is shared with nested assertions) and
  the nested assertion `Field`/`Op` keys, shared by dispatcher, CLI, MCP, and
  diagnostic senders. `AutomationCommandCatalogTests.cs` protects the wire spellings.
  Manifest authentication metadata describes the static credential locations and
  precedence; it never reads or serializes a configured credential. The dispatcher
  owns enforcement, including blank-only legacy payload fallback for all commands.
- `AutomationPipeProtocol.cs` owns pipe names, auth env var, manifest revision,
  command resolution, request envelope shape, the fallback-security predicate
  shared by app and tests, pipe command result handoff, pipe client exception
  taxonomy, tolerant response-state parsing, synthetic error-envelope factory,
  exception-to-error-code mapping, and throw-vs-synthetic unknown-command
  policy shared by command transports and retry policy.
  `AutomationPipeErrorCodes` owns the nine legacy client transport values and
  immutable registry consumed by diagnostic retry classification.
  `FailureCodeRegistryContractsTests.cs` checks exact values, membership, and uniqueness.
  Shared transport forwards an optional explicit token before its trailing
  cancellation token. Request writes await the actual cancellable pipe operation
  before releasing resources, with UTF-8 and newline framing preserved.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the golden
  numeric command-ID adapter plus shared automation/tool contract legacy
  `Program` implementations for catalog/manifest/path-policy checks,
  shared snapshot formatter behavior, PresentMon parser, ssctl pipe transport,
  KS audio-node probe ownership, and EGAVDS probe ownership. Routing tests should assert captured
  `request.command` values through `AssertAutomationCommandId`, not raw numbers
  or direct golden-table lookups.

Do not reintroduce linked source for these files from `tools/Common`. Consumers
should reference `Sussudio.Automation.Contracts`.
`tools/Common` provides shared formatters and PresentMon support. Diagnostic
sessions live in `tools/DiagnosticSession`; neither directory should own command IDs, catalog metadata, protocol
constants, pipe-client handoff DTOs, response-state field parsing, synthetic
automation error envelopes, unknown-command policy, or pipe security policy.

Fast checks:

```powershell
dotnet build Sussudio.slnx -p:Platform=x64 --no-restore
dotnet test tests\Sussudio.Tests\Sussudio.Tests.csproj --no-restore
```

Automation diagnostics ownership:

- `Sussudio/Services/Automation/AutomationCommandDispatcher.cs` owns the
  command envelope, correlation setup, manifest revision validation,
  authentication command handling, unauthorized-command rejection,
  device-readiness gating, payload extraction, command metadata/path helpers,
  enum payload parsing, shared response shaping, Flashback rejection
  diagnostics, UI/settings command application, the show-all compatibility
  no-op, stats-section expand/collapse response text, and port-typed
  trivial-handler dispatch plus the custom automation command router for
  multi-field payloads, special response shapes, capture routing, domain command
  handoff, read-only snapshot/manifest/diagnostic/timeline/audio-ramp readback
  commands, verification commands, visual probe/capture commands, the small
  device-selection, audio-control, capture-control, output-path, and
  recording-enable command bodies it dispatches, plus Flashback action/export/
  segment/restart/enable command bodies. Construct it with
  `AutomationViewModelPorts`; this dispatcher root should not expose or store
  the aggregate automation ViewModel dependency. Keep the dispatcher in a
  single class body unless a command group becomes a named injected
  collaborator rather than an in-file section; the deliberate partials are
  `AutomationCommandDispatcher.PerfTelemetry.cs` (see
  [performance telemetry](#performance-telemetry)), whose handlers touch only
  process-wide telemetry state, and the agent-sense pair
  `AutomationCommandDispatcher.AudioProbe.cs` and
  `AutomationCommandDispatcher.UiAutomation.cs` (see
  [agent senses](#agent-senses-ears-and-fingers)); all three share the
  payload/path helpers in this file.
  Required string and boolean extraction have one owner in the dispatcher,
  shared by custom routes and table handlers. Its narrow request-validation
  exception maps existing caller rejections to `invalid-request`; invoked port
  failures remain `command-failed`, and cancellation remains `canceled`.
- `Sussudio/Services/Automation/IAutomationViewModel.cs` owns the aggregate
  automation ViewModel contract plus feature-shaped ports for readiness,
  snapshot queries, device selection, capture settings, audio, preview/recording,
  UI, Flashback, and probes. It also owns `AutomationViewModelPorts`, the
  composition-time adapter from the aggregate compatibility contract to named
  port targets. Keep those ports grouped in this file until a consumer needs a
  separate file; do not create many tiny interface files for line-count optics.
  `AutomationCommandDispatcher.cs` owns manifest revision, auth-token, and
  readiness gating beside the command envelope, the port-grouped tables and
  ordered dispatch for UI/settings plus simple one-property commands, and the
  payload/path/enum helpers used by all dispatcher command bodies, plus the
  target-typed trivial-handler wrapper used by the one-property command tables.
  `AutomationCommandDispatcher.cs` consumes the
  device-selection, audio, capture-settings, preview/recording, snapshot-query,
  diagnostics, probe, and window-control ports for custom command bodies,
  including AssertSnapshot response shaping, assertion payload parsing, snapshot
  comparison helpers, WaitForCondition response shaping, wait-condition polling,
  snapshot predicates, full-screen, recordings-folder, arm-close, close-arm
  gating, and low-level window action execution. It also consumes the Flashback
  port for Flashback action/export/segment/restart/enable command bodies.
- `Sussudio/Services/Automation/NamedPipeAutomationServer.cs` owns automation
  pipe constructor/configuration state, server start/stop/dispose, the accept
  loop, per-connection safety/disposal, request-session handoff, error/timeout
  responses, four bounded connection workers so diagnostics remain available
  during long exports, cancellation and joining of those workers at shutdown,
  fallback trace logging, bounded per-request JSON line framing,
  oversize-request rejection, client PID logging, dispatch timeouts, late
  dispatch observation, response writing,
  Windows pipe security descriptor setup, fallback policy, P/Invoke, and secure
  stream creation.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.cs` owns polling,
  field/constructor state, start/stop/dispose behavior, and the polling loop.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` owns
  preview jitter, MJPEG, D3D, and Flashback recording recent-counter baselines
  and delta updates because those baselines are sampled only by the snapshot
  refresh loop. The D3D frame-statistics deltas (raw missed refreshes, cadence
  missed refreshes, failures) travel together as `D3DFrameStatsRecentCounters`
  to the projection, the present-lane text and the slow-stage classifier, which
  reads the cadence delta.
  The hub constructor should take `IAutomationSnapshotQueryPort` directly because
  snapshot refresh and verification are read-only over that port.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` also
  owns alert rule evaluation, active-alert transitions, signal alert
  orchestration and rules for preview blank/stall/startup/cadence/display 1%
  low, capture cadence drop/1% low, audio muted signal, recording output
  growth, Flashback alert group routing, Flashback recording alert
  orchestration, export progress/force-rotation gap alerts, temp-cache pressure
  alerts, encoder failure alerts, recording path degradation alerts, Flashback
  playback alert orchestration, Flashback playback performance alert routing,
  and frame-submission failure alerts.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` also
  owns Flashback playback alert orchestration, command queue/failure alerts,
  target-rate/present-cadence/slow-playback/frametime alerts, submit-failure
  alerts, audio-master fallback alerts, audio-queue backlog alerts, diagnostics
  event publication, event throttling, Flashback export completion events, and
  recent event storage.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` also owns
  manual recording/file verification entry points, flashback-export
  verification profile shaping, event publication for explicit verification,
  last-verification snapshot state, post-recording auto-verification gating, and
  background scheduling.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.FlashbackEvaluation.cs`
  owns the `FlashbackDiagnosticEvaluator` collaborator: Flashback-specific
  diagnostic verdict ordering, Flashback storage pressure, current recording
  encoder failure separated from restored recovery history, export-rotation gap,
  backend staleness, recording degradation, Flashback recording diagnostic
  condition assembly, active/stalled export, playback command, playback
  performance, frametime, and submission diagnostic verdicts. It is nested in
  the hub so it reads the private Flashback thresholds that
  `AutomationDiagnosticsHub.Snapshots.cs` shares with the alert path.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Evaluation.cs` owns
  performance scoring, root diagnostic verdict orchestration, final
  healthy/mixed diagnostic fallback,
  realtime diagnostic verdict ordering, idle/warmup/recording/audio/source/MJPEG
  and preview verdicts, shared renderer-drop threshold constants, diagnostic
  lane text orchestration, MJPEG decode lane formatting, source
  cadence/source-signal lane formatting, recording/audio lane formatting,
  preview scheduler/renderer/present/display/visual-cadence lane formatting,
  Flashback recording/export/playback lane formatting, lane DTOs used by
  diagnostic verdicts, the `DiagnosticEvaluation.Create` mapping of the seven
  output lanes shared by realtime and Flashback verdicts, shared alert-detail formatting, and health classifiers
  used by alerts and diagnostic evaluation.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.SnapshotProjection.cs`
  owns HDR truth classification from capture pipeline, source-HDR, and
  verification metadata evidence, plus preview HDR input detection, HDR
  pixel-format helpers used by preview state, and tone-map state projection.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` owns
  automation snapshot input projection for preview pacing stage classification.
- `Sussudio/Services/Automation/PreviewPacingSlowStageClassifier.cs` owns the
  preview pacing classifier DTOs plus pure slow-stage classification ordering:
  source capture, visual duplicate/low-motion, MJPEG decode, preview jitter
  scheduler, compositor-miss, renderer-submit, and D3D dominance
  predicates/evidence.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` owns
  public snapshot read/refresh APIs, refresh-gate serialization, core snapshot
  refresh orchestration, cached last-output file existence/size probing,
  process CPU/memory/GC/thread-pool sampling, latest-snapshot publication,
  timeline append, event notification, and auto-verification handoff, plus
  the poll-tick versus on-demand refresh split (only the poll tick appends to
  the timeline and advances the recent-counter and CPU baselines), plus
  manual recording/file verification commands, verification-profile adaptation,
  explicit verification events, automatic post-recording verification
  scheduling, and recording-start verification reset.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.SnapshotProjection.cs`
  owns the single `BuildAutomationSnapshot` initializer. It consumes the 18
  already-collected runtime, view-model, health, recording, preview, evaluation,
  output and process-resource inputs and assigns the final `AutomationSnapshot`
  fields directly. It does not query providers or construct a second snapshot
  input/projection aggregate. Arrays and retained verdicts pass through without
  copying, except the existing MJPEG per-decoder type conversion.
- The same file retains twelve computed/stateful projection helpers, called in
  their original relative order: `SnapshotStatus`, `SnapshotEvaluation`,
  `AudioDrops`, `UserSettings`, `CaptureFormatNegotiated`, `SourceSignal`,
  `SourceTelemetry`, `PreviewRuntimeFrame`, `PreviewRuntimeStartup`,
  `RecordingBackend`, `MjpegTiming`, and `HdrPipeline`. These own verification
  and threshold sampling, derived audio-drop totals, selected/negotiated format
  fallbacks, source telemetry preference/age, preview latency truncation,
  startup strategy formatting, mux-result normalization, per-decoder conversion
  and HDR policy. Keep those computations beside the initializer.
- Direct mappings in that initializer own capture command counters, requested
  and observed media formats, AV-sync, source and visual cadence, capture/recording
  ingest, WASAPI state, recording integrity, recording and GPU queues,
  preview surface/display/D3D telemetry, MJPEG packet/jitter counters, recording
  output/verification evidence and process-resource fields. Recording integrity
  reads `CaptureRuntimeSnapshot` directly; there is no intermediate integrity
  record or additional normalization layer.
- Flashback export progress/last result, recording cleanup/force-rotation,
  startup cache, encoder/queue/runtime state, and playback cadence/decode/audio/
  command diagnostics also map directly in that initializer. Backend
  `FlashbackExportVerificationFormat` and `FlashbackCodecDowngradeReason` prefer
  capture-runtime values with `??` health fallback; empty strings still win.
- `tests/Sussudio.Tests/AutomationSnapshotRegressionTests.cs` compares all
  serialized fields, nested values and ordered arrays for deterministic populated
  and default inputs. `tests/Sussudio.Tests/AutomationSnapshotValuesTests.cs`
  separately verifies null/empty backend precedence. Keep those frozen expected
  values independent of the mapping implementation. The 807-field
  fixtures retain their synthetic null arrays; health playback alone now projects
  to `N/A` or the explicitly seeded `Paused` state. Model and automation contract
  tests cover every typed playback state and absence across reflection JSON,
  source-generated logging JSON, automation, and human-readable performance lanes.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.Snapshots.cs` owns
  stateful snapshot bookkeeping for audio mute suspicion and recording file
  growth tracking.
- `Sussudio/Services/Automation/AutomationDiagnosticsHub.cs` owns
  performance-timeline ring reads, append mechanics and the direct159field
  `AutomationSnapshot` to `PerformanceTimelineEntry` initializer, grouped by
  capture, preview, Flashback playback/export and process resources.
- `Sussudio/Services/Automation/HubProcessCounters.cs` owns the hub's current-process
  working set, private bytes and CPU time read (two kernel32 calls, no process
  enumeration); `AutomationDiagnosticsHub.Snapshots.cs` owns when it is sampled.
  `ProcessSensors.cs` stays the full sensor read for perf reports. The preview
  fragment in `AutomationDiagnosticsHub.Snapshots.cs` is one provider call (one UI
  work item), so it has no producer-epoch bracket; see
  `performance-telemetry.md` 2.11 for the cost evidence.
  `AutomationSnapshotRegressionTests.TimelinePreservesEveryCapturedField`
  checks independent default/populated timeline fixtures captured before the
  copy-only projection layers were removed. No providers or devices start.
## Performance Telemetry

Contract and rationale: `docs/architecture/performance-telemetry.md`. The owner of
all process-wide performance telemetry is `Sussudio/Services/Performance/`
(namespace `Sussudio.Services.Performance`). It depends on nothing else in the
app except `Logger` (log tap and knob-change log lines); capture, preview,
recording and audio sites call into it, never the other way round.

- `PerfHistogram.cs`, `PerfCounter.cs`, `PerfRegistry.cs`, `PerfMetrics.cs` own
  the lock-free log-linear histograms (microsecond time metrics, true or
  approximate max), counters, the copy-on-write name registry, and the static
  metric catalog recording sites use (`PerfMetrics.<Field>.RecordElapsedSince(...)`).
  Metric names are wire names: append, never rename.
- `PerfWindowSet.cs` and `PerfWindows.cs` own named measurement windows (at most
  16): begin/read/end/cancel/list as registry deltas plus the system samples at
  both ends. `End(name, build)` runs the report builder while the window is still
  open and releases it (and so the sensor demand) only afterwards; the
  `PerfWindow end` handler uses it so the report sees the sensors that measured
  the interval.
- `FrameTraceBuffer.cs`, `FrameTraceRecorder.cs`, `FrameTraceEventKind.cs` and
  `PerfMarkers.cs` own the opt-in frame trace flight recorder (seqlock ring with
  slot ownership by compare-exchange, a chunked reader, Chrome Trace JSON dump
  streamed through a pooled chunk, ring reuse across traces of one capacity), the
  marker log and `PerfThreadNames` (live thread labels plus bounded
  `<role> (retired)` labels). A stopped recorder costs one volatile read per
  record site.
- `TuningKnobCatalog.cs`, `TuningKnobStore.cs` and `TuningKnobs.cs` own the
  `SUSSUDIO_*` knob catalog (type, default, range, apply scope, owner file),
  validation (reject, never clamp), launch-value capture and reset, and the
  `TUNING_KNOB_SET` log line (written only when a set or reset changes the value). A new knob is one catalog row; read it at its
  consumer through the environment as before. `SUSSUDIO_AUTOMATION_TOKEN`,
  the pipe name, log root and recovery directory are excluded by design.
  `SUSSUDIO_DIAGNOSTICS_POLL_MS` (`AutomationDiagnosticsHub.RunLoopAsync`) and the two
  `auto|on|off` sensor knobs `SUSSUDIO_TELEMETRY_SENSORS` and `SUSSUDIO_PREVIEW_GPU_TIMING`
  (read through `TelemetrySensorModes`) are the live knobs wired so far.
- `PerfExperimentLease.cs` owns the perf experiment lease (command 68): one
  experiment at a time holds its knobs, `ChangeKnob` is the only automation path
  to `TuningKnobStore` and refuses a leased knob without the lease id, and an
  expiry timer (or a forced release) restores the leased knobs to the baseline
  taken at acquire. Its lock is taken before the store's. `TuningKnobs.Lease` is
  the process instance.
- `HotThreads.cs` owns the dedicated-thread registry (`HotThreads.Register(role)`),
  per-thread CPU time/cycles/priority (a name, `mmcss/<n>` or `raw/<n>`) and the
  bounded retired list; retiring a registration also retires its trace thread
  label. Roles:
  `capture.read` (`MfSourceReaderVideoCapture.ReadLoop`), `mjpeg.worker-<n>`
  and `mjpeg.emitter` (`ParallelMjpegDecodePipeline`), `mjpeg.jitter`
  (`MjpegPreviewJitterBuffer.EmitLoop`), `preview.render`
  (`D3D11PreviewRenderer.RenderThreadMain`), `recording.encode`
  (`LibAvRecordingSink.EncodingLoop`), `flashback.encode`
  (`FlashbackEncoderSink.EncodingLoop`), `flashback.playback`
  (`FlashbackPlaybackController.PlaybackThreadEntry`), `audio.capture`
  (`WasapiAudioCapture.CaptureThreadMain`) and `audio.render`
  (`WasapiAudioPlayback.RenderThreadMain`). Register beside the MMCSS
  registration and pass whether it succeeded.
- `PerfScope.cs` is a readonly-struct `using` helper that times a block with
  several exits into a histogram plus one trace span without re-indenting it
  (used for `flashback.segment_rotation`). Per-frame sites record explicitly
  beside their own QPC stamps instead.
- `IngressClockClassifier.cs` owns `QpcMath` (overflow-safe QPC to 100 ns
  conversion) and the 120-sample ingress clock classifier; `PerfIngressSamples.cs`
  is the 4-way set-associative ledger that hands each frame's MF sample time (as QPC)
  from the read loop to the renderer, keyed by the frame's arrival timestamp,
  for `preview.ingress_to_visible` (a lookup miss is `preview.ingress_lookup_miss`). `PerfReasons.cs` owns the fixed reason
  tables (`PreviewDropReasons`, `JitterReasons`) and `PerfReasonCounters`, so
  `preview.drop.*`, `preview.jitter_drop.*` and `preview.jitter_underflow.*`
  stay bounded and allocation free.
- Record sites, by owner (the spec lists every metric to its method):
  `Sussudio/Services/Capture/MfReadLoopTelemetry.cs` owns the per-read-loop
  state for the capture metrics (readsample wait, arrival interval, ingress
  clock and lag, deliver) and the `capture.sample_time` trace instant;
  `UnifiedVideoCapture.TrackPreviewVisualFrame` times the visual scan;
  `ParallelMjpegDecodePipeline` records queue wait, decode and pipeline;
  `MjpegPreviewJitterBuffer` records residence and the jitter drop/underflow
  counters; `D3D11PreviewRenderer` (and `.RenderPasses.cs`) records every
  `preview.*` stage and the drop reasons;
  `Sussudio/Services/Recording/EncoderPerfMetrics.cs` carries the recording or
  Flashback role (histograms and trace kinds) injected into `LibAvEncoder`, which
  records `encode_submit` and video `mux_write`, while `LibAvRecordingSink` and
  `FlashbackEncoderSink` stamp packets at enqueue (the GPU packet also carries the
  frame's arrival tick from `UnifiedVideoCapture`, the trace id) and record
  `queue_dwell` after dequeue; `FlashbackPlaybackController` records playback decode and present
  interval; `WasapiAudioCapture` and `WasapiAudioPlayback` record the audio
  intervals, drain, queue depth and underruns; `NvmlMonitor` records NVML
  utilization; `AutomationDiagnosticsHub.RefreshSnapshotAsync` records hub
  refresh time and allocation; `AutomationCommandDispatcher.ExecuteAsync`
  records command time; `GpuTimestampRing` records `preview.gpu_render` for the renderer (zero-tick
  spans go to `preview.gpu_timing_unmeasured`, tallied per render path),
  `UiResponsivenessProbe` records `ui.dispatcher_latency` and `ui.stall_50ms`, and
  `GpuEngineSensor` records `gpu.engine.*`.
- `ProcessSensors.cs` owns process CPU/memory/IO/handle sensors, GC counters and
  the runtime GC-pause `EventListener`, and `DwmGetCompositionTimingInfo`.
  `PerfIngressClock.cs` holds the capture ingress clock classification the
  report states.
- Sensors are demand-driven (spec 2.8). `SensorDemand.cs` owns the `auto|on|off` demand
  rule (`SensorDemandPolicy`), `CachedDemand` (the render thread's once-a-second check) and
  `TelemetrySensorSupervisor`, which starts and stops the thread sensors from the `Changed`
  events of `PerfWindowSet`, `FrameTraceRecorder` and `TuningKnobStore`.
  `TelemetrySensors.cs` is the process-wide facade: `Configure` (from `MainWindow`, with the
  UI enqueue delegate), `Shutdown` (from window shutdown cleanup) and the `Sensors` report
  section. `UiResponsivenessProbe.cs` owns the UI dispatcher probe. `GpuEngineSensor.cs` owns
  PDH engine and dedicated-memory sampling and its aggregation (each PDH open and read is a
  `telemetry.gpu_engines` trace span), with `NativePdh.cs` as the
  production PDH reader behind `IGpuCounterReader`. `GpuMemorySensor.cs` owns the on-demand
  `QueryVideoMemoryInfo` read behind `Gpu.Adapters`. `PerfDisplaySource.cs` owns the
  renderer-to-report hook for the swap chain's DXGI frame statistics and
  `DwmCompositionInterpreter`, which classifies the DWM composed rate
  (`Dwm.CompositionPath`). `GpuTimestampRing.cs` owns the GPU timestamp query ring policy
  (spec 2.8.4); the renderer side is `D3D11PreviewRenderer.GpuTiming.cs` (Preview rendering).
- `LogTapBuffer.cs` and `LogTap.cs` own the 4,096-line log ring with per-caller
  and per-tag counts, fed by the logger's writer task (`AppRuntime.RunLogWriterAsync`
  isolates a tap failure so it never ends the writer loop; `LogWriterBatch` gives the
  tap the dropped-lines warning as well).
- `PerfReportBuilder.cs` owns the perf report DTOs and builds lifetime and
  window reports (microseconds reported as milliseconds, idle metrics omitted
  unless asked), including the `Gpu`, `Dwm` and `Display` sections and the `Sensors`
  section.
- `Sussudio/Services/Automation/AutomationCommandDispatcher.PerfTelemetry.cs`
  owns the handlers for commands 58-64 (`GetPerfReport`, `PerfWindow`,
  `AddPerfMarker`, `FrameTrace`, `GetTuningKnobs`, `SetTuningKnob`,
  `GetLogTail`) and 68 (`PerfExperimentLease`). They are ready-independent, return no snapshot, and the frame
  trace dump goes through the `WriteFile` path policy. The dispatcher is a
  partial class for this one command group because its handlers share the
  payload/path helpers in `AutomationCommandDispatcher.cs`.
- Wire surface: command IDs 58-64 and 68 and manifest revision 3 live in
  `Sussudio.Automation.Contracts/AutomationCommandCatalog.cs` and
  `AutomationPipeProtocol.cs`. ssctl verbs are `perf report|window|mark|trace|lease`,
  `knobs`, `knob set|reset` and `log tail` in `tools/ssctl/CommandHandlers.Perf.cs`
  (rendering in `tools/ssctl/PerfFormatters.cs`); MCP tools are in
  `tools/McpServer/Tools/PerfTelemetryTools.cs`. AutomationClient and
  `tools/send-automation-command.ps1` resolve commands by catalog name and need
  no per-command code.
- Tool-side analysis is in `tools/Common/Performance/`, compiled into ssctl,
  McpServer and the test project: `FrameTraceAnalyzer` reads a trace dump offline.
  `FrameTraceReader` owns the pooled streaming buffer, root/schema routing,
  metadata and format errors; `FrameTraceEventParser` owns one reusable event's
  field state and instant/span routing. `FrameTraceCapture` owns the shared
  accumulators and retention limits consumed by the reader and analysis builder.
  The builder and formatter keep a slow frame's pre-arrival and after-present
  stages separate and never dominant. `PerfExperimentRunner`
  (spec, preflight, session, statistics, result) runs a knob A/B experiment through the
  existing automation commands under the experiment lease and restores the app;
  `PerfExperimentPreflight` validates and normalizes against the live app without
  mutation and supplies the successful immutable plan required to create a session.
  `PerfExperimentLeaseClient` owns the lease capability, acquisition/release,
  renewal clock and virtual wait accounting. `PerfExperimentSession` owns
  per-run mutations and defensive restore ordering, with lease-acquired
  baselines authoritative for restore and a foreign lease protected from mutation.
  Neither adds an app command: ssctl `perf trace analyze` and `perf experiment` are in
  `tools/ssctl/CommandHandlers.Perf.cs`, the MCP tools `analyze_frame_trace` and
  `run_perf_experiment` are in `tools/McpServer/Tools/PerfAnalysisTools.cs`, and
  the example spec is `scripts/performance/experiments/example-jitter-depth.json`.
- Tests are isolated and cover failure modes only: histogram boundaries and
  concurrency, window limits, trace wraparound/torn slots, knob validation and
  reset, log tap bounds, sensor demand, the UI probe, GPU engine aggregation, the GPU
  timestamp ring and DWM classification. Pure pieces are linked into
  `tests/Sussudio.Tests/Sussudio.Tests.csproj`; the rest is verified end to end
  against the live app with artifacts under `artifacts/perf-overhaul/`.
  `scripts/performance/Verify-PerfTelemetry.ps1` is the repeatable end-to-end
  check for this surface: it drives ssctl through report, window, marker,
  trace, knob and log-tail, saves each raw response and writes
  `verify-result.json`. It starts no preview or recording.
  `scripts/performance/Verify-AgentSenses.ps1` is the matching check for the
  senses: audio listen (loopback packets, WAV, latency or an explained
  refusal, tap-busy, input rejection) and UI tree and invoke (toggle, slider,
  rejections, hidden targets). It returns the Stats overlay and preview
  volume to where they started and changes no persisted setting.

## Agent Senses (Ears And Fingers)

Contract and rationale: `docs/architecture/performance-telemetry.md` sections 2.9
(ears) and 2.10 (fingers). Commands 65-67 (`CaptureAudioOutput`, `GetUiTree`,
`InvokeUiElement`) are ready-independent, return `Data` without an automation
snapshot, and keep a failed result's `Data` so the agent can recover.

Ears (all under `Sussudio/Services/Performance/`, no UI or capture-device
dependency):

- `AudioOutputProbe.cs` owns one `CaptureAudioOutput` run: process loopback
  activation of this process id (include-process-tree), the dedicated MTA capture
  thread `AudioOutputProbe.Capture` (event driven, 50 ms wait slices, at most 256
  packets per drain), the optional WAV write and the status mapping
  (`captured` is the only success; `no-audio-rendered`, `unsupported-os`,
  `tap-busy`, `activation-failed`, `initialize-failed`, `capture-failed` and
  `wav-write-failed` are visible failures). `AudioOutputProbeModels.cs` holds its
  response DTOs (`AudioOutputProbeResult`, `AudioProbeDiagnostics`), separate so the
  test project can link them without the Windows interop.
- `WasapiProcessLoopbackInterop.cs` owns the `ActivateAudioInterfaceAsync`
  process loopback activation, its agile completion handler and the 5 s timeout.
- `AudioSignalAnalysis.cs` and `AudioLatencyAnalysis.cs` are the pure analysis
  (levels, clipping, clicks, dropouts, verdict; envelope cross-correlation with the
  confidence gates). Every threshold is a named constant. `AudioWavWriter.cs` writes
  the float WAV.
- `AudioMonitorTap.cs` owns the single-writer snapshot ring (`AudioMonitorRing`)
  and the process-wide arm/disarm point (`AudioMonitorTap`). Its only producer is
  `WasapiAudioCapture.OfferToMonitorTap` in `Sussudio/Services/Audio/`, called on the
  capture-delivery thread for an instance that feeds a preview playback: one volatile
  read when disarmed, a QPC stamp and a copy when armed, no lock, no allocation.
- `Sussudio/Services/Automation/AutomationCommandDispatcher.AudioProbe.cs` owns
  the command 65 handler (payload validation, `.wav` and `WriteFile` path policy,
  response and error mapping).

Fingers:

- `Sussudio/Controllers/Window/UiAutomationBridge.cs` owns the UI-thread work for
  commands 66 and 67: the bounded tree walk (window content plus open popups),
  target resolution against live elements, the peer pattern calls and the post-action
  re-read. `Sussudio/Controllers/Window/UiElementReader.cs` reads one element's state
  (patterns, text, bounds, accelerators, effective visibility and enabled state).
  `MainWindow` exposes both through `IAutomationWindowControl` (`GetUiTreeAsync`,
  `InvokeUiElementAsync`) and creates the bridge lazily.
- The decisions that need no visual tree are pure and unit tested in
  `Sussudio/Services/Automation/`: `UiTargetResolver` (path, `x:Name`,
  `AutomationId`, automation name, text; ambiguity, hidden and disabled handling),
  `UiActionPlanner` (action and value validation against what the element
  supports), `UiSelectionMatcher` (item text or `#N`), `UiSelectionVia` (the
  truthful `Via` text of the three select routes: item-data peer, container peer,
  `Selector.SelectedIndex`), `UiDisplayMemberPath` (item text from
  `ItemsControl.DisplayMemberPath`), `UiVisibilityRules` (effective
  visibility) and `UiInvokeSequence` (the order of one invoke: perform, settle,
  read back; the request's cancellation stops the action only before the UI
  thread starts it, and the result reports an action that ran).
  `Sussudio/Models/Automation/UiAutomationModels.cs` owns the wire DTOs and status
  constants; `Services/Automation/UiTreeLimits.cs` owns traversal limits and
  invoke-settle timing.
- `Sussudio/Services/Automation/AutomationCommandDispatcher.UiAutomation.cs` owns
  the command 66 and 67 handlers and the status to error-code mapping
  (`invalid-request` for what rewording fixes, `command-failed` for live UI state).
- `accelerator` is not an invokable action: WinUI has no public API to raise a
  `KeyboardAccelerator`, so the tree lists them and the agent invokes the owning
  element.

Wire surface: command IDs 65-67 (manifest revision 3, no bump) in
`Sussudio.Automation.Contracts/AutomationCommandCatalog.cs`. ssctl verbs are
`audio listen`, `ui tree` and `ui invoke` in `tools/ssctl/CommandHandlers.Senses.cs`
(rendering in `tools/ssctl/SenseFormatters.cs`); MCP tools `listen_audio_output`,
`get_ui_tree` and `invoke_ui_element` are in `tools/McpServer/Tools/AgentSenseTools.cs`
and return a failed call's `Data` through
`McpToolResultFactory.FromStructuredResponseKeepingFailureData` in
`tools/McpServer/Tools/ToolCommandFormatter.cs`. AutomationClient and
`tools/send-automation-command.ps1` resolve commands by catalog name and need no
per-command code.

Tests are isolated and cover failure modes only: audio analysis, latency, tap ring
and WAV (`AudioSignalAnalysisTests`, `AudioLatencyAnalysisTests`, `AudioMonitorTapTests`), the
pure UI resolver, planner, selection and visibility rules, the formatter field
contracts and the MCP failure-data factory. Pure pieces are linked into
`tests/Sussudio.Tests/Sussudio.Tests.csproj`. Process loopback activation, the
visual tree walk, peer patterns and every UI action are verified only against the
live app.

## Capture Runtime

Primary current owner: `Sussudio/Services/Capture/`

Important entry points:

- `CaptureSessionCoordinator.cs` owns construction, shared state fields, the
  public lifecycle/audio/Flashback command facade into the serialized worker,
  queue/session snapshot projection, work-item creation, command enqueueing,
  enqueue-failure handling, disposed-state ingress guards, worker-loop
  execution, command coalescing, operation cancellation/failure accounting,
  pending-command failure drain, and pending-command counter decrement policy,
  plus dispose/drain/cancel lifecycle for the worker queue and cancellation
  token source.
- `CaptureSessionCoordinator.cs` also owns command enums, queue receipts,
  session snapshots, queued Flashback mutations, read-only Flashback status,
  Flashback playback/buffer status projections, Flashback export and segment
  query forwarding, playback/scrub/marker/go-live command adapters, and active
  playback-controller readiness checks and rejection logging.
- `CaptureModels.cs` owns capture settings/device/audio leaf models, input
  `MediaFormat` descriptors and pixel-format/frame-rate behavior, pure
  transition legality, steady-state resolution, mutable session state,
  transition generation, frame-ledger DTOs, and the inherited diagnostics/health
  snapshot DTO surface used by runtime, automation, stats, recording, Flashback,
  cleanup, disposal, and fatal cleanup paths. Health retains the existing nullable
  `FlashbackPlaybackState` enum; its property-scoped JSON converter writes named
  states or `N/A` and restores the nullable value on read. Automation DTOs and
  human-readable lanes project that value to text at their boundaries. The enum
  remains in `FlashbackModels.cs`, also linked into NativeXuAudioProbe alongside
  the capture models.
- `DeviceService.cs` owns capture/audio device enumeration orchestration, the
  complete discovery worker boundary, the audio-only worker entry point, the
  combined discovery result with a per-call error outcome used by startup
  refresh, discovery summary state,
  device priority/capability scoring, audio endpoint association, native XU
  interface path resolution for supported devices, inline/background Media
  Foundation format probing, persisted format-cache DTOs and load/save/delete
  helpers, and pixel-format/frame-rate normalization. It converts format-probe
  failures into per-call discovery/completion errors; only successful probes
  replace capabilities, including successful empty results. Native discovery
  runs on MTA thread-pool workers. Background probes capture device identity
  before scheduling and retain the existing two-probe concurrency limit.
  `MainViewModel.AudioState.cs` routes audio refresh through this same owner and
  owns refresh generations, disposal checks, and selection resolution at commit.
  A committed full device scan invalidates older pending audio-only results.
- `Sussudio/Services/NativeXu/KsExtensionUnitNative.cs` owns supported
  4K X VID/PID recognition, exact selected-interface path projection, and the shared
  native XU transport gate used by telemetry, audio controls, discovery, and
  NativeXuAudioProbe linked-source builds. The same owner frames topology and
  extension-unit GET/SET requests, captures native errors at its per-call IO
  boundary, and bounds topology retries and reply parsing to 64 KiB.
  `XUnit.KsExtensionUnitNativeTests.cs` executes the probe's linked bridge with
  synthetic IO plus ordinary-file open/fallback/handle-ownership checks.
- `Sussudio/Services/Capture/MfDeviceEnumerator.cs` owns its private MF entry
  points, device and format enumeration, WASAPI capture endpoint enumeration
  and friendly-name reads, subtype/FourCC naming, and direct plus fallback MF
  source activation. Native format-probe errors propagate to DeviceService;
  Media Foundation's no-more-types result remains normal enumeration completion.
- `Sussudio/Services/Capture/MfInterop.cs` owns shared Media Foundation ABI
  constants, GUIDs, helper methods, and the Capture-local COM release wrapper.
- `Sussudio/Services/Interop/ComObjectReleaser.cs` owns shared best-effort COM
  release and safe-release behavior. Audio and Capture keep their local
  forwarding helpers so neither domain depends on the other.
- `CaptureService.cs` owns shared service state, construction, the
  event/property surface, and the public initialization transition with initial
  selected device/settings capture, negotiated-format seeding, observed-pixel
  telemetry reset, fallback source telemetry, telemetry refresh, NTSC
  frame-rate correction, and initialized status event. It should not receive
  unrelated UI, Flashback, recording lifecycle, or diagnostics behavior.
- `CaptureService.PreviewLifecycle.cs` owns preview volume/mute commands,
  WASAPI audio-level and capture-failure event projection, preview WASAPI
  capture startup, video-only audio fallback logging, playback attach, preview
  rollback, preview-time microphone monitor startup, audio-preview start/stop
  lifecycle, optional capture teardown, live audio input switching, committed
  old/new capture handoff, Flashback audio attach, and deferred cancellation
  checks.
- `CaptureService.cs` owns the capture service resource holders:
  `PreviewAudioGraphResources` owns live program WASAPI capture, microphone
  capture, playback startup/shutdown, audio-monitor attach/detach order, preview
  volume/mute application, playback best-effort cleanup helpers, and
  capture-fault telemetry. CaptureService callers use this aggregate directly
  instead of private root shims for audio preview resources.
  `CaptureRecordingBackendResources` owns active recording backend resources:
  LibAv/Flashback sink identity, recording context/settings snapshot, pending
  LibAv drain task tracking/reentry policy, and explicit install/detach/clear
  operations used directly by recording start, finalization, rollback, snapshot,
  and cleanup paths without root `CaptureService` shim properties.
- `CaptureService.PreviewLifecycle.cs` owns microphone-monitor shared state,
  mic-level event projection, mic writer-detach/disposal cleanup, the public
  monitor update transaction, preview-time Flashback mic writer attachment,
  and post-recording mic monitor restart/reattachment.
- `CaptureService.cs` owns explicit cleanup transitions,
  disposal-triggered cleanup, dispose flow, app shutdown teardown, Flashback
  segment preservation when cleanup finalization fails, calls to root
  cleanup and disposed-state helpers, best-effort semaphore
  release/disposal, coordination-lock disposal, Flashback backend/export
  held-lock release helpers, Flashback eviction resume warnings, fatal
  capture/recording/Flashback backend failure callbacks, fatal capture cleanup
  launch, Flashback backend cleanup launch, GPU device-lost classification,
  recovery segment preservation, generation-stale guards, last-failure
  telemetry state fields, lock, mutation helpers, clear helpers, and snapshot
  reads. It routes cleaning-up/faulted transitions through root CaptureService
  transition helpers and must not write session state directly.
- `CaptureService.cs` owns transition serialization,
  transition-state entry, steady-state input sampling and resolution, fault
  publication, transition-lock release, cleanup/disposal state helpers,
  current-state projection, public initialization, and initialization/disposal guards.
  Cleanup awaits the renderer handoff before capture ownership is transferred or
  released. UI cancellation limits admission; admitted stop work remains awaited.
  Failed cleanup retains capture, renderer registrations, and coordination locks,
  blocks new session/sink admission, and can be retried. It also records its scope:
  a preview pipeline teardown or a full capture cleanup. A retry re-runs that scope,
  so a finished teardown keeps capture initialized and retires Flashback segments
  (kept on disk for bounded startup cleanup) exactly as a teardown stop does; only
  a finished full cleanup uninitializes capture and purges them. Apart from explicit
  cleanup, a video-preview stop or an initialize finishes either scope and a
  video-preview start finishes a teardown, each then running its own transition
  under the same lock hold; every other transition refuses (`CAPTURE_RETAINED_CLEANUP_*`).
  A teardown stop that fails still commits preview stopped, and stops the audio
  monitor with it, so a published capture error never mirrors preview back on over
  retained resources and no audio plays behind a stopped preview.
  `SUSSUDIO_CAPTURE_FAULT_PRE_CLEANUP_FAILURES` fails the first N renderer handoffs
  for the live check `scripts/performance/Test-CaptureLateCleanupRecovery.ps1`.
  Disposal callers share one owned task; a caller timeout does not retire its
  resources or start a second cleanup operation. The original fatal capture cause
  remains the published error.
- `CaptureService.Flashback.cs` owns Flashback public state, segment
  access, enable/disable transition gating, restart entry points, committed
  restart orchestration after preview backend teardown, buffer/GPU settings
  updates, live playback-controller GPU decode propagation, complete recording
  selection application through `ApplyRecordingSettingsAsync`, encoder-setting cycles,
  rollback after failed Flashback buffer cycles, preview backend startup/disposal
  transition coordination, AV1 encoder support probing, video/audio readiness
  waiting, resource-owner request construction, teardown lock ordering,
  purge-policy resolution, service callback binding, cancellation-token choice,
  and preview backend disposal request construction.
- `CaptureService.Flashback.cs` owns Flashback recording backend ownership checks,
  WASAPI and microphone input restoration for Flashback preview/recording
  backends, audio attachment, frame-encoded fan-out, recording topology
  validation, and Flashback session context construction.
- `Sussudio/Services/Capture/FlashbackBackendResources.cs` owns startup construction, install, playback
  initialization, rollback cleanup, producer attach/detach request contracts,
  feed wiring, teardown mechanics, and backend artifact cleanup. This is the
  Capture-owned integration with Flashback resources and concrete producers. Resource
  replacement is private to this owner, including lazy exporter creation through
  `GetOrCreateExporter`; startup and cycling schedule artifact cleanup within this owner.
  `CaptureService` owns the shared export semaphore and lends it to the backend once at
  construction. Immediate teardown requires the caller's backend lease and export gate;
  deferred cleanup awaits the detached sink and then acquires that same export gate.
  Cancellation before a completed backend's purge transfers its resources to deferred
  nonpurging cleanup before reporting cancellation, preserving the segment files.
  An undrained sink keeps the original purge policy in its deferred handoff.
  `FlashbackBackendCleanupTests.cs` exercises cleanup with real semaphore ownership,
  detached-sink completion, cancellation, recovery retention, and failed acquisition.
  Playback
  replacement also owns state-event subscription transfer, generation stamps
  for rejecting retired notifications, and the per-instance prewarm latch.
- `CaptureService.Flashback.cs` owns buffer-cycle transition
  coordination: backend/export lock ordering, purge-preserve decisions, and
  full rebuild fallbacks. Sink-only resource mechanics live in
  `Sussudio/Services/Capture/FlashbackBackendResources.cs`: playback disposal, old-sink stop/dispose,
  replacement sink startup, playback restore, and failed replacement cleanup.
- `CaptureService.Flashback.cs` owns Flashback export entry points, lock-scoped
  backend snapshotting, session/backend lock release before native export,
  shared export lifetime, export-operation locking, eviction pause/resume,
  live force-rotate and stable-path sampling, path normalization, active-file
  sampling, diagnostics/logging, fallback counters, throttle-provider wiring,
  exporter dispatch, partial-fallback result marking, and cleanup.
  `FlashbackExportPlanner.cs` owns pure post-eviction range and last-N
  resolution, buffer-position clamps, saturating PTS math, force-rotate outcome
  selection, request skeleton construction, segment metadata mapping, and PTS
  repair from immutable snapshots. Keep the planner free of buffer, sink,
  filesystem, lock, clock, and FFmpeg ownership. `CaptureService.Flashback.cs`
  also owns export result/rejection diagnostic
  state, progress forwarding/normalization, force-rotate fallback counters,
  locked diagnostic field copy, elapsed/progress-age/file-length helpers,
  derived progress/throughput projection used by health snapshots, and the
  export failure-kind taxonomy shared by capture diagnostics and automation
  responses.
- `CaptureService.Flashback.cs` owns Flashback recording backend
  ownership checks, audio attachment, encoded-frame forwarding, and recording
  topology validation, Flashback recording session-context construction, codec
  selection, GPU handle handoff, HDR guardrails, and legacy Flashback export
  verification/downgrade snapshot fields.
- `CaptureService.RuntimeSnapshots.cs` owns delivered-cadence frame-rate
  rational preservation/inference shared by Flashback, regular recording, and
  negotiated capture snapshots. HDMI source timing remains separate from USB
  delivery timing; source telemetry only supplies provisional initialization.
- `CaptureService.HealthSnapshots.cs` samples health snapshot field groups,
  owns the private field builders, the service-state/scalar handoff, and the
  final `CaptureHealthSnapshot` DTO construction consumed by diagnostics and
  automation health checks. An absent producer supplies its own empty metrics;
  playback state remains a nullable enum through the sampler and assembly handoff.
  Internal performance checks compare that enum with `Playing`; the wire snapshot
  consumer retains its case-insensitive state-name comparison.
- `CaptureService.HealthSnapshots.cs` owns the read-only health snapshot
  sampler, including source-cadence metric projection, MJPEG timing, preview
  jitter, visual cadence, packet hash, per-decoder projection, source
  telemetry backend/circuit projection, Flashback backend/queue projection,
  Flashback playback projection, recording health projection, and the matching
  health field records.
- Keep the health snapshot assembly handoff record and allocation-neutral
  `init`-property map in `CaptureService.HealthSnapshots.cs` unless a
  deliberate snapshot construction pattern exists; do not split it into
  post-construction mutators or shallow fragment records.
- `CaptureService.HealthSnapshots.cs` also owns Flashback buffer,
  startup-cache, backend-staleness reason policy, encoder summary, live
  Flashback audio/video queue, force-rotate, backpressure, and GPU queue field
  projection; Flashback playback state/frame/segment/PTS/seek-cap/
  submit-failure/A/V drift, cadence, decode timing, audio-master, and command
  telemetry sampling; and recording health orchestration, active recording
  backend selection, LibAv-vs-Flashback sink
  fallback, failure precedence, backend-specific queue/counter normalization,
  and their private field records.
- `CaptureService.PreviewLifecycle.cs` owns the video-preview start/stop transition
  entry points and sequencing, preview pipeline and Flashback backend recycle
  decisions before start, retained-backend fast-path reattachment, reuse
  predicates and capture-settings cloning, fresh UVC startup, preview-start
  rollback, fresh preview backend startup ordering, keep-pipeline-alive detach
  semantics, stopped-state/telemetry commit, preview pipeline disposal ordering,
  Flashback backend disposal, WASAPI disposal, and microphone cleanup.
  The start rollback is a pending preview pipeline teardown from its first step to
  its last, and `_videoPipeline` owns the half-started capture before the renderer
  handoff. A rollback that stops part way (the renderer never acknowledged) leaves
  the capture, Flashback backend and audio to the retained teardown instead of
  orphaning a running capture in the failed start's frame. A completed rollback
  releases the audio graph the start began, program audio and then the microphone
  monitor, in the same order as the preview pipeline teardown, before it clears the
  pending cleanup.
  `SUSSUDIO_CAPTURE_FAULT_PREVIEW_INSTALL_FAILURES` fails the first N fresh starts
  after their capture is running and before the pipeline installs it
  (`CAPTURE_FAULT_PREVIEW_INSTALL_FAILED`), for the `StartRollback` scenarios of
  `scripts/performance/Test-CaptureLateCleanupRecovery.ps1`.
  `SUSSUDIO_CAPTURE_FAULT_PREVIEW_FLASHBACK_FAILURES` fails the first N fresh starts
  where they would start the Flashback backend, after the audio graph started
  (`CAPTURE_FAULT_PREVIEW_FLASHBACK_FAILED`), for its `AudioGraphRollback` scenario.
  `SUSSUDIO_CAPTURE_FAULT_PREVIEW_START_FAILURES` fails the first N video-preview
  starts (`CAPTURE_FAULT_PREVIEW_START_FAILED`) for the live check
  `scripts/performance/Test-PreviewStartFailureResolution.ps1`.
- `CaptureService.cs` also owns `CaptureVideoPipelineResources`:
  active unified-video capture storage,
  preview-frame sink storage, negotiated video getters, and cached MJPEG
  pipeline timing snapshots, plus deferred unified-video cleanup after LibAv
  drains. CaptureService callers use this aggregate directly instead of private
  root shims for the active capture and preview sink.
- `CaptureService.PreviewLifecycle.cs` owns preview frame sink attachment, shared
  D3D preview-device handoff, unified-video fatal/pixel callback attach/detach,
  and preview start/reuse/fresh-pipeline orchestration.
- `CaptureService.RuntimeSnapshots.cs` owns read-only automation probes,
  preview-frame capture waits, diagnostics compatibility snapshot helpers, and
  the shared snapshot helper policy consumed by runtime and health readback.
- `CaptureService.RecordingLifecycle.cs` owns public recording start
  transition routing, recording output-folder resolution, LibAv and Flashback
  `RecordingContextRequest` assembly, the private rollback-state holder,
  standard LibAv recording startup sequencing, video-capture reuse/creation,
  source-reader compatibility checks, preview sink/shared-device handoff, video
  pipeline installation, audio-input startup, WASAPI sink attachment, preview
  playback preservation, recording microphone capture wiring, and failed-start
  rollback cleanup.
  `CaptureService.Flashback.cs` owns Flashback recording backend
  startup, fast-path reuse, live-edge finalize/export handoff,
  finalize-in-progress choreography, Flashback recording integrity summaries,
  cancellation-result classification, post-finalize backend reconciliation,
  failed-finalize recovery preservation, deferred settings apply, buffer
  cycling, buffer-cycle failure classification, outcome publication, backend
  cleanup launch, and Flashback-specific microphone monitor restart.
  `CaptureService.RecordingLifecycle.cs`
  owns normal and emergency recording stop transition routing plus the
  stop/finalize router for active Flashback and LibAv backends.
- `CaptureService.RecordingLifecycle.cs` owns standard LibAv
  recording finalization sequencing, unified-video recording stop,
  source-reader boundary diagnostics, WASAPI recording sink detach, microphone
  capture disposal before sink stop, LibAv sink normal/emergency stop, sink
  disposal, LibAv drain task tracking, inactive-preview teardown after
  recording, audio-fault folding, encoder/runtime and recording-integrity
  summaries, recording integrity active-backend resolution, private video/audio
  counter DTOs, baseline deltas, final `RecordingIntegritySummary`
  construction, status/reason/audio-status classification, structured
  `RECORDING_INTEGRITY` logging, final state completion, pending Flashback enable-after-recording
  detection, guarded Flashback preview backend restore, failed-restore rollback
  and purge, standard post-recording microphone monitor restart,
  `FLASHBACK_ENABLE_AFTER_RECORDING_*` breadcrumbs, preview-restore ordering,
  and the visible final outcome publication before delayed cancellation throws.
- `CaptureService.RecordingLifecycle.cs` also owns publication of the last
  recording output path, finalize status, finalize timestamp, and preserved
  artifact fields for both recording-start and recording-finalize outcomes,
  plus transient backend teardown after recording-start failures, including the
  failure log/last-failure update, Flashback rollback accounting, rollback
  artifact cleanup, best-effort sink, WASAPI, unified-video, and deferred LibAv
  drain cleanup.
- `CaptureService.Flashback.cs` also owns Flashback
  recording export finalization, cancellation-result classification, and
  live-edge boundary snapshots, including idempotent
  `EndFlashbackRecordingAccounting()` calls, source-frame counters, recording
  integrity counters, and audio integrity counters.
- `CaptureService.RuntimeSnapshots.cs` samples runtime snapshot inputs consumed by UI,
  automation, and verification, owns video ingest/source-reader/WASAPI playback
  and reader/transport projections, recording-integrity summary projection,
  HDR pipeline/warmup projection, source-telemetry detail/frame-rate-origin/age/
  alignment projection, `HdrOutputPolicy`, their private handoff models, and
  final DTO construction.
- `CaptureService.RuntimeSnapshots.cs` also owns final `CaptureRuntimeSnapshot` DTO construction
  from already-sampled field groups and the private runtime snapshot assembly
  handoff contract consumed by that map.
- `CaptureService.RuntimeSnapshots.cs` also owns diagnostics-snapshot
  compatibility, read-only automation probes, preview-frame capture waits,
  shared tick-age snapshot helper policy, recording byte-count projection,
  recording-format labels, observed frame-format telemetry projection, A/V sync
  published drift/health fields, source telemetry backend/suppression/circuit policy
  shared by runtime and health projections, source telemetry polling, provider
  reads, fallback snapshot construction, merge policy, capture-format runtime
  telemetry, observed pixel-format normalization/reset/counters, NTSC frame-rate
  correction, and frame-rate argument formatting. Its capture-owned worker samples
  managed A/V counters before source-provider polling and publishes one immutable
  drift/rate pair; snapshot reads never select the baseline or advance the rate window.
  Sampling follows retained capture ownership independently of native polling demand.
- `UnifiedVideoCapture.cs` owns public control/configuration surface, capture
  fields, counters, recording/Flashback attachment state, source-reader/D3D/MJPEG
  initialization through `VideoCaptureNegotiationOptions` (including ownership
  of DXGI and external MJPEG decoding options), committed runtime state reset, read-loop start/stop,
  preview-reinit disposal, CPU MJPEG pipeline construction, stop/retention
  semantics, preview jitter buffer setup/disposal, capture/MJPEG fatal-error
  callbacks, source-reader frame arrival routing, MJPEG decoded-frame emission
  fan-out, capture-arrival ledger records, source-lifetime observed pixel-format
  evidence and observer dispatch (notification samples, not full frame counts),
  preview sink assignment, live-preview suppression drains, MJPEG decoded
  preview-frame routing, raw preview submission, visual-cadence reset/recording
  helpers, fatal-error dedupe/signaling, recording and Flashback sink enqueue
  helpers, recording and Flashback queue rejection accounting, required raw/GPU
  Try admission with optional lease transfer and raw-copy fallback, Flashback
  recording sequence-gap accounting,
  the `FrameLedger` ring-buffer helper, source-reader cadence forwarding, MJPEG
  pipeline/jitter/hash metrics, preview visual cadence metrics, and frame-ledger
  summary projection over the root capture fan-out state. Missing source-reader
  and jitter owners use producer-local empty metrics. `SourceCadenceMetrics`
  in `MfSourceReaderVideoCapture.cs`, `PlaybackCadenceMetrics` in
  `FlashbackPlaybackController.cs`, and `Metrics` in `MjpegPreviewJitterBuffer.cs`
  own their empty arrays/reason strings. Live no-sample getters retain configured
  expected cadence and accumulated slow-frame evidence.
- `Services/Capture/Mjpeg/FrameFingerprintCadenceTracker.cs` owns source-packet hash cadence ingestion
  beside its CPU MJPEG decoder consumer in the capture MJPEG area:
  duplicate-run counters, fast packet hashing, duplicate-pattern metrics DTO
  construction, interval statistics, unique-interval projection, and pattern
  labels.
- `CaptureCadenceTrackers.cs` owns `VisualCadenceTracker` for visual-cadence state, reset, frame
  validation, output/change ingestion, repeat-run bookkeeping, decoded-frame
  luma sampling, crop selection, sample-buffer promotion, rolling sample writes,
  stopwatch elapsed-time conversion, metrics DTOs, snapshot construction,
  delta/output/change statistics, and motion-confidence labels.
- `ParallelMjpegDecodePipeline.cs` owns construction, callback storage, channel
  creation, compressed input admission, startup invalid-MJPG drops, byte-budget
  rejection, queue-depth accounting, queue-full rejection, packet-hash
  recording, CPU MJPEG worker thread creation/naming, decoder array ownership,
  worker decode-loop execution, worker liveness checks, startup sequencing,
  stop/dispose, worker/emitter shutdown joins, emitter signaling, fatal callback
  dispatch, remaining-time calculations, decoder disposal, queued work-item
  return, remaining reorder-frame disposal, emit-signal disposal during final
  resource cleanup, decoded-frame ordering, missing-sequence handling, decoded
  reorder state/capacity policy, emit-loop ordered draining, preview
  decoded-frame notification, and reorder/pipeline latency samples recorded
  during emission.

Invariants:

- Starting or stopping recording must not restart live preview unless the
  transition explicitly requires it.
- Capture lifecycle legality should be expressed in
  `CaptureSessionTransitionPolicy`, not scattered through ad hoc boolean checks.
- Mutating capture lifecycle state should go through serialized coordinator or
  transition-lock paths.
- Capture operations that only serialize in-place mutations may pass the
  current state to `RunTransitionAsync`; lifecycle-changing operations should
  pass an explicit target `CaptureSessionState`.
- Snapshot display state should be derived from service/runtime snapshots, not
  hand-updated independently in multiple event handlers.

`PooledVideoFrame` in `Services/Contracts/ServiceContracts.cs` owns shared NV12/P010
frame-size arithmetic for capture, recording, Flashback, and encoder validation.
Consumers retain their existing packing, stride, acceptance, and lease policies.

## Recording

Primary current owner: `Sussudio/Services/Recording/`

Entry points:

- `LibAvEncoder.cs` owns encoder fields, stable public core state, FFmpeg
  initialization forwarding, encoder open/setup orchestration, option
  validation, video codec context setup, NVENC private options, and video
  bitstream-filter setup.
- `LibAvEncoder.Audio.cs` owns audio/microphone stream state, public status
  properties, public sample entry points, payload alignment checks,
  accumulator handoff, audio sample queueing, drift-corrected encode chunks,
  planar sample copies, prepared-frame drains, A/V sync diagnostics, stream
  packet writes, pending-sample flush, and input-accumulator ingress.
  One AAC initializer configures either existing `AudioStreamState` by reference
  with its own rate, channels, and bitrate, publishing native allocations into
  that owner as they occur so root cleanup can unwind partial initialization.
- `LibAvEncoder.cs` owns encoder core state plus the encoder option and
  rotation-result DTOs consumed by the rest of the encoder family.
- `LibAvEncoder.cs` owns bitstream-filter selection, NVENC preset/split-encode
  mapping, frame-size math, sample-format support, rational conversion helpers,
  encoder open/setup, open-state guards, FFmpeg error strings, structured libav
  exceptions, and D3D11 device-removed checks.
- `LibAvEncoder.VideoFrames.cs` owns D3D11 hardware frame setup,
  ArraySize=1 texture-pool creation,
  hardware-frame fallback cleanup, D3D11 hardware-frame submission,
  CPU packed-frame submission, packed-frame copy, forced-keyframe handling,
  GPU device-removed checks, hardware/software frame PTS/keyframe assignment,
  per-frame HDR side-data attachment/removal, HDR mastering-display metadata
  parsing, video packet drains, bitstream-filter drains, timestamp rescaling,
  interleaved video packet writes, the `VideoKeyframeWritten` notification
  (stream PTS plus the output byte offset sampled before the interleaved
  write), and hardware-frame unref cleanup. Video PTS is allocated through
  `AllocateVideoPts` (`LibAvEncoder.Audio.cs`), which with
  `LibAvEncoderOptions.LockVideoPtsToAudioClock` follows the audio sample
  clock: a lead of two frames or more that holds for a whole 120-frame window
  moves the frame counter up to the audio time (frames lost upstream or
  dropped by the sink), a persistent video lead is logged only, and audio is
  never resampled or padded. The Flashback sink turns the lock on; the
  recording sink does not.
- `LibAvEncoder.cs` also owns output rotation, zero-delay NVENC output for
  independently decodable rotated files, IO close/reopen, stream reinitialization,
  retained game-audio/microphone counters for finalization after native cleanup,
  video bitstream-filter reset, segment runtime reset, container
  muxer option policy for open and rotated outputs, flush/final close, dispose,
  trailer writing, close-result logging, final output telemetry, native
  frame/context/buffer release, hardware texture pool release, and encoder
  state reset. Path-preparation failures leave the encoder usable; failures
  after native rotation starts mark it unusable. Disposal of an unusable encoder
  releases resources without further audio/microphone flush or trailer writes.
  MPEG-TS outputs preserve the encoder clock across segments,
  including the negative AAC priming timestamps at startup. Presets and split modes
  remain enum values through internal options and are serialized at the native boundary.
- `Sussudio/Services/Recording/RecordingArtifactManager.cs` owns recording
  context creation, temp/final output file naming, HDR-active context fields,
  final-output validation, sink-failure preservation, rollback,
  preserved temp-artifact discovery, unresolved-finalization marker writing and
  restart restoration, the stable LocalApplicationData recovery mirror (its
  root is redirected by `SUSSUDIO_RECOVERY_DIRECTORY`, unset in production), the
  write-ahead active-recording journal and Flashback artifact-root recovery,
  legacy `audio_temp` journal compatibility, newest-first recoverable-media
  selection, journal retirement, and best-effort
  artifact deletion.
- `CaptureService.RecordingLifecycle.cs` owns the atomic operation/outcome
  snapshot, the shared recording epoch for video/program-audio/microphone
  boundaries, requested-track integrity folding, runtime-failure attribution,
  requested-versus-observed track publication, structural-verification
  publication, and cleanup-completion re-entry gate.
- `tests/Sussudio.Tests/InProcessRecordingStructureVerifierTests.cs` executes saved-file
  verification against the committed `Fixtures/RecordingStructure` media corpus;
  `RecordingFailureEvidenceTests.cs` and `LibAvRecordingDrainBehaviorTests.cs`
  cover failure evidence and actual queued audio/video drain behavior.
  The latter also drives CaptureService recording start, synthetic source ingress,
  verified finalization, and format-mismatch rollback. `HevcP010Capability.cs`
  owns the independent codec-open capability decision; `RecordingNativeTestChild.cs`
  owns child-process deadlines, private recovery paths, and cleanup after confirmed exit.
  `MfSourceReaderFrameStrideTests` in `XUnit.AutomationContractsTests.cs` directly
  exercises NV12/P010 row packing and rejects invalid pitches before memory access.
- `tests/Sussudio.Tests/NativeFfmpegCapabilitiesTests.cs` covers private probe protocol,
  process lifetime, native bundle selection and capability selection preservation.
  `AppProcessStartupTests.cs` covers process admission before shared startup work,
  compiled SDK initialization ordering, and private apphost rejection with an empty PATH.
  `LoggerLifecycleTests.cs` exercises early diagnostics, explicit initialization,
  admission rejection, private probe roots, idempotence and IO fallback in owned
  child processes. `XUnit.LoggerTests.cs` covers bounded-channel saturation,
  drain, rotation and direct fatal writes using explicitly initialized isolated loggers.
- `Sussudio/Services/Recording/Verification/RecordingVerifier.cs` owns strict verification orchestration, early
  failure results, dimensions/frame-rate/cadence/container/codec/HDR validation policy, Flashback export
  format resolution, primary mismatch parsing, HDR parity, mismatch taxonomy, ffprobe path resolution, process specs,
  accessibility checks, HDR side-data probing, cadence frame timestamp analysis, scalar/key-value/JSON parsing of
  ffprobe output, and the public verifier surface. Expected file-length access
  failures return `output-stat-failed`; explicit output-read failures in any
  probe return `ffprobe-failed` with stream and original exception details.
  Optional empty or malformed secondary probe output retains its existing policy.
- `Sussudio/Services/Recording/RecordingFailureCodes.cs` owns recording failure
  vocabulary, including the six legacy file/ffprobe verifier codes. These remain
  distinct from the in-process verifier's `recording-output-*` values.

## Flashback

Primary current owner: `Sussudio/Services/Flashback/`

Entry points:

- `Sussudio/Services/Capture/FlashbackBackendResources.cs` is Capture-owned integration
  with the Flashback subsystem. It owns preview backend resource grouping,
  install/take/clear state, recovery-preserve flag storage and policy,
  recording-finalize handoff, producer attach/detach request shapes, video,
  audio, and microphone feed wiring, preview backend startup
  construction/install/playback initialization, startup failure rollback
  cleanup, sink-only buffer-cycle orchestration, purge/finalize decisions,
  full-rebuild fallback outcomes, playback disposal, old-sink stop/dispose,
  replacement sink startup/playback restore, failed replacement cleanup,
  preview-backend teardown, sink stop/dispose, backend clear, and artifact
  cleanup request/retry/dispose/purge mechanics. The backend borrows the single
  service-owned export semaphore for deferred artifact cleanup; immediate teardown
  requires the caller-held backend lease and export gate. `CaptureService` keeps
  semaphore disposal and transition/readiness coordination and reads/writes the backend
  aggregate directly, without private resource shim properties.
- Playback health notifications follow the backend resource lifetime, through
  stable `CaptureService.Flashback.cs` and `CaptureSessionCoordinator` events.
  Backend generation is checked both before forwarding and after UI dispatch,
  so callbacks from a retired controller cannot show a delayed notice.
  `FlashbackHealthLifetimeTests.cs` executes replacement, captured-callback
  retirement, clear, initialization/prewarm, and hidden-timeline health cases.
- Flashback recording stop uses accepted/retired per-queue fences and a latched
  pre-stop video PTS. `CaptureService.Flashback.cs` freezes video and requested
  audio/microphone counters at that boundary, publishes the verified outcome
  before nonessential preview maintenance, and keeps that maintenance visible
  as cleanup-pending so recording cannot re-enter early.
- `FlashbackBufferManager.cs` owns buffer core state, read-only live counters,
  latest-PTS reset/update, sink-cycle active segment finalization, encoder
  frame-rate truth, initialization, segment-extension setup, disposal,
  disposed-state guards, recovery-preserve state/marker files, explicit segment
  purge, full session purge, guarded purge file deletion, disk-byte accounting
  updates, active segment path generation, active segment start, generated-path
  abandonment, completion registration, duplicate-path rejection, same-path
  segment extension, playback path lookup with fallback, completed-segment export
  range selection, start-PTS lookup,
  session-directory path safety checks, read-only segment counts, active-path
  projection, active segment start PTS calculation, segment-info projection,
  eviction-pause state, recording PTS range capture, pause-driven disk warning
  state, eviction selection, eviction file deletion, disk-budget/window
  retention policy, the writer-side keyframe index (per session segment: PTS
  plus the byte offset before the interleaved write, bounded per segment,
  monotonic, dropped with the segment on eviction, abandonment, and purge) with
  at-or-before lookup, and the playback stream hints the encoder sink publishes
  for hinted decoder opens.
- `FlashbackStartupCacheCleanup.cs` owns startup stale-root/stale-session cleanup, temp-drive free-space probing, session-directory naming/path-safety scanner helpers, startup session-cache budget calculation, session-directory stats, oldest-session eviction, and cache-budget cleanup telemetry.
- `FlashbackDecoder.cs` owns decoder lifecycle, file open/close, dispose shell,
  H.264/HEVC header-only probing, hinted opens (writer-supplied stream
  parameters pre-fill the demuxer so the probe parses headers only, with no
  probe decode, frame-rate sampling, or duration scan), compatible MPEG-TS input continuation with
  retained codec state and validated stream parameters, hardware surface capacity
  for the controller's bounded read-ahead queue, completed-input decoder drains (only after
  the controller has found a successor file),
  stream-count/index bounds, decoded frame-size/dimension validation,
  D3D11/software decoded-frame validation, decoded video/audio output DTOs,
  keyframe/exact seek control flow (indexed byte seek plus keyframe-only
  decode first; timestamp seek with a one-GOP MPEG-TS back-off as the
  fallback; exact seek decodes forward from the keyframe and converts only the
  presented frame; a frame-threaded software decoder drops frames to the
  keyframe instead of using skip_frame), audio prebuffering that demuxes ahead
  while stashing the video packets it passes (fed back before the demuxer is
  read again; no video decode and no rewind),
  seek timestamp conversion helpers,
  pending-frame transfer, seek-cap diagnostics, seek-buffer flushing, video
  frame receive, packet feeding, inline audio interleave during video reads,
  audio codec/resampler initialization, audio callback failure handling,
  bounded audio output, live-file EOF clearing, recoverable seek log
  suppression, decode phase timing state, video codec setup, D3D11
  device-context initialization, get-format callback behavior, hardware decoder
  context setup, D3D11VA/software fallback selection, D3D11VA decoder
  selection, hardware-config diagnostics, frame-rate metadata, MJPEG
  single-thread decode policy, bounded interframe software decode threading,
  software output-buffer allocation, decoded video
  frame output, hardware/software frame selection, PTS-to-TimeSpan conversion,
  best-effort frame timestamp selection, software plane copies, and
  YUV-to-NV12/P010 conversion kernels.
- `FlashbackPlaybackController*.cs` plus `FlashbackPlaybackCommandMailbox.cs` own playback, scrub, and marker control.
- `FlashbackPlaybackController.cs` owns decoder creation (D3D device identity,
  keyframe-index lookup wiring, hinted open for session segment paths), active file
  identity, file open checks, shared decoder close/open identity transitions,
  best-effort decoder file close handling, held-frame release during teardown,
  decoder close/dispose timing, cleanup telemetry, active fMP4 reopen retry,
  keyframe-reopen recovery, near-live reopen guards, adjacent-segment seek
  fallback policy, segment-start probing, segment switch telemetry, and
  adjacent-seek failure handling.
- `FlashbackPlaybackController.cs` owns construction, the `FlashbackBufferManager`
  dependency, component reference lifecycle, preview-detach/deferred reattach
  lifecycle, public playback state surface, GPU-decode toggle, live-gap
  projection, decoder HW state, playback PTS anchors, scrub resume state,
  disposal, state-transition logging, the playback-thread command payload
  contract, public playback command entry points for scrub, seek, play/pause,
  go-live, and nudge, public command/thread metrics, command readiness/failure
  state, and no-op logging. `FlashbackPlaybackCommandMailbox.cs` owns each
  playback generation's bounded channel, command admission/drop policy,
  seek/scrub coalescing and queued-position resolution, control-yield peek
  policy, nudge-delta coalescing (a queued nudge absorbs later nudges until
  any other command closes its slot), pending-command accounting, shared
  command-kind payload formatting, queue telemetry, completion, and
  abandoned-command draining.
  `ResolveLatestPositionAndReleaseCoalescingSlot` resolves the latest seek or
  scrub position and releases its queued coalescing slot under the same lock.
  The mailbox owns no decoder or playback state.
- `FlashbackPlaybackController.ThreadCommands.cs` owns playback-thread
  state, timeouts, start/recovery, stop/cancel/join diagnostics,
  command mailbox generation lifetime, scheduling policy, exit transactions, live-restore
  cleanup, CTS disposal warnings, `PlaybackThreadEntry`, command
  dequeue/waiting, cancellation exits, continuous-playback pacing handoff,
  active-command telemetry, command-complete logging, the dispatch switch, seek
  and scrub begin/update command execution, end-scrub resume, coalesced
  seek/scrub resolution, exact resume targets, playback resume handoff, frozen
  valid-start sampling, scrub-display failure recovery, audio/preview
  suppression/resume ordering, and terminal go-live/stop live-restore handoff.
  Its private `PlaybackWorkerState` is created once inside `PlaybackThreadEntry`
  and holds that thread's decoder, playback flags, timing, exact resume target,
  frozen position origin, and prebuffer queue. Command handlers share this
  worker state; captured cancellation and mailbox generations retain their
  existing exit ownership. `RestoreLiveAfterNoFile` owns the six no-file
  branches' common frame-release, audio, preview, rendering, and Live-state
  restoration sequence; each command retains its own failure and state updates.
- `FlashbackPlaybackController.ThreadCommands.cs` owns playback-thread play
  command execution, including exact resume, file-open/reopen, audio prebuffer,
  and rendering resume ordering.
- `FlashbackPlaybackController.ThreadCommands.cs` owns playback-thread
  pause command execution, including the pause-from-live freeze (live
  submission stops so the last presented picture stays on screen; the paused
  position is the live edge; nothing is opened or decoded until the next
  command), exact resume targets, and audio/preview suppression.
- `FlashbackPlaybackController.ThreadCommands.cs` owns the worker decoder's
  lifetime across interactions: Go Live keeps the decoder warm and closes only
  the segment file, Stop and thread exit dispose it, and the decoder is
  recreated only when the D3D device pointer changes.
- `FlashbackPlaybackController.ThreadCommands.cs` owns playback-thread
  nudge command execution, including coalesced-delta resolution, frame-step
  decode, no-file recovery, and seek-display failure recovery.
- Flashback UI feedback: `MainViewModel.FlashbackState.cs` owns the pushed,
  coalesced playback-state refresh that follows every controller transition
  (`QueueFlashbackPlaybackStateRefresh`) alongside the 250 ms status poll;
  `Controllers/Flashback/FlashbackUiControllers.cs` owns the scrub pointer
  throttle (Stopwatch-based window with a trailing flush so the last pointer
  position is always sent) and the position label, which follows the pointer
  while scrubbing.
- `FlashbackPlaybackController.cs` owns live audio
  suppress/restore, decoder audio callback wiring, playback chunk
  validation/return, playback PTS gate handling, pooled audio-buffer return
  warnings, playback-state audio/preview routing, best-effort preview
  submission guards, audio renderer pause/resume/flush guards, playback
  startup/seek audio prebuffering, target/timeout/stash-size policy (audio is
  primed by demuxing ahead while the decoder stashes video packets; the
  decoder is never rewound), audio-master clock sample state,
  stale-clock detection, read-only A/V drift projection, clock-drift
  computation, correction policy, delay-adjustment counter projection,
  fallback accounting/classification, fallback reason/drift/clock-age telemetry,
  and pacing waits on the playback thread's `PrecisionWaiter` (high-resolution
  waitable timer with a short spin tail; sleep/spin fallback without it).
- `FlashbackPlaybackController.PlaybackFrames.cs` owns continuous playback frame
  decode/submit pacing, seek/scrub keyframe-or-exact display, keyframe seek/reopen retry,
  file-PTS mapping for displayed seek frames, seek/scrub decoded-frame
  acquisition, adjacent-segment fallback display, preview-sink selection,
  submission telemetry, renderer calls, validation, GPU/CPU skip reasons,
  NV12/P010 byte-size policy, held-frame handoff/release, no-frame seek-display
  failure accounting, frame-skip catch-up, frame-rate resolution,
  continuous-playback snap threshold policy,
  software-decode budget detection, decoder hardware-acceleration status
  refresh, over-budget snap telemetry, rolling playback cadence metric updates,
  decoded PTS cadence state/projection/tracking, mismatch telemetry,
  cadence-baseline reset, segment-edge routing, write-head waits, next-segment
  switching, active fMP4 reopen/reseek recovery, post-switch audio gates,
  decode-error snap, near-live snap, and playback failure recovery back to live
  state.
- `FlashbackPlaybackController.PlaybackFrames.cs` owns playback-frame dequeue/decode selection, bounded GPU read-ahead with retained hardware frames and early segment continuation, prebuffer cleanup, A/V drift frame-skip catch-up policy, held playback frame backing state, release-for-live reset policy, best-effort decoded frame release warnings, continuous playback frame progression, decoded-frame submission flow, live-recovery policy invocation, cadence pacing, and A/V drift diagnostics.
  The playback thread releases the read-ahead queue on invalidating seek,
  source-change, and terminal transitions, and when continuous playback stops.
  Ignored commands and same-file resume without an exact seek retain queued
  pictures; forward nudge consumes the next retained picture before decoding.
  A same-file resume keeps retained video instead of re-priming; audio refills
  as decoding resumes after those pictures drain. Existing audio pause/flush
  and seek/start priming policies remain unchanged. Worker state and native
  frame-reference behavior are exercised by
  `FlashbackPlaybackWorkerBehaviorTests.cs` and `FlashbackPrebufferBehaviorTests.cs`.
- `FlashbackPlaybackController.cs` owns the marker command API, in/out marker state, file-PTS projection, marker normalization, invalid-range clearing, recovery restore, out-point pause checks, scrub/seek clamp policy, saturating timestamp math, active fMP4 segment detection, and playback path comparison.
- `FlashbackPlaybackController.cs` owns component lifecycle, dispose,
  preview-detach deferred reattach lifecycle, playback cadence/decode metric
  DTOs, percentile projection, private metric counters, read-only projections,
  cadence/decode sample rings, playback metric reset, seek-cap telemetry, decode
  timing wrappers, max decode phase state, and dominant decode phase resolution.
- `FlashbackEncoderSink.cs` owns construction, root field state, keyframe-event forwarding into the buffer manager's index, playback stream hint publication, buffer session creation, generated session ID formatting, encoder option construction, segment extension policy, transport container selection, session frame-rate rational validation, recording-to-Flashback session mapping, recording-format codec mapping, split-encode wire mapping, recording frame-rate argument parsing, encoder initialization, active-segment setup, startup queue allocation, session validation, frame-rate fallback/clamping, startup metric/counter reset, video diagnostics reset, start-failure rollback, PTS continuation, background task startup, start-transaction orchestration, queue completion/signaling, shared queue-depth accounting, cancellation waits, failure notification, video/audio/GPU packet DTOs, video enqueue result classification, ArrayPool packet buffer rent/return helpers, leased video packet disposal, queued-buffer cleanup, raw/lease/GPU video enqueue entry points, video/GPU rejection guards, frame-size validation, texture AddRef ownership, audio/microphone enqueue entry points, force-rotate audio rejection guards, hot WASAPI writer adapters, video/GPU/audio/microphone queue admission transactions, queue-full classification, producer wakeup signaling, enqueue lifecycle guards, channel writes, rejection counters, backlog eviction accounting, throttled queue diagnostics, the background encode loop, normal drain ordering, force-rotate dispatch, export force-rotate state/status projections, idle waits, request admission/publication, timeout/cancellation result classification, committed-pending grace handling, pending-request cancellation, force-rotate drain abort policy, the `ForceRotateRequest` state machine, queue drain-to-rotate ordering, commit/rotation execution, result completion, failure logging, draining-gate cleanup, cancellation handling, fatal cleanup, final segment registration, bounded packet drains, frame-size defense, encoder submission, encoder PTS resolution, latest-PTS and disk-byte refresh, frame-encoded event dispatch, segment-rotation triggering, active-segment registration, rotation-failure recovery, public runtime counters, queue telemetry, encoder status/format projections, recording PTS boundary state, active-recording projection, begin-recording availability checks, the `IRecordingSink.StartAsync` adapter, recording begin/end validation, eviction-pause handoff, active-state publication, PTS clamping, ready logging, saturated PTS conversion, non-negative byte/duration math, best-effort eviction resume fallback, `StopAsync`, stop drain timeout classification, final stop result reporting, `Dispose`/`DisposeAsync`, deferred cleanup, final dispose reset, cancellation/disposal helpers, and best-effort encoder/buffer manager disposal.
- The sink's internal rotation-operation constructor supports controlled calls
  into the real encoder while `RotateSegment` retains path, index, counter, and
  fatal-state ownership. Normal construction calls the concrete encoder directly.
  Recoverable preflight failures retain bounded retries; terminal failures leave
  the packet drain immediately and publish the first cause through `FailEncoding`.
  Inactive and failed recording ends use the existing failed-result factories.
  `ForceRotateRequest` carries the existing `FlashbackForceRotateResult` through
  completion: rotation errors, encoding failure observed after drain, and abandoned
  requests remain `Failed`; successful empty ranges remain `Completed`. Cancellation
  before commit and committed-pending timeout keep their distinct outcomes. The
  export planner consumes that status without reconstructing success from paths.
  `FlashbackForceRotateResultTests.cs` protects typed completion and commit ownership.
- `tests/Sussudio.Tests/FlashbackRotationBehaviorTests.cs` exercises bundled
  libav/libx264 output, retry recovery/escalation, scheduled and forced terminal
  rotation, lease cleanup, retained artifacts, and failed recording results.
  Dual-audio cases cover independent AAC rates/channels/bitrates, partial input
  buffers during output-open failure, and demuxed track metadata after normal
  finalization. The mono case feeds the native encoder before the sink owner
  starts because public sink admission remains stereo. An unsupported microphone
  rate exercises cleanup after audio initialization. Native allocation failures
  are not individually injected.
- `FlashbackExporter.cs` owns the native export session: disposal/cancellation,
  export locking, FFmpeg input/output context setup, stream-template/layout
  validation, public request routing, packet pumping/rebasing, progress/pacing,
  result shaping, and FFmpeg error formatting. Segment cuts retain keyframe
  decoding preroll at negative timestamps and use MP4 edit lists to present
  the requested start without exposing preroll or dropping reference frames.
  Segment timeline metadata supplies the input timestamp origin; delayed AAC
  packets do not move the requested video cut. The same timeline fixes output
  segment offsets so delayed packets cannot overlap the preceding segment.
  `FlashbackEncoderSink` rounds resumed encoder counters to the nearest frame
  and sample so floating-point conversion cannot replay the previous timestamp.
- `FlashbackExportFailureCodes.cs` owns export failure codes and their existing
  automation categories. Producers attach codes to `FinalizeResult`; diagnostics
  and automation classify those codes without interpreting display messages or
  user paths. Native export exceptions retain the code through catch boundaries.
- `FlashbackExportOutputTransaction.cs` owns one export's filesystem lifetime:
  unique temporary-file reservation, identity checks, abandoned-output cleanup,
  stale-temp cleanup, validation, and no-replace publication. The exporter
  closes the native output before handing the file to this collaborator.

Invariants:

- Disable means the timeline should be hidden/locked out.
- Scrub frames must not contaminate live/playback cadence metrics.
- Export must refuse existing destinations; the force flag is compatibility-only
  and must not enable overwrite.

## UI Shell And Presentation

`MainWindow.xaml.cs` binds preview lifecycle callbacks to the existing session
and renderer owners. Callbacks for later-constructed watchdog, overlay, animation,
button, and audio-fade owners use invocation-time lambdas; initialization order
must not turn those into early method-group captures. Policy adapters remain in
the window where they translate arguments or compose UI behavior.


Primary current owners:

- `Sussudio/MainWindow.xaml.cs` for shell, renderer, fullscreen, screenshots,
  animations, and window lifecycle.
- `Sussudio/Controllers/FullScreen/FullScreenController.cs` and
  `Sussudio/Controllers/FullScreen/FullScreenTransitionMath.cs` own fullscreen
  public toggle/state, enter/exit orchestration, monitor-space FLIP lift/settle
  geometry, synchronous `SizeChanged` transition lock-in, corner-radius and
  backdrop scrim transitions, chrome/material state, overlay pointer/auto-hide
  behavior, and full-screen key
  routing behind the shared full-screen context.
  `Sussudio/MainWindow.xaml.cs` wires the controller context,
  button/menu/double-tap and automation command adapters, key routing, pointer,
  and auto-hide adapters. Flashback command execution lives in
  `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs`.
- `Sussudio/Controllers/Screenshot/ScreenshotControllers.cs` owns automation
  whole-window screenshot dispatch plus preview-frame screenshot button workflow:
  UI-thread enqueue/cancellation, failure wrapping, output directory creation, screenshot result shaping, pure
  PNG/BMP byte-stream encoding helpers, pure preview-frame screenshot output-directory fallback,
  file naming, status/log text policy, preview-frame capture, logging side
  effects, and button enable/disable state. Keep whole-window screenshot
  automation on `MainWindow.xaml.cs` with the rest of the
  `IAutomationWindowControl` adapter; `MainWindow.xaml.cs` is the
  XAML-facing adapter for preview-frame screenshots.
  `Sussudio/Controllers/Screenshot/WindowScreenshotNativeCapture.cs` owns
  PrintWindow capture, validated GDI handle acquisition, selection restoration,
  complete DIB readback, and native resource cleanup. It returns complete BGRA
  pixels before the controller creates an output file; its native API boundary
  supports fault injection without loading WinUI.
- `Sussudio/Controllers/Window/WindowControllers.cs` owns window geometry
  automation plus the recordings-folder command and shell automation host
  lifecycle: UI-thread dispatch, AppWindow and DisplayArea access, maximized
  presenter restore, side effects, pure snap-region rectangle math, automation
  token/pipe-name resolution, diagnostics hub construction, command dispatcher
  construction, named-pipe server construction, once-only startup, ready/disabled
  logging, and pipe-before-hub shutdown disposal. `MainWindow.xaml.cs`
  is the `IAutomationWindowControl` adapter and starts the host controller after
  initial device refresh; `Sussudio/MainWindow.xaml.cs` passes the host dispose
  delegate into the shutdown cleanup controller. Recording-aware close handling
  stays with the close lifecycle/finalization owners.
- `Sussudio/MainWindow.xaml.cs` owns the XAML-facing shell
  launch/chrome adapter surface: native shell bootstrap callbacks, control-bar
  animation callbacks, launch entrance/startup callbacks, settings shelf
  callbacks, static shell elevation, shell property-change routing callbacks,
  and splash phrase start/stop callbacks. Window close routing/finalization ownership is detailed in the
  window close section below:
  `Sussudio/Controllers/Window/WindowControllers.cs`,
  and `Sussudio/MainWindow.xaml.cs`.
- `Sussudio/Controllers/Preview/Renderer/PreviewRendererHostController.cs` owns top-level
  preview resize telemetry throttling and reset state for preview compositor
  transforms. `Sussudio/MainWindow.xaml.cs` wires the
  renderer host context, `SizeChanged` adapter, renderer-host reset handoff,
  stable start/stop, shutdown, and reinit-unsafe-window automation adapters.
  `Sussudio/Controllers/Preview/Renderer/PreviewRendererHostController.cs` owns hosted preview
  renderer context, public runtime state, counters, start/stop/shutdown flow,
  renderer startup dimension/fps/HDR/min-present-interval planning, CPU fallback
  attachment, D3D renderer startup and event/failure handling, cleanup, the renderer-stop timeout policy for
  every stop including capture pre-teardown and reinit (a renderer whose stop timed out is abandoned: its swap
  chain stays on the old panel and the next start gets a fresh one),
  disposal, unsafe-window telemetry, stop tick accounting, and fresh
  SwapChainPanel replacement.
  `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns preview
  surface content-fit sizing, GPU panel visibility, video/control-bar
  composition shadow visuals, bounds alignment, clear behavior, compositor
  opacity fade routing, preview shell/content transitions, startup overlay,
  and reinit transition state. `MainWindow.xaml.cs`
  is the XAML-facing adapter for preview renderer and surface wiring.
- `Sussudio/MainWindow.xaml.cs` owns the stable
  automation preview snapshot adapter and context wiring alongside preview
  renderer host composition.
  `Sussudio/Controllers/Preview/Renderer/PreviewRuntimeSnapshotControllers.cs`
  owns the UI-dispatch sampling wrapper, UI-thread-only preview runtime field
  sampling, startup missing-signal refresh from the single startup session owner,
  sampled-input assembly, read-only
  preview runtime snapshot construction orchestration, and the UI-thread
  sampled preview signature shared by the snapshot controller and renderer
  sampling; final preview runtime snapshot DTO flattening from that signature
  and captured renderer metric groups; direct surface/startup/GPU playback mapping;
  the health input factory; preview startup elapsed timing; and
  blank/stall suspicion policy.
  `Sussudio/Controllers/Preview/Renderer/PreviewRuntimeSnapshotControllers.cs`
  owns the captured renderer metric bundle, independent frame-counter and
  renderer-state policies, and renderer metric sampling order.
  Display cadence, render CPU timing, pipeline latency, frame ownership, DXGI
  frame statistics, and frame-latency wait defaults are applied once in the final
  mapper; each renderer metric group is sampled once under its existing lock,
  without implying an atomic snapshot across groups.
  Window close routing/finalization ownership is detailed in the window close
  section below:
  `Sussudio/Controllers/Window/WindowControllers.cs`,
  and `Sussudio/MainWindow.xaml.cs`.
- `Sussudio/MainWindow.xaml.cs` keeps the XAML-facing title
  update hook; `Sussudio/Controllers/Shell/ShellChromeController.cs` owns window title
  base/build-stamp formatting and the recording-time suffix used by property
  changes, plus bottom status-strip projection: status text, recording time, disk warning,
  disk-space text, recording size, recording bitrate, the status-line tooltip that
  shows the full message only while it is ellipsis-trimmed, the status-strip
  `PropertyChanged` router, the recording-only title-refresh callback, the
  Flashback bitrate fallback used while Flashback is enabled and recording is
  idle, and the re-projection of that idle bitrate slot when Flashback is
  turned on or off (called from the Flashback `IsFlashbackEnabled` route). `Sussudio/MainWindow.xaml.cs` is the XAML-facing
  adapter and builds the ViewModel snapshot passed into the controller.
- `Sussudio/Controllers/Window/WindowControllers.cs` owns window close
  request flags, completion TCS, cleanup latch, recording-stop handoff flags,
  close-in-progress exception classification, automation close dispatch
  orchestration, actual close request execution, recording finalization side
  effects, and post-`Closed` cleanup order: `Close()`, pre-close ViewModel/audio
  disposal while the quarantine UI remains available, completion timing after
  safe non-recording closes, close-in-progress success handling, COM
  `Application.Current.Exit()` fallback, requested-state reset after unexpected
  failures, `AppWindow.Closing` decision choreography, the 120-second stop
  budget, `StopRecordingAndWaitAsync` wait race, timeout/failure breadcrumbs,
  close-preparation error completion and retry admission, status text, shutdown-content dim/restore policy, timer stops, event detaches,
  preview shutdown, post-close recording finalization handoff, automation
  disposal, NVML disposal, ViewModel disposal, and final bounded logger drain.
- `Sussudio/MainWindow.xaml.cs` owns the XAML/AppWindow close adapter:
  `RegisterCloseLifecycle`, `CloseAsync`, and the stable
  `RequestWindowClose()` adapter, plus the quarantined-WASAPI explanation,
  emergency recording cleanup attempt, acknowledgment, ten-second countdown,
  and bounded process-exit path.
- `Sussudio/MainWindow.xaml.cs` wires MainWindow cleanup
  delegates and the stable `Closed` event adapter into
  `WindowShutdownCleanupController`, and owns the timer,
  event-detach, stats, recording-visual, and preview-size cleanup delegate
  adapters.
- `Sussudio/Controllers/Window/WindowControllers.cs` also owns native window
  bootstrap: `AppWindow` lookup, ViewModel window handle handoff,
  minimum-size subclassing, DWM cloak/dark-mode setup, first-composed-frame
  shell reveal scheduling/cancellation, initial shell size, icon, and native
  helpers used by shell startup and automation controllers.
  `Sussudio/MainWindow.xaml.cs` is the XAML-facing shell
  launch/chrome native-window adapter and keeps the `_hwnd` field consumed by screenshot and window
  automation paths.
- `Sussudio/Controllers/Dispatch/UiDispatchControllers.cs` owns MainWindow
  UI-thread direct execution, dispatcher enqueue/cancellation/error wrapping,
  preview-snapshot-style result dispatch with three-attempt enqueue retry, and
  guarded async event-handler status updates used by automation adapters and
  XAML event handlers. `Sussudio/MainWindow.xaml.cs` keeps the stable
  private MainWindow adapter names for callers.
- `Sussudio/MainWindow.xaml.cs` owns the root `SetupBindings()`
  startup binding sequence and leaves feature-specific binding clusters in
  focused partials or controllers, including initial recording lockout,
  device-selection change hooks, stats visibility sync, and status-strip
  projection.
- `Sussudio/MainWindow.xaml.cs`
  owns the preview-transition XAML command and callback adapter surface.
  `PreviewButtonActionController` owns the preview
  fade/reinit/start/stop command behavior. One-line XAML command bridges for
  capture-device, recording, output-path, and preview-screenshot buttons live in
  their feature adapter partials beside the owning controllers.
- `Sussudio/MainWindow.xaml.cs` owns the root ViewModel
  PropertyChanged event envelope, property-name normalization, and route order.
  Capture-selection and
  status-strip adapters are still considered first through the
  `Sussudio/MainWindow.xaml.cs` adapter and
  `MainWindow.xaml.cs`; broad domain property-name switches
  and status-strip routing logic live in focused controllers/partials.
- `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns shared
  compositor opacity fade helpers for preview shadow visuals without adding
  dispatcher hops.
- `Sussudio/Controllers/Audio/AudioControlBindingController.cs` owns the audio-control
  binding context, initial audio/microphone projection, preview-volume binding and priming,
  audio/microphone/device-audio selection handlers,
  record/preview/custom-audio/microphone toggle handlers, audio-meter activation,
  initial meter presentation, device-audio gain/meter resize hooks, and
  audio/microphone property-change projections for audio toggles, monitoring
  meter state, preview-volume slider sync, microphone enablement, microphone
  volume sync, audio/microphone meter setup, the XAML/view-model meter
  dependency bag, runtime meter fields, smoothing, peak/range markers,
  microphone meter clipping, reset behavior, timer lifetime, `TranslateMarker`,
  monitoring/disabled animations, and rounded content clips.
  `Sussudio/MainWindow.xaml.cs` is its XAML-facing adapter.
- `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` owns stats
  dock visibility orchestration, stats/frame-time toggle event hookup and
  checked/unchecked handling, stats toggle-to-view model sync, frame-time
  overlay visibility, shared sampling demand and timer lifetime, the
  stats overlay runtime facade, construction-order entry point, and graph
  factory wiring: snapshot provider, frame-time presentation, dock graph,
  overlay controller, and section chrome controller.
  The grouped stats composition context contracts for shell controls, snapshot
  sources, dock targets, hardware sources, and frame-time targets live with
  `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs`.
  `Sussudio/MainWindow.xaml.cs` owns the XAML-facing stats
  overlay adapter surface: composition controller instantiation, shell-control
  wiring, snapshot sources, dock targets, MJPEG/NVML sources, compact frame-time
  targets, lifecycle/polling commands, and section chrome event adapters.
  `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` owns stats dock
  presentation, diagnostic row, hardware row, and refresh-controller graph
  construction plus the dock graph context contract because the dock is only
  driven by the overlay controller. The presentation controller consumes the
  existing `StatsOverlayDockTargetsContext` directly; control references have
  one construction and ownership boundary.
  `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` owns stats dock refresh
  orchestration: shared snapshot consumption, dock presentation build/apply,
  diagnostics visibility gating, decode/GPU row refresh ordering, stats dock
  metric text, visibility, and status brush application after the presentation
  model is built. `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs`
  keeps the local section chrome controller that owns stats dock section
  expand/collapse chrome and automation-visible section visibility application;
  `Sussudio/MainWindow.xaml.cs`
  owns the XAML/automation adapter for that stats shell wiring.
  `Sussudio/StatsWindow.xaml.cs` also owns detached stats-window metric text,
  dynamic telemetry detail rendering, and visibility-scoped subscriptions to
  the shared sampler. It has no independent polling timer; there is currently
  no shell construction site for this window.
  `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` owns shell stats snapshot
  orchestration from capture-health, renderer metrics, and view state, including
  renderer cadence acquisition and null fallback policy. Heavy health and
  percentile snapshots refresh every 500 ms; lightweight labels every 250 ms.
  `Sussudio/Controllers/Stats/StatsUiSampler.cs` owns sample caching, producer
  epoch checks, subscriber fanout, and demand transitions.
  `RefreshIfDueAndGetSnapshot` explicitly collects and publishes a due sample
  before returning the cache; the shell forwards through
  `RefreshStatsIfDueAndGetSnapshot`. Its cache is UI-only; automation continues
  to collect independent fresh snapshots.
  `Sussudio/Controllers/Stats/StatsDockMotionController.cs` owns fixed-slot dock
  visibility, compositor translation/opacity, reduced motion, clipping, and
  revision-checked transition completion, coordinating its layout spacer with
  `Sussudio/Controllers/Shell/PreviewLayoutMotionController.cs` so the preview
  glides smoothly via GPU FLIP without per-frame SwapChainPanel resizing.
  `Sussudio/Controllers/Shell/PreviewLayoutFlipMath.cs` owns pure FLIP geometry
  and cubic-bezier interpolation rules covered by `PreviewLayoutFlipMathTests.cs`.
  `Sussudio/Controllers/Flashback/FlashbackFilmstripController.cs` owns the NLE
  filmstrip tile grid, rounded compositor clip, dynamic timecode ruler, and hover
  scrub timestamp pill backed by `Sussudio/Services/Flashback/FlashbackThumbnailStrip.cs`
  and `Sussudio/Services/Preview/D3D11PreviewRenderer.Thumbnails.cs`.
  `Sussudio/MainWindow.xaml.cs` is the XAML-facing
  surface for stats visibility, polling, snapshot source wiring, frame-time
  targets, and section chrome commands; stats provider/controller context
  contracts and provider/controller composition live in
  `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs`.
- `tests/Sussudio.Tests/MainWindowControllerOwnershipTests.cs` owns contract
  checks for stats overlay lifecycle wiring and stats section chrome through
  the MainWindow controller ownership surface; xUnit wrappers for those facts
  live in `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`.
- `tests/Sussudio.Tests/XUnit.ModelContractsTests.cs` owns model and presentation
  contract checks, including stats presentation formatting plus stats dock
  refresh orchestration, diagnostic row update delegation, hardware row
  projection, source-shape ownership, HDMI source telemetry panels, and row
  chrome pooling.
- `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` owns stats dock row
  chrome alongside refresh orchestration: shared row creation, label/value text
  mutation, visibility toggles, dock row style application, dynamic decode/GPU
  simple row pools, diagnostic row presentation, empty-state rows, group
  headers, diagnostic row pooling, hardware row refresh, availability, and
  decode/GPU minimum pool sizing. It also keeps
  the hardware input provider, which shares `StatsOverlayHardwareSourceContext`
  directly with shell composition and owns live MJPEG/NVML input acquisition,
  decode availability policy, and pure telemetry projection into the hardware-row
  presentation input DTOs;
  `Sussudio/ViewModels/StatsPresentationBuilder.cs` owns pure decode/GPU row
  text projection over presentation inputs, and
  `StatsDockRowChromePresenter` owns shared row chrome plus decode/GPU row
  pooling inside the refresh owner that decides when decode/GPU rows refresh.
- `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` owns compact
  frame-time overlay text application and graph lifecycle wiring.
  `Sussudio/Controllers/Stats/FrameTimeGraphController.cs` owns the two native
  Composition graph surfaces, incremental sample drains, reusable line pools,
  shared scrolling clock, scale labels, gaps, and active/reduced-motion lifecycle.
  `Sussudio/Controllers/Stats/FrameTimeGraphGeometry.cs` owns pure QPC projection,
  aligned FPS/frame-time scales, discontinuity rules, and marked overflow.
  `Sussudio/Services/Preview/PreviewFrameTimeHistory.cs` owns bounded ten-second
  measurement history and cursor reads. Globally unique history epochs prevent
  continuity across renderer replacement; capture/automation producer epochs
  are freshness versions and must not be treated as graph session identifiers.
  The renderer appends under its cadence lock; graph drains do no percentile
  sorting and retain no capture-frame or texture references.
  `Sussudio/MainWindow.xaml.cs` owns the XAML-facing
  compact overlay adapter beside the stats overlay visibility route.
  `Sussudio/ViewModels/StatsPresentationBuilder.cs` owns the cohesive pure stats
  presentation projection surface: shared formatting helpers, stats dock summary
  construction, HDMI/capture/preview resolution text, compact preview-stat
  formatting, range/sample text policy, frame-time overlay presentation,
  visual-cadence FPS/repeat/motion text formatting, expected visual-repeat drift
  helpers, encoder dock visibility, codec label, bitrate, encoder drift text
  formatting, diagnostic row construction, and source-summary parsing.
  `Sussudio/Controllers/Stats/StatsOverlayCompositionController.cs` owns the local
  hardware input provider for live MJPEG/NVML sampling callbacks and pure
  telemetry-to-presentation-input projection for hardware rows.
  `Sussudio/ViewModels/StatsPresentationBuilder.cs` also owns decode/GPU row
  text projection over presentation inputs, frame-lane diagnostic health summary
  classification, detached stats-window text, telemetry-detail presentation,
  stats lane status classification, and the visual-repeat drift result.
  The internal presentation DTO records/enums live in the same file so stats
  text/model contracts can be reviewed with the builder.
  `Sussudio/ViewModels/StatsPresentationBuilder.cs` also owns the UI stats
  snapshot DTO plus capture-health, renderer, and shell view-state projection
  into that DTO after acquisition, keeping snapshot and presentation contract
  review in one pure stats view-model file.
- `Sussudio/ViewModels/ViewModelSelectionPolicies.cs` owns pure capture option
  construction and ViewModel selection policies: resolution/video-format option
  construction, HDR mode enablement, source aspect-ratio filtering,
  source-aware resolution matching, HDR support hints, SDR auto/fallback,
  selected-format choice, audio endpoint fallback, and late device-format
  retarget decisions. Shell/controller files bind, mutate, or apply those
  policy results.
- `tests/Sussudio.Tests/XUnit.ModelContractsTests.cs` owns detached-window, dock
  encoder, display-repeat visual-cadence, compact preview summary, frame-time
  range and stats dock source-shape
  assertions, builder/controller/DTO ownership assertions, HDMI source telemetry
  panel projection checks, hardware row presentation and input-provider behavior
  checks, and shared StatsPresentation/StatsHardwareRows xUnit reflection/file
  helpers.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns
  MainWindow preview runtime xUnit wrappers and backing `Program` methods for
  preview resize telemetry, preview renderer startup-plan fallback policy,
  preview surface/shadow, renderer host lifecycle, D3D startup/reinit, stats
  adapter, preview runtime snapshot mapping, captured D3D metric groups,
  preview runtime snapshot controller Build integration, D3D policy
  null-renderer defaults, health policy/input factory, and
  final snapshot surface/startup/GPU playback field-preservation regression checks.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns
  MainWindow startup/launch ownership, launch entrance animation, first-load
  hosting, splash loading phrases, splash pacing policy, native bootstrap,
  adapter, first-frame reveal, window-lifecycle composition, close lifecycle
  state, close request/app-closing controllers, recording-stop close protection,
  recording-finalization stop-wait policy, post-close shutdown cleanup,
  automation-host disposal, and ownership documentation assertions. Keep the
  presentation-preview window-lifecycle and launch/startup wrappers plus their
  backing `Program` method bodies together unless an independent fixture or
  reusable helper boundary emerges.
- `tests/Sussudio.Tests/MainWindowControllerOwnershipTests.cs` owns
  MainWindow property-change routing ownership assertions across focused
  controller adapters, visual shell/preview controller-adapter ownership for
  control bar, shell elevation, shell chrome settings shelf/title/live signal
  info/status-strip presentation, agent-facing automation ID inventory,
  full-screen/window automation, UI dispatching, preview-transition, preview startup overlay,
  and preview fade-in controllers, plus window-title formatting,
  recording-button chrome, responsive breakpoint/placement and snap-region rectangle policy checks,
  output path display/action ownership, output picker and output drive
  free-space presentation bridge checks, preview screenshot workflow/text-policy,
  whole-window PNG/BMP header checks, stats snapshot builder/provider
  contract checks, recording-state presentation, and
  recording-state presentation policy assertions, plus recording action,
  preview audio fade, preview button presentation, audio control presentation,
  and microphone control ownership assertions.
- `tests/Sussudio.Tests/WindowScreenshotNativeCaptureTests.cs` injects native
  acquisition, selection, PrintWindow, and readback failures and verifies that
  no incomplete buffer is returned and acquired handles are released in order.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns MainWindow capture-controller ownership assertions: capture selection
  binding XAML-adapter, controller shell, `PropertyChanged` routing, collection
  sync, queued sync, available-option rebinding, capture device/audio
  input/capture mode/recording selection, selection-normalizer placement and
  fallback-policy behavior, device-audio projection, capture/recording option
  binding controller-adapter ownership, capture option presentation
  controller-adapter, refresh/apply button controller-adapter, affordance-policy,
  and HDR/FPS tooltip text-policy assertions. Keep the capture-option and
  capture-selection wrappers plus their backing `Program` method bodies together
  unless an independent fixture or reusable helper boundary emerges.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns MainWindow
  Flashback status/playback polling, scrub release/cancel/capture-lost behavior,
  fullscreen Flashback bridge hooks, timeline toggle rollback/lockout, timeline
  geometry, timeline track layout, marker/export presentation, playhead
  motion, playback presentation/coordinator, settings binding, and command
  controller ownership assertions. Keep the Flashback automation wrappers plus
  their backing `Program` method bodies together unless an independent fixture
  or reusable helper boundary emerges.
- `tests/Sussudio.Tests/HarnessCore.cs` owns the shared
  MainWindow source readers used by root, Flashback, preview, shell-chrome,
  capture-binding, and stats-overlay ownership assertions.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns the
  MainViewModel automation xUnit wrappers and backing `Program` methods for
  the `IAutomationViewModel` async surface contract plus Flashback/probe
  dispatcher routing, UI-dispatch cancellation disposal assertions,
  automation audio/microphone command entry points, microphone monitor
  suppression, recording transition routing through the shared transition gate,
  recording runtime ownership assertions, recording-setting automation routing
  for Flashback encoder cycles, emergency recording-stop dispatcher/coordinator
  routing assertions, bounded bitrate sample-window behavior assertions,
  preview-volume persistence, automation UI-setting persistence,
  frame-time/stat visibility contracts, settings persistence projection
  semantics, capture-mode reinitialization, device refresh, device/audio-input
  selection routing contracts, HDR/true-HDR preview enablement guards, HDR mode
  change side-effect ownership assertions, automation options surface, capture
  audio-monitoring coordinator surface and runtime-guard assertions,
  MainViewModel Flashback coordinator-routing assertions, negative
  `_captureService` access guards, Flashback settings owner checks for
  automation enable/restart entry points, Flashback export backend-lease and
  export-operation lock assertions, ViewModel export routing, and export CTS
  lifecycle assertions. A few presentation-preview wrappers still call these
  same backing methods when the contract belongs to preview/HDR presentation.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs`
  owns the serialized diagnostics refresh ownership check, core ownership
  orchestration, runtime/HDR verification checks, refresh pipeline/gate,
  evaluation-policy, diagnostic evaluation, realtime and Flashback diagnostic
  lane ownership assertions, snapshot/dispatcher assertions, preview-runtime
  projection assertions, diagnostics alert/event ownership assertions,
  source-reader partial ownership assertions used by diagnostics refresh,
  diagnostics-refresh snapshot projection integration wiring,
  diagnostics-refresh Flashback alert coverage, capture-service and dispatcher
  Flashback export operation ownership assertions, diagnostic-session preview
  metric assertions, diagnostic-session core/export/recording ownership
  assertions, diagnostic-session Flashback playback metrics/result, scenario,
  health-policy, stress, and warning-tolerance assertions, initial snapshot
  construction, BuildAutomationSnapshot composition, and snapshot flattening
  ownership assertions.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs`
  owns diagnostics refresh source/fixture readers for the diagnostics hub,
  capture service, source reader, and tool-surface source text used by refresh
  ownership assertions, including diagnostic-evaluation, alerts,
  snapshot-projection, aggregate `SourceFamilyText` composition, and the
  corresponding diagnostics-refresh ownership assertions.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns shared
  diagnostic-session source-family readers used by refresh, MCP, and tool
  ownership assertions alongside the broad diagnostic-session ownership checks.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs`
  owns automation async surface and automation snapshot/options source-shape
  assertions, including the diagnostics-loop contract that keeps options
  snapshots out of hot diagnostics refresh paths.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs`
  owns xUnit execution for the former legacy diagnostics-loop polling catalog
  check.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs`
  owns focused automation diagnostics projection ownership assertions for
  snapshot root, audio/ingest, capture commands/settings, capture
  format/transport, source/cadence, MJPEG, recording, preview, and Flashback
  projection families; keep this surface separate from the old mega diagnostics
  refresh assertion.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns the xUnit execution surface for MainViewModel source and behavior
  contracts after their removal from the legacy offline harness catalog,
  including analog gain curve mapping, audio monitoring visual state, preview
  audio monitoring volume-ramp, audio meter callback-state, audio-ramp trace
  telemetry, audio device selection policy, device audio refresh, saved-state
  guard, device-audio request-controller ownership, native XU audio-control
  service cohesion/profile/payload/raw-transport assertions, and MainViewModel
  dependency-composition seam assertions for root construction, controller
  graph creation, UI-dispatch, recording-transition, preview lifecycle/
  reinitialize/state/automation, capture/device, source-telemetry, runtime
  lifecycle/event ingress/subscription/disposal dependency contexts, state
  partial ownership, and default dependency factory wiring.
- `tests/Sussudio.Tests/HarnessCore.cs` owns shared source-inspection helpers,
  including MainViewModel source readers, member extraction, comment/string
  stripping, regex assertions, and token-order assertions used by capture,
  Flashback, automation, MCP, recording, stats, and docs tests.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns the
  MainViewModel capture selection-policy xUnit wrappers and backing `Program`
  methods for resolution-selection source-shape assertions for option rebuild,
  auto-selection state, pure policy placement, and policy behavior assertions
  including HDR and SDR source retarget behavior, plus frame-rate source-filter,
  automatic-selection, always-on capture-option, timing-policy ownership,
  automatic frame-rate choice, and pure timing-policy behavior assertions.
- `tests/Sussudio.Tests/CaptureSelectionSuppressionTests.cs` exercises the
  view-model selection mutation operation with nested callbacks, incoming
  suppression, and failures. It verifies that inner selections cannot clear
  an outer selection's preview-reinitialization guard.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns xUnit execution for the former legacy presentation-preview frame-rate
  selection/timing and resolution-selection catalog groups.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns selected capture-format and mode-tuple video-format filtering policy
  assertions plus compact selection-policy ownership assertions for
  mode-selection reset, resolved automatic frame-rate application, and
  recording format selection policy ownership. It also owns capture settings
  projection ownership assertions, including the focused frame-rate request
  projector used by `BuildCaptureSettings`.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns xUnit execution for the former legacy presentation-preview MainWindow
  and adjacent selection/runtime guard catalog groups after their removal from
  the legacy offline harness catalog.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns xUnit execution for the former legacy presentation-preview late
  device-format probe retarget catalog group.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns xUnit execution for the former legacy presentation-preview
  mode-selection, capture-format, and recording-settings selection catalog group.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns
  capture format, resolution, frame-rate timing/auto/source-filtering,
  recording settings, capture settings projection, and late device-format probe
  retarget selection-policy ownership/behavior checks plus the shared
  reflection, option-list, and capture-mode model construction helpers for the
  selection-policy test family after their removal from the legacy
  selection-policy sidecar.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns
  presentation-preview startup xUnit wrappers and backing `Program` methods for
  preview startup signal, watchdog, lifecycle-event, fade-in, preview-stop
  audio-ramp, device-discovery-before-recording-capability, UI/audio preview
  reveal ordering, timeout, failure-stop, formatter assertions, preview startup
  session/reinit adapter source-shape ownership, MainViewModel preview
  lifecycle/reinitialize controller placement, preview startup session
  controller attempt-state, signal, timeout and failure-stop orchestration behavior,
  preview reinit transition
  controller presentation and animation-state behavior, plus pending Flashback
  encoder settings cycle waits during preview reinitialization.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns
  xUnit execution for the former legacy presentation-preview preview-startup
  source-shape ownership, controller behavior, signal/failure text, and
  startup ordering catalog groups.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` also
  owns xUnit execution for the former legacy presentation-preview capture
  preview-lifecycle/audio-fallback catalog group.
- Preview-startup ordering xUnit execution also lives in
  `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`.
- `tests/Sussudio.Tests/HarnessCore.cs` owns the shared
  source readers for the consolidated `MainWindow.xaml.cs`
  adapter family, shell-chrome, stats-overlay, capture-binding,
  Flashback, and preview-renderer adapters.
- Fullscreen tests use the shared shell-chrome helper for
  `MainWindow.xaml.cs`; shutdown cleanup tests use the shared
  MainWindow root helper for `MainWindow.xaml.cs`.
- `tests/Sussudio.Tests/HarnessCore.cs` also owns the source
  reader for property-changed preview assertions over
  `MainWindow.xaml.cs`.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns retained
  Flashback preview backend, audio restoration, preview stop rollback
  assertions, device-switch teardown ordering between video stop, Flashback
  backend disposal, preview reinit disposal, Flashback lifecycle outcome
  log-token, codec no-downgrade, export force-rotate, buffer-cycle,
  delivered-cadence rational, and enable/disable preview-state assertions
  through the automation capture/Flashback routing xUnit wrapper group.
- `tests/Sussudio.Tests/XUnit.CoreRuntimeContractsTests.cs` owns the core
  runtime xUnit execution surface, including the `SmallContractsTests` wrapper
  for ported audio input, audio level event, capture device metadata/default
  collection, automation window action enum contract checks, Native XU
  telemetry/provider ownership, root active-read/rolling-poll locality, shared
  snapshot assembly ownership, cohesive KS bridge source/probe-link ownership,
  and supported 4K X product-revision checks.
- `tests/Sussudio.Tests/XUnit.ModelContractsTests.cs` owns the xUnit
  model-contract suites. It keeps `CaptureConfigurationModelsTests` and
  `SnapshotModelsTests` class identities in one source owner, with capture
  configuration reflection helpers, MediaFormat equality/hash-code checks, and
  snapshot-model spec DTOs, registration state, reflection JSON round-trip,
  registered-property coverage, property-list, nullability, and helper
  assertion methods beside the facts that use them. It also owns
  AutomationSnapshot and AutomationOptions DTO shape checks for CPU MJPEG,
  MJPEG preview, preview diagnostics,
  capture-command/cadence, recording, Flashback recording/playback/export,
  visual cadence, and advanced control-state options; CaptureDiagnosticsSnapshot
  property spec/default/round-trip/reflection JSON/source-ownership checks;
  CaptureHealthSnapshot and SourceTelemetryDetailEntry DTO contracts; and
  SourceSignalTelemetrySnapshot plus source telemetry automation projection
  contract checks.
- `tests/Sussudio.Tests/XUnit.DeviceDiscoveryTests.cs` owns controlled native
  delegate failures and worker scheduling, including an owned STA caller,
  blocked native work, the two-probe bound, captured identity, cancellation,
  and latest-refresh/probe-result guards. These fixtures do not enumerate
  physical devices or write persistent format-cache entries.
- `tests/Sussudio.Tests/XUnit.CoreRuntimeContractsTests.cs` owns the core
  runtime xUnit execution surface plus the ported HdrOutputPolicy, HDR output
  environment-switch, disabled source-telemetry-provider behavior checks, and
  small no-hardware model/protocol contract wrappers, plus CaptureService
  diagnostics-snapshot compatibility, recording format/profile helper, HDR
  warmup-state, recording-stats ownership, observed pixel telemetry, source
  telemetry backend/circuit, tick-age, and telemetry-alignment helper
  assertions.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` owns recording queue
  xUnit wrappers and backing `Program` methods for the shared recording queue
  source readers, source-block extraction helpers, recording/Flashback queue
  overload, fatal-failure, lifecycle, recording backend start-policy,
  source-loading, buffer-cycle, LibAv/Flashback overload, buffer recovery,
  recording backend finalization, Flashback cleanup, microphone restart,
  post-finalize telemetry, health/automation telemetry, LibAv recording sink
  try-enqueue, video-queue submission, audio queue, queue-cleanup, output
  validation, video-session setup, drain-loop, encoding-loop, startup
  sequencing, stop-lifecycle, lifetime-helper, and single in-file
  `LibAvRecordingSink` body ownership assertions.
  It also owns CaptureService recording lifecycle, recording-stop finalization
  failure propagation, active recording backend resource aggregate, recording
  start rollback, and recording outcome-state file-ownership assertions.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` owns the
  xUnit execution surface and backing `Program` methods for recording queue,
  LibAv sink, WASAPI, capture fan-out, and CaptureService recording ownership
  contracts after their removal from the legacy harness catalog. It includes
  WASAPI capture-loop, hot-write, conversion, root diagnostics, COM contract,
  bounded stop assertions, UnifiedVideoCapture frame-ingress, CPU-MJPEG format
  reporting, stop-failure MJPEG pipeline retention, sink fan-out, CaptureService
  Flashback backend aggregate ownership assertions, the shared source family
  helper for Flashback backend orchestration/recording finalization partials,
  focused Flashback orchestration partial ownership contracts, LibAv
  live-preview restoration, and recording outcome-state ownership.
- `tests/Sussudio.Tests/MjpegPipelineTests.cs` owns CPU MJPEG pipeline
  source-shape, focused-partial ownership, startup-drop, known-loss,
  packet-hash duplicate cadence, visual-cadence crop sampling, shared-reorder
  behavior checks, and the xUnit execution surface for CPU MJPEG runtime,
  timing metric math, stopwatch timeout helper, software decoder shape,
  cadence, pooled-frame, preview-jitter, queued lease-release contracts,
  shared pooled-frame reflection/frame/jitter-buffer/tracking-pool helpers,
  pooled video frame lease lifecycle, MJPEG pooled-frame fan-out contracts,
  preview-jitter frame-ingress, emit-loop, adaptive deadline policy, queue,
  D3D pending-frame, recording, and Flashback queued lease return coverage,
  metrics source-ownership assertions, and queue/drop/reprime behavior tests
  after their removal from the legacy harness catalog.
- `tests/Sussudio.Tests/XUnit.CoreRuntimeContractsTests.cs` owns recording
  integrity summary defaults, automation snapshot field contracts, automation
  projection ownership checks, summary policy, Flashback recording scoped
  sequence gaps, CaptureService focused-partial ownership, runtime projection
  ownership and behavior scenarios for ingest/audio, reader transport, observed
  formats, HDR pipeline/parity, source telemetry/alignment, inactive thread
  probes, frame-ledger recent-event contracts, recording integrity, and shared
  formatter rendering checks after their removal from legacy `Program`
  sidecars.
- `tests/Sussudio.Tests/CaptureServiceOwnershipTests.cs` owns CaptureService
  initialization, session-state-machine and transition-policy ownership,
  asserts that lifecycle partials route state changes through
  transition/state-machine helpers, owns last-failure telemetry and Flashback
  backend failure cleanup source placement, keeps the
  no-direct-session-state-write/faulted-session guards for failure cleanup, and
  owns video-only preview fallback, missing audio endpoint, preview-stop API
  surface, preview backend log contracts, CaptureService audio source-family
  helpers, audio focused-partial ownership, PreviewAudioGraphResources
  ownership, post-recording microphone monitor restart assertions, health
  snapshot assembly, capture-cadence, MJPEG, AV-sync, Flashback
  export/buffer/queue/playback, recording, and source-telemetry ownership
  assertions, structured source telemetry, cached MJPEG timing propagation for
  health and diagnostics snapshots, the synthetic MJPEG timing metric factories
  used by those scenarios, and shared health snapshot assertion helpers. Actual
  idle CaptureService/UnifiedVideoCapture observations cover empty cadence/jitter
  references and absent playback through automation projection; no-sample source
  and playback observations preserve expected cadence and slow-frame counters.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` owns the xUnit
  execution surface and consolidated backing `Program` methods for the
  recording verifier integration seam: fake process-supervisor,
  runtime-snapshot, verifier-construction, verification-invocation helpers,
  early failure paths, verifier contract/source-shape assertions, result DTO
  property coverage, dedicated LibAv verification script contract, ffprobe
  failure/priority scenarios, HEVC/H264 codec success and mismatch, Flashback
  verification format, resolution/frame-rate mismatch, HDR validation, and
  NTSC frame-rate tolerance scenarios.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns D3D11
  preview renderer xUnit wrappers and backing `Program` methods for renderer
  diagnostics contract assertions plus core and render-pipeline source-ownership
  assertions:
  diagnostics source-shape, frame queue, frame ownership, present cadence metric
  shape/suppression baseline, public renderer diagnostics API, preview runtime,
  automation snapshot, nested renderer metrics, preview tracking, slow-frame
  diagnostic reflection contracts, `AutomationModels.cs` preview,
  Flashback playback, Flashback export, and process diagnostics reflection
  contracts,
  configuration, native interop, frame type/ownership state, DXGI frame-stat
  state, slow-frame state, metric-window lifecycle, metric-tracking method/state,
  panel binding, shared-device, device initialization, input-resource,
  input-view, raw-upload, frame-latency, viewport, letterbox, render-pass,
  shader-rendering, shader-source, public submission state,
  lifecycle/stop-lifecycle state, pending-frame state and draining,
  render-thread loop, device-lost classification/recovery, first-frame
  notification, failure telemetry method/state, Present shared
  present-accounting source-ownership, screenshot and frame-capture
  cancellation, shared D3D device reference lifecycle, black-edge counting,
  preview PNG encoder CRC, and preview PNG capture assertions.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns NVML snapshot
  computed-property/unit-conversion checks and `NvmlMonitor` native interop
  ownership assertions alongside the tool-model contract group.
- `tests/Sussudio.Tests/XUnit.CoreRuntimeContractsTests.cs` owns RuntimePaths,
  RuntimePaths resolution-policy source ownership, FFmpeg runtime location,
  bounded external process supervision, MMCSS registration, ProcessSpec, and
  ProcessRunResult contract checks alongside the broader no-hardware core
  runtime xUnit surface.
  `FfmpegRuntimeLocator.cs` owns app-local/PATH runtime and tool resolution,
  required native-library filename checks against the binding ABI, and
  encoder discovery from the selected native runtime and cached split-encode capability
  trials through bounded `NativeFfmpegCapabilityProbe` app children. The private child
  uses the same runtime, isolated logs, explicit result validation and supervised process
  lifetime. The locator also owns one-time native initialization, the native FFmpeg
  log callback (an unmanaged function pointer that filters by level before any
  marshalling, formats error lines with the original va_list, and rate limits
  them), and recoverable seek-log suppression.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns app-surface
  legacy `Program` helpers, named-pipe automation server framing/security/app
  auth wiring checks, project-file build/publish policy contract helpers, and
  xUnit execution for those checks after their removal from the legacy offline
  harness catalog.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` owns recording
  service contract DTO checks such as GpuPipelineHandles,
  RecordingContextRequest, FinalizeResult, and RecordingStats, plus the
  xUnit execution surface for recording pipeline, recording-model/Flashback
  buffer, recording verifier, LibAv encoder, Flashback integrity, shared
  formatter, and dedicated LibAv verification script contracts after their
  removal from the legacy offline harness catalog. It also owns LibAvEncoder
  codec policy, diagnostics/frame-size helpers, HDR metadata, ValidateOptions
  reflection coverage, source-ownership and output lifecycle layout
  assertions, and shared source-reading helpers. Keep the public wrapper
  classes in this file unless a group needs independent fixture state.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` owns recording
  service contract DTO checks plus xUnit temp artifact finalize/rollback
  behavior for recording output cleanup.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns automation
  dispatcher xUnit wrappers and backing `Program` methods for the live
  dispatcher source-family reader, shared dispatcher/proxy helpers,
  consolidated root dispatcher authorization and manifest behavior, Flashback
  failure response, Flashback command placement, verification command placement,
  command-kind handling, dispatcher JSON payload extraction helper coverage,
  payload defaults, trivial-handler payload-field parity checks against
  `AutomationCommandCatalog`, the custom `GetAudioRampTrace.maxEntries`
  metadata guardrail, dispatcher readiness gating, ready-independent
  no-hardware command coverage, window close, preview health, stale
  wait-refresh cadence guards, UI automation readiness-independent coverage,
  and harness payload/fake device support.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns shared
  reflection helpers plus automation command kind, catalog metadata, manifest,
  path-policy, reliability-gates contract checks, and the expected command-ID
  table used by automation protocol/tool tests.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns fast xUnit
  coverage for pure `Sussudio.Automation.Contracts` command IDs, manifest IDs,
  pipe protocol command resolution, timeout, auth-token, envelope, and
  `CommandMap` contracts.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns legacy harness
  coverage for window action enum membership and keeps the
  `ExpectedAutomationCommands()` adapter used by protocol/MCP helpers.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` also owns shared
  implementations for automation command catalog metadata, manifest projection,
  path policy validation, manifest serialization, and the direct
  `AutomationToolContractsProtocolXunitTests` coverage for automation client
  timeout policy, pipe-connect failure, tool delegation, and response-state
  contracts.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns the
  xUnit execution surface for catalog, manifest, and path-policy checks after
  their removal from the legacy offline harness catalog.
- `tests/Sussudio.Tests/AutomationSnapshotValuesTests.cs` checks backend value
  precedence between runtime, health, and default sources.
- `tests/Sussudio.Tests/XUnit.FlashbackFailureTests.cs` checks structured
  export causes through real validation failures, misleading filenames,
  cancellation, artifact preservation, diagnostics, and output publication.
- `tests/Sussudio.Tests/ArchitectureGuardrailsTests.cs` owns the RTK I2C probe
  unsafe-native-path guard.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the shared/ssctl
  snapshot formatter contract family: typed accessors, core section formatting,
  section-order, Flashback opt-in smoke checks, Flashback output rendering, and
  Preview D3D output rendering.
  `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the xUnit execution
  surface for those shared snapshot formatter checks plus the focused formatter
  JSON parsing and shared snapshot-field alignment checks.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the ssctl formatted
  options and timeline output goldens after their removal from the legacy
  offline harness catalog.
- `tests/Sussudio.Tests/XUnit.CoreRuntimeContractsTests.cs` owns
  `RuntimeContractSource`, whose repository-root lookup resolves fixture paths
  and relative assembly paths for `SussudioAssembly`. Its `ReadRepoFile` reader
  serves the remaining source-text tests, which the testing policy is retiring. The offline
  harness retains its separate assembly-directory solution-root lookup.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns pipe-captured ssctl
  routing contract checks for device, capture controls, recordings, Flashback,
  window, manifest, observability, automation-flow, UI visibility, and
  verification commands, ssctl help/catalog force-flag coverage,
  routing-capture helpers, and `AssertSsctlCommandRequest`, which routes
  captured ssctl `request.command` checks through the shared golden command
  table instead of per-test numeric IDs. Keep the `SsctlCommandHandlerContractsTests`
  wrappers and backing `Program` method bodies together in this tool-contract
  owner unless the routing harness gains independent fixture state.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns tool-probe
  behavior contracts for PresentMon parser swap-chain
  selection, artifact filtering, CSV field versions, app-present correlation,
  ssctl pipe transport command/retry/error shaping, KS audio-node probe
  ownership, and EGAVDS probe ownership.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the xUnit execution
  surface for PresentMon parser, ssctl pipe transport, KS
  audio-node, EGAVDS probe, RTK I2C unsafe-native-path, NVML snapshot, and
  CaptureSessionSnapshot tool-model checks after their removal from the legacy
  offline harness catalog. Keep the public wrapper classes in this file unless
  a group needs an independent fixture or executable helper state.
- `tests/Sussudio.Tests/HarnessCore.cs` owns shared tool assembly loading,
  isolated load contexts, freshness checks, and tool build command mapping used
  by the legacy harness and xUnit slices.
- `tests/Sussudio.Tests/HarnessCore.cs` owns the assembly-load smoke entry point
  and xUnit target-assembly bootstrap; regression checks live in focused xUnit
  slices and contract files rather than a second harness catalog.
- `tests/Sussudio.Tests/TestProcessRecoveryRoot.cs` owns recording-recovery
  isolation for every process that loads the test assembly: a module initializer
  points `SUSSUDIO_RECOVERY_DIRECTORY` at a private temp root (keeping one a parent
  process already passed) before any test runs, so tests never write markers into,
  or restore them from, the user's `%LOCALAPPDATA%\Sussudio\RecordingRecovery`.
  Tests that need their own root push and restore it inside
  `RecoveryEnvironmentCollection`.
- `tests/Sussudio.Tests/XUnit.CoreRuntimeContractsTests.cs` owns the former
  core-runtime registration group for runtime telemetry, capture-service
  snapshot, recording-integrity, NativeXu, frame-ledger, and basic app contract
  checks after their removal from the legacy offline harness catalog.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` also owns the former
  core-runtime recording registration group for recording verifier, LibAv
  encoder, Flashback integrity, recording-facing shared formatter, and
  dedicated LibAv verification script checks after their removal from the
  legacy offline harness catalog.
- `Sussudio/Services/Runtime/SettingsService.cs` owns `UserSettings`, the
  source-generated JSON context, and LocalAppData settings persistence:
  serialized load/save, temporary-file replacement, and failure reporting.
- `Sussudio/Services/Gpu/NvmlMonitor.cs` owns NVML polling, gated by `NvmlPollingDemand` sources through `SetPollingDemand`: the stats dock sets `StatsDock` while it shows the values and `Sussudio/Services/Gpu/NvmlDemandSensor.cs` sets `TelemetrySensors` while the telemetry sensor supervisor has demand (a perf window, a frame trace or the sensors knob); the timer is parked while no source is set.
- `Sussudio/Services/Runtime/RuntimeHelpers.cs` owns runtime helper types
  shared across multiple services: AtomicMax, AtomicCounter, QueueAdmission,
  TelemetryAgeHelper, EnvironmentHelpers, RingBufferHelpers (allocating window
  copies and the allocation-free `CopyNewest` into caller scratch), EncodingTaskHelpers,
  PercentileHelpers, IntervalCadenceStatistics (record struct), shared minimum-window-size Win32
  subclassing, bounded external process supervision contracts and runner,
  best-effort MMCSS worker registration, and `PrecisionWaiter` (a per-thread
  high-resolution waitable timer for frame pacing, with a sleep/spin fallback
  when the OS declines one). `ProcessRunResult` retains independent
  stdout/stderr read exceptions; diagnostic wrappers preserve each original
  cause. `AtomicCounter.TrySubtractSaturating` saturates at zero and reports success only
  when the entire positive amount was available.
  Renderer telemetry uses RingBufferHelpers.Copy for chronological samples;
  renderer-owned locks and sample limits remain at its call sites.
  `tests/Sussudio.Tests/XUnit.CoreRuntimeContractsTests.cs` owns their behavior
  and native-entry-point contracts. Tests that mutate the HDR force-off
  environment variable use the existing nonparallel `RecoveryEnvironmentCollection`,
  alongside process-wide recovery-path tests.
- `tests/Sussudio.Tests/XUnit.CaptureCleanupBarrierTests.cs` owns actual capture
  cleanup/disposal, event-handoff lifetime, shared disposal-task, and close-admission
  failure/retry regressions. `XUnit.PreviewRendererLifecycleTests.cs` owns controlled
  renderer stop/fence/join behavior and unbind acknowledgement, timeout, unavailable-UI,
  late-callback, and retained-cleanup tests. These tests do not prove live WinUI,
  capture-device, or GPU behavior.
- `tests/Sussudio.Tests/ProcessFailureEvidenceTests.cs` owns output-read failure
  identity, verifier stat/probe results, native-probe/HDR failure propagation,
  and bounded supervised-child cancellation regressions.
  `tests/Sussudio.Tests/AtomicCounterTests.cs` owns exact and partial subtraction,
  saturation, large amounts, and concurrent subtraction behavior.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` owns the former
  automation-diagnostics xUnit execution groups for app-surface, ViewModel and
  Flashback UI, dispatcher, capture/Flashback routing, snapshot projection,
  catalog/manifest/path-policy/reliability, and diagnostics-loop checks after
  their removal from the legacy offline harness catalog. Keep the public
  wrapper classes in this file unless a group needs an independent fixture or
  executable helper state.
- Focused `tests/Sussudio.Tests/XUnit.PresentationPreview*.cs` slices own
  presentation-preview capture/root policy, MainViewModel, MainWindow, stats,
  D3D renderer, preview pacing, and harness-registration execution surfaces.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns the former presentation-preview MainWindow xUnit execution groups:
  window lifecycle, launch/startup, preview screenshot workflow, shell chrome,
  visual shell, recording controls, audio controls, responsive layout, capture
  selection, resolution selection, capture runtime guardrails, initial
  MainWindow checks, preview runtime shell/policy checks, capture option checks,
  and output path checks. Keep the public wrapper classes in this file unless a
  group needs an independent fixture or executable helper state.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns the former presentation-preview MainViewModel xUnit execution groups:
  initial recording-transition failure propagation, audio controls and
  monitoring, output path and disk-space presentation, source telemetry text,
  dependency-composition seams, automation/runtime routing, capture settings,
  preview lifecycle ownership, and audio ramp trace telemetry. Keep the public
  wrapper classes in this file unless a group needs an independent fixture or
  executable helper state.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs`
  owns the former presentation-preview capture Flashback buffer startup/recovery
  group for stale session cleanup and recovery-preserve behavior after their
  removal from the legacy offline harness catalog.
- `tests/Sussudio.Tests/XUnit.PresentationPreviewContractsTests.cs` owns the
  xUnit execution surface for the former presentation-preview D3D harness
  groups: pacing, geometry/screenshot, present cadence, device-lost,
  diagnostics, contracts/metrics ownership, runtime capture, render setup, and
  render pipeline checks.
- `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs`
  owns the automation diagnostics mixed-epoch projection check and the
  behavioral preview pacing classifier cases.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` also owns the
  `FlashbackBufferManagerBehaviorTests` group: segment lifecycle, purge,
  eviction, recovery, and failure handling against temp directories.
- `tests/Sussudio.Tests/XUnit.FlashbackContractsTests.cs` owns the xUnit
  execution surface for Flashback buffer option sizing, session/playback/export
  DTO contracts, and the former legacy Flashback exporter, decoder, playback,
  and encoder sink registration groups while preserving the same test classes
  and method names.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the xUnit execution
  surface for the former legacy NVML snapshot, CaptureSessionSnapshot
  default-state, and RTK I2C unsafe-native-path tool-contract checks.
- `tools/HdrLab/Sussudio.FfmpegEncodeLab/Program.cs` owns the shared HDR lab
  source for `tools/HdrLab/Sussudio.FfmpegEncodeLab/Sussudio.FfmpegEncodeLab.csproj`
  and `tools/HdrLab/Sussudio.HdrLab/Sussudio.HdrLab.csproj`: P010 capture-lab
  orchestration, encode-lab CLI parsing, tool-path resolution, child-process
  log capture, FFmpeg argument construction, validation routing, and AV1
  encoder selection policy.
- `tests/Sussudio.Tests/HarnessCore.cs` owns shared harness primitives:
  generic assertions, repo-root/file reads, automation snapshot source family
  readers, source-text extraction, reflection/private-field access,
  enum/type lookup, capture configuration reflection helpers, synthetic
  capture/settings/recording-context factories, capture-service initialization,
  async disposal, polling waits, and field-value fixture helpers.
- `tests/Sussudio.Tests/XUnit.ModelContractsTests.cs` owns shared capture
  configuration reflection helpers plus capture mode option display metadata,
  option-builder behavior, capture settings defaults, output path/file naming,
  bitrate policy, MJPEG HFR policy, recording selection policy, encoder
  support, and recording pipeline option xUnit contract checks.
- Focused capture session coordinator coverage lives in
  `tests/Sussudio.Tests/XUnit.AutomationContractsTests.cs` and `CaptureModels`
  files; API/model/source ownership checks include the consolidated coordinator
  root, focused Flashback coordinator partials, coordinator
  queue/cancellation/rejection contracts, and shared reflective harness
  helpers.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns MCP command-routing
  xUnit wrappers and consolidated backing `Program` methods for route/formatter
  assertions plus surface compatibility checks that span raw app state, capture
  options, capture settings, and UI settings tools. It also owns source guards
  that fixed-command MCP automation routes call `AutomationCommandKind` enum
  overloads at the pipe seam while preserving existing command labels and wire
  IDs.
- Keep MCP command-routing route/formatter assertions in the focused sections
  of `XUnit.ToolContractsTests.cs` for the
  `CommandRouting.Capture`, `CommandRouting.Host`,
  `CommandRouting.Recording`, `CommandRouting.Formatting`,
  `CommandRouting.Device`, `CommandRouting.Pipeline`, `CommandRouting.Ui`, and
  `CommandRouting.Verification` owner files. Captured command-ID assertions use
  the shared `AssertAutomationCommandId` helper so the golden command table is
  the only test-owned numeric ID list.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the xUnit execution
  surface and consolidated backing `Program` method bodies for the general MCP
  tool-surface, command-routing, host/pipe, verification, Flashback tool,
  diagnostic-session tool entry, performance/probe, and window/preview tool
  contracts. This includes MCP `run_diagnostic_session` success/failure
  artifact contract tests, focused diagnostic-session runner behavior,
  diagnostic-session helper ownership checks, shared source-family readers, and
  Flashback scenario/metrics/wait/export ownership assertions.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns diagnostic-session
  model ownership assertions, formatter ownership, builder summary-write
  failure, artifact, JSON/shared-text checks, core result-builder
  construction, preview scheduler, overview/capture checks, Flashback
  playback, recording, and export result projections, preview result
  projections, analysis-warning, diagnostic-health, and artifact-handoff
  ownership through the diagnostic-session result-surface wrapper class.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns the
  xUnit execution surface for the former legacy diagnostic-session catalog
  bands: infrastructure, result surface, command/run context, scenario
  execution, Flashback scenarios/helpers/metrics/waits/validation/stress,
  sampler/metric/health core checks, and runner behavior checks. Keep the
  public wrapper classes in this file unless a band needs an independent
  fixture or executable helper state.
- `tests/Sussudio.Tests/HarnessCore.cs` keeps the compatibility runner entry
  point; diagnostic-session checks now execute through xUnit wrappers.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns MCP performance
  timeline contract, Flashback timeline formatting, PresentMon MCP correlation
  and option precedence coverage, and frame-pacing verdict tests. Keep the
  xUnit wrappers and backing `Program` method bodies for
  rendering text contracts, Flashback command-counter formatting checks,
  `PerformanceTimelineEntry` projection contracts, PresentMon correlation
  coverage, and frame-pacing verdict behavior checks together
  in this tool-contract owner unless a distinct fixture or reusable helper
  boundary emerges.
- `tests/Sussudio.Tests/XUnit.ToolContractsTests.cs` owns MCP wait, window
  action, preview toggle, Flashback toggle, screenshot, preview-frame-capture,
  and probe tests. Keep the `McpWindowPreviewToolContractsTests` wrappers and
  backing `Program` method bodies for wait/window/screenshot/preview-frame/
  preview-toggle/probe source-shape and pipe-routing checks together in this
  tool-contract owner unless a distinct fixture or reusable helper boundary
  emerges.
- `tests/Sussudio.Tests/HarnessCore.cs` owns shared MCP process/JSON-RPC,
  reflection/tool-result, pipe-capture, and JSON assertion helpers, plus shared
  Flashback test helper source readers, helper methods, buffer test factories,
  completed-segment insertion, and sized-file helpers used across focused
  Flashback test files.
- `tests/Sussudio.Tests/XUnit.RecordingContractsTests.cs` owns the
  Flashback buffer manager xUnit wrappers and backing `Program` methods for
  segment completion metadata, outside-path rejection, disposed-state no-op,
  recovery-preserve, segment diagnostics, PTS clamp, byte accounting,
  same-path extension tests, segment position lookup, next-segment path lookup,
  path normalization, segment-start PTS, segment range query, active path,
  segment-count, and segment-list behavior. It also owns Flashback buffer startup-generated
  segment cleanup, legacy root cleanup, stale session directory cleanup,
  session-recovery scanner ownership, unrelated temp-directory preservation,
  startup-cache budget, session-id and segment-extension validation, eviction
  accounting, purge retention, active-byte accounting, eviction-pause behavior,
  and initialization recording-PTS reset tests after their removal from the
  legacy segment-validation sidecar.
- `tests/Sussudio.Tests/XUnit.FlashbackContractsTests.cs` owns Flashback encoder
  sink xUnit wrappers and consolidated backing `Program` methods for frame-rate,
  option, startup rollback, runtime counter, PTS guard, queue rejection,
  lifecycle cleanup, codec-name mapping, and initial encoder PTS resolution
  after their removal from the legacy harness catalog.
- `tests/Sussudio.Tests/XUnit.FlashbackContractsTests.cs` owns Flashback
  exporter xUnit wrappers and backing `Program` methods for request-surface
  smoke tests, path/request validation, cancellation precedence, cancelled
  lock-wait behavior, export throttle tests, failure-classifier status-message
  mapping, range validation, buffered-packet failure cleanup,
  progress/finalization assertions, timestamp saturation, segment template
  selection, stream-layout validation, requested-segment skip policy,
  task-wrapper infrastructure, disposal timeout/native
  state lifetime guards, stream-count/template stream-copy owner/call-site
  tests, segment path, duplicate path, missing segment, output path validation,
  source-overwrite guard, unique/identity-checked temp-output tests,
  no-overwrite refusal/force compatibility behavior, final validation
  preservation, orphan temp-file
  cleanup, and output-directory scan guard tests after their removal from the
  legacy harness catalog.
- `tests/Sussudio.Tests/XUnit.FlashbackContractsTests.cs` owns Flashback
  playback xUnit wrappers and backing `Program` methods for root state,
  pre-initialize command no-ops, no-op/coalesced command state,
  segment-open recovery, near-live snap, snap-live identity cleanup,
  live-preview transition, audio guard, audio-master projection, fMP4 reopen,
  seek-display, seek recovery, in/out
  marker API, normalization, disposal, marker clamp, frame-duration, decoded-PTS
  cadence projection/telemetry, decode metrics reset/projection, decoded-frame
  submit-failure, preview frame submission, held-frame ownership, and
  live-recovery ownership tests. Remaining prebuffer source checks cover owner,
  command/resume wiring, policy constants, and diagnostic contracts.
- `tests/Sussudio.Tests/FlashbackPrebufferBehaviorTests.cs` owns executable
  prebuffer frame retention/cleanup, rewind PTS, audio queue thresholds and
  timestamp gates, pending-command, and cancellation scenarios. It invokes the
  production controller and decoder against committed media fixtures and the
  managed WASAPI queue. Hardware-marked AVFrame sentinels verify actual native
  reference release without claiming D3D11 decode, display, or audible output.
  Real H.264 software opens cover incomplete probe metadata, and HEVC HDR
  decoding verifies the HDR flag and every converted luma/chroma sample in
  the P010 software output.
  Prebuffer behavior lives in the dedicated behavioral suite.
- `tests/Sussudio.Tests/XUnit.FlashbackContractsTests.cs` owns the xUnit
  execution surface and backing `Program` methods for the former legacy
  Flashback playback startup, command-queue, cadence, submission,
  reopen, transition-guard, and metric-reset checks after their removal from
  the legacy harness catalog. It includes Flashback playback command queue
  capacity/drop-oldest, scrub coalescing, seek-slot
  barrier/failure behavior, playback thread recovery, command dispatch, thread
  lifecycle, and command telemetry coverage.
- `tests/Sussudio.Tests/XUnit.FlashbackContractsTests.cs` owns the xUnit
  execution surface and legacy `Program` implementations for Flashback decoder
  frame-buffer sizing, disposal lifetime, and decoder behavior theory checks
  after their removal from the legacy harness catalog.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` owns Flashback
  timeline visibility, lockout, toggle synchronization, timeline track layout
  sizing, show/hide storyboard state, immediate collapse, fullscreen animation
  reset, active pointer-scrub state, scrub throttling, release/cancel/capture-lost
  cleanup, fullscreen scrub termination, lockout clearing, scrub visual updates,
  pure timeline fraction/duration math, playhead motion context, playback-state
  sampling, scrub/window gating, live right-edge pinning, long-horizon
  extrapolation scheduling, playhead anchor timing, compositor visual setup, snap
  placement, magnetic pointer-scrub movement, linear keyframe animation, and
  label clamp/positioning. `Sussudio/MainWindow.xaml.cs` owns the XAML-facing
  command, polling, playhead, scrub, settings, timeline, and presentation
  adapter surface.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` owns
  Flashback marker placement, selection-region layout, and compact duration
  text formatting. `Sussudio/MainWindow.xaml.cs` wires marker
  presentation callbacks.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` also owns
  Flashback playback UI sequencing: track-resize snap/position/marker/playhead
  refresh order, playback state polling start/stop, play/pause glyph policy,
  Go Live enabled state, buffer-duration text, buffer-fill/position/marker
  refresh order, and position-label updates with playhead re-anchor gating.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` also owns
  Flashback command semantics for in/out points, clear, play/pause, Go Live,
  fullscreen keyboard shortcuts including left/right nudge rejection logging,
  export, save-last-5m, forwarding enable-toggle changes that differ from
  `IsFlashbackEnabled`, apply/restart, and the XAML command event-handler
  surface adapter.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` also owns
  Flashback export progress-bar value, visibility, and reset-on-complete
  semantics. `Sussudio/MainWindow.xaml.cs` wires the
  export progress presentation controller.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` also owns the
  Flashback health banner: its severity (only the not-buffering fault is a
  warning; the snap-to-live notice is informational), Restart Flashback action
  visibility, and open state. `MainViewModel.FlashbackState.cs` decides when a
  health message exists (the not-buffering fault needs Flashback enabled and
  video capture open, which includes the pipeline a normal preview stop keeps
  for Flashback), and publishes `IsFlashbackBuffering` from the
  one-second lifecycle tick (`MainViewModel.OnIsPreviewingChanged` also
  republishes it as a preview start or stop commits); the tick clears the
  status-strip Flashback rate when buffering stops.
- The "capture device stays in use" hint on the unavailable-preview placeholder
  shows only while `IsFlashbackEnabled && IsFlashbackBuffering`; the rule is
  `MainWindow.UpdateFlashbackKeepAliveHint()`, and the Flashback property-change
  controller in `FlashbackUiControllers.cs` reapplies it when either property
  changes. Placeholder reveals in `PreviewLifecycleControllers.cs` do not touch
  it, so a failed start (no Flashback capture) leaves it hidden.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` owns Flashback
  settings-control initialization, enable toggle sync from
  `IsFlashbackEnabled`, GPU decode toggle binding/sync, buffer duration combo
  selection/sync, and buffer-duration change logging.
  `Sussudio/MainWindow.xaml.cs` is the XAML-facing settings
  adapter; apply/restart command behavior lives in `FlashbackUiControllers.cs`,
  and the enable transition with its rollback lives in
  `MainViewModel.FlashbackState.cs`.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` owns Flashback status
  and playback-position polling timers. `Sussudio/MainWindow.xaml.cs`
  is the XAML-facing adapter; playhead anchor timing lives with Flashback UI
  playhead motion in `FlashbackUiControllers.cs`. These presentation timers
  request prewarm but do not own health observation or playback subscriptions.
- `Sussudio/Controllers/Shell/ShellChromeController.cs` owns settings shelf
  visibility, the animation gate, and show/hide storyboard construction.
  `Sussudio/MainWindow.xaml.cs` is the XAML-facing adapter.
- `Sussudio/Controllers/Launch/LaunchFlowController.cs` owns loaded-time
  startup ordering and launch entrance choreography: native shell reveal
  scheduling, initial ViewModel settings load, preview audio fade priming before
  device refresh, no-preview fallback presentation, automation host start,
  splash/entrance trigger, initial hidden/scaled shell state, splash fade,
  one-shot splash playback state, loading-phrase start/stop ordering, splash
  phrase file lookup, Markdown-ish parsing, cached defaults, exception fallback,
  randomized interval/mode selection, DispatcherTimer lifecycle, two-line text
  animation, handoff into shell entrance, shell chrome/button/stats entrance
  choreography, deferred preview reveal logging, active-storyboard cleanup, and
  the delayed control-bar shadow fade routed through the shadow controller in
  `PreviewLifecycleControllers.cs`. `Sussudio/MainWindow.xaml.cs`
  is the XAML-facing Loaded, phrase start/stop, and launch entrance adapter.
- `Sussudio/Controllers/Shell/ShellChromeController.cs` owns control-bar
  button entrance/hover/press/release animation, static shell ThemeShadow and
  translation setup for the control bar and record button, plus shell
  property-change routing across stats overlay and settings shelf controllers,
  settings shelf animation, status-strip projection, and window title formatting.
  `Sussudio/MainWindow.xaml.cs` is the XAML-facing adapter.
- `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns preview
  shell/content fade and scale transitions, video-shadow fade timing,
  unavailable-placeholder fades, startup/unavailable presentation prep, preview
  reinit animation active state, first-visual transition clears, startup-reset
  preservation, completion presentation decisions, and the
  `D3D11_RENDERER_REINIT_FLAG` / `PREVIEW_REINIT_ANIMATE_*` logs. Element
  opacity fades hand off: a new fade stops the one it replaces on that element,
  and a replaced fade-out never collapses the element after a later fade-in.
  `Sussudio/MainWindow.xaml.cs` wires
  preview-transition animation callbacks; video-shadow fade callbacks route
  through the preview surface shadow controller in this owner.
- `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns preview
  button glyph/tooltip presentation for Start Preview and Stop Preview plus
  preview button command choreography: pending-reinit cancel, user stop intent,
  audio/visual fade-out ordering, preview start/stop calls, reinit animation
  reset, unavailable-placeholder reveal, and delayed preview reveal after first
  visual while preserving the `PreviewButtonActionController`,
  `PreviewButtonPresentationController`, and `PreviewFadeInController` types.
  `Sussudio/MainWindow.xaml.cs` wires preview button presentation callbacks and preview
  lifecycle property/event routing.
- `Sussudio/MainWindow.xaml.cs`
  keeps the XAML event name stable as part of the preview transition/presentation
  adapter.
- `Sussudio/Controllers/Recording/RecordingControlsControllers.cs` owns
  recording visual behavior: pure recording-state lockout decisions, recording
  property-change routing, ViewModel-derived lockout/HDR/title/audio-meter
  policy application, delegated record-button chrome, recording glow, Rec pulse,
  starting spinner, normal/recording content, padding, enabled-state
  application, the circle/pill width morph, and the recording-unavailable
  banner that explains a record button disabled for missing NVENC encoders. `MainWindow.xaml.cs`
  wires the chrome controller, recording action adapter, and recording-state
  presentation adapter.
- `Sussudio/Controllers/Recording/RecordingControlsControllers.cs` owns the recording
  button command workflow and preview-state logging after a start.
  `MainWindow.xaml.cs` is the XAML-facing adapter for recording and
  capture-device button workflows.
- `Sussudio/Controllers/Shell/ShellChromeController.cs` owns live-signal pill
  text application, visibility state, show/hide debounce timers, and the small
  scale/fade animation beside the rest of shell chrome. `MainWindow.xaml.cs`
  is the XAML-facing adapter. `Sussudio/ViewModels/ViewModelBuilders.cs` owns
  the view-model live-signal label formatting and pixel-format/codec suffix
  policy.
- `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns when the
  preview audio fades run (armed at prime, released once on first visual,
  faded out on the stop button), preview start/stop/reinit event routing, and
  preview button presentation/fade-in timing. The fades themselves are
  volume-owner ramps, not XAML storyboards. `Sussudio/MainWindow.xaml.cs`
  is the XAML-facing adapter.
- `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns preview
  reinit animation active state, first-visual transition clears, startup-reset
  preservation, completion presentation decisions, and the
  `D3D11_RENDERER_REINIT_FLAG` / `PREVIEW_REINIT_ANIMATE_*` logs.
  `Sussudio/MainWindow.xaml.cs` is the XAML/MainWindow
  adapter that supplies renderer-stop-before-teardown and UI callback endpoints
  for reinit completion.
- `Sussudio/Models/Automation/AutomationModels.cs` owns the shared
  `PreviewStartupState` vocabulary used by the startup controller and in-process
  preview runtime snapshot. `AutomationSnapshot` retains the existing string
  wire representation at the projection boundary.
- `Sussudio/Controllers/Preview/Startup/PreviewStartupControllers.cs` owns preview
  startup attempt/state bookkeeping, timestamps, cached failure/missing-signal
  details, state/log transitions, first-visual confirmation sequencing,
  signal-window predicates, snapshot missing-signal refresh gates, reset
  orchestration, watchdog/telemetry timers, timeout configuration, timeout
  recovery, failure-stop scheduling, readiness-signal coordination,
  required/received state, missing-signal calculation and updates,
  playback-progress diagnostics, startup signal log strings, first-visual
  confirmation decisions, signal-list formatting, timeout diagnostic payload
  formatting, and the required/received readiness snapshot.
  `PreviewStartupSessionController` is the single attempt owner; the readiness
  signal state and signal formatter remain local helpers without UI
  dependencies. It also resolves a start that ended before its capture session
  ran: each `PreviewStartRequest` begins or joins the attempt and the latest one
  owns it, so only that request's `PreviewStartFailure` resolves the attempt, once
  and only while it is still `StartingSession` (a failure becomes `Failed` with
  its reason, a cancellation resets to `Idle`). A superseded, duplicate or late
  outcome logs `PREVIEW_START_FAILURE_IGNORED`; once the renderer attach began,
  `HandlePreviewStartedAsync` owns the outcome. The runtime sampler reads this owner's signal snapshot and
  timeout directly. Both renderer strategies require only `FirstVisual`, which
  `ConfirmFirstVisual` records; the MediaPlayer-era dual GPU signal path
  (MediaOpened/FirstCaptureFrame/PlaybackAdvancing readiness and its
  `PreviewGpuSignal*` snapshot fields) and its playback position telemetry
  (the PositionChanged event counter and position, `PreviewGpuPosition*`
  snapshot fields) left with the WinRT preview. The D3D11 renderer has no
  playback position, so the playback snapshot log reports renderer state,
  visibility and signals only. The `PreviewStartupSignalFlags` members stay
  because the automation snapshot projects required/received signals as flag
  values.
  `Sussudio/MainWindow.xaml.cs` supplies external UI/runtime callbacks to the
  session owner and keeps renderer-attached, first-visual, reset, signal-configuration,
  and watchdog adapters for its lifecycle and renderer collaborators. Construction
  stores callbacks without invoking collaborators initialized later. Timeout
  diagnostics receive external visibility values; startup state stays in the owner.
  `PreviewStartupControllers.cs` also owns preview startup timeout reason,
  timeout status, and failure-stop status text; the wording comes from
  `Sussudio/Models/StatusMessages.cs`, and a timeout reason maps back to the same
  readable timeout status after teardown.
  `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns preview-
  specific ViewModel event lifecycle and the preview property-change router for
  preview start/stop/reinit state. `HandlePreviewStartFailed` hands a pre-session
  start outcome to the session owner and reveals the unavailable placeholder
  when that resolved the attempt, unless a reinitialize owns the presentation.
  `Sussudio/MainWindow.xaml.cs` wires preview button
  presentation callbacks and
  preserves preview event-handler signatures and delegates into the controller.
  `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns preview
  reinit animation active state, first-visual transition clears, startup-reset
  preservation, completion presentation decisions, and reinit transition logs.
  `Sussudio/MainWindow.xaml.cs` keeps the renderer-stop-before-teardown
  handoff and XAML callback endpoints for completion presentation.
  Keep preview startup fields out of the composition root.
- `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns delayed
  preview reveal after first visual: rendered-frame threshold, fade-in timer,
  renderer replacement fallback, and preview-audio fade start ordering.
  `Sussudio/MainWindow.xaml.cs` wires the XAML-facing adapter. Keep
  timeout/watchdog recovery in `PreviewStartupSessionController`.
- `Sussudio/Controllers/Preview/PreviewLifecycleControllers.cs` owns preview-
  startup loading overlay presentation while the app waits for visual
  confirmation: ProgressRing activation, fade-in/fade-out routing, and the
  reinit-collapse opacity reset. It also owns preview reinit animation state and
  completion presentation decisions. `Sussudio/MainWindow.xaml.cs`
  is the XAML-facing adapter.
- `Sussudio/Controllers/Preview/Renderer/PreviewRendererHostController.cs` owns top-level
  preview resize log throttling and reset state.
  `Sussudio/MainWindow.xaml.cs` wires renderer-host
  context callbacks, the XAML-facing `SizeChanged` adapter, renderer-host reset
  handoff, renderer start/stop/shutdown, and reinit-unsafe-window adapters;
  reinit renderer-stop/timeout policy lives with `PreviewRendererHostController.cs`;
  preview surface presentation and preview shadow visuals live in
  `PreviewLifecycleControllers.cs`.
- `Sussudio/MainWindow.xaml.cs` is the XAML-facing recording
  adapter. Recording-specific property-name routing, record-button, glow, pulse,
  and recording-time lockout projection live in
  `RecordingStatePresentationController`.
- `Sussudio/MainWindow.xaml.cs` is the XAML-facing recording,
  device, and output-path button/display adapter. `OutputPathController` owns
  output-path property-change routing, textbox updates, and browse/open
  commands.
- `Sussudio/MainWindow.xaml.cs` is the XAML-facing adapter
  for capture option setup, event binding, and capture-option/source-signal
  property-change routing; the property-name router lives in
  `CaptureOptionBindingController`.
- `Sussudio/MainWindow.xaml.cs` is the XAML-facing
  shell property-change adapter.
  `Sussudio/Controllers/Shell/ShellChromeController.cs` owns the shell
  property-change route order across `StatsOverlayCompositionController` and
  `SettingsShelfController`; stats visibility behavior still lives in the stats
  composition controller. `ShellPropertyChangedController` calls the settings
  shelf's `TryHandlePropertyChanged` directly; settings visibility behavior stays
  in `SettingsShelfController` within `ShellChromeController.cs`.
- `Sussudio/MainWindow.xaml.cs` is the XAML-facing live signal
  adapter. `ShellChromeController.cs` owns live source-signal property-change
  routing and pill presentation.
- `Sussudio/Controllers/Flashback/FlashbackUiControllers.cs` owns
  Flashback-specific property-change routing for timeline lockout, markers,
  playhead updates, export progress, and settings-control synchronization.
  `Sussudio/MainWindow.xaml.cs` is the XAML/MainWindow property-change
  adapter that composes the Flashback route table callbacks alongside the root
  ViewModel router.
- `Sussudio/Controllers/Audio/AudioControlBindingController.cs` owns audio and
  microphone property-change routing/projections: audio toggles, monitoring
  meter state, preview volume slider sync, microphone enablement, and microphone
  volume sync, alongside initial audio/microphone projection, event hookup,
  microphone volume slider synchronization, save triggers, shelf enablement, and
  mic-meter row animation state.
  `Sussudio/MainWindow.xaml.cs` is the XAML-facing audio/microphone
  presentation adapter.
- `Sussudio/Controllers/Shell/ShellChromeController.cs` owns the responsive
  control-bar label breakpoint, narrow/wide placement policy, responsive
  visibility for the complete control-bar label set, and capture-settings grid
  placement to XAML elements beside shell chrome animation/status/title owners.
  `MainWindow.xaml.cs` is the XAML-facing adapter.
- `Sussudio/Controllers/Capture/CaptureBindingControllers.cs` owns
  the capture-selection binding controller shell, context lifetime, XAML
  control dependency bag, capture/audio/microphone/encoder collection source
  wiring, collection-change debounce/queued sync, available-option
  property-change rebinding, capture-device ComboBox/ViewModel synchronization,
  pending-device apply state, selected-device property-change mismatch logging,
  audio-input and microphone ComboBox/ViewModel synchronization, resolution and
  frame-rate ComboBox/ViewModel synchronization, recording
  format/quality/preset/split-encode ComboBox synchronization, shared string
  ComboBox selection application, device-audio mode/gain control projection,
  and the capture-selection `PropertyChanged` router. The local
  `CaptureComboBoxSelectionNormalizer` in
  `Sussudio/Controllers/Capture/CaptureBindingControllers.cs` owns pure
  capture/audio/microphone/resolution/frame-rate/string ComboBox selection and
  fallback matching.
  `Sussudio/MainWindow.xaml.cs` owns controller
  instantiation, XAML dependency wiring, collection/property-change adapters,
  and the thin XAML-facing selection bridges for device, audio, device-audio,
  capture-mode, and recording option selection.
- `Sussudio/Controllers/Audio/AudioControlBindingController.cs` owns the audio-control
  binding context, initial audio/microphone projection, preview-volume binding and priming,
  audio/microphone/device-audio selection handlers,
  record/preview/custom-audio/microphone toggle handlers, audio-meter activation,
  initial meter presentation, device-audio gain/meter resize hooks, and
  audio/microphone property-change projections for audio toggles, monitoring
  meter state, preview-volume slider sync, microphone enablement, and
  microphone volume sync. It also keeps microphone volume slider synchronization,
  save triggers, shelf enablement, and mic-meter row animation state because
  those are driven only by the audio-control binding/presentation flow.
  Device-audio mode/gain control projection stays in
  `Sussudio/Controllers/Capture/CaptureBindingControllers.cs`.
  `Sussudio/MainWindow.xaml.cs` is its XAML-facing adapter.
- `Sussudio/Controllers/Capture/CaptureBindingControllers.cs` owns the capture-
  device refresh/apply button workflows and preserves the explicit apply/reinit
  path alongside capture-device selection synchronization.
  `MainWindow.xaml.cs` is the XAML-facing adapter for recording,
  capture-device, and output-path button/display bridges.
- `Sussudio/Controllers/Capture/CaptureBindingControllers.cs` owns the
  capture option binding adapter context, setup, UI event attachment,
  initialization, resolution/frame-rate selection, recording option event
  bindings, show-all binding, HDR/true-HDR click binding,
  `CaptureComboBoxSelectionNormalizer` use for shared frame-rate auto/exact
  matching, capture-option/source-signal property-change routing,
  custom-bitrate control sync, HDR/true-HDR ViewModel-to-control sync, preview
  HDR passthrough forwarding, pure capture-option presentation decisions, XAML
  control application, decoder-count selection handling, HDR hint/FPS telemetry
  tooltip text policy, and delegated presentation callbacks for option
  affordances, telemetry tooltips, and source overlay refreshes.
  `MainWindow.xaml.cs` is the XAML-facing capture and
  recording option adapter, including the small property-change forwarding
  method that delegates to this controller.
- `Sussudio/Controllers/Recording/RecordingControlsControllers.cs` owns recording output-
  path textbox, tooltip, resize-event updates, and browse/open-recordings button
  workflows plus pure output-path truncation text policy.
  `MainWindow.xaml.cs` is the XAML-facing adapter used by binding
  setup, property changes, and button events.
- `Sussudio/ViewModels/MainViewModel.*.cs` for root presentation state and
  automation-facing compatibility. `MainViewModel.cs` owns the public
  compatibility-facade shell, shared shell/status/live-info state, native
  window handle state, UI collection replacement, construction, dependency
  assignment, collaborator fields, controller graph handoff, startup lifecycle
  kick-off, non-preview coordination gates, and small bridge methods.
  `MainViewModel.cs` owns preview lifecycle compatibility entry
  points, preview-sink handoff, preview lifecycle flags,
  preview reinitialize coordination, and preview request events; `MainViewModel.cs` owns capture-selection
  state, option collections, HDR capture/runtime presentation state, and
  source signal/source-telemetry presentation state. Its synchronous
  `ApplyCaptureModeOptions` operation owns the option-rebuild guard around
  controller-requested option and selection mutations. `ApplyResolvedFrameRateSelection`
  separately owns automatic frame-rate selection, and
  `ApplyCaptureSelectionWithoutReinitialize` owns format-reinitialize suppression.
  Each operation restores the caller's prior guard through nesting and exceptions;
  controllers cannot set these guards directly. Dependent option rebuilds and
  explicit preview renegotiation remain outside the corresponding mutation phase.
  `MainViewModel.AudioState.cs` owns audio,
  microphone, device-native audio/XU UI state, live meter callback state,
  custom audio-input retargeting, preview-monitoring ramp handoff, and
  audio-preview property-change routing; `MainViewModel.FlashbackState.cs` owns Flashback
  timeline/export state plus buffer, bitrate, playback-state, in/out marker,
  and gap-from-live UI projection. Keep callback-thread meter targets
  in `MainViewModel.AudioState.cs` and out of the root facade file.
  `Sussudio/Controllers/ViewModel/PreviewAudioTransitionControllers.cs`
  owns audio ramp diagnostic state, bounded ring-buffer storage, snapshot
  projection, trace session start/complete, trace-point capture, sampler loop,
  delayed sampler shutdown, requested/effective preview volume, operation and
  writer generations, cancellation, teardown, priming, restoring, trace adapters,
  preview-audio ramp constants, easing, and async ramp-down/ramp-up execution.
  `PreviewAudioFadeController` in `PreviewLifecycleControllers.cs` runs the
  preview-start and stop-button fades through that owner's ramp-up/ramp-down;
  a storyboard cannot target a code-only dependency property (no XAML type
  metadata), so do not reintroduce one for audio.
  `AudioControlBindingController` owns explicit user input and guards synchronous
  projection updates so animation readback cannot become a user request.
  `SetupBindings` initializes meters and the three audio selections directly.
  `MainViewModel.AudioState.cs` keeps the automation-facing audio-ramp trace
  adapter methods plus trace recorder and preview-volume transition controller
  wiring.
  `MainViewModel.AudioState.cs` owns
  audio capture enablement and Flashback restart/teardown routing.
  `MainViewModel.AudioState.cs` owns audio-preview monitoring toggle routing,
  requested-volume persistence and effective-volume change notification,
  ramp adapter methods, persisted preview-volume save routing, preview
  monitoring coordinator sequencing, custom audio-input property handlers,
  retargeting, preview-monitoring ramp handoff, microphone observable state,
  endpoint volume synchronization, persistence, and microphone property-change
  routing.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  is a top-level `Sussudio.Controllers` owner for device-native audio request
  lifetime: selected-device refresh scheduling, mode-change scheduling, shared
  debounce CTS fields, UI enqueue lifetime, graph-port context contract,
  analog-gain property-change scheduling, UI/XU request debounce,
  flash-persist debounce, and cancellation cleanup. The compatibility
  property-change adapters stay with the observable device-audio state in
  `MainViewModel.AudioState.cs`.
  `MainViewModel.AudioState.cs` owns device-native audio-control support
  probing, readback, pending saved-state reconciliation, mode switching, and
  failure readback through the supported native-XU switch command surface,
  not the legacy AT input-source fallback path. It also owns shared
  audio-control guards, mode normalization, analog gain XU writes,
  settings persistence, and the pure percent-to-XU-byte analog gain curve helper
  used by device-native gain application.
  `MainViewModel.AudioState.cs` owns audio capture property
  handlers and serializes complete monitoring ramp/teardown/restart transitions
  so an older disable cannot stop newly enabled audio. It owns audio-preview property
  handlers, microphone monitor property handlers, and selected-microphone
  property handlers.
  `MainViewModel.cs`
  owns capture-mode property handlers for selected resolution, selected format,
  selected video format, and MJPEG decoder count changes.
  `Sussudio/Controllers/Dispatch/UiDispatchControllers.cs` owns
  shared view-model UI dispatcher enqueue/invoke policy, disposal skip logging,
  cancellation handoff, enqueue-failure logging, status projection, and the UI
  dispatch graph-port contract for dispatcher access, disposal state, logging,
  exception logging, and status text projection.
  `MainViewModel.cs` owns the stable private UI-dispatch adapter
  names plus preview event fan-out for the partial family, beside the
  controller graph construction that consumes those ports.
  `Sussudio/Controllers/ViewModel/MainViewModelLifecycleController.cs`
  is a top-level `Sussudio.Controllers` owner for periodic timer refresh orchestration, initial
  source-telemetry/HDR/live-info/timer/disk-space bootstrap, and the
  runtime lifecycle graph-port contract for timer creation, runtime
  snapshot sampling, telemetry bootstrap, live-info/HDR projection, recording
  stats refresh, Flashback bitrate refresh, disk-space refresh, and watcher
  disposal, plus runtime event handling through graph-built context ports:
  system-resume preview rebind handling, audio-device-invalidated rebind
  scheduling through the preview lifecycle owner, capture status/error fan-out,
  capture pre-cleanup renderer stop fan-out, frame-captured callbacks, the
  runtime event ingress graph-port contract, and event
  subscription/unsubscription ordering including the desktop power-resume
  signal. The existing runtime timer and initial/status/error refresh update
  persistent Flashback health regardless of timeline visibility; runtime ingress
  owns the stable playback health subscription and detaches it for disposal.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  is a top-level `Sussudio.Controllers` owner for late device-format probe event
  ingress, UI enqueue/generation checks, selected-device capability refresh,
  UI-side late-probe retarget application, HDR/SDR reinitialize dispatch,
  MJPG HFR preserve, session mismatch checks, and active-capture restore
  through graph-built context ports.
  `MainViewModel.cs` owns recording-runtime counters and the DiskSpaceInfo assignment bridge,
  while `Sussudio/ViewModels/ViewModelBuilders.cs` owns output drive probing,
  fallback, formatting, and suppressed-warning logging.
  `MainViewModel.cs` owns
  recording size/bitrate label assignment, recording-state reset reactions, and
  the bounded byte-sample smoothing helper shared by recording and Flashback
  bitrate presentation.
  `MainViewModel.cs` owns capture presentation adapters:
  live-capture info projection from `CaptureRuntimeSnapshot`, including
  audio-preview activity and live-resolution/frame-rate/pixel-format
  assignment, preview-stop live-info reset, HDR runtime state/readiness
  projection, target-summary property application, and auto-resolution display
  text used by status and telemetry presentation. It delegates live-signal
  label formatting to
  `Sussudio/ViewModels/ViewModelBuilders.cs`.
  `MainViewModel.cs` owns the impure capture-settings adapter that
  samples UI selection and observed runtime/source state.
  `Sussudio/ViewModels/ViewModelBuilders.cs`
  owns final `CaptureSettings` assembly, audio/microphone device application,
  pure projection policy/input DTOs, selected frame-rate option seed,
  auto-resolved effective FPS, negotiated rational/source-telemetry overrides,
  rational/decimal fallbacks, requested pixel format, and MJPEG decode forcing.
  `MainViewModel.cs` keeps the compatibility facade entry points
  for device initialization, preview start/stop, selected-device apply, and
  preview reinitialization. `Sussudio/Controllers/ViewModel/MainViewModelLifecycleController.cs`
  is a top-level `Sussudio.Controllers` owner for the underlying preview
  lifecycle operations: device initialization, preview start/stop,
  selected-device apply, and the reinitialize facade. Failed initialization repairs
  visible state and faults the caller so automation publishes command failure.
  Each preview start numbers its request, and a start that fails or is cancelled
  before the capture session runs raises `PreviewStartFailed` for that request
  (`PREVIEW_START_ABORTED`) before the exception propagates, so every start path
  (button, automation, device scan, reinitialize) resolves its startup attempt.
  A preview stop that leaves capture uninitialized (it finished a half-done full
  capture cleanup) clears the initialized flag, and the recording flag when that
  cleanup finalized the recording; it never sets either flag from capture state.
  It also owns the preview lifecycle graph-port contract for preview
  state/events, capture/session operations, source telemetry refresh, UI
  dispatch, audio-preview activity, and preview-volume ramp-down.
  Sibling ViewModel controllers receive that preview lifecycle owner directly
  from `MainViewModelControllerGraph` instead of routing controller-to-controller
  calls back through the root facade.
  `Sussudio/Controllers/ViewModel/MainViewModelLifecycleController.cs`
  is a top-level `Sussudio.Controllers` owner for debounced reinitialization,
  its own generation, semaphore and restart-cancellation state, Flashback-cycle
  wait-before-reinit, stale-request rejection after gate acquisition, renderer-stop
  handoff, teardown restart, and reinit gate release.
  It also owns the graph-built reinitialization port contract for selected
  device/format state, pending Flashback-cycle waits, debounce/timeout policy,
  and renderer notifications. Coordination state stays inside the controller.
  Admitted reinitialization and recording starts exclude one another, with recording
  and transition state checked after waits; recording stops remain available.
  Failed preview stops restore only their own audio transition operation.
  `Sussudio/Controllers/ViewModel/MainViewModelRecordingSettingsController.cs` owns
  recording-selection validation and application for both UI property reactions and
  awaitable automation, including suppression during grouped selection writes and
  tracking the pending application. `RecordingSettingsSelection.cs` carries the
  complete desired encoder selection through coordinator coalescing; the coordinator
  retains transition serialization and explicit application dispositions.
  `MainViewModel.cs` owns the stable recording facade:
  toggle, desired-state, graceful-stop, the direct emergency-stop coordinator
  bridge, recording option selections, output path, counters, and observable
  transition flags.
  `Sussudio/Controllers/ViewModel/MainViewModelLifecycleController.cs`
  is a top-level `Sussudio.Controllers` owner for recording toggle
  serialization, desired-state routing, graceful stop, transition gating, and
  in-flight transition wait/error propagation, graph-port context contract,
  concrete start/stop operation execution, failure/cancellation state repair,
  recording timer state, status/count presentation updates, and direct use of
  the preview lifecycle owner for recording startup initialization.
  `Sussudio/Controllers/ViewModel/MainViewModelLifecycleController.cs` is a
  top-level `Sussudio.Controllers` owner for one shared disposal task and bounded
  caller waits, teardown cancellation, watcher/runtime stop, coordinator
  cleanup/disposal, and asynchronous capture-service disposal. A caller timeout
  leaves the actual operation owned; only completed failure permits a retry.
  The renderer cleanup handoff stays registered until capture disposal succeeds.
  `MainViewModel.cs` is the public refresh/dispose adapter and owns active
  Flashback export cancellation during teardown.
  `MainViewModel.cs` owns automation-facing command,
  capture runtime, health, and recording snapshot projection.
  `MainViewModel.cs` also owns automation-facing source/preview probes and preview frame capture.
  `MainViewModel.cs` owns automation-facing view-model runtime snapshot UI-thread capture.
  `ViewModelBuilders.cs` owns pure view-model runtime snapshot DTO construction.
  `tests/Sussudio.Tests/XUnit.ModelContractsTests.cs` owns executable coverage for
  those pure view-model DTO builders plus source telemetry and live-signal text
  presentation helpers through `ViewModelBuildersTests`.
  `MainViewModel.cs` owns automation-facing options
  UI-thread snapshot capture for CLI/MCP clients, while
  `ViewModelBuilders.cs` owns the pure selected-control-state DTO
  construction.
  `MainViewModel.FlashbackState.cs` owns buffer, bitrate, playback-state,
  in/out marker, gap-from-live UI projection, read-only Flashback playback
  snapshot and segment access, rejection status projection for UI, CLI, and
  MCP callers, scrub, nudge, in/out marker command routing, and
  automation-facing Flashback playback action dispatch. It owns health-message
  presentation, voluntary live-reason filtering, dead-backend priority, the
  five-second transient notice timer, and UI-dispatch generation checks; it
  neither caches a playback controller nor repairs subscriptions while polling.
  `MainViewModel.FlashbackState.cs` owns Flashback UI export commands,
  save-picker flow, active-export guard, user-facing export result/status
  handling, shared export operation lifecycle, asynchronous request serialization
  through UI cleanup, progress handoff, stale-result
  classification, current-operation checks, CTS cancellation/disposal cleanup,
  and automation-facing export execution with linked cancellation and dispatcher
  cleanup.
  `MainViewModel.cs` owns capture-device selection reactions,
  effective resolution helpers, frame-rate selection reactions, and
  auto-selection entry points. `MainViewModel.cs` keeps
  the resolution, frame-rate, selected-format, and video-format rebuild
  compatibility adapters alongside capture-mode transaction state, while
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  owns the cohesive capture-mode option rebuild transaction, including
  frame-rate option rebuilding, source-rate filtering handoff, auto/source
  option selection, observable frame-rate collection mutation, and selected
  frame-rate application through graph-built context ports.
  `Sussudio/ViewModels/ViewModelSelectionPolicies.cs` owns pure frame-rate
  option choice: pending SDR bucket preference, Source-rate nearest match with
  timing-family tie-break, generic auto fallback, and previous/manual selection
  fallback.
  `MainViewModel.cs` owns shared frame-rate selection reset,
  resolved automatic frame-rate application, disabled frame-rate reason
  projection, and capture-mode reset flags.
  `Sussudio/ViewModels/ViewModelSelectionPolicies.cs` also owns source-rate
  filtering with capture options always visible. `MainViewModel.cs`
  owns deferred rebuild behavior, capture-mode reinitialization serialization,
  and duplicate-reinit suppression.
  `Sussudio/ViewModels/ViewModelSelectionPolicies.cs` owns pure frame-rate
  timing family and variant models, rational parsing, friendly/exact frame-rate
  matching, timing-family ranking, and preferred-format ranking helpers used by
  frame-rate, resolution, capture-settings, and automation projections.
  `Sussudio/ViewModels/FrameRateTimingPolicy.Match.cs` holds the exact frame-rate
  comparator used by capture bindings and is linked into their isolated tests.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  owns the stateful resolver that resolves timing variants and source/preferred
  timing from resolution capabilities, runtime snapshots, selected formats,
  source telemetry, UI selection state, and its graph-built context ports.
  `MainViewModel.cs` keeps selected-format and video-format
  rebuild compatibility adapters, while
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  is a top-level `Sussudio.Controllers` owner for selected-format assignment,
  video-format option collection mutation, capture-format request shaping,
  and the capture-mode option rebuild graph-port contract for option
  collections, stable Source/Auto sentinel values, source telemetry,
  resolution/frame-rate selection state, automatic retarget flags,
  format-change suppression, and projected status text.
  `Sussudio/ViewModels/ViewModelSelectionPolicies.cs`
  owns pure selected capture-format choice and mode-tuple video-format filtering.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  is a top-level `Sussudio.Controllers` owner for startup FFmpeg capability
  probes for recording formats and split-encode modes through graph-built
  context ports, UI enqueue failure logging, recording-format policy
  application to observable state, source telemetry ingress behavior,
  projection, enum-string caching, summary-age refresh, source-aware
  auto-retargeting hints, and the source telemetry graph-port contract consumed
  by source telemetry ingress and projection.
  `MainViewModel.cs`
  owns HDR toggle side effects: recording-time revert/status, mode option
  rebuilds, immediate reinitialize scheduling, and settings persistence.
  `Sussudio/ViewModels/ViewModelBuilders.cs` also owns pure recording
  codec filtering, selected-codec fallback policy, string-to-model format/quality
  parsing, and custom bitrate clamp policy shared by UI and automation.
  the root `MainViewModel.cs` keeps the public capture-device refresh facade,
  while `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  is a top-level `Sussudio.Controllers` owner for startup refresh
  orchestration: requesting the combined discovery result, applying
  audio-device startup selection, replacing the capture-device collection,
  starting background format probes, restoring saved capture-device selection,
  and directly auto-starting preview through the preview lifecycle owner.
  It also owns the device-refresh graph-port contract for discovery, startup
  audio selection, device collection mutation, background format probes,
  selection restore, and scan status projection. The shallow `MainViewModel.DeviceManagement.cs`
  partial was retired instead of keeping another sub-100-line facade. Selected
  capture-device reactions, capability projection, source telemetry reset, and
  device-native audio-control refresh handoff live in `MainViewModel.cs`; capture-mode property-change hooks live
  in `MainViewModel.cs`; startup audio-list and
  watcher-driven audio endpoint refresh adaptation live in `MainViewModel.AudioState.cs`.
  `Sussudio/ViewModels/ViewModelSelectionPolicies.cs` owns pure capture-card
  endpoint filtering plus previous/saved/default audio and microphone selection
  fallback policy.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  is a top-level `Sussudio.Controllers` owner for late device-format probe
  reconciliation, format collection mutation, capability refresh after
  background probes, enqueue/failure logging, and UI-side late-probe retarget
  application.
  It also owns the late-probe reconciliation graph-port contract for UI
  enqueue, device-scan generation, selected-device lookup/state, active capture
  guards, scoped selection mutation, capability rebuild, and retarget
  applier construction. It also owns HDR/SDR reinitialize dispatch, MJPG HFR
  preserve, session mismatch check, active-capture restore behavior, and the
  late-probe retarget graph-port contract for capture-mode
  state, resolution/frame-rate mutation, reinitialize dispatch, runtime
  snapshot checks, frame-rate rebuild, and target-summary refresh.
  `Sussudio/ViewModels/ViewModelSelectionPolicies.cs`
  owns the pure late-probe decision policy for HDR retarget, SDR NV12 retarget,
  MJPG HFR preservation, session mismatch, and active-capture restore.
  `MainViewModel.cs` keeps the compatibility adapter for
  resolution option rebuild callers.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  owns resolution option rebuilds inside the top-level capture option
  rebuild controller: automatic resolution dropdown option construction,
  automatic resolution-selection adaptation over current ViewModel state,
  auto-resolution state refresh, and resolution dropdown mutation through
  graph-built context ports.
  `MainViewModel.cs` owns effective Source resolution state
  and state-backed delegates to the pure selection policy.
  `Sussudio/ViewModels/ViewModelSelectionPolicies.cs` owns automatic resolution
  ranking, source-aware frame-rate selection, and the pure resolution selection
  policy: source-telemetry-aware resolution matching, HDR frame-rate-preserving
  retarget and support-hint selection, SDR auto/fallback resolution selection,
  parsing, frame-rate support checks, nearest-resolution ranking, and the
  policy request/result records.
  State-backed capability queries for callers that live across the ViewModel
  partial family stay in `MainViewModel.cs`; observable
  resolution dropdown mutation routes through the top-level
  `MainViewModelDeviceControllers.cs`.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  also keeps the pure summary builder and auto-resolution predicate ports that
  keep facade-private helpers explicit.
  `Sussudio/ViewModels/ViewModelBuilders.cs`
  owns source telemetry summary, telemetry age, and target-summary display text formatting.
  `MainViewModel.cs` owns settings initialization, simple
  persistence reactions, the impure settings load/save adapter, persisted-settings
  validation, clamping, deferred-selection handoff, save DTO projection,
  load/save projection contracts, validated load-plan application order,
  feature-specific state assignment, and deferred device/audio/microphone
  selection staging.
  `MainViewModel.FlashbackState.cs` owns active Flashback reactions to
  recording-format, encoder quality/preset/split, bitrate, buffer-duration,
  and GPU-decode setting changes.
  `MainViewModel.cs` owns UI-only automation mutators
  for settings visibility, Flashback timeline visibility, show-all capture
  options, stats dock/section visibility, and frame-time overlay display.
  `MainViewModel.cs` owns automation command entry points for
  app audio enablement, audio-preview enablement, preview-volume
  clamp/persist, device-native mode/gain application, and microphone
  enablement with recording-time refusal and idempotent handling.
  `MainViewModelLifecycleController.cs` owns top-level automation preview
  enable/disable idempotence, pending-reinit cancellation, and start/stop
  routing behind the `MainViewModel.cs` compatibility facade.
  `MainViewModel.cs` owns automation HDR and true-HDR
  preview recording-time guard enforcement and availability checks alongside
  HDR mode change side effects.
  `MainViewModel.FlashbackState.cs` owns the one Flashback enable transition
  shared by the settings toggle and automation: it publishes
  `IsFlashbackEnabled`, applies it through the capture session coordinator,
  and, when the last in-flight request settles, adopts the backend's enabled
  state (`CaptureService.IsFlashbackEnabled`), reopens a timeline that a
  refused disable closed, and runs the buffer-status inactive pass if the
  backend stopped buffering. It also owns automation restart routing alongside
  buffer/GPU setting reactions.
  `MainViewModel.cs` owns automation device refresh,
  capture-device selection, audio-input selection, and custom audio-input
  enablement.
  `MainViewModel.cs` keeps the stable public automation
  facade for capture resolution, frame-rate, video-format, MJPEG decoder
  worker-count, recording format, encoder, and output-path settings.
  `Sussudio/Controllers/ViewModel/MainViewModelSettingsAutomationControllers.cs`
  is a top-level `Sussudio.Controllers` owner for UI-thread setting mutations,
  validation, MJPEG decoder clamping, and active capture-mode reinitialization
  routing.
  It also owns the capture-settings automation graph-port contract for option
  collections, selected capture-mode state, preview reinitialization checks,
  UI-thread dispatch, and scoped selection mutation through the view-model owner.
  `MainViewModel.cs` owns capture-mode/HDR
  property-change side effects outside the capture-settings automation
  controller.
  `Sussudio/Controllers/ViewModel/MainViewModelRecordingSettingsController.cs`
  owns the shared recording-settings application path for UI changes and automation:
  UI dispatch, option validation, HDR compatibility, grouped selection suppression,
  complete selection capture, pending application tracking, bitrate clamping,
  encoder preset and output-directory creation. Faulted or canceled applications
  remain observable until consumed or superseded.
  `Sussudio/Controllers/ViewModel/MainViewModelDeviceControllers.cs`
  is a top-level `Sussudio.Controllers` owner for startup FFmpeg capability
  probes for recording formats and split-encode modes plus observable
  recording-format option rebuilds.
  `Sussudio/ViewModels/MainViewModel.cs` keeps recording-runtime
  counters, disk-space assignment, and the stable recording-capability facade
  methods used by settings initialization and HDR mode-change rebuild callers.
  It also owns the recording-capability graph-port contract for default encoder
  names, observable recording/split-encode option collections, selected
  recording format state, HDR/status state, FFmpeg-missing state, and UI
  dispatch.

Refactor direction:

- Keep `MainWindow.xaml.cs` as a shell/composition root over time.
- `MainWindow.xaml.cs` owns construction, startup event wiring, and phased controller
  initialization. Keep the phase methods grouped by runtime surface
  (window/shell, Flashback, presentation, preview, recording, launch/status,
  preview actions, audio, capture, output) so adding a controller does not turn
  the composition root back into an undifferentiated list.
- Keep `Sussudio/MainWindow.xaml.cs` adapter methods thin over named controllers.
  Preview startup, preview runtime snapshot dispatch/sampling, MainWindow UI
  dispatching, stats projection, and Flashback playback/export presentation
  already have named owners. The thin Flashback XAML-facing adapter methods
  live in `MainWindow.xaml.cs` with construction and controller initialization
  order, while behavior remains in named Flashback controllers. The preview-startup and
  preview-transition adapter family is consolidated in
  `MainWindow.xaml.cs`; start the next UI cleanup from
  remaining broad adapters not covered by controller ownership tests.
- Keep `MainViewModel` as a compatibility facade while moving feature state to
  capture, recording, audio, Flashback, diagnostics, and automation adapters.
- `Sussudio/Services/Automation/IAutomationViewModel.cs` keeps the aggregate
  compatibility contract, grouped feature ports, and `AutomationViewModelPorts`
  composition adapter. Keep those ports in one file until a consumer needs a
  stronger reason to split them. The automation dispatcher consumes readiness/device-selection/snapshot-query,
  capture-settings, audio, and preview-recording ports for matching command
  families, plus the UI, Flashback, and probe ports for matching focused
  command partials. Audio-ramp trace reads use the snapshot-query port. Window
  screenshots remain on `IAutomationWindowControl`. `AutomationDiagnosticsHub`
  consumes the snapshot-query port for read-only diagnostic and verification
  snapshots.
- `MainViewModel.cs` owns the default service graph for the root
  compatibility view model until a fuller app composition root injects feature
  view models and narrower ports.
- `Sussudio/ViewModels/MainViewModel.cs` owns
  construction order for the view-model controller graph plus UI-dispatch and
  device-audio, device-refresh, capture-settings automation, source telemetry,
  runtime event-ingress, recording, preview lifecycle/reinitialize, capture
  option rebuild, device-format probe, runtime lifecycle, and disposal graph
  ports. Keep
  service construction in `MainViewModel.cs`, and keep
  `_runtimeLifecycleController.Start()` plus initial presentation timing in the
  root constructor after all graph fields have been assigned.

## Tooling And Diagnostics

See `tools/README.md` for the seven C# tool projects, the separate RtkIoShim
C++ build, and script placement. `tools/Common` and `tools/DiagnosticSession`
are source linked into both ssctl and MCP; rebuild both consumers after changes.

Primary owners:

- `tools/ssctl/` for the preferred CLI.
- `tools/McpServer/` for MCP bridge tools.
- `tools/McpServer/Program.cs` owns MCP host bootstrap, stdio transport
  registration, tool discovery, and the `PipeClient` DI adapter over the shared
  automation command transport.
  MCP startup `--token` and ssctl global `--token`/`-t` feed the shared explicit
  token path; omitted tokens retain the existing environment fallback.
- `tools/Common/` for shared tool helpers that are not contracts, including
  snapshot formatting, PresentMon probing, and shared JSON options.
- `tools/DiagnosticSession/` for diagnostic sessions, scenario cataloging,
  and diagnostic-session pipe retry policy.
- `Sussudio.Automation.Contracts/AutomationPipeProtocol.cs` owns the shared
  pipe-client helper family used by ssctl, MCP, diagnostic sessions, and smoke
  tools.
- `Sussudio.Automation.Contracts/AutomationPipeProtocol.cs` owns command
  envelope sending, typed `AutomationCommandKind` command-id routing,
  `not_ready` retry behavior, response-state parsing, named-pipe connect
  orchestration, pipe connect failure classification, exact CLI/MCP diagnostic
  error codes, request/response framing, response timeout, command-specific
  timeout selection for string and typed commands, shared response-element
  validation, synthetic error shaping, and the internal transport used by the
  friend tool assemblies.
- Fixed MCP routes whose commands exist in `AutomationCommandKind` should call
  the typed MCP `PipeClient.SendCommandAsync(AutomationCommandKind, ...)`
  overload at the pipe seam; fixed ssctl routes should do the same through
  `PipeTransport.SendCommandAsync(AutomationCommandKind, ...)`, which lives
  with `tools/ssctl/CommandHandlers.cs` so command parsing, payload shaping,
  response exit-code handling, and ssctl-specific pipe policy stay in one
  command-surface file. The shared command transport must keep those enum calls
  typed until the request envelope is created. Do not list converted routes
  here; the shared catalog, per-file MCP owner bullets, and `McpToolSurface.*`
  source guards are the source of truth. String command names remain only for
  catalog/manifest-backed dynamic batches and diagnostic-session command
  callbacks.
- `tools/AutomationClient/Program.cs` owns the low-level pipe client entry
  flow, cancellation handling, shared-protocol command resolution, timeout
  selection, response printing, the local options DTO, flag parsing/help text,
  and JSON/base64/key-value payload construction for scripts and ad hoc
  automation calls. Keep this low-level tool as one cohesive CLI entrypoint.
- `tools/AutomationClient/README.md` owns AutomationClient usage notes.
- `tools/send-automation-command.ps1` owns the PowerShell helper wrapper and
  its AutomationClient rebuild freshness inputs.
- `tools/ssctl/CommandHandlers.cs` owns the complete ssctl command-handler
  surface: top-level CLI routing, the per-invocation command context wrapper,
  shared command sending, response exit-code shaping, usage validation,
  required words, argument joining, flag consumption, optional flag value
  parsing, command-handler JSON detection/pretty-printing, primitive parsing,
  Flashback export numeric validation, on/off and show/hide parsing, recording
  format normalization, snap action mapping, assertion value parsing,
  wait/assert/probe plus recording/file verification scripting flow commands,
  diagnostic and observability commands, presentmon parsing/swap-chain
  discovery/probe invocation, diagnostic-session parsing/runner invocation,
  preview/record/screenshot/frame commands, device commands, set-value capture
  and audio mutations, window and shell visibility commands, recordings-folder
  commands, and Flashback timeline/playback/scrub/marker/range/export payload
  shaping. Fixed ssctl automation routes should call shared enum overloads with
  `AutomationCommandKind` values; labels and wire command IDs remain catalog
  owned. Dynamic diagnostic-session runner command names stay string-based at
  the transport seam. The diagnostic handler passes request cancellation to the
  runner and each runner-supplied command token to the transport so restoration
  can complete independently after cancellation. Do not reintroduce
  `CommandHandlers.*.cs` partial files
  unless a command family becomes an independently tested collaborator with a
  real boundary.
  MCP and ssctl export clients send their existing relative generated defaults
  or explicit paths unchanged. Destination directory creation belongs to the
  server path policy; `outputPath` remains required on raw export requests.
- `tools/NativeXuAudioProbe/Program.cs` owns probe command routing, direct
  AT read/write/input subcommands, the captured audio-switch replay workflow,
  RTK I2C unsafe-native-path probe workflow, service-control smoke/payload
  workflows, supported-device lookup, and
  the probe-host Trace logging adapter for linked app service sources. Its
  project compiles the shared production capture model instead of a local copy;
  `Program.DefaultExperiment.cs` owns the default baseline/experiment/restore
  runner, experiment spec records, shared Native XU command IDs, shared
  raw-payload formatting, analog-gain sequence, default experiment AT
  read/decode/diff/snapshot reporting, and readback/result-diff records;
  `Program.I2cCommands.cs` owns the exploratory `i2c-cmd` command family:
  router, basic get/set/scan paths, selector transport probing,
  high-selector probing, topology/property-set probing, and I2C
  SET/readback/restore verification, plus the legacy `i2c-probe` selector
  scan and raw/AT-wrapped I2C frame experiment; and
  `Program.I2cCommands.cs` also owns I2C-over-AT transport helpers.
- `tools/KsAudioNodeProbe/Program.cs` owns KS audio node probe argument parsing,
  interface selection, open failure handling, workflow dispatch, SetupAPI,
  file-handle, KS property transfer, native interop constants/DTOs, topology
  enumeration, and Win32 formatting helpers;
  `Program.ScanWorkflows.cs` owns set-and-hold, topology, brute-force,
  full-probe orchestration, extended-node mutation tests, ADC volume, mux, and
  mute probe workflows.
- `tools/EgavdsAudioProbe/Program.cs` owns EGAVDS audio probe command flow,
  device lookup, audio input/gain actions, result text, SWIG callback
  registration, EGAVDeviceSupport entry points, SetupAPI entry points, and
  native interface DTOs.
- `tools/ssctl/Program.cs` owns the process entry point, Ctrl-C cancellation,
  CLI option parsing, exit-code shaping, the `ssctl` help facade,
  operator-facing help section text, and catalog-backed CLI help lines.
- `tools/ssctl/CommandHandlers.cs` owns the root command dispatcher, the
  per-invocation command context wrapper, shared command sending, response
  exit-code shaping, usage validation, required words, argument joining, flag
  consumption, optional flag value parsing, command-handler JSON
  detection/pretty-printing, primitive parsing, Flashback export numeric
  validation, on/off and show/hide parsing, recording format normalization,
  snap action mapping, and assertion value parsing. It is a partial class: the
  performance-telemetry verbs live in `tools/ssctl/CommandHandlers.Perf.cs`
  (`perf report|window|mark|trace|experiment|lease`, `knobs`, `knob set|reset`,
  `log tail`; `perf trace dump` resolves its path client-side because the app
  does not share the CLI working directory, and `perf trace analyze` and
  `perf experiment` are tool-only) and render through
  `tools/ssctl/PerfFormatters.cs`. The agent-sense verbs (`audio listen`,
  `ui tree`, `ui invoke`) live in `tools/ssctl/CommandHandlers.Senses.cs`
  (`audio listen --wav` resolves its path client-side like `perf trace dump`) and
  render through `tools/ssctl/SenseFormatters.cs`, which reuses the failure and
  data helpers of `PerfFormatters`.
- `tools/ssctl/Formatters.cs` owns CLI result formatting:
  shared result/JSON helpers, recent diagnostic-event output, standalone
  memory/GC summaries, capture option summaries, device-list output,
  performance timeline response validation, JSON row projection, private row
  model, table output, and first-vs-last trend summary text. Its snapshot entry
  point delegates to `tools/Common/AutomationSnapshotFormatter.cs` with the
  CLI presentation choice and Flashback enabled. It does not duplicate the
  shared snapshot sections.
- `tools/McpServer/Tools/ToolCommandFormatter.cs` owns command execution and
  text inside `CallToolResult`, including ordered optional batches that stop
  at the first failure and preserve earlier applied changes. Batch-tool
  descriptions state their application order and partial-failure behavior.
  It also owns required-object validation and structured payload/error
  outcomes for raw app state and capture options.
  `McpToolResultFactory` owns response-message fallback and failure-code
  formatting for both single and batch results. Tool contract tests compare
  advertised action tokens with the app enums and preserve codes exactly once.
- `tools/McpServer/Tools/AppStateTools.cs` owns the public app-state,
  diagnostic-event, memory/GC/thread-pool, and diagnostic-session MCP entry
  points while preserving the `AppStateTools`, `DiagnosticsTools`,
  `MemoryDiagnosticsTools`, and `DiagnosticSessionTools` tool types.
- `tools/McpServer/Tools/AutomationControlTools.cs` owns the public device,
  capture settings, pipeline settings, structured capture-options, window
  action, full-screen, recordings-folder, UI visibility/settings,
  preview-toggle, recording-toggle, condition-wait, Flashback control, and
  verification MCP entry points while preserving the `CaptureSettingsTools`,
  `DeviceTools`, `CaptureOptionsTools`, `PipelineSettingsTools`,
  `WindowTools`, `UiSettingsTools`, `PreviewTools`, `RecordingTools`,
  `WaitTools`, `FlashbackTools`, and `VerificationTools` tool types.
- `tools/McpServer/Tools/PreviewInspectionTools.cs` owns the public preview
  color, video-source probe, preview-frame capture, and window-screenshot MCP
  entry points while preserving the `PreviewColorProbeTools`,
  `VideoSourceProbeTools`, `PreviewFrameCaptureTools`, and
  `WindowScreenshotTools` tool types.
- `tools/McpServer/Tools/PerformanceTools.cs` owns the public performance MCP
  tool entry points, including timeline command response handling, timeline
  JSON row projection orchestration, root cadence, preview/MJPEG/D3D, Flashback
  playback, Flashback export, and system projection field groups, the private
  row model, timeline table text rendering, first-vs-last trend text, preview
  cadence, visual/MJPEG fingerprint, jitter, D3D, slow-stage, Flashback
  playback, command, failure, cleanup, stage, export trend text, 1%-low target
  summaries, preview, Flashback, and system pressure summaries, plus compact
  cell, command-message, optional-value, preview jitter-depth, D3D bottleneck,
  Flashback stage, cleanup, export, byte-rate formatting, shared summary
  predicates, pressure counters, PresentMon MCP entry points, structured-content
  shape, probe invocation, and app-snapshot request/fallback behavior.
- `tools/McpServer/Tools/FramePacingVerdictTools.cs` owns the public
  `get_frame_pacing_verdict` MCP tool entry point, pipe command orchestration,
  response shaping, performance-timeline projection, snapshot cadence channel
  projection, recent-interval parsing, readiness and verdict policy, private
  row/channel records, and the operator-facing verdict text. Its
  `minSampleSeconds` default (15) tracks `PreviewPacingSlowStageClassifier`'s
  minimum cadence window, which must stay below the 20 s cadence windows.
- `tools/McpServer/Tools/PerfTelemetryTools.cs` owns the eight performance
  telemetry MCP tools (`get_perf_report`, `perf_window`, `add_perf_marker`,
  `frame_trace`, `get_tuning_knobs`, `set_tuning_knob`, `perf_experiment_lease`,
  `get_log_tail`). Each
  forwards one automation command and returns the app's structured `Data`
  payload unchanged.
- Shared PresentMon option precedence and preview-present field extraction live
  in `tools/Common/PresentMon/PresentMonProbe.cs`. Request cancellation terminates
  only the child owned by that probe. MCP handlers propagate SDK request tokens
  through pipe waits, batch commands and diagnostic sessions; failed PresentMon
  results preserve structured evidence and set the MCP error flag.
- `tools/DiagnosticSession/DiagnosticSessionResult.cs` owns diagnostic session run
  options, sampled snapshot DTOs, shared tool invocation defaults, the ssctl
  usage string, explicit scenario phase input handoff, mutable in-flight phase
  state, immutable scenario phase result handoff consumed by completion, and
  the diagnostic-session summary DTO fields: core metadata, artifact paths,
  terminal state, actions, warnings, end-of-run overview, capture/source,
  Flashback playback/recording/export, preview cadence, preview scheduler, and
  preview D3D result fields. It also owns the human-readable diagnostic-session
  result text flow used by ssctl and MCP, including overview/health/evidence,
  capture mode, recording verification, PresentMon, Flashback playback/
  recording/export, preview scheduler, preview D3D, visual cadence, process
  performance, artifacts, actions, warnings, and shared optional text
  formatting used by scenarios, result builders, result formatters, and
  validation policies. Keep `DiagnosticSessionRunner.Format(...)` as the
  stable compatibility wrapper.
- `tools/DiagnosticSession/DiagnosticSessionScenarioCatalog.cs` owns scenario name
  constants, MCP-compatible scenario description text, the CLI help-list
  constant, the `Names` projection, normalization, entry lookup, requirement
  queries, export-verification lookup, scenario ordering, and core, Flashback
  playback, Flashback export/lifecycle, Flashback recording/rejection, and
  combined scenario metadata. Its plan stores one `DiagnosticSessionScenarioKind`
  identity, with catalog lookup and grouped warning/validation policies,
  including the preview-cycle grouped predicate, used by the runner. It also
  owns diagnostic-session initial setup and optional background startup
  orchestration: Flashback enable/disable for scenario requirements, preview
  start and video-flow readiness wait, recording start and Flashback
  recording-readiness wait, setup/startup result records, Flashback scenario
  registration delegation, deferred Flashback recording-settings task
  registration, direct Flashback playback start command, optional PresentMon
  launch, correlation snapshot capture, and `presentmon.csv` output selection.
  Startup and scenario registration pass the existing `DiagnosticSessionCommandChannel`
  as one dependency. Scenario owners select senders at the leaf invocation:
  scrub stress, range export with audio switching, concurrent export, and
  disable-during-export use raw sends; other startup routes use serialized sends.
  Deferred recording settings retains the `allowFailure` overload; cleanup
  helpers retain senders bound to independent cleanup tokens.
  Startup records acknowledged mutation ownership before cancellable readiness waits.
  The runner reconciles lost responses and restores confirmed owned changes using
  an independent bounded cleanup token, reporting uncertainty as a failure warning.
- `tools/DiagnosticSession/DiagnosticSessionResultBuilder.cs` owns diagnostic-session
  result phase orchestration, artifact-write handoff, summary-write handoff,
  final summary emission, summary-write failure repair, and final-result
  orchestration from retained analysis and artifact paths directly into the final
  `DiagnosticSessionResult` DTO. The initializer owns serialized field mapping;
  intermediate records are retained only when they compute analysis.
  It also owns result artifact path construction, pre-summary sample,
  frame-ledger, and timeline artifact writes, frame-ledger trace shaping,
  shared JSON object creation / artifact serialization helpers, overview,
  capture, Flashback playback/recording/export, preview cadence/scheduler,
  preview D3D, and visual-cadence projection composition, plus
  the result-build request handoff created by `DiagnosticSessionRunner.cs` and
  consumed by the result builder. It also owns diagnostic-session metric
  preparation for validation/results, analysis warning emission,
  Flashback playback/export analysis warning text, Flashback playback
  stutter-cause classification, threshold guards, tolerated
  Flashback scenario warning classification, diagnostic-session validation
  handoff order for Flashback playback, cleanup lifecycle restore, preview
  scheduler analysis, and diagnostic health. It also owns cleanup restore
  warnings after diagnostic sessions stop recording, preview, Flashback, or
  playback state, plus the private analysis handoff record, including the single
  `PreviewScheduler` record property used by preview-scheduler result
  projection. Preview-scheduler analysis includes MJPEG jitter-buffer counters,
  deltas, last drop/underflow reasons, underflow ages, max schedule-late
  aggregation, target-FPS fallback, visual-cadence tolerance checks, sparse
  deadline/drop tolerance selection, and the call into shared Flashback preview
  validation. Flashback playback projection includes command, cadence, 1% low,
  decode, audio-master, and stage DTO value maps consumed by the final result
  initializer. Diagnostic-health analysis includes health summary snapshot
  selection, health verdict composition, source-reader/ingest warning deltas for
  sparse source-capture tolerance, sparse preview-scheduler warning tolerance,
  tolerated-warning reason selection, and health warning text emitted during
  result construction. Keep `summary.json` field shape stable in the builder
  family.
- `tools/DiagnosticSession/DiagnosticSessionRunContext.cs` owns diagnostic-session core mutable run infrastructure:
  bootstrap, scenario normalization, scenario-plan selection, duration/sample
  clamping, session identity, output-directory creation, runner process
  metadata, actions, warnings, samples, terminal exception state, last-stage
  tracking, best-effort artifact write failure recording, command channel,
  serialized diagnostic-session automation command sending, command failure
  accounting, `AutomationCommandKind`-to-catalog command-name resolution for
  fixed channel-owned commands, raw command send overloads, connect-retry
  wrapping, local failure-response fallback when connect retry returns no
  response, pipe connect retry classification, local failure-response
  envelopes, fixed wait command payload shaping, best-effort
  `session-live.json` breadcrumb path, payload shape, health projection,
  warning projection, terminal override mapping, and sampling live-state write throttle,
  scenario cancellation source, initial snapshot state, baseline snapshot capture,
  automation response shape helpers for snapshot and verification envelopes,
  unknown-state warning, live-state handoff, run-context disposal, and
  scenario/completion context construction.
- `tools/DiagnosticSession/DiagnosticSessionRunner.cs` owns the public diagnostic-session
  compatibility surface, phase sequencing around context creation, initial
  snapshot capture, named scenario phase invocation and execution, cleanup,
  post-cleanup evidence/result sequence, result-build request mapping,
  post-run performance timeline and final health snapshot fetches, result-build
  invocation, terminal live-state write, and completion context handoff consumed by the post-cleanup completion phase.
  It passes the existing cleanup context directly to each stop/restore helper.
  It also owns diagnostic-session cleanup and recording-check flow, cleanup
  ordering, stage/action naming, cleanup result handoff,
  recording stop for verification, Flashback playback go-live restore with
  state confirmation after mailbox acknowledgement, preview
  stop, Flashback enable-state restore through typed automation commands,
  deferred Flashback recording-settings restore, last-recording or Flashback
  export verification command selection, payload shape, 60-second timeout,
  cloned verification result, skipped-verification action text, and Flashback
  recording validation. It also owns scenario sampling, snapshot
  sample collection, post-sampling completion order, fault-drain delegation,
  scenario background task registration, deterministic await order, normal
  registered scenario completion, PresentMon and deferred recording-settings
  task tracking, interrupted task observation, warning collection, and the drain
  result handoff. Registrations with locally bounded cleanup remain owned through
  fault drain before global cleanup, result publication, or channel disposal; other
  background tasks retain their existing interruption observation policy.
  Preserve sample-loop ordering: append the cloned sample before
  running checkpoint callbacks. Keep the `timeline` and `final-snapshot` stage
  names stable there. It also owns the per-output-directory exclusive lock that
  prevents concurrent diagnostic sessions from writing the same artifact set.
- `tools/DiagnosticSession/DiagnosticSessionFlashbackCycleScenarios.cs` owns Flashback
  restart/encoder/lifecycle and preview-cycle diagnostic task registration,
  priorities, task labels, started action strings, restart-cycle playback
  priming/restart/refill/export verification, encoder-cycle preset cycling,
  snapshot validation, export verification, original-preset restore, playback
  disable/re-enable command flow, post-disable playback-thread/queue health
  checks, post-re-enable active-state validation, normal Flashback preview-cycle
  stop/restart command choreography, pre-stop encoded-frame capture, preview-off
  Flashback/encoder validation, export-while-preview-off verification,
  playback-under-preview-stop validation, recording-backed readiness/counter
  validation, and restart frame-flow validation.
  Each of the six cycles owns restoration from its first attempted mutation.
  Required cleanup senders use independent bounded tokens; restart completion
  must be observed Live, preset restore preserves the original failure, and
  interrupted preview/Flashback cycles restore their state before finishing.
  Their registered tasks retain the command channel until this bounded cleanup
  settles. `tests/Sussudio.Tests/XUnit.DiagnosticCycleLifetimeTests.cs` exercises
  mutation faults, cancellation, secondary cleanup failures, and full-runner
  restoration with pre-existing preview, Flashback, and recording sessions.
- `tools/DiagnosticSession/DiagnosticSessionMetrics.cs` owns read-only diagnostic-session
  metric DTOs and projections: source/preview/visual cadence aggregation,
  visual-cadence health classification, D3D metric aggregation, playback
  command-health deltas, shared counter-delta helpers, and Flashback diagnostic
  recording/export, playback-session, and playback-result metric projection.
  It includes the `FlashbackRecordingSessionMetrics`,
  `FlashbackExportSessionMetrics`, `FlashbackPlaybackSessionMetrics`, and
  `FlashbackPlaybackResultMetrics` handoff shapes; read-only recording metric
  projection; export-relevance and snapshot max aggregation; playback snapshot
  observation dispatch; active/relevant snapshot gating; session frame-count
  projection; 1% low window capture; frame/decode/audio-master maxima;
  end-of-session playback counter deltas; final result construction; and the
  direct command, cadence, decode, audio-master, and stage end-snapshot reads.
  Export metrics include force-rotate fallback total, delta, and last fallback
  segment count; keep those counters derived outside export-observed relevance
  gating. These helpers remain snapshot-only projections and must not send
  automation commands.
- `tools/DiagnosticSession/DiagnosticSessionFlashbackSupport.cs` owns Flashback diagnostic
  support helpers: cycle export requests and strict verification, rotated-export
  segment-count parsing, strict verification payload construction, the audio-toggle
  companion used by the range export audio-switch scenario, read-only
  `FlashbackGetSegments` response parsing, completed-segment discovery,
  playable completed-segment target selection, buffered-boundary projection,
  playback headroom polling, read-only snapshot polling waits for preview,
  Flashback, recording, stress-buffer, playback-state, warmed-playback, and
  position convergence, parsed segment DTOs, and Flashback recording, playback,
  and preview scheduler warning policy over already projected metrics. Keep
  scenario-specific setup and post-transition assertions in the scenario owners.
- `tools/DiagnosticSession/DiagnosticSessionFlashbackExportScenarios.cs` owns Flashback
  export diagnostic scenario task registration plus concurrent export, rotated
  export, disable-during-export command coordination, export-during-playback
  choreography, selection-range export orchestration, rejected-export dispatch,
  inactive-buffer failure-kind assertions, and active-Flashback-recording
  backend-stability assertions. Keep the scenario registration, command flows,
  verification, cleanup, and playback command-health checks together in this
  scenario-family owner.
  Range export owns selection cleanup from the first marking mutation and awaits
  audio restoration before finishing a failed export; cleanup preserves the original
  operation failure and reports its own failed commands.
  Export during playback owns returning to Live from its first playback mutation;
  disable during export observes both started requests before re-enabling Flashback.
  Both use independent bounded cleanup tokens and observe restored state before
  completion, preserving the original operation failure if restoration fails.
  Their registered tasks retain the runner command channel until cleanup finishes.
  `XUnit.DiagnosticExportCleanupTests.cs` verifies these lifetimes, failure identity,
  cancellation, and delayed restoration through the complete runner.
- `tools/DiagnosticSession/DiagnosticSessionFlashbackScenarioTasks.cs` owns deferred
  recording-settings preset state, during-recording preset mutation,
  restart/disable rejection-message policy, active-recording backend/file/
  counter stability checks, post-stop preset verification, encoder-frame
  checks, original-preset restore verification, and the Flashback
  completed-segment playback scenario: task registration, target acquisition,
  boundary-crossing playback, go-live restore, snapshot/FPS/command-health
  validation, and recording-assisted segment rotation fallback.
- `tools/DiagnosticSession/DiagnosticSessionFlashbackStressScenario.cs` owns Flashback
  stress thresholds, stress/scrub-stress task registration, main stress and
  scrub-stress command choreography, stress export verification, warmed-playback
  frame/FPS/1% low checks, audio-master fallback delta capture/classification,
  shared command-drain polling, and command-health/latency/final-state warning
  policy.
- `tools/DiagnosticSession/DiagnosticSessionHealthPolicy.cs` owns diagnostic-session health
  observation, severity, Flashback warmup filtering, source/preview/Flashback
  health-observation classifiers, sparse-cadence tolerances, and tolerated
  Flashback warning classification.
- `tools/Common/AutomationSnapshotFormatter.cs` owns the top-level shared
  automation snapshot console text flow for both CLI and MCP. The explicit
  CLI presentation choice preserves the existing WASAPI and MJPEG detail
  differences; default callers retain optional Flashback output. It owns
  state/capture-command queue,
  selected-device and initialized/preview/recording text, audio enablement,
  capture option, recording format, HDR, pipeline, compact UI setting text,
  preview, signal, clipping, reader and audio-frame text, video reader, encoder
  queue, queue-latency, backpressure, failure, GPU queue, freshness,
  diagnostics, thread-health row text, recording output, backend, integrity,
  audio-integrity and last-finalize text, diagnostic health, summary, evidence
  and frame-lane text, legacy performance, process CPU, memory, GC, thread-pool
  text, capture cadence, low-FPS, jitter/drop, MJPEG packet fingerprint, sampled
  visual cadence, AV-sync drift and encoder correction text, preview routing,
  source dimensions, source frame-rate summary, HDR, source telemetry text,
  routing to MJPEG/Preview D3D sections, Flashback gate/header/subsection
  ordering, encoding status/health text, export progress/result text, playback
  command text, playback cadence/decode/frame stage/A/V drift text, MJPEG
  timing activation/header/output order, decode/copy/callback/per-decoder
  timing text, compressed queue/drop-reason/reorder/pipeline timing text, MJPEG
  preview-jitter queue/input/output/latency/ownership/underflow text, D3D
  routing/header order, CPU timing, pipeline-latency, frame-latency wait text,
  frame-ownership, DXGI frame-stat text, reusable slow-frame diagnostics,
  diagnostic millisecond formatting, automation response-success detection,
  tolerant JSON string/bool/numeric accessors, and shared byte, number,
  interval, frame-budget, and tick-age display helpers.
- Keep new scenario booleans and grouped derivations with
  `DiagnosticSessionScenarioPlan` in
  `tools/DiagnosticSession/DiagnosticSessionScenarioCatalog.cs` instead of adding string
  comparisons in `DiagnosticSessionRunner`.
- `tools/Common/PresentMon/PresentMonProbe.cs` owns the complete PresentMon
  probe: option/result, summary, swap-chain, app-correlation summary, and metric
  DTOs; public option construction; preview snapshot correlation extraction;
  run orchestration; target process/PresentMon executable/output-path
  resolution; command-line construction; argument quoting; process supervision;
  stdout/stderr drain; timeout kill; temp CSV cleanup; probe-result message
  shaping; result text rendering used by diagnostic-session output surfaces;
  CSV parse overloads; selected-row filtering; summary assembly; swap-chain
  normalization/selection; header/field parsing; scalar metric reads; CSV line
  tokenization; row ingestion; header index construction; schema-presence
  detection; private parsed CSV row shapes; app-present correlation; displayed/
  not-displayed outcome classification; warnings; counted text fields; and
  percentile metric aggregation.

Invariants:

- Do not add new automation metadata to tool-specific files if it belongs in
  `Sussudio.Automation.Contracts`.
- Fixed CLI/MCP automation routes should use `AutomationCommandKind` overloads
  at the pipe seam; keep string command names only for operator-facing labels,
  catalog/manifest-backed dynamic batches, and diagnostic-session runner
  command-channel delegates.
- Long-running Flashback operations must use catalog timeouts, not hard-coded
  shorter client defaults.
- Diagnostic sessions are evidence surfaces; preserve summary JSON stability
  when refactoring runners.
- Preserve diagnostic-session artifact filenames and JSON shapes when moving
  artifact helpers; tests read `summary.json`, `session-live.json`, samples,
  frame ledger, and timeline outputs.
- Preserve diagnostic-session terminal-state semantics: canceled wins when the
  caller token is canceled, otherwise terminal exceptions fail and clean runs
  complete. `session-live.json` is best-effort breadcrumb output.
- Preserve diagnostic metric projection semantics; these helpers must stay
  read-only over sampled snapshots and must not send automation commands.
- Preserve Flashback metric projection semantics; this helper should only read
  sampled snapshots and derive deltas/statuses, not mutate playback/export
  state.
- Preserve Flashback validation warning thresholds; these warnings feed
  diagnostic-session pass/fail summaries and should stay explainable in result
  text.
- Preserve health policy semantics when moving tolerance logic; warmup filtering
  must still ignore only transient low-severity Flashback startup observations.
- Preserve sampler checkpoint ordering; checkpoint callbacks are allowed to
  observe the sample that was just appended.
- Preserve diagnostic-session background task await order when moving scenario
  startup; interrupted-task warnings are evidence and should keep stable stage
  names.
- Preserve diagnostic-session scenario sampling/completion order when moving
  runner code: sampling live state and sample loop stay in the sampling owner;
  scenario task await, deferred recording-settings await, rejected-export
  handling, PresentMon await, and fault drain stay in the completion owner.
  Their sequence and stage names are evidence and must remain stable.
- Preserve diagnostic-session cleanup stage/action names when moving cleanup
  mutations; downstream result text and failure reports use those names as
  evidence.
- Preserve result text compatibility when refactoring diagnostic-session
  formatting; ssctl and MCP both flow through `DiagnosticSessionRunner.Format`.
- Preserve pipe error-code semantics when refactoring diagnostic-session retry:
  `pipe-access-denied` is permanent, while connect failed/timeout are retried.
- Add new diagnostic-session scenario names and requirement/query helpers in
  `tools/DiagnosticSession/DiagnosticSessionScenarioCatalog.cs` only when a new entry shape
  needs them, plus export verification metadata and plan metadata in
  `tools/DiagnosticSession/DiagnosticSessionScenarioCatalog.cs` before wiring scenario
  behavior into `DiagnosticSessionRunner`. Preserve the final order there.
- Keep diagnostic-session grouped policy derivation in
  `DiagnosticSessionScenarioPlan` inside
  `tools/DiagnosticSession/DiagnosticSessionScenarioCatalog.cs`; the runner should consume
  named properties instead of comparing normalized scenario strings directly.
