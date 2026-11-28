# Preview Performance and Stats Implementation (2026-09-04)

> **Historical implementation record.** Baseline commit: `b2853a86` (September 4, 2026).
> For current file ownership, see [AGENT_MAP.md](../architecture/AGENT_MAP.md).

## Summary of changes

This slice modernized Sussudio's preview stats UI and tightened preview renderer
readiness without altering recording, Flashback, HDR, or automation contracts:

1. **Preview readiness and wait-handle ownership.** Moved swap-chain resize and
   display-readiness waits before frame selection on the render thread, with
   explicit `SafeWaitHandle` ownership across resize and reset. Waitable pacing
   remains enabled by default (`SUSSUDIO_PREVIEW_WAITABLE_SWAPCHAIN=1`, 2 swap-chain
   buffers, max frame latency 1, queue depth 4).
2. **Shared stats sampling (`StatsUiSampler`).** Consolidated duplicate polling
   into one UI sampler (250 ms labels, 500 ms heavy health/percentile reads)
   that pauses when hidden or fullscreen-suppressed and rejects stale producer
   epochs. Automation continues taking independent fresh snapshots.
3. **Native Composition frame-time graph (`FrameTimeGraphController`).** Replaced
   the 2 Hz XAML graph with a 4,096-sample (10 s) timestamped history driving
   aligned FPS and frame-time plots using Windows Composition line geometry
   (10 Hz geometry updates, 60+ Hz compositor scroll; respects reduced motion and
   pauses when inactive). Breaks traces across session boundaries and gaps, with
   budget markers and amber spike overflow.
4. **Stats dock presentation and motion (`StatsDockMotionController`).** Moved
   summary rows above expandable details, improved dark-theme contrast, showed
   an em dash for unavailable latency, and replaced dependent width animation
   with compositor translation and opacity.
5. **Bounded input-view cache (`PreviewInputViewCache`).** Added an LRU cache
   for `ID3D11VideoProcessorInputView` entries keyed by texture pointer and
   subresource (initially 8 entries, later raised to 32 in October 2026 for
   Flashback GPU playback). Owned COM references clear before processor teardown;
   disable via `SUSSUDIO_PREVIEW_INPUT_VIEW_CACHE=0`. Separate GPU devices remain
   deferred.

## Architecture decision

Three options were evaluated: minimal XAML cleanup, a full scheduler/GPU-device
split, and a hybrid (native Composition graph + shared sampler + bounded
renderer changes). The hybrid was selected because Windows App SDK Composition
line geometry needs neither Win2D nor a second swap chain, while a separate GPU
device lacked supporting measurements to justify its synchronization cost.

## Validation and limits

- **Automated checks (2026-09-04):** Full x64 build (0 warnings), 1,174 xUnit
  tests passing, offline assembly-load check, and `git diff --check`.
- **Native UI inspection (no live HDMI signal):** Verified fullscreen hide/restore,
  dock toggle reversals, minimize/restore, and graph visibility at 200% DPI.
- **Isolated helper microbenchmarks (.NET 8.0.30 x64 Release):**
  - Cached input-view lookup: 23.9–37.8 ns (median 35.5 ns), 0 B allocated.
  - History append + incremental copy: 31.2–32.3 ns, 0 B allocated.
  - 10,000 unique textures through the cache: bounded retention, all 10,000 disposed on clear.
- **Not verified in this slice:** No active HDMI signal was connected, so live
  frame-drop rates, P99 present cadence, scan-out latency, and GPU cache savings
  under load were left for matched live runs:

```powershell
./scripts/performance/Measure-PreviewScenario.ps1 -Label current-graph-on `
    -ScenarioDescription '1080p59.94 on 60 Hz, SDR, graph/dock visible, Flashback off' `
    -ExpectedWaitable 1 -ExpectedMaxFrameLatency 1 -ExpectedBufferCount 2 -PresentMon
```
