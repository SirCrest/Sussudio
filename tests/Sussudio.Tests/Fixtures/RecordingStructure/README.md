# Recording Structure Fixtures

Synthetic MP4 fixtures (16 files, 146,491 bytes total) exercising
`InProcessRecordingStructureVerifier` in `InProcessRecordingStructureVerifierTests.cs`.
All media is generated black 64x64 @ 50 fps video and sine tones — tests run
against the bundled native libav runtime without launching `ffmpeg.exe` or
requiring capture hardware or NVENC.

`manifest.json` records each file's SHA-256 hash and expected stream metadata.
Tests copy each fixture to a temp directory, verify its hash, run the verifier,
and confirm the file is untouched and its handle is closed.

## Corpus

| Fixtures | Purpose |
| --- | --- |
| `h264-video.mp4` | 2 s H.264 video only: baseline, codec/dimension mismatch, missing audio, 0.25 s minimum shortfall boundary (2.25 s vs. 2.2501 s). |
| `h264-program.mp4` | 2 s H.264 + 1 AAC track: program audio, mic-only, and track-count mismatches. |
| `h264-dual.mp4` | 2 s H.264 + 2 AAC tracks (440/880 Hz): dual program + mic topology. |
| `hevc-hdr-explicit.mp4` | 2 s HEVC Main10 with explicit BT.2020 primaries, SMPTE 2084 transfer, and BT.2020 NCL matrix. |
| `hevc-sdr.mp4` | 2 s HEVC without HDR metadata: valid SDR and rejected HDR request. |
| `av1-video.mp4` | 2 s AV1 baseline. |
| `h264-floor-boundary.mp4` | 0.1 s video against a 0.25 s expected interval. |
| `h264-percent-boundary.mp4` | 9.5 s video bracketing the 5% shortfall limit (10.0 s vs. 10.0001 s). |
| `h264-cap-boundary.mp4` | 42 s video bracketing the 2 s maximum shortfall cap (44.0 s vs. 44.0001 s). |
| `h264-audio-short-boundary.mp4`, `h264-audio-too-short.mp4` | 2 s video with 1.5 s vs. 1.48 s audio (shorter-audio tolerance). |
| `h264-audio-long-boundary.mp4`, `h264-audio-too-long.mp4` | 2 s video with 2.5 s vs. 2.52 s audio (longer-audio tolerance). |
| `empty.mp4`, `garbage.mp4` | 0-byte file and plain text disguised as MP4. |
| `header-without-packets.mp4` | Fast-start H.264 headers with all packet payloads stripped. |

## Regeneration

Generated and verified on 2026-09-07 with FFmpeg/ffprobe
`2026-01-29-git-c898ddb8fe-essentials_build-www.gyan.dev` (`libx264`, `libx265`,
`libaom-av1`, `aac`) and bundled libav `N-123250-gb8a4d8a18d-20260307`.

To regenerate into a fresh empty scratch directory:

```powershell
& 'tests/Sussudio.Tests/Fixtures/RecordingStructure/Generate-Fixtures.ps1' `
    -OutputDirectory 'artifacts/recording-structure-fixtures' `
    -Ffmpeg 'C:/WINDOWS/ffmpeg.exe' `
    -Ffprobe 'C:/WINDOWS/ffprobe.exe'
```

Note that `x265` requires explicit `colorprim`, `transfer`, and `colormatrix`
parameters in the generator (generic color flags did not preserve HDR metadata).
Review diffs and update `manifest.json` together with any intentional fixture
changes. These tests verify saved-file structure and handle cleanup only — not
recording timing, audible playback, or HDR display output.
