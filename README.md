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

- Primary hardware target: **Elgato 4K X**. Other UVC capture cards may work, with broader device support planned for the future.

## License

MIT. See `LICENSE`.
