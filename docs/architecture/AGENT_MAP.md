# Sussudio Agent Map

This map links each subsystem to its live source owners and key runtime
invariants. Update it in the same commit whenever you move or split a
responsibility.

- Automation wire protocol: [AUTOMATION_CONTRACTS.md](AUTOMATION_CONTRACTS.md)
- Performance telemetry and agent senses: [performance-telemetry.md](performance-telemetry.md)

## Dependency direction

High-level service dependencies flow in one direction:

```text
Automation -> Capture -> Flashback
```

`Capture` owns integration with concrete video and audio producers. `Audio`,
`Telemetry`, `Preview`, `Recording`, `Gpu`, `NativeXu`, `Performance`, `Runtime`,
and `Contracts` are lower-level services: they may depend on `Runtime` or each
other where noted, but must not depend on `Capture`, `Flashback`, or
`Automation`. `Performance` is ambient and process-wide — hot paths call into it,
and it depends only on `Runtime` and `Logger`.

## Major runtime families

These four multi-file families have deliberate splits. Do not merge or further
split them just to move file counts.

| Family | Files | Deliberate split |
| --- | --- | --- |
| `CaptureService` | `CaptureService.cs`, `.PreviewLifecycle.cs`, `.RecordingLifecycle.cs`, `.Flashback.cs`, `.HealthSnapshots.cs`, `.RuntimeSnapshots.cs` | Root transition serialization/state, preview lifecycle, recording lifecycle, Flashback orchestration, health snapshots, and runtime snapshots. |
| `AutomationDiagnosticsHub` | `AutomationDiagnosticsHub.cs`, `.Snapshots.cs`, `.SnapshotProjection.cs`, `.Evaluation.cs`, `.FlashbackEvaluation.cs`, `HubProcessCounters.cs` | Polling/timeline loop, refresh/alerts/verification, 18-input snapshot projection initializer, realtime evaluation, Flashback evaluation, and kernel32 process counters. |
| `FlashbackPlaybackController` | `FlashbackPlaybackController.cs`, `.ThreadCommands.cs`, `.PlaybackFrames.cs`, `FlashbackPlaybackCommandMailbox.cs` | Public admission/state/audio/markers, playback-thread command execution, frame decode/pacing, and per-generation bounded command mailbox. |
| `D3D11PreviewRenderer` | `D3D11PreviewRenderer.cs`, `.RenderPasses.cs`, `.Resources.cs`, `.GpuTiming.cs` | Facade/thread/queue/metrics, render passes and screenshot staging, D3D/swap-chain/shader lifetime, and GPU timestamp queries. |

## App shell and runtime

| Area | Owners | Role |
| --- | --- | --- |
| Entry point & admission | `Sussudio/Program.cs`, `Sussudio/Services/Runtime/AppProcessStartup.cs`, `Sussudio/App.xaml.cs` | Private native FFmpeg probe routing, single-instance admission before shared logging starts, deferred Windows App SDK init, WinUI startup, and unhandled-exception / emergency recording finalization. |
| Build workflow | `Sussudio/Sussudio.csproj`, `Sussudio/Sussudio.Build.targets` | Project metadata, publish/staging policy, and deferred Windows App SDK bootstrapper targets. |
| Paths & logging | `Sussudio/AppRuntime.cs`, `Sussudio/Services/Runtime/LogWriterBatch.cs` | Repo/temp/log paths (`RuntimePaths`), explicit idempotent `Logger.Initialize(logRoot)`, bounded async log writer, rotation, fatal breadcrumbs, and feeding the in-memory log tap. |
| FFmpeg runtime | `Sussudio/Services/Runtime/FfmpegRuntimeLocator.cs`, `NativeFfmpegCapabilityProbe.cs` | Locating bundled/system FFmpeg DLLs, bounded child-process NVENC/split-encode capability probes, native init, and rate-limited error-level FFmpeg log callback. |
| Settings & helpers | `Sussudio/Services/Runtime/SettingsService.cs`, `RuntimeHelpers.cs` | Persisted JSON settings, MMCSS thread registration, `PrecisionWaiter` (high-resolution waitable timer), `ProcessSupervisor`, and ring-buffer helpers. |
| UI surface & copy | `Sussudio/AppSurface.cs`, `Sussudio/Models/StatusMessages.cs`, `Sussudio/Themes/AppResources.xaml`, `Sussudio/SplashPhrases.md` | XAML converters/formatters, footer status wording and notice-banner sentences (`StatusMessages`), dark-acrylic `NoticeBannerStyle` (`NoticeStack`), and splash loading phrases. |
| Shared app interfaces | `Sussudio/Services/Contracts/ServiceContracts.cs`, `ISourceSignalTelemetryProvider.cs` | Internal video/audio/recording/preview/telemetry interfaces and `PooledVideoFrame` NV12/P010 sizing math. Distinct from `Sussudio.Automation.Contracts`. |
| Domain models | `Sussudio/Models/{Audio,Automation,Capture,Flashback,Recording}/` | Leaf DTOs, `AutomationSnapshot`, `CaptureModels`, `RecordingModels`, `FlashbackModels`, `DeviceAudioModeParser`, and `RecordingSettingsSelection`. |

## Capture runtime

Primary folder: `Sussudio/Services/Capture/`

| Area | Owners | Role |
| --- | --- | --- |
| Session coordinator | `CaptureSessionCoordinator.cs` | Serialized worker queue for lifecycle, audio, and Flashback mutations; command coalescing and drain/dispose lifecycle. |
| Service root & cleanup | `CaptureService.cs` | Transition lock, `CaptureSessionTransitionPolicy` enforcement, active resource holders (`PreviewAudioGraphResources`, `CaptureRecordingBackendResources`, `CaptureVideoPipelineResources`), cleanup barrier awaiting renderer handoff, retained-cleanup retry, and fatal failure handling. |
| Preview lifecycle | `CaptureService.PreviewLifecycle.cs` | Video preview start/stop/reuse, fresh UVC startup and rollback, WASAPI program/mic audio monitoring, and live audio input switching. |
| Recording lifecycle | `CaptureService.RecordingLifecycle.cs` | Standard LibAv recording start/stop/finalization, emergency stop, rollback, `RecordingIntegritySummary`, and post-recording Flashback restore. |
| Flashback integration | `CaptureService.Flashback.cs`, `FlashbackBackendResources.cs` | Flashback enable/disable/restart/buffer-cycle transitions, recording boundary fences, export entry points, and backend resource/artifact cleanup under the shared export semaphore. |
| Snapshots & telemetry | `CaptureService.HealthSnapshots.cs`, `CaptureService.RuntimeSnapshots.cs` | Read-only health/runtime snapshot assembly, `HdrOutputPolicy`, delivered-cadence FPS rational preservation, A/V drift sampling, and NativeXU source-telemetry polling (every fourth 500 ms tick). |
| Device discovery | `DeviceService.cs`, `MfDeviceEnumerator.cs`, `MfInterop.cs` | MTA capture/audio device enumeration, format probing and disk cache, endpoint matching, NativeXU interface path lookup, and Media Foundation ABI helpers. |
| Source reader & fan-out | `MfSourceReaderVideoCapture.cs`, `MfReadLoopTelemetry.cs`, `UnifiedVideoCapture.cs` | Non-blocking Media Foundation read loop, D3D/CPU fan-out (preview submitted first, visual scan last), `FrameLedger`, and MJPEG decode routing (parallel CPU decode above 60 fps by default). |
| MJPEG & cadence | `Mjpeg/ParallelMjpegDecodePipeline.cs`, `Mjpeg/FrameFingerprintCadenceTracker.cs`, `MjpegPreviewJitterBuffer.cs`, `CaptureCadenceTrackers.cs` | Bounded compressed-frame queue, CPU MJPEG worker pool, ordered emit, source-packet hash cadence, adaptive preview jitter buffer, and luma visual-cadence tracking. |

**Invariants**

- Starting or stopping recording must not restart live preview unless a transition explicitly requires it.
- Lifecycle legality lives in `CaptureSessionTransitionPolicy`, never ad hoc boolean checks.
- Source-reader fan-out callbacks must stay non-blocking.
- Failed cleanup retains resources and blocks new admissions until retried or cleared by stop/initialize.

## Preview rendering

Primary folder: `Sussudio/Services/Preview/`

| Area | Owners | Role |
| --- | --- | --- |
| Renderer core | `D3D11PreviewRenderer.cs` | Public facade, render thread, waitable swap-chain pacing (default on; timeout derived from measured refresh), SwapChainPanel bind/unbind ordering, pending-frame queue, and cadence/latency/DXGI stats. |
| Render passes & capture | `D3D11PreviewRenderer.RenderPasses.cs`, `PreviewScreenshotCapture.cs` | VideoProcessor, NV12 shader, and HDR shader passes; viewport/letterboxing; GPU readback and BMP/16-bit PNG frame capture. |
| Resources & devices | `D3D11PreviewRenderer.Resources.cs`, `PreviewInputViewCache.cs`, `PreviewOutputSizePolicy.cs` | Shared vs. owned D3D11 device setup (no-op when pointer unchanged), swap-chain/HDR probing, process-cached HLSL bytecode, device-lost recovery (`DEVICE_REMOVED`/`RESET`/`HUNG`/`DRIVER_INTERNAL_ERROR`), and 32-entry LRU input-view cache. |
| GPU timing & cadence | `D3D11PreviewRenderer.GpuTiming.cs`, `D3D11TimestampQueries.cs`, `PreviewRefreshCadencePolicy.cs`, `PreviewFrameTimeHistory.cs` | Demand-gated D3D11 timestamp queries (`preview.gpu_render`), DXGI refresh-slip cadence policy (distinguishing normal repeat refreshes from missed source frames), and bounded 10-second QPC frame-time history. |

**Invariants**

- Unbind the swap chain from `SwapChainPanel` on the UI thread before joining and tearing down D3D resources.
- Clear `PreviewInputViewCache` before releasing the video processor on resize, reset, or shutdown.
- Never block the render thread waiting for GPU timestamp queries.

## Recording

Primary folder: `Sussudio/Services/Recording/`

| Area | Owners | Role |
| --- | --- | --- |
| Encoder | `LibAvEncoder.cs`, `LibAvEncoder.VideoFrames.cs`, `LibAvEncoder.Audio.cs`, `EncoderPerfMetrics.cs` | FFmpeg/libav NVENC lifecycle, D3D11 hardware-frame texture pool, HDR10 mastering metadata, dual AAC audio streams, optional Flashback audio-clock PTS lock (`LockVideoPtsToAudioClock`), segment rotation, and `VideoKeyframeWritten` index callbacks. |
| Recording sink | `LibAvRecordingSink.cs` | Bounded CPU/GPU video and audio queues, MMCSS-registered `AboveNormal` encode loop, interlocked wakeup gate, and drain/stop lifecycle. |
| Artifacts & recovery | `RecordingArtifactManager.cs`, `RecordingFailureCodes.cs` | Temp/final file naming, write-ahead active-recording journal, LocalApplicationData recovery mirror (`SUSSUDIO_RECOVERY_DIRECTORY`), and recording failure-code constants. |
| Verification | `Verification/RecordingVerifier.cs`, `Verification/InProcessRecordingStructureVerifier.cs` | External `ffprobe` strict verification (codec, dimensions, cadence, HDR colorimetry) and in-process libav structural packet/metadata verification. |

**Invariants**

- Never silently fall back from requested HDR10/P010 or selected NVENC codecs/presets.
- Recording timestamps stay un-locked by default; audio-clock video PTS locking is enabled only for Flashback segments.

## Flashback

Primary folder: `Sussudio/Services/Flashback/`

| Area | Owners | Role |
| --- | --- | --- |
| Buffer & cache | `FlashbackBufferManager.cs`, `FlashbackStartupCacheCleanup.cs` | Active and completed MPEG-TS/fMP4 segments, retention window, disk-budget/eviction policy, recovery-preserve markers, writer-side keyframe byte index, stream hints, and startup stale-session cleanup. |
| Encoder sink | `FlashbackEncoderSink.cs` | Rolling background encoder sink, force-rotate request state machine, recording PTS boundary tracking, and keyframe index publication. |
| Decoder | `FlashbackDecoder.cs` | D3D11VA/software decode, hinted fast opens, keyframe-indexed byte seeks (`AVSEEK_FLAG_BYTE`) with timestamp fallback, keyframe-only scrub decode, and demux-only audio prebuffering with video packet stashing. |
| Playback control | `FlashbackPlaybackController.cs`, `.ThreadCommands.cs`, `.PlaybackFrames.cs`, `FlashbackPlaybackCommandMailbox.cs` | Warm-decoder lifecycle, instant pause-from-live, live-restore ordering (preview first, audio second, cleanup last), bounded GPU read-ahead, audio-master clock pacing (`PrecisionWaiter`), in/out markers, and seek/scrub/nudge coalescing. |
| Export | `FlashbackExporter.cs`, `FlashbackExportPlanner.cs`, `FlashbackExportOutputTransaction.cs`, `FlashbackExportFailureCodes.cs`, `FlashbackExportState.cs` | Pure post-eviction range planning, stream-copy remux with MP4 edit lists, temp-file reservation, and no-replace publication (`force` payload flag is compatibility-only and never overwrites). |

**Invariants**

- Disabling Flashback hides and locks out the timeline.
- Scrub frames must never contaminate live or continuous-playback cadence metrics.
- Exports never overwrite existing destination files.

## Audio, GPU, and hardware telemetry

| Area | Owners | Role |
| --- | --- | --- |
| WASAPI capture & render | `Sussudio/Services/Audio/WasapiAudioCapture.cs`, `WasapiAudioPlayback.cs`, `WasapiComInterop.cs`, `WasapiProcessLoopbackInterop.cs`, `WasapiWorkerQuarantine.cs` | Shared-mode `IAudioClient3` (minimum period with fallback), MMCSS "Pro Audio" workers, volume ramps, `AudioMonitorTap` capture hook, process loopback activation, and late-exiting worker quarantine. |
| Native XU & device audio | `Sussudio/Services/NativeXu/KsExtensionUnitNative.cs`, `Sussudio/Services/Audio/NativeXuAudioControlService.cs`, `Sussudio/Services/Telemetry/NativeXuAtCommandProvider.cs`, `NativeXuAtProtocol.cs` | Kernel Streaming XU transport for Elgato 4K X, HDMI/Analog input switching and analog gain writes, AT-command source-signal telemetry, and change-only AT/topology logging. |
| GPU & interop | `Sussudio/Services/Gpu/SharedD3DDeviceManager.cs`, `NvmlMonitor.cs`, `NvmlDemandSensor.cs`, `FfmpegD3D11Ownership.cs`, `Sussudio/Services/Interop/ComObjectReleaser.cs` | Capture-owned D3D11/MF shared device lifetime and COM handoff (`ILiveVideoSource`), demand-gated NVML polling (stats dock or telemetry sensors), atomic D3D11 device/context ownership transfer to FFmpeg, and shared COM safe-release helpers. |

## Automation, telemetry, and agent senses

| Area | Owners | Role |
| --- | --- | --- |
| Shared wire contracts | `Sussudio.Automation.Contracts/AutomationCommandCatalog.cs`, `AutomationPipeProtocol.cs` | Single source of truth for numeric command IDs, manifest revision, payload keys, path policy, pipe transport, and security descriptors. Never move these into `tools/Common/`. |
| Pipe server & dispatcher | `Sussudio/Services/Automation/NamedPipeAutomationServer.cs`, `AutomationCommandDispatcher.cs` (+ `.PerfTelemetry.cs`, `.AudioProbe.cs`, `.UiAutomation.cs`), `AutomationErrorCodes.cs`, `IAutomationViewModel.cs` | Bounded 4-worker named-pipe server, auth/revision/readiness gating, port-typed command routing, and error-code constants. |
| Diagnostics hub | `Sussudio/Services/Automation/AutomationDiagnosticsHub*.cs`, `HubProcessCounters.cs`, `PreviewPacingSlowStageClassifier.cs` | 500 ms polling loop, 2-minute performance timeline, 18-input `BuildAutomationSnapshot` initializer, alerts, auto-verification, and slow-stage pacing classification. |
| Performance telemetry | `Sussudio/Services/Performance/` (`PerfHistogram`, `PerfMetrics`, `PerfWindows`, `FrameTrace*`, `TuningKnob*`, `PerfExperimentLease`, `HotThreads`, `IngressClockClassifier`, `PerfIngressSamples`, `TelemetrySensors`, `UiResponsivenessProbe`, `GpuEngineSensor`, `GpuMemorySensor`, `GpuTimestampRing`, `ProcessSensors`, `LogTap*`, `PerfReportBuilder`) | Lock-free histograms/counters, named measurement windows, Chrome Trace flight recorder, runtime `SUSSUDIO_*` knob catalog/store, experiment lease, demand-gated sensors, and 4,096-line log tap. See [performance-telemetry.md](performance-telemetry.md). |
| Agent senses (ears & fingers) | `Sussudio/Services/Performance/AudioOutputProbe*.cs`, `AudioSignalAnalysis.cs`, `AudioLatencyAnalysis.cs`, `AudioMonitorTap.cs`, `AudioWavWriter.cs`; `Sussudio/Controllers/Window/UiAutomationBridge.cs`, `UiElementReader.cs`; `Sussudio/Models/Automation/UiAutomationModels.cs`; `Sussudio/Services/Automation/Ui*.cs` (`UiTreeLimits`, `UiTargetResolver`, `UiActionPlanner`, etc.) | Process-loopback audio analysis and capture-to-mixer latency (`CaptureAudioOutput`), plus live WinUI visual tree inspection, traversal limits/settle timing, and automation-peer control (`GetUiTree`, `InvokeUiElement`). |

## UI shell and presentation

`MainWindow.xaml.cs` is the single WinUI composition root and XAML event
adapter. Feature logic lives in focused controllers under
`Sussudio/Controllers/` and in `Sussudio/ViewModels/`.

| Area | Owners | Role |
| --- | --- | --- |
| Shell & window | `Sussudio/MainWindow.xaml`, `MainWindow.xaml.cs`, `Controllers/Shell/ShellChromeController.cs`, `Controllers/Window/WindowControllers.cs`, `Controllers/Dispatch/UiDispatchControllers.cs`, `Controllers/FullScreen/FullScreenController.cs`, `Controllers/Launch/LaunchFlowController.cs`, `Controllers/Screenshot/{ScreenshotControllers,WindowScreenshotNativeCapture}.cs` | XAML wiring, responsive control-bar layout (900 px label threshold / 700 px capture-settings breakpoint), title/status strip, native window bootstrap, automation host lifecycle, close/recording-stop protection, UI dispatch, fullscreen transitions, launch/splash flow, and native PrintWindow/preview screenshots. |
| Preview & stats UI | `Controllers/Preview/PreviewLifecycleControllers.cs`, `Controllers/Preview/Renderer/PreviewRendererHostController.cs`, `PreviewRuntimeSnapshotControllers.cs`, `Controllers/Preview/Startup/PreviewStartupControllers.cs`, `Controllers/Stats/{StatsOverlayCompositionController,StatsUiSampler,StatsDockMotionController,FrameTimeGraphController,FrameTimeGraphGeometry}.cs`, `Sussudio/StatsWindow.xaml.cs` | Preview surface/transitions, hosted renderer lifecycle, single-hop preview runtime snapshots, startup watchdog, shared 250/500 ms stats sampler, compositor dock motion, and 60+ Hz native Composition frame-time graphs. |
| Capture, audio, recording & Flashback UI | `Controllers/Audio/AudioControlBindingController.cs`, `Controllers/Capture/CaptureBindingControllers.cs`, `Controllers/Recording/RecordingControlsControllers.cs`, `Controllers/Flashback/FlashbackUiControllers.cs` | Audio/mic controls and level meters, capture-option comboboxes and tooltips, recording button chrome/lockout/output-folder picker, and Flashback timeline, scrubbing (8 ms Stopwatch throttle with trailing flush), markers, and export progress. |
| ViewModels | `Sussudio/ViewModels/MainViewModel.cs`, `MainViewModel.AudioState.cs`, `MainViewModel.FlashbackState.cs`, `ViewModelBuilders.cs`, `ViewModelSelectionPolicies.cs`, `FrameRateTimingPolicy.Match.cs`, `StatsPresentationBuilder.cs`; `Controllers/ViewModel/*.cs` | Root manual-binding facade, audio and Flashback state partials, pure DTO builders and capture-option selection policies, stats formatting, and graph-wired ViewModel controllers (device refresh/probes, lifecycle/reinit, recording settings, automation settings, and audio volume ramps). |

**Invariants**

- Preserve XAML `AutomationProperties.AutomationId` values and manual `PropertyChanged` binding names.
- Callbacks for controllers constructed later in `MainWindow` must use invocation-time lambdas, not early method-group captures.
- Add new footer status copy to `Sussudio/Models/StatusMessages.cs` and new warning banners to `NoticeStack` using `NoticeBannerStyle`.

## Tooling, scripts, and tests

See [tools/README.md](../../tools/README.md) for all nine C# tool projects, the
`RtkIoShim` C++ build, and operational scripts.

| Area | Owners | Role |
| --- | --- | --- |
| Automation CLI & MCP | `tools/ssctl/`, `tools/McpServer/`, `tools/AutomationClient/`, `tools/send-automation-command.ps1` | Operator CLI (`ssctl`), MCP server bridge, low-level pipe client, and PowerShell wrapper. Fixed commands use typed `AutomationCommandKind` overloads. |
| Shared tool source | `tools/Common/` (`AutomationSnapshotFormatter.cs`, `PresentMon/`, `Performance/`), `tools/DiagnosticSession/` | Compiled into both `ssctl` and `McpServer` via `Compile Include` globs — rebuild both after edits. Includes offline trace analysis (`FrameTraceAnalyzer`, `FrameTraceReader`, `FrameTraceEventParser`, `FrameTraceCapture`), knob A/B runner (`PerfExperimentRunner`, `PerfExperimentPreflight`, `PerfExperimentLeaseClient`, `PerfExperimentSession`), PresentMon wrapper, and diagnostic scenarios. |
| Hardware probes & labs | `tools/{CoreAudioEndpointProbe,EgavdsAudioProbe,KsAudioNodeProbe,NativeXuAudioProbe,HdrLab,RtkIoShim}/` | Audio/XU/KS/HDR diagnostic probes. `NativeXuAudioProbe` links production capture/XU sources directly. |
| Validation & perf scripts | `scripts/validate.ps1`, `scripts/architecture/Report-DeadSurface.ps1`, `scripts/performance/*.ps1`, `tools/reliability-gates.ps1`, `tools/package-github-release.ps1` | Single-entry validation, dead-surface audit, live telemetry/sense/recovery checks, release gating, and signed ZIP packaging. |
| Test suite | `tests/Sussudio.Tests/` | xUnit regression suite + `HarnessCore.cs` assembly-load smoke check. See [tests/Sussudio.Tests/MIGRATION.md](../../tests/Sussudio.Tests/MIGRATION.md). |

## Environment variables

All runtime-tunable `SUSSUDIO_*` knobs (defaults, ranges, apply scopes, and
owners) are cataloged in `Sussudio/Services/Performance/TuningKnobCatalog.cs`
and queryable live via `ssctl knobs`.

Key operator and fault-injection variables not settable through `SetTuningKnob`:

| Variable | Owner | Purpose |
| --- | --- | --- |
| `SUSSUDIO_AUTOMATION_PIPE` | `AutomationPipeProtocol.cs` | Overrides the default `SussudioAutomation` named pipe. |
| `SUSSUDIO_AUTOMATION_TOKEN` | `NamedPipeAutomationServer.cs` | Shared secret required on all automation requests when set. |
| `SUSSUDIO_LOG_ROOT` | `AppRuntime.cs` | Redirects log output directory at startup. |
| `SUSSUDIO_RECOVERY_DIRECTORY` | `RecordingArtifactManager.cs` | Redirects the LocalApplicationData recording recovery mirror (used by isolated tests). |
| `SUSSUDIO_CAPTURE_FAULT_PREVIEW_START_FAILURES` | `CaptureService.PreviewLifecycle.cs` | Live-test fault injection: fails the first N video preview starts (`Test-PreviewStartFailureResolution.ps1`). |
| `SUSSUDIO_CAPTURE_FAULT_PRE_CLEANUP_FAILURES` | `CaptureService.cs` | Live-test fault injection: fails the first N pre-cleanup renderer handoffs (`Test-CaptureLateCleanupRecovery.ps1`). |
| `SUSSUDIO_CAPTURE_FAULT_PREVIEW_INSTALL_FAILURES` | `CaptureService.PreviewLifecycle.cs` | Live-test fault injection: fails fresh preview starts before pipeline install (`Test-CaptureLateCleanupRecovery.ps1`). |
| `SUSSUDIO_CAPTURE_FAULT_PREVIEW_FLASHBACK_FAILURES` | `CaptureService.PreviewLifecycle.cs` | Live-test fault injection: fails fresh preview starts after audio startup (`Test-CaptureLateCleanupRecovery.ps1`). |
| `SUSSUDIO_PREVIEW_FAULT_WEDGE_RENDERER_START` | `PreviewRendererHostController.cs` | Live-test fault injection: holds a preview render thread for 30 s (`Test-PreviewRendererWedgeRecovery.ps1`). |

## Evaluated and rejected performance ideas

Do not re-propose these without fresh per-frame or lock-contention measurements:

- **NVDEC MJPEG (`mjpeg_cuvid`):** Offline throughput showed no capacity advantage over the parallel CPU workers and adds CUDA/D3D11 interop complexity; revisit only with measured per-frame latency wins.
- **`libjpeg-turbo`:** Matches FFmpeg on entropy-bound YUV decode (~16 ms at 4K); do not add a native dependency without a direct benchmark beating FFmpeg + NV12 pack.
- **NVENC `delay=0` on standard recording:** Serializes `avcodec_send_frame` and risks falling behind real time at 4K120 p6/p7.
- **Separate D3D11 device for the encoder:** Still requires an immediate-context copy; revisit only if copy-duration histograms show lock contention.
- **Exclusive-mode WASAPI:** Locks out vendor capture software and other apps on the user's audio output.
