# Performance Telemetry and Agent Instrumentation

This document specifies Sussudio's performance telemetry core, demand-driven
sensors, runtime tuning knobs, agent senses (audio probe and UI automation),
automation wire contracts, and usage playbooks.

Section numbers are referenced directly from source and test comments — keep
them stable when updating this document.

## 1. Pre-overhaul audit (context)

Before the October 2026 telemetry overhaul (measured on 4K59.94 SDR NV12 from an
Elgato 4K X, RTX 4090, Ryzen 9 7950X, Debug build), instrumentation relied on
ad hoc fixed-size `double[]` rings copied and sorted on every 500 ms diagnostics
poll.

### 1.1 Legacy limitations

- **No interval histograms:** Fixed rings could not be subtracted to measure an
  arbitrary time window `[t0, t1]`.
- **Inconsistent windows:** Ring lengths varied by subsystem (100 to 4,096
  samples), and some trackers mixed cumulative and windowed counters.
- **No system or GPU timing:** No per-thread CPU, GPU timestamp queries, PDH GPU
  engine utilization, VRAM budgets, GC pause tracking, or UI dispatcher latency.
- **Static environment knobs:** ~50 `SUSSUDIO_*` variables required an app
  relaunch to change, preventing automated A/B experiments.

### 1.2 Key defects resolved by this overhaul

| ID | Defect | Resolution |
| --- | --- | --- |
| D1 | Slow-stage classifier required 30 s of samples, but cadence rings only held 20 s. | Lowered `MinSampleDurationMs` and `get_frame_pacing_verdict` default to 15 s. |
| D2–D7 | Incomplete frame ledger, missing ingress lag, coarse `TickCount64` audio/queue timing, unexported NVML/mux/cache stats, and misleading legacy counters. | Replaced with lock-free QPC histograms, frame tracing, ingress clock classification, and demand-gated sensors (Section 2). |
| D8 | PresentMon required admin or Performance Log Users rights. | Added in-app DXGI frame statistics and DWM composition classification (Section 2.8.5). |
| D9 | Diagnostics hub refresh cost 22.4 ms (p50) and 324 KB per 500 ms tick. | Reduced to ~1.8–3.5 ms and ~77 KB per tick (Section 2.11). |
| D10, D14 | Control and timeline responses embedded a ~120 KB automation snapshot by default. | Telemetry, sense, and timeline responses omit the embedded snapshot. |
| D12 | Agents had no generic way to inspect or click arbitrary UI controls or verify rendered audio. | Added `CaptureAudioOutput`, `GetUiTree`, and `InvokeUiElement` (Sections 2.9–2.10). |
| D13 | DWM composed-frame rate (~0.06 fps under independent flip) looked like a stalled display. | Added swap-chain DXGI `Display` stats and `Dwm.CompositionPath` classification (Section 2.8.5). |
| D15 | On-demand snapshot reads appended to the timeline and reset "recent" counter baselines. | Only the 500 ms poll tick appends to the timeline and advances baselines. |
| D16 | Raw DXGI missed-refresh counts treated normal slower-source repeats (e.g., 60 fps on 120 Hz) as misses. | Added cadence-adjusted missed-refresh counts while keeping raw fields intact (Section 2.8.7). |

### 1.3 Capabilities added

- Lock-free log-linear histograms with delta measurement windows (`PerfWindow`).
- Per-frame, cross-stage Chrome Trace flight recorder (`FrameTrace`) and offline analyzer.
- Demand-gated UI probe, PDH GPU engine/memory sensor, NVML polling, DXGI VRAM, and D3D11 GPU timestamp queries.
- Process-loopback audio verification and capture-to-mixer latency (`CaptureAudioOutput`).
- Live WinUI visual tree inspection and peer-based invocation (`GetUiTree`, `InvokeUiElement`).
- Runtime `SUSSUDIO_*` tuning knobs with exclusive experiment leases and an automated A/B runner.

## 2. Telemetry core

Owner: `Sussudio/Services/Performance/` (namespace
`Sussudio.Services.Performance`; distinct from `Services/Telemetry`, which owns
capture-card source telemetry). Telemetry is process-wide and ambient like
`Logger`: hot paths record into static owners, and the folder depends only on
`Services/Runtime` and `Logger`.

### 2.1 `PerfHistogram`

Lock-free log-linear histogram over non-negative `long` values (microseconds for
time; bytes, percent, or centi-percent otherwise).

- **Bucketing:** Exact buckets for `0–63`; above 63, each power of two has 32
  sub-buckets (bucket width <= 1/32 of lower bound; midpoint relative error <= 1.6%).
- **Bounds:** `0` to `2^32 - 1`. Negative inputs clamp to `0`; values above the
  top bucket clamp into the top bucket while still updating `max`. Recording never throws.
- **Hot path (`Record`):** Four interlocked operations (`begun`, bucket, `sum`,
  `finished`) plus a CAS only on a new maximum. Zero allocations, no locks, safe
  for concurrent writers.
- **Consistent snapshots (`Snapshot`):** Reads `max` after buckets and before
  `begun`, retrying up to 4 times if a write overlapped. If writes never pause,
  `sum` is clamped to the bucket bounds and `max` is capped to the highest
  non-empty bucket (`MaxApprox = true`). Counts and `max` never decrease.
- **Deltas (`Subtract`):** Per-bucket difference clamped at zero. Delta
  percentiles are exact to bucket precision; delta `max` is the upper bound of
  the highest non-empty delta bucket (clamped to lifetime `max`, `MaxApprox = true`).

### 2.2 `PerfMetrics` catalog

`PerfMetrics.cs` declares every metric statically with a stable dotted wire
name, unit, and description. Names are wire contracts — append only, never rename.

- **Histograms** (`PerfHistogram`): durations (recorded in microseconds, reported in milliseconds), intervals, latencies, utilization, bytes.
- **Counters** (`PerfCounter`, cache-line padded `long`): monotonic event counts.

| Name | Kind | Description |
| --- | --- | --- |
| `capture.ingress_lag` | hist (us) | Read loop `now - MF sample time` (QPC clock domain only; Section 2.6). |
| `capture.readsample_wait` | hist (us) | Time blocked in Media Foundation `ReadSample`. |
| `capture.arrival_interval` | hist (us) | QPC interval between successful reads. |
| `capture.deliver` | hist (us) | `DeliverFrame` fan-out duration on the read thread. |
| `capture.visual_scan` | hist (us) | Luma visual-cadence scan duration. |
| `mjpeg.decode` | hist (us) | Per-frame CPU MJPEG decode time on a worker. |
| `mjpeg.queue_wait` | hist (us) | Compressed enqueue to worker dequeue. |
| `mjpeg.pipeline` | hist (us) | Arrival to strict-order emit. |
| `preview.jitter_residence` | hist (us) | Jitter buffer enqueue to submit. |
| `preview.queue_dwell` | hist (us) | Renderer submit until render pass starts (only frames that pass drop checks). |
| `preview.frame_latency_wait` | hist (us) | Waitable swap-chain wait duration. |
| `preview.input_upload` | hist (us) | Render CPU input-upload stage. |
| `preview.render_submit` | hist (us) | Render CPU submit stage. |
| `preview.present_call` | hist (us) | DXGI `Present` call duration. |
| `preview.render_total` | hist (us) | Total render CPU time per frame. |
| `preview.gpu_render` | hist (us) | GPU pass duration (`Draw` or `VideoProcessorBlt`) from D3D11 timestamp queries. Zero-tick spans go to `preview.gpu_timing_unmeasured`; real spans < 1 us clamp to 1 us (Section 2.8.4). |
| `preview.present_interval` | hist (us) | Present-to-present interval on cadence frames. |
| `preview.pipeline_latency` | hist (us) | Arrival to estimated visible (live frames only). |
| `preview.ingress_to_visible` | hist (us) | MF sample time to estimated visible (QPC domain, live frames only). |
| `recording.queue_dwell` | hist (us) | Video packet enqueue to encode-loop dequeue (CPU and D3D11 lanes). |
| `recording.encode_submit` | hist (us) | `avcodec_send_frame` + receive/drain loop (includes nested `mux_write`). |
| `recording.mux_write` | hist (us) | Video-packet `av_interleaved_write_frame` including I/O. |
| `flashback.queue_dwell` | hist (us) | Same as `recording.queue_dwell`. |
| `flashback.encode_submit` | hist (us) | Same as `recording.encode_submit`. |
| `flashback.mux_write` | hist (us) | Same as `recording.mux_write`. |
| `flashback.segment_rotation` | hist (us) | `RotateSegment` total across all exit paths. |
| `flashback.playback_decode` | hist (us) | Steady-state continuous playback decode per paced iteration (excludes seeks/scrubs/steps). |
| `flashback.playback_present_interval` | hist (us) | Paced present interval during continuous Flashback playback. |
| `audio.capture_interval` | hist (us) | WASAPI capture event interval (HDMI and mic instances combined). |
| `audio.capture_drain` | hist (us) | WASAPI capture packet drain duration. |
| `audio.render_interval` | hist (us) | WASAPI render event interval (baseline resets across pause/resume). |
| `audio.render_queue_ms` | hist (ms) | Monitor queue depth sampled per render event. |
| `ui.dispatcher_latency` | hist (us) | UI responsiveness probe enqueue-to-run wait (Section 2.8.2). |
| `gc.pause` | hist (us) | Runtime GC suspension duration (`EventListener`). |
| `gpu.engine.{3d,video_encode,video_decode,copy,other}` | hist (%) | PDH per-process GPU engine utilization at 1 Hz (recorded in centi-percent, reported in percent; Section 2.8.3). |
| `gpu.nvml.{gpu_util,encoder_util,decoder_util}` | hist (%) | NVML utilization sampled per poll. |
| `telemetry.hub_refresh` | hist (us) | Diagnostics hub snapshot refresh duration. |
| `telemetry.hub_alloc` | hist (bytes) | Process-wide allocated bytes during one hub refresh (upper bound). |
| `automation.command` | hist (us) | Automation command dispatch duration. |
| `preview.drop.<reason>` | counter | Renderer drops by fixed reason code (Section 2.2.1). |
| `preview.jitter_drop.<reason>` | counter | Jitter-buffer drops by reason (skipped missing runs add their length). |
| `preview.jitter_underflow.<reason>` | counter | Jitter-buffer underflows by reason. |
| `capture.read_errors` | counter | Read-loop exceptions. |
| `ui.stall_50ms` | counter | UI dispatcher waits exceeding 50 ms. |
| `preview.gpu_timing_skipped` | counter | Frames skipped by GPU timing (all slots pending, disjoint, or implausible). |
| `preview.gpu_timing_unmeasured` | counter | Zero-tick GPU spans not measurable on the current queue (Section 2.8.4). |
| `preview.ingress_lookup_miss` | counter | Presented QPC-domain frames whose sample time was missing/evicted from `PerfIngressSamples`. |
| `audio.render_underrun` | counter | WASAPI render events with an empty buffer. |

#### 2.2.1 Record sites and reason tables

Every recording site is observation-only: no allocations, no new locks, no
blocking, and a single volatile read when tracing is off.

- **Capture:** `MfSourceReaderVideoCapture.ReadLoop` (via `MfReadLoopTelemetry`),
  `UnifiedVideoCapture.TrackPreviewVisualFrame` (outside tracker locks),
  `ParallelMjpegDecodePipeline`, and `MjpegPreviewJitterBuffer`.
- **Preview:** `D3D11PreviewRenderer` and `.RenderPasses.cs` (`preview.*`), plus
  `D3D11PreviewRenderer.GpuTiming.cs` / `GpuTimestampRing` (`preview.gpu_render`).
  In traces, `preview.input_upload` is anchored at render start and
  `preview.render_submit` ends at `Present` (exact durations, approximate placement).
- **Recording & Flashback:** `LibAvRecordingSink` and `FlashbackEncoderSink`
  (queue dwell via enqueue QPC stamp on packets; segment rotation via `PerfScope`),
  `LibAvEncoder` (encode/mux via injected `EncoderPerfMetrics`), and
  `FlashbackPlaybackController` (continuous playback decode and present cadence).
- **Audio, GPU, Hub, Automation:** `WasapiAudioCapture`, `WasapiAudioPlayback`,
  `NvmlMonitor`, `UiResponsivenessProbe`, `GpuEngineSensor`,
  `AutomationDiagnosticsHub.RefreshSnapshotAsync`, and
  `AutomationCommandDispatcher.ExecuteAsync`.

**Fixed reason tables (`PerfReasons.cs`):** Drop and underflow counters map
open-ended reason strings into fixed enum codes without allocating (unknown,
null, or empty map to `other`; `<x>:stale` maps to `stale`; code `0` means none).
Call sites inside locks pass literal enum codes for a single interlocked add and
emit trace instants after releasing the lock.

- `preview.drop.<reason>`: `renderer-stopped`, `renderer-backlog`,
  `explicit-drain`, `live-preview-suppressed`, `live-preview-resumed`,
  `shared-device-reset`, `stale-generation`, `stale`, `render-skipped`,
  `render-failed`, `stale-before-render`, `renderer-exit`, `renderer-stop`,
  `device-lost`, `other`.
- `preview.jitter_drop.<reason>`: `queue-full`, `late-sequence`,
  `missing-sequence`, `submit-failed`, `hard-deadline`, `soft-deadline`,
  `cleared`, `suppressed`, `other`.
- `preview.jitter_underflow.<reason>`: `empty-queue`, `waiting-for-sequence`,
  `selection-blocked`, `resume-reprime`, `other`.

### 2.3 Measurement windows

`PerfWindows` (`PerfWindowSet.cs`) holds up to 16 named measurement windows.

- `begin` snapshots every histogram, counter, thread CPU total, process CPU/I/O,
  and GC counter. Beginning an existing name restarts it and notes the restart.
- `read` computes the delta without closing the window.
- `end` builds the delta report **while the window is still open** (so sensors
  are still active during report construction), removes the window only if it
  was not restarted concurrently, and then fires `Changed` to release sensor
  demand. If report building throws, the window stays open.
- **Semantics:** Lifetime reports measure from process start. Process and thread
  CPU are expressed as percent of one core over the interval (threads that start
  or exit mid-window divide by their active lifetime; retired threads with zero
  CPU in the interval are omitted). I/O bytes are interval deltas; memory and
  handles are instantaneous. Window reports include only markers added during
  the window.

### 2.4 `FrameTrace` flight recorder

Lock-free ring of 40-byte events (`FrameTraceBuffer.cs`, `FrameTraceRecorder.cs`),
off by default (one volatile read per site when stopped).

- **Event layout:** `{ long Stamp; long Ts; long Dur; long Id; ushort Kind; ushort Arg; int Tid }`
  (`Ts`/`Dur` in QPC ticks; `Arg` carries drop reason code or MJPEG worker index + 1).
- **Lock-free seqlock + ownership:** Writers claim an index via
  `Interlocked.Increment`, claim the slot via CAS (`lastStamp -> -1`), write
  fields, and publish `Stamp = index + 1`. If a preempted writer wraps the ring
  and sees a newer lap, it drops its stale event and increments `abandoned`.
  Readers verify `Stamp == index + 1` before and after copying, skipping torn slots.
- **Ring reuse & generations:** `start` (capacity `2^12`–`2^22`, default `2^18`)
  reuses the existing buffer when capacity matches and no dump is reading,
  bumping a generation counter packed in the head so stale writers cannot
  pollute the new trace.
- **Streaming dump:** `dump` walks the ring in two passes using a single pooled
  1,024-event chunk and flushes `Utf8JsonWriter` roughly every 32 KB, keeping
  allocations to tens of KB even for a 168 MB ring. Cancellation is checked per
  chunk and deletes partial output files. The output is standard Chrome Trace
  Event JSON (`ui.perfetto.dev`, `chrome://tracing`, `ssctl perf trace analyze`),
  with a `sussudio` metadata block (`recorded`, `retained`, `overwritten`,
  `abandoned`, `originQpc`, `qpcFrequency`).
- **Frame identity:** Every frame stage uses the frame's `arrivalTick` (QPC
  taken right after `ReadSample`) as `Id` (Flashback playback uses submit tick;
  non-frame events like GC, UI stalls, hub refresh, and `*.mux_write` use `-1`;
  `automation.command` uses the command kind). `capture.sample_time` records an
  instant at the MF sample time (QPC domain only) for exact ingress-to-visible
  analysis.
- **Thread names:** Populated from `HotThreads.Register`, with a bounded 256-entry
  retired list (`<role> (retired)`) so threads that exit mid-trace remain named.

### 2.5 Runtime tuning knobs

`TuningKnobCatalog.cs` and `TuningKnobStore.cs` catalog all runtime-tunable
`SUSSUDIO_*` variables (type, default, valid range, apply scope, owner file,
description).

- Setting a knob writes the process environment variable so existing consumers
  read it naturally. Launch values are captured on first use; `reset` restores
  them. Changes are never persisted to disk.
- Out-of-range or ill-typed values are rejected (`invalid-request`), never
  clamped. Effective changes log `TUNING_KNOB_SET name= old= new= apply=`;
  no-op sets/resets succeed quietly without logging.
- **Apply scopes:** `live`, `preview-restart`, `recording-start`,
  `flashback-restart`, `pipeline-restart` (e.g., `SUSSUDIO_HDR_OUTPUT_FORCE_OFF`
  rebuilds shared capture format on preview restart with no recording active),
  and `app-restart` (static initializers).
- **Excluded variables:** Security, transport, storage-root, and fault-injection
  variables (`SUSSUDIO_AUTOMATION_TOKEN`, `SUSSUDIO_AUTOMATION_PIPE`,
  `SUSSUDIO_LOG_ROOT`, `SUSSUDIO_RECOVERY_DIRECTORY`, and
  `SUSSUDIO_*_FAULT_*`) cannot be set through automation and appear under
  `Excluded` in `GetTuningKnobs`.
- **Live telemetry knobs:**
  - `SUSSUDIO_DIAGNOSTICS_POLL_MS` (default `500`, range `100–10000`) — hub poll interval.
  - `SUSSUDIO_TELEMETRY_SENSORS` (`auto|on|off`, default `auto`) — demand-driven sensors (Section 2.8.1).
  - `SUSSUDIO_PREVIEW_GPU_TIMING` (`auto|on|off`, default `auto`) — D3D11 GPU timestamp queries (Section 2.8.4).
- **Lease enforcement:** While a perf experiment holds a knob (Section 2.12),
  changes without the matching `lease` ID are rejected with `invalid-state`
  (`Failure = Leased`) and logged as `TUNING_KNOB_REFUSED`.

### 2.6 Ingress clock

`IngressClockClassifier.cs` determines whether Media Foundation sample times
share the Windows QPC clock domain:

- `QpcMath` converts QPC ticks to 100 ns units without overflowing `long` (splitting
  whole seconds and remainder, with saturating `Int128` fallback).
- For the first 120 positive samples of each read loop, `IngressClockClassifier`
  checks `now - sampleTime`. Any offset outside `[0, 2 s)` immediately and
  permanently classifies the run as `relative`; 120 consecutive in-range samples
  classify it as `qpc`. Each restarted capture starts `unknown`.
- Once classified `qpc`, the read loop records `capture.ingress_lag` and inserts
  `(arrivalTick, sampleTimeQpc)` into `PerfIngressSamples` — a cache-line-aligned
  4-way set-associative ledger (256 sets x 4 ways, evicting the oldest arrival
  tick in a set). The renderer looks up `arrivalTick` lock-free to record
  `preview.ingress_to_visible`; misses increment `preview.ingress_lookup_miss`.

### 2.7 Thread CPU

`HotThreads.Register(role)` is called at startup on every dedicated hot thread
(beside MMCSS registration) and disposed on exit. Reports read `GetThreadTimes`
and `QueryThreadCycleTime`, preserving totals of exited threads in a bounded
retired list.

- **Priority formatting:** Standard Win32 priorities use their names (`Normal`,
  `AboveNormal`, etc.); MMCSS-elevated priorities report `mmcss/<n>` (or
  `raw/<n>` if non-standard without MMCSS).
- **Registered roles:** `capture.read`, `mjpeg.worker-<n>`, `mjpeg.emitter`,
  `mjpeg.jitter`, `preview.render`, `recording.encode`, `flashback.encode`,
  `flashback.playback`, `audio.capture`, and `audio.render`.

### 2.8 Sensors

Sensors that run background threads or allocate GPU objects stay off when nobody
is measuring. Every report includes a `Sensors` summary stating active mode,
reason, and per-sensor status.

#### 2.8.1 Demand and the supervisor

`TelemetrySensorSupervisor` (`SensorDemand.cs`) starts and stops `IDemandSensor`
implementations (`UiResponsivenessProbe`, `GpuEngineSensor`, `NvmlDemandSensor`)
in response to `Changed` events from `PerfWindowSet`, `FrameTraceRecorder`, and
`TuningKnobStore` — no background polling timer when idle.

- `SUSSUDIO_TELEMETRY_SENSORS`: `off` forces sensors off, `on` forces them on,
  and `auto` runs them while any perf window is open or a frame trace is active.
- `Sensors.Reason` reports `knob:off`, `knob:on`, `window:<names>`, `trace`, or `idle`.
- `SUSSUDIO_PREVIEW_GPU_TIMING`: `on` and `off` win; `auto` follows sensor
  demand. The render thread checks demand via `CachedDemand` at most once per
  second (one timestamp compare + volatile read per frame).

#### 2.8.2 UI responsiveness

`UiResponsivenessProbe` (`telemetry.ui_probe`) enqueues a single cached no-op on
the UI `DispatcherQueue` every 100 ms. At most one probe is in flight at a time
so a stalled UI thread never accumulates backlog. Completion records
`ui.dispatcher_latency`, increments `ui.stall_50ms` above 50 ms, and emits a
trace span when waits exceed 16 ms.

#### 2.8.3 GPU engines, dedicated memory, and VRAM

- **PDH GPU engines (`GpuEngineSensor`, `telemetry.gpu_engines`):** Samples
  `\GPU Engine(*)\Utilization Percentage` and `\GPU Process Memory(*)\Dedicated Usage`
  at 1 Hz, filtered strictly by `pid_<pid>_`. Values sum per engine type
  (`3d`, `video_encode`, `video_decode`, `copy`, `other`; may exceed 100% across
  multiple engines). Missing/pending ticks record nothing (never 0%); PDH errors
  retry with backoff and report `unavailable`. Each PDH open/read emits a
  `telemetry.gpu_engines` trace span. Stop waits up to 3 s and hands off cleanly
  if a slow PDH call outlives the wait.
- **DXGI VRAM (`GpuMemorySensor`):** Read on demand at report time via
  `IDXGIAdapter3.QueryVideoMemoryInfo` for every DXGI adapter (`Gpu.Adapters`),
  reporting local/non-local budget and usage in bytes and flagging WARP adapters
  with `Software: true`.

#### 2.8.4 GPU render timing

`preview.gpu_render` uses D3D11 timestamp queries (`D3D11TimestampQueries.cs`,
`GpuTimestampRing.cs`, `D3D11PreviewRenderer.GpuTiming.cs`) around the preview
`Draw` (NV12/HDR shader) or `VideoProcessorBlt` (excluding upload, clear, and
`Present`).

- **Non-blocking ring:** 6 slots (cap 8). Results are polled on later frames
  with `DoNotFlush`. Full rings, disjoint clocks, and implausible/stale (> 1 s)
  queries skip and increment `preview.gpu_timing_skipped`.
- **Zero-tick spans:** Identical begin/end GPU timestamps (observed on some
  `VideoProcessorBlt` frames when work executes on a separate hardware video
  queue) are counted in `preview.gpu_timing_unmeasured` rather than recorded as
  0 us. Real spans under 1 us record as 1 us. Per-path counts (`VideoProcessor`,
  `Nv12Shader`, `HdrShader`) are logged on release.
- **Clock and contention:** On a shared capture/preview D3D11 device,
  `preview.gpu_render` is an upper bound under concurrent GPU submissions. Trace
  spans anchor at CPU submit time with the GPU duration and frame `arrivalTick`.
- **Lifecycle:** Disabled on WARP software adapters and when demand is off.
  Queries are released before context teardown on device lost or swap-chain reset.

#### 2.8.5 DWM and display truth

`Dwm.FramesComposedPerSec` measures DWM composition passes, not scan-out rate
(independent flip / hardware overlays bypass DWM and read near 0 fps while
presenting normally).

- **`Display` section:** Uses the preview swap chain's DXGI `PresentCount`,
  `SyncRefreshCount`, and `SyncQPCTime` deltas to report `PresentsPerSec`,
  `VblankPerSec`, and `PresentsPerVblank`. Reports `Available: false` with a
  `Note` on lifetime reports, device resets, or idle preview.
- **`Dwm.CompositionPath`:** Classifies DWM composed rate against
  `Display.PresentsPerSec`: `idle` (< 1 present/s), `bypass` (< 25% composed),
  `composed` (>= 75%), `mixed` (between), or `unknown` (missing data).

#### 2.8.6 Always-on and on-demand readings

- **Process & GC:** `GetProcessTimes`, `GetProcessMemoryInfo`,
  `GetProcessIoCounters`, handle/thread counts, GC generation counts,
  `GC.GetTotalPauseDuration`, and a runtime `EventListener` for `gc.pause`.
- **NVML:** Polling runs only while `StatsDock` or `TelemetrySensors` holds
  demand (`NvmlDemandSensor`), staying parked when idle.
- **Log tap (`LogTapBuffer`):** Retains the last 4,096 log lines plus lifetime
  per-caller and per-tag counts, including logger saturation warnings.
  `NATIVEXU_AT` and `NATIVEXU_TOPOLOGY` log on first sight and on change only
  (plus a 30 s verbose heartbeat) to avoid flooding the tap. `GetLogTail`
  applies case-insensitive `contains` and `exclude` filters before counting
  `maxEntries`.

#### 2.8.7 Missed refreshes against the source cadence

Each DXGI frame-statistics sample produces two missed-refresh counts:

- **Raw (`PreviewD3DFrameStatsMissedRefreshCount`):** `refreshes - presents`
  whenever refreshes exceed presents. Retains its legacy wire meaning, which
  includes normal repeat refreshes when source fps < display Hz.
- **Cadence (`PreviewD3DFrameStatsCadenceMissedRefreshCount`):** Uses
  `PreviewRefreshCadencePolicy` (capture fps vs. measured DXGI refresh rate,
  snapping ratios within 1% of an integer) to count only refreshes beyond
  `ceil(presents * ratio)`. Never exceeds the raw count, and falls back to raw
  when source >= display or rates are unknown.

The slow-stage classifier (`dxgiRecentCadenceMissed`) and `dxgi_refresh_slip`
slow-frame checks use the cadence count; `ssctl` and MCP views show both.

### 2.9 Ears: audio output probe

`CaptureAudioOutput` (command 65) captures this process's rendered audio via
Windows process loopback (`ActivateAudioInterfaceAsync("VAD\Process_Loopback")`,
include-process-tree mode; requires Windows build 20348+ x64) and returns
signal and optional latency analysis.

- **Payload:** `{ seconds?: 0.5..30 (default 5), outputPath?: WriteFile .wav, measureLatency?: bool }`.
  Out-of-range values are rejected, never clamped.
- **Capture thread:** Dedicated above-normal MTA thread
  (`AudioOutputProbe.Capture`), 48 kHz float32 stereo, 50 ms wait slices, max
  256 packets per drain. App audio threads never block or allocate.
- **Statuses:** `captured` is the only success. Failures (`no-audio-rendered`,
  `unsupported-os`, `tap-busy`, `activation-failed`, `initialize-failed`,
  `capture-failed`, `wav-write-failed`) return `command-failed` while keeping
  full `Data` (including `FailureStage` and `FailureHResult`). Digital silence
  always reports `no-audio-rendered`, never a pass.
- **Signal analysis (`Data.Analysis`, 10 ms blocks, -120 dBFS floor):** Per-channel
  RMS/peak, channel balance, silent-block percentage (< -60 dBFS), clipping
  (>= 2 consecutive samples >= 0.999), isolated clicks/DC steps (second-difference
  detector with cooldown), mid-audio dropouts (0.5–100 ms exact-zero runs bounded
  by audio > -50 dBFS), non-finite sample counts, and WASAPI packet flags / max
  timestamp gap. Verdict: `empty`, `silent`, `ok`, or `issues`.
- **Latency (`measureLatency`):** Arms `AudioMonitorTap` (preallocated
  single-writer 48 kHz stereo ring hooked into `WasapiAudioCapture.OfferToMonitorTap`
  for preview-fed capture only; one volatile read when disarmed). Aligns tap and
  loopback packets on a QPC timeline (handling `TIMESTAMP_ERROR` packets
  sample-continuously), cross-correlates 1 ms RMS envelopes over -20 to +1000 ms,
  and refines to sample level within 3 ms when waveforms correlate. Requires
  correlation >= 0.6, secondary peak <= 0.9x primary, >= 200 overlapping bins,
  and both signals > -60 dBFS; otherwise returns `insufficient-signal` or
  `unavailable` rather than guessing. `Latency.Scope` states that this measures
  capture-delivery-to-mixer latency only (excluding device input and endpoint
  output latency).
- **CLI / MCP:** `ssctl audio listen [--seconds N] [--wav PATH] [--latency] [--json]`,
  `listen_audio_output`.

### 2.10 Fingers: UI tree and invoke

`GetUiTree` (66) and `InvokeUiElement` (67) inspect and operate WinUI controls
through their UI Automation peers (`UiAutomationBridge`, `UiElementReader`, and
pure testable planners in `Sussudio/Services/Automation/Ui*.cs`).

- **Tree (`GetUiTree`):** Walks window content plus open popups
  (`VisualTreeHelper.GetOpenPopupsForXamlRoot`) on the UI thread. Reports unique
  paths (e.g., `window/Grid[0]/Button#RecordButton[3]`), type, `x:Name`,
  `AutomationId`, automation name, visible text, effective visibility/enabled
  state with root-cause reasons, DIP bounds, supported patterns, current values,
  list items (up to 50), and `KeyboardAccelerator`s. Passwords are never emitted.
  `interactiveOnly` defaults to `true` (realized `SelectorItem`s report
  `SelectionItem` via their owning selector). Caps: `maxDepth` 1–64 (default 10),
  max 1,500 emitted nodes, max 20,000 visited elements, with explicit `Truncated`
  and `TruncationReason`.
- **Target resolution:** Exact precedence order — tree path -> `x:Name` (exact,
  case-sensitive) -> `AutomationId` (exact, case-sensitive) -> automation name
  (trimmed, case-insensitive) -> visible text (trimmed, case-insensitive). Stops
  at the first level that matches. Prefers visible, enabled, interactive matches;
  remaining ties fail as `ambiguous` with up to 10 exact-path candidates (`force`
  never breaks ambiguity).
- **Actions (`InvokeUiElement`):** `invoke`, `toggle`, `set-value`, `select`,
  `expand`, `collapse`, `focus`, `scroll-into-view` (omitted uses the control's
  natural action). Range values are validated against limits and never clamped;
  read-only controls are rejected.
  - `select` on a list/combo accepts exact trimmed case-insensitive item text or
    `#N` (zero-based index; bare numbers match text). Item text resolves in
    order: `string` -> `ContentControl`/`UIElement` -> `DisplayMemberPath` ->
    realized container text -> `ToString()`. Selection tries item-data peer,
    then container peer, then `Selector.SelectedIndex`, reporting the exact
    route and reason in `Via`.
  - `accelerator` is rejected as unsupported (WinUI cannot programmatically
    raise a `KeyboardAccelerator`); invoke the owning element instead.
- **Execution & errors:** Runs in one UI dispatch, settles 100 ms, and re-reads
  the element state. Rewordable errors (`not-found`, `ambiguous`, `invalid-action`,
  `action-unsupported`, `invalid-value`) return `invalid-request`; live-UI state
  errors (`hidden`, `disabled`, `action-failed`, `window-unavailable`) return
  `command-failed`. Once started on the UI thread, an action finishes its settle
  and re-read rather than reporting cancellation.
- **CLI / MCP:** `ssctl ui tree [--root NAME] [--depth N] [--all] [--json]`,
  `ssctl ui invoke <target> [action] [value] [--force] [--json]`,
  `get_ui_tree`, `invoke_ui_element`.

### 2.11 Hub observer cost

The diagnostics hub runs every 500 ms and cannot simply be paused when no pipe
client is connected — it drives post-recording auto-verification, alert/event
baselines, and the 2-minute performance timeline.

To keep observer overhead low without altering the ~800-field wire contract:

1. `HubProcessCounters` uses `K32GetProcessMemoryInfo` and `GetProcessTimes` on
   the current process handle instead of `Process.Refresh()` (eliminated ~22 ms
   wall time per tick).
2. `RefreshSnapshotCoreAsync` fetches the preview runtime snapshot once per tick
   instead of three times (eliminated two UI-thread hops and ~150 KB/tick).
3. `IntervalCadenceStatistics.Compute` and six renderer metric getters sort in
   pooled `ArrayPool<double>.Shared` scratch outside locks (eliminated ~65 KB/tick).

Combined result at steady 4K60 preview: hub refresh dropped from **22.4 ms (p50)
and 324 KB/tick** to **~2–3.5 ms (p50) and ~77 KB/tick** (process allocation
rate fell from 820 KB/s to ~320 KB/s).

### 2.12 Perf experiment lease

`PerfExperimentLease` (command 68) gives one running A/B experiment exclusive
ownership over the tuning knobs it varies.

- **`acquire`:** Takes a client capability `lease` ID (1–64 chars, never shown
  to other clients), `holder` description (1–200 chars), knob list, and
  `ttlSeconds` (10–600, default 60). Returns each knob's baseline captured under
  the store lock. A second concurrent experiment fails with `invalid-state`
  naming the active holder; same-ID retry renews and preserves the original baseline.
- **`renew` / expiry:** Renews extend the deadline. If a runner crashes or stops
  renewing, the lease expires (checked both by a timer and eagerly on every
  lease/knob command), automatically restoring all leased knobs to baseline and
  logging `PERF_EXPERIMENT_LEASE_EXPIRED`.
- **`release`:** Holder release frees the lease without touching knobs (the
  runner restores them itself). `release` with `force: true` breaks any active
  lease and restores its knobs (`PERF_EXPERIMENT_LEASE_FORCED`).
- **Limits:** Expiry restores knob values only; it does not stop a recording,
  close a window, or restart preview/Flashback on its own.
- **CLI / MCP:** `ssctl perf lease [status|release --force]`, `perf_experiment_lease`.

## 3. Automation commands

Appended in manifest revision 3 after `SetFlashbackGpuDecode = 57`:

| ID | Command | Payload | `ssctl` | MCP |
| --- | --- | --- | --- | --- |
| 58 | `GetPerfReport` | `{ window?, filter?, includeIdle? }` | `perf report` | `get_perf_report` |
| 59 | `PerfWindow` | `{ action: begin\|read\|end\|cancel\|list, name? }` | `perf window ...` | `perf_window` |
| 60 | `AddPerfMarker` | `{ text }` | `perf mark <text>` | `add_perf_marker` |
| 61 | `FrameTrace` | `{ action: start\|stop\|status\|dump, capacity?, outputPath? }` | `perf trace ...` | `frame_trace` |
| 62 | `GetTuningKnobs` | `{ filter? }` | `knobs` | `get_tuning_knobs` |
| 63 | `SetTuningKnob` | `{ name, value?, reset?, lease? }` | `knob set\|reset` | `set_tuning_knob` |
| 64 | `GetLogTail` | `{ maxEntries?, contains?, exclude? }` | `log tail` | `get_log_tail` |
| 65 | `CaptureAudioOutput` | `{ seconds?, outputPath?, measureLatency? }` | `audio listen` | `listen_audio_output` |
| 66 | `GetUiTree` | `{ root?, maxDepth?, interactiveOnly? }` | `ui tree` | `get_ui_tree` |
| 67 | `InvokeUiElement` | `{ target, action?, value?, force? }` | `ui invoke` | `invoke_ui_element` |
| 68 | `PerfExperimentLease` | `{ action: status\|acquire\|renew\|release, lease?, holder?, knobs?, ttlSeconds?, force? }` | `perf lease [status\|release --force]` | `perf_experiment_lease` |

Tool-only surfaces (no app command): `ssctl perf trace analyze <file>`,
`ssctl perf experiment <spec.json>`, MCP `analyze_frame_trace`, and
`run_perf_experiment`.

All 11 commands are ready-independent and omit the embedded automation snapshot.
Commands 65–68 preserve structured `Data` on failure so agents can inspect
candidates, audio analysis, or active lease holders.

### 3.1 Perf report shape

```json
{
  "Window": "baseline",
  "Since": "process-start|window",
  "StartedUtc": "2026-10-14T20:00:00.0000000Z",
  "GeneratedUtc": "2026-10-14T20:00:30.0120000Z",
  "DurationMs": 30012.4,
  "Metrics": [
    {
      "Name": "preview.present_interval", "Unit": "ms", "Count": 1799,
      "RatePerSec": 59.94, "Mean": 16.68, "P50": 16.67, "P90": 16.9,
      "P99": 18.2, "P999": 21.0, "Max": 21.3, "MaxApprox": true
    }
  ],
  "Counters": [
    { "Name": "preview.drop.stale-before-render", "Delta": 2, "RatePerSec": 0.07 }
  ],
  "Threads": [
    {
      "Role": "preview.render", "ThreadId": 1234, "CpuPercent": 6.1,
      "Cycles": 123456789, "Priority": "AboveNormal", "Mmcss": true, "Alive": true
    }
  ],
  "Process": {
    "CpuPercentOfOneCore": 18.2, "PrivateBytes": 0, "WorkingSetBytes": 0,
    "IoReadBytes": 0, "IoWriteBytes": 0, "Handles": 0, "Threads": 0
  },
  "Gc": { "Gen0": 0, "Gen1": 0, "Gen2": 0, "PauseMs": 0.0, "AllocatedBytes": 0 },
  "Gpu": {
    "Engines": [ { "Type": "VideoEncode", "MeanPercent": 31.0, "P95Percent": 35.0 } ],
    "DedicatedBytes": 412356608,
    "Adapters": [
      {
        "Name": "<adapter>", "Luid": "0x00000000_0x0000F5A2", "Software": false,
        "DedicatedVideoMemoryBytes": 0, "LocalBudgetBytes": 0, "LocalUsageBytes": 0,
        "NonLocalBudgetBytes": 0, "NonLocalUsageBytes": 0
      }
    ],
    "AdaptersError": null
  },
  "Dwm": {
    "RefreshHz": 120.0, "FramesComposedPerSec": 0.06, "RefreshCountPerSec": 0.2,
    "CompositionPath": "bypass", "Interpretation": "..."
  },
  "Display": {
    "Available": true, "Note": "...", "SampleSeconds": 29.9,
    "PresentsPerSec": 60.0, "VblankPerSec": 120.0, "PresentsPerVblank": 0.5
  },
  "Capture": { "IngressClock": "qpc|relative|unknown", "IngressClockMinOffsetMs": null },
  "Sensors": {
    "Active": true, "Reason": "window:baseline", "Mode": "auto",
    "Details": [ "ui_probe: running ...", "gpu_engines: running ...", "gpu_timing: ...", "vram: on demand at report time" ]
  },
  "Trace": { "Running": false, "Events": 0, "Capacity": 0 },
  "Knobs": [
    { "Name": "SUSSUDIO_PREVIEW_JITTER_TARGET_DEPTH", "Value": "1", "Launch": null, "Apply": "preview-restart" }
  ],
  "Markers": [ { "TimestampUtc": "...", "Text": "variant B" } ]
}
```

- Time metrics report in milliseconds; idle metrics and zero-delta counters are
  omitted unless `includeIdle: true`. `filter` matches by case-insensitive name
  prefix.
- Prefer `Display.VblankPerSec` over `Dwm.RefreshCountPerSec` as the display
  refresh rate.

## 4. Invariants

- Hot-path recording sites are allocation-free and lock-free; disabled traces
  and idle sensors cost one volatile read.
- Telemetry never alters pipeline behavior or existing knob defaults.
- Wire names (commands, metrics, knobs, report fields) are append-only.
- Background sensors (`UiResponsivenessProbe`, `GpuEngineSensor`, `NvmlDemandSensor`)
  run only on demand; an idle app has no sensor threads or timers.
- GPU timestamp queries exist only while wanted, never run on WARP, and never
  block the render thread.
- All file outputs pass through the catalog `WriteFile` path policy.

## 5. Failure modes covered by isolated tests

Pure components are linked directly into `tests/Sussudio.Tests/` to test failure
modes E2E runs cannot reliably inject:

- **Histograms & windows (`PerfHistogramTests`, `PerfWindowTests`):** Negative/zero/`long.MaxValue`
  bounds, 63/64 sub-bucket transitions, concurrent writers without lost counts,
  monotonic snapshots, 1.6% accuracy, 16-window cap, end-while-open report
  building, concurrent end/restart races, and throwing builders.
- **Frame trace & analyzer (`FrameTraceTests`, `FrameTraceAnalyzerTests`):**
  Disabled no-op, wraparound ordering, torn-slot rejection, preempted-writer
  abandonment, streaming chunk allocation/cancellation bounds, ring generation
  reuse, retired thread labels, malformed/truncated JSON handling, hitch-cause
  ranking, and before-arrival / after-present stage exclusion.
- **Ingress clock & reason tables (`PerfIngressClockTests`, `PerfIngressSamplesTests`, `PerfReasonTests`):**
  Overflow-safe QPC-to-100 ns math beyond 25.6 hours, 120-sample classification
  and sticky state, 4-way set eviction of oldest arrival tick, lock-free read
  races, zero-allocation reason mapping, and `<x>:stale` / `other` folding.
- **Knobs, lease & log tap (`TuningKnobStoreTests`, `PerfExperimentLeaseTests`, `LogTapBufferTests`):**
  Rejection without clamping, launch-value reset, no-op log suppression,
  concurrent lease acquire, overdue deadline expiry before timer runs, forced
  release restore, runner restore/takeover handling, and `contains`/`exclude`
  filtering.
- **Sensors & cadence (`SensorDemandTests`, `UiResponsivenessProbeTests`, `GpuEngineSensorTests`, `GpuTimestampRingTests`, `DwmCompositionInterpreterTests`, `PreviewRefreshCadencePolicyTests`, `PreviewRendererMetricWindowTests`):**
  Mode precedence, supervisor error isolation, single-in-flight UI probe, exact
  `pid_<pid>_` filtering, PDH backoff/reopen, non-blocking GPU timestamp ring
  with zero-tick unmeasured handling, DWM bypass classification, pooled sort
  scratch isolation, and cadence-adjusted missed-refresh math.
- **Agent senses (`AudioSignalAnalysisTests`, `AudioLatencyAnalysisTests`, `AudioMonitorTapTests`, `UiTargetResolverTests`, `UiActionPlannerTests`, `UiDisplayMemberPathTests`, `UiSelectionAndVisibilityTests`, `UiSelectionViaTests`, `SenseFormatterContractsTests`):**
  Silence/empty/click/dropout/clipping/NaN detection, envelope/sample lag
  refusal gates, `TIMESTAMP_ERROR` handling, ring wrap races, target precedence
  and ambiguity, visibility/disabled culprits, `DisplayMemberPath` safety,
  selection `Via` accuracy, and wire formatter round-trips.

## 6. Validation

- Automated unit/contract suite: `powershell -NoProfile -File scripts\validate.ps1`
- Repeatable live checks (write `verify-result.json`, exit non-zero on failure):
  - `scripts/performance/Verify-PerfTelemetry.ps1` — 47 checks across report,
    windows, markers, trace, knobs, cadence timeline, experiment lease, and log tail.
  - `scripts/performance/Verify-AgentSenses.ps1` — 24 checks across audio listen,
    UI tree, and UI invoke (restores touched UI state afterward; `captured` with
    latency requires audible source audio).

## 7. Agent playbook

### Measure a time window

```powershell
ssctl perf window begin steady
Start-Sleep 30
ssctl perf window end steady --json > artifacts/steady.json
```

### Capture and analyze a frame trace

```powershell
ssctl perf trace start
# reproduce hitch
ssctl perf trace dump artifacts/hitch.trace.json
ssctl perf trace analyze artifacts/hitch.trace.json --top 10
```

`perf trace analyze` (MCP: `analyze_frame_trace`) runs offline and needs no
running app. It reports per-stage percentiles, `arrival_to_present`,
`ingress_to_visible`, hitch intervals (> 1.5x median and >= 2 ms over median)
with likely causes, drop counts by reason, and warnings for `overwritten` or
`abandoned` events. Stages ending before arrival (`capture.read`) or after
present (async encoders) are separated so they never mask the true dominant
stage. You can also open the `.trace.json` file in https://ui.perfetto.dev.

### Run a knob A/B experiment

```powershell
ssctl perf experiment scripts/performance/experiments/example-jitter-depth.json --out artifacts/exp-run
```

`perf experiment` (MCP: `run_perf_experiment`) validates the spec against the
live app before touching anything, acquires a `PerfExperimentLease`, runs
variants interleaved with reversed order per repeat (`A B`, `B A`, `A B`),
restarts preview/Flashback as required by each knob's apply scope, and restores
all knobs and app state afterward (even on failure or Ctrl-C).

Example spec (JSON with comments/trailing commas allowed; unknown keys rejected):

```json
{
  "name": "jitter depth",
  "warmupSeconds": 5,
  "measureSeconds": 20,
  "repeats": 3,
  "recording": false,
  "metrics": ["preview.present_interval", "preview.jitter_drop."],
  "verdictStatistic": "p99",
  "variants": [
    { "name": "baseline", "knobs": {} },
    { "name": "deeper", "knobs": { "SUSSUDIO_PREVIEW_JITTER_TARGET_DEPTH": 5 } }
  ]
}
```

A verdict is `better` or `worse` only when per-repeat ranges of
`verdictStatistic` (default `p99`, lower is better) are completely separated;
overlapping ranges or a single repeat are `inconclusive`. Artifacts written:
`result.json`, `summary.md`, `spec.json`, and `reports/NN-variant-rN.json`.
If a crashed runner leaves a lease active, wait 60 s for automatic expiry or run
`ssctl perf lease release --force`.

### Hear rendered audio and drive the UI

```powershell
ssctl audio listen --seconds 5 --latency --wav artifacts/out.wav
ssctl ui tree
ssctl ui invoke StatsToggle toggle
ssctl screenshot artifacts/after.png
```
