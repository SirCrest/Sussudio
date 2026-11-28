# Latency and Frame-Time Research (2026-09-28)

> **Dated code-level investigation.** Date: 2026-09-28, baseline commit
> `e49f05afb`. No live HDMI source was connected during this audit; timings came
> from reading code, Windows/FFmpeg docs, and offline `avcodec-62.dll`
> benchmarks. Later work in [flashback-responsiveness-2026-10-02.md](flashback-responsiveness-2026-10-02.md)
> and [performance-telemetry.md](../architecture/performance-telemetry.md)
> implemented many of the remaining Flashback, background-poll, and measurement
> items below.

## 1. Estimated pipeline latency breakdown

- **Live preview (NV12/P010 D3D texture path, fps = Hz):** Typically 1.5–2.5
  source frames after `ReadSample` returns (worst case 4.5–5.5 frames), split
  across read-loop fan-out, renderer queue dwell (up to 1.5 intervals), waitable
  swap-chain wait, 2–4 ms render CPU at 4K, and 1–2 refresh intervals for DWM
  composition + scan-out.
- **Live preview (4K120 MJPEG software decode path):** Adds ~35–43 ms (~4–5
  frames) before the renderer: ~16 ms single-thread JPEG decode, ~2 ms planar
  NV12 pack, thread-pool worker wake, and 17–25 ms jitter-buffer residence
  (40–60% of the pre-renderer budget at default target depth 3).
- **Audio monitoring (WASAPI shared mode):** ~30–50 ms at defaults, trending
  upward over long sessions without a fill target; ~10–15 ms is reachable with
  minimum engine period via `IAudioClient3`.

## 2. Implemented on 2026-09-29 (contract-preserving fixes)

These contained fixes shipped without changing pacing defaults, codec/preset
selection, automation wire contracts, or non-blocking source-reader fan-out:

| Area | Fix |
| --- | --- |
| Recording-start renderer reset (2.1) | `D3D11PreviewRenderer.SetSharedDevice` returns early when the device pointer is unchanged and active, avoiding a swap-chain/shader rebuild on recording start or preview re-attach. |
| `IAudioClient3` interop & period (2.2) | Added the 3 missing `IAudioClient2` vtable slots ahead of `IAudioClient3`'s 3 methods (12 + 3 + 3 total); requests minimum shared-mode period with fallback to default then legacy `Initialize`, logged via `WASAPI_CLIENT3_INIT`. |
| Hot-thread scheduling (2.3) | Registered recording/Flashback encode loops (`AboveNormal`, MMCSS "Playback"), MJPEG emitter (`AboveNormal`), and WASAPI workers (MMCSS "Pro Audio"). |
| Unnecessary GPU-to-CPU readback (2.6) | Set `SkipCpuReadback` before `Start()` on preview and D3D-backed recording starts, with rollback restoration on failed starts. |
| Fan-out order (2.8) | Moved preview submission first and the luma visual-cadence scan last across all four capture fan-out paths. |
| CPU fallback copies (2.9) | Routed CPU-backed samples arriving on the D3D-manager path through the single pooled copy (`FanOutPooledCpuFrame`) instead of three inline copies. |
| Signaling, locks, and minor hot-path wins (3.5, 3.7, 3.11, 3.15, 3.17) | Replaced exception-throwing `SemaphoreSlim(0,1)` dedupe in `LibAvRecordingSink` with an interlocked pending gate; moved renderer metric sorts outside locks with two-segment `Array.Copy`; fixed post-render `ResetFrameReady` lost-wake race; made `AudioPeak` volatile instead of raising `PropertyChanged` on the WASAPI thread; cached the HDR first-frame log string; early-out in `ResumePreviewSubmission`. |

## 3. Open structural and measurement-gated items

Items deliberately deferred pending live measurements or product sign-off:

- **Copy-at-capture GPU texture ring (2.4):** Media Foundation samples are
  released at the end of each read-loop iteration while downstream sinks copy
  from the `AddRef`'d `ID3D11Texture2D` later. Copying into an app-owned 16–24
  slot texture ring on the read thread removes the allocator-reuse hazard.
  Making recording queue overflow survivable (drop-newest + `SkipVideoFrame` PTS
  advance) is a separate policy change.
- **MJPEG jitter buffer latency & packet-loss recovery (2.5):** Default target
  depth 3 (floor 2) can be A/B tested at 1/1/1 today; structural fixes include
  feeding known-missing sequence numbers from `ParallelMjpegDecodePipeline` into
  the jitter buffer, deriving emit intervals from an EMA of measured input
  intervals, and stopping full re-prime on underflow.
- **WASAPI monitor fill target (2.7):** Live audio monitoring currently fills
  underruns with silence without trimming backlog until 128 chunks (~1.28 s).
  Add a live-mode fill controller targeting ~1 capture + 1 render period with
  gentle slew or crossfaded chunk trims.
- **Renderer hot-path options (3.2–3.4, 3.9):** Latest-wins dequeue at depth >= 2,
  `ID3D11VideoProcessor` zero-copy HDR passthrough (after probing
  `CheckVideoProcessorFormatConversion`), `IDXGISwapChain2::SetSourceSize`
  resizing without rebuilding input rings, and `IDXGIOutput3::CheckOverlaySupport`.
- **Standard-recording A/V timestamps (6):** Anchor video PTS to correlated MF
  sample times and audio PTS to `qpcPosition` (handling
  `AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR` sample-continuously). Flashback segments
  now use `LockVideoPtsToAudioClock` (see [flashback-responsiveness-2026-10-02.md](flashback-responsiveness-2026-10-02.md)).

## 4. Evaluated OS / library candidates

- **Worth adopting:** `AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | SRC_DEFAULT_QUALITY`
  on WASAPI capture (matching render), `IAudioClock::GetPosition`,
  `PROCESS_POWER_THROTTLING` EcoQoS opt-out, larger custom `AVIOContext` write
  buffer (1–4 MiB) on a bounded writer thread, `AV_CODEC_FLAG_LOW_DELAY` for
  Flashback decode, and custom `get_buffer2` + SIMD UV interleave for CPU MJPEG.
- **Evaluated and rejected / deferred:**
  - *NVDEC MJPEG (`mjpeg_cuvid`):* Offline CLI throughput (86 fps single / 272 fps
    4-session) showed no capacity win over CPU workers (62 fps single / 310 fps
    6-process); revisit only with per-frame submission-to-completion latency data.
  - *libjpeg-turbo:* Parity at best on entropy-bound decode (~16 ms greyscale);
    revisit only if `tjDecompressToYUV` beats FFmpeg + NV12 pack in a direct test.
  - *FFmpeg MJPEG internal threading:* Decoder reports no frame/slice threading;
    app-level workers remain the right model.
  - *NVENC `delay=0` on standard recording:* Serializes `avcodec_send_frame` and
    risks falling behind at 4K120 p6/p7.
  - *Separate D3D11 encoder device:* Deferred unless copy-duration histograms
    show immediate-context lock contention.
  - *Exclusive-mode WASAPI:* Locks out vendor software and other apps.

## 5. Latency-shaping environment knobs

All runtime-tunable `SUSSUDIO_*` knobs (including preview pacing, jitter depth,
MJPEG decode, and MMCSS task/priority knobs) are now cataloged in
`Sussudio/Services/Performance/TuningKnobCatalog.cs` and queryable live via
`ssctl knobs`. See [performance-telemetry.md](../architecture/performance-telemetry.md#25-runtime-tuning-knobs).
