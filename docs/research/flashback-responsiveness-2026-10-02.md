# Flashback Responsiveness and App Latency Research (2026-10-02)

> **Dated investigation & implementation log.** Date: 2026-10-02, baseline
> commit `a50ead960` (extends [latency-frame-time-2026-09-28.md](latency-frame-time-2026-09-28.md)).
> Measurements came from offline `ffprobe`/`ffmpeg` runs on real 4K60 HEVC
> Flashback segments and app logs; no live 4K playback session was run during
> the initial audit.

## 1. Baseline measurements (4K60 HEVC segments)

Offline probes of real session segments (`3840x2160` HEVC Main, 59.94 fps, no
B-frames, AAC, 196 Mbit/s, ~7.36 GB per 300 s MPEG-TS segment, forced IDR every
60 frames / ~23 MB per GOP):

- **MPEG-TS seek behavior:** `av_seek_frame(BACKWARD)` landed on a mid-GOP P
  frame just before the target. Because the decoder discarded mid-GOP P frames
  with RPS errors until the next IDR, the first decoded frame appeared 0 to 1.0 s
  *after* the target while emitting 60–180 `AV_LOG_ERROR` lines per scrub.
- **Decode speed (this rig):** D3D11VA decoded ~5 ms/frame (180 frames in 0.97 s);
  a 2 s preroll cost ~0.65 s net. `-skip_frame nokey` reached the IDR ~2.5x faster
  (0.090 s vs. 0.225 s) with zero RPS errors.
- **Non-issues (ruled out by logs):** Segment rotation averaged 1.5 ms (max 5.2 ms),
  decoder disposal took 2.4 ms, and a 2-hour session saw only 1 GPU queue reject.
- **Prior 1080p software-decode playback timings (`FLASHBACK_PLAYBACK_CMD_COMPLETE`):**
  Seek median 58 ms (p90 194 ms), Play median 64 ms (p90 108 ms), Pause median 44 ms,
  UpdateScrub median 32 ms, GoLive median 2.6 ms.

## 2. Root causes found

### Flashback interaction bottlenecks

1. **Scrubs decoded up to 60 useless P frames** and jumped ahead of the cursor
   because MPEG-TS had no keyframe byte index and did not skip non-keyframes.
2. **Play from paused ran two full 2 s exact seeks** (~1.3–2.0 s estimated at
   4K60) because audio prebuffering discarded decoded GPU frames and rewound.
3. **Pause from live decoded from disk** to a point >= 300 ms behind the live
   frame already on screen.
4. **Go Live disposed the decoder and D3D11VA context** before resuming preview,
   forcing the next interaction to recreate D3D11VA and run a 20 MB / 5 s probe.
5. **Steady-state waste:** 2 ms spin tail per paced frame, 2 ms polling in the
   MJPEG jitter buffer while preview was suppressed, 8-entry input-view cache
   too small for D3D11VA's 12+ surface cycle, and triple copies on software frames.
6. **UI lag:** 250 ms poll-only state refresh, 15.6 ms `TickCount64` scrub
   throttle dropping trailing moves, position label ignoring the drag cursor,
   and uncoalesced arrow-key nudges.

### Multi-second A/V drift in long Flashback sessions

Video PTS was a frame counter and audio PTS was a sample counter, neither
anchored to a common clock. Over a 2-hour session, capture restarts and upstream
drops shifted audio ahead of video by **+6.7 s to +19.3 s**, tripping the
audio-master pacer's 500 ms fallback limit and desynchronizing Flashback
playback.

## 3. Implemented fixes (Phases A–D)

| ID | Area | What shipped | Primary owners |
| --- | --- | --- | --- |
| F1 | Scrub decode | `AVDISCARD_NONKEY` on single-threaded D3D11VA seeks (frame-threaded software drops to keyframe); 1-GOP + 100 ms back-off on timestamp fallback. | `FlashbackDecoder` |
| F2 | Keyframe index | Writer records `(pts, avio_tell)` for every `AV_PKT_FLAG_KEY` packet per segment; seeks use `AVSEEK_FLAG_BYTE` with timestamp fallback. | `LibAvEncoder.VideoFrames.cs`, `FlashbackEncoderSink`, `FlashbackBufferManager`, `FlashbackDecoder` |
| F3 | Audio prebuffer | Demux-only `PrebufferAudio` stashes up to 128 video `AVPacket`s while priming audio, eliminating the video decode, rewind, and second seek. | `FlashbackDecoder`, `FlashbackPlaybackController` |
| F4 | Warm decoder & hints | Go Live closes only the segment file and keeps the D3D11VA decoder warm; writer publishes `FlashbackPlaybackStreamHints` for fast hinted opens (8 MB / 200 ms, `fps_probe_size=0`). | `FlashbackPlaybackController.ThreadCommands.cs`, `FlashbackDecoder` |
| F5 | Instant pause | Pause from live freezes the last presented frame at `LatestPts` without opening a file or decoding until the next scrub/nudge/play. | `FlashbackPlaybackController.ThreadCommands.cs` |
| F6 | Go Live order | Restores preview submission first, audio second, cleanup last across all restore paths. | `FlashbackPlaybackController.ThreadCommands.cs` |
| F7 | Exact seek | Receives raw frames and converts only the presented frame (cloning best-so-far only if decode ends early). | `FlashbackDecoder`, `FlashbackPlaybackController.PlaybackFrames.cs` |
| F8 | Frame pacing | `PrecisionWaiter` using `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` with a 0.25 ms spin tail (sleep/spin fallback). | `RuntimeHelpers.cs`, `FlashbackPlaybackController` |
| F9 | Suppressed jitter | `MjpegPreviewJitterBuffer` waits 250 ms while preview is suppressed (20 ms while unprimed) instead of polling every 2 ms. | `MjpegPreviewJitterBuffer` |
| F10 | UI responsiveness | Coalesced UI state push on every controller transition, pointer-following scrub label, 8 ms `Stopwatch` scrub throttle with trailing flush, and nudge-delta coalescing. | `MainViewModel.FlashbackState.cs`, `FlashbackUiControllers.cs`, `FlashbackPlaybackCommandMailbox` |
| F11 (partial) | View cache | Raised `PreviewInputViewCache.Capacity` from 8 to 32. (Software-frame pooled lease submit remains deferred.) | `PreviewInputViewCache.cs` |
| F12 | Flashback A/V lock | `LibAvEncoderOptions.LockVideoPtsToAudioClock` (Flashback only): when audio leads by >= 2 frames for a full 120-frame window, video PTS advances to match (leads > 30 s or video-ahead are logged only). | `LibAvEncoder.Audio.cs`, `FlashbackEncoderSink` |
| F13 | FFmpeg logging | `[UnmanagedCallersOnly]` callback filters at `AV_LOG_ERROR` before marshalling and rate-limits to 40 lines/s. | `FfmpegRuntimeLocator.cs` |
| Phase D | Preview & background | Demand-gated NVML (1 s when stats dock visible); NativeXU telemetry every 4th 500 ms tick; single hub preview snapshot per tick; off-UI `DriveInfo` disk checks; refresh-derived waitable timeout (4–20 ms); `DEVICE_HUNG`/`DRIVER_INTERNAL_ERROR` device-loss classification + throttled render-error logging; process-cached HLSL shader bytecode. | `NvmlMonitor`, `CaptureService`, `AutomationDiagnosticsHub`, `MainViewModel`, `D3D11PreviewRenderer` |

## 4. Remaining open items and live verification

- **Still open / deferred:**
  - Inserting silence on WASAPI `DATA_DISCONTINUITY` gaps and opting standard
    recordings into `LockVideoPtsToAudioClock`.
  - Pooled-lease software frame upload (`SubmitRawFrameLease`, remaining half of F11).
  - Live A/B decisions: renderer latest-wins dequeue, retaining input texture
    rings across resize, and hub idle gating.
- **Live verification needed:** Run `run_diagnostic_session` scenario
  `flashback-scrub-stress` on a 4K60 GPU-decode session and inspect
  `FLASHBACK_PLAYBACK_CMD_COMPLETE`, `FLASHBACK_DECODER_SEEK_INDEXED`,
  `FLASHBACK_DECODER_OPEN probe_ms hinted=true`, `FLASHBACK_PLAYBACK_AUDIO_PREBUFFER`,
  and long-session `LIBAV_AV_SYNC driftMs` (target: within 50 ms).
