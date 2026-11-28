# Sussudio

Sussudio is a Windows app for HDMI capture cards. Plug in a capture device, watch a low-latency live preview, and record straight to MP4 — including true 10-bit HDR whenever your source and codec support it.

It started as a side project and grew into a dedicated capture app. It is still pre-release and evolving, with a focused, hardware-accelerated core pipeline at its center.

## What it can do

- **Low-latency live preview** of your HDMI source, rendered on the GPU with Direct3D 11.
- **Hardware-accelerated MP4 recording** in H.264, HEVC, or AV1 using NVIDIA NVENC.
- **True 10-bit HDR recording** (HEVC and AV1). If the HDR pipeline cannot be established cleanly, recording fails explicitly instead of silently falling back to SDR.
- **Flashback** — a rolling replay buffer that lets you scrub back through the last several minutes and export a clip of something that already happened.
- **Clean audio routing**: HDMI audio via WASAPI, optional microphone capture on a separate track, live monitoring with volume control, and switching between HDMI and analog/Chat Link inputs.
- **Up to 4K120 capture**, including an MJPEG path with GPU-assisted decoding.
- **Full remote control**: everything the app can do is automatable through the `ssctl` CLI, an MCP server for AI agents, and a named-pipe JSON protocol underneath both.

## What powers it

- **WinUI 3** on **.NET 8** for the desktop interface.
- **Media Foundation** for capture — preview and recording share a single capture stream, so starting or stopping a recording never interrupts the preview.
- **Direct3D 11** for preview rendering and video processing.
- **WASAPI** for audio capture and live monitoring.
- **FFmpeg/libav** (via `FFmpeg.AutoGen`) for encoding and muxing, powered by **NVENC**. Release archives bundle the native FFmpeg DLLs; when building from source, place them in `Sussudio/ffmpeg/` yourself (they are not checked into the repository). Expected filenames, versions, and SHA-256 checksums are pinned in `Sussudio/ffmpeg/manifest.json`.

## Requirements

- Windows 10 or 11 (x64).
- An NVIDIA GPU for recording (encoding is currently NVENC-only, with no software fallback yet).
- Primary hardware target: **Elgato 4K X**. Other UVC capture cards may work, with broader device support planned for the future.

## Building from source

Install the .NET 8 SDK and Visual Studio (or Build Tools) with Windows desktop and Windows App SDK support.

```powershell
dotnet build Sussudio.slnx -p:Platform=x64
```

Run the test suite:

```powershell
dotnet test tests\Sussudio.Tests\Sussudio.Tests.csproj
```

For full pre-release verification, run `tools\reliability-gates.ps1`. It builds the full x64 solution and shared-contract tools, runs the xUnit test suite (requiring nonzero executed tests), runs the offline assembly/freshness check separately, and verifies the working diff.

The desktop app lives in `Sussudio/`, automation tools and operational helpers in `tools/`, repository analysis and measurement scripts in `scripts/`, and tests in `tests/`. See the [documentation index](docs/README.md) for architecture maps, automation contracts, telemetry specs, and release guides, or the [tooling guide](tools/README.md) for project boundaries, shared source consumers, and script layout. Local debug logs are written to `temp/logs/Sussudio_Debug.log`.

## Releases

Official builds ship as a signed, self-contained Windows x64 prerelease ZIP containing the app, `ssctl`, the MCP server, and `AutomationClient`. First-party binaries are Authenticode-signed and Microsoft-timestamped via Azure Artifact Signing; bundled third-party FFmpeg DLLs are verified against the tracked hash manifest and keep their original signatures.

Official archives are built only from a clean commit with an exact `v<SemVer-prerelease>` tag (any `0.y.z` before 1.0), and every ZIP is published alongside a SHA-256 checksum. See [`docs/release-process.md`](docs/release-process.md) for the full release workflow.

MSIX packaging and the Stream Deck plugin are on the future roadmap and are not included in the current ZIP.

## License

MIT. See `LICENSE`.
