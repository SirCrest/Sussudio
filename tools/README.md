# Tooling guide

`tools/` contains Sussudio's runnable automation programs, hardware probes, and
operational build, release, and validation helpers. Repository analysis and
measurement workflows live in topic folders under `scripts/`, such as
[architecture baselines](../scripts/architecture/Capture-SussudioDefragBaseline.ps1)
and [preview measurements](../scripts/performance/Measure-PreviewScenario.ps1).
Keep supporting helpers alongside the program or workflow they serve.

## Buildable programs

These nine C# projects are included in [Sussudio.slnx](../Sussudio.slnx).

| Project | Purpose |
| --- | --- |
| [ssctl](ssctl/ssctl.csproj) | Primary automation CLI and diagnostic session runner. |
| [McpServer](McpServer/McpServer.csproj) | MCP bridge exposing automation and diagnostics to AI agents. |
| [AutomationClient](AutomationClient/AutomationClient.csproj) | Low-level named-pipe client; see its [usage guide](AutomationClient/README.md). |
| [CoreAudioEndpointProbe](CoreAudioEndpointProbe/CoreAudioEndpointProbe.csproj) | Capture endpoint enumeration and volume-control probe. |
| [EgavdsAudioProbe](EgavdsAudioProbe/EgavdsAudioProbe.csproj) | Audio routing and gain experiments via Elgato Studio's `EGAVDeviceSupport` DLL. |
| [KsAudioNodeProbe](KsAudioNodeProbe/KsAudioNodeProbe.csproj) | Kernel Streaming audio node and control probe. |
| [NativeXuAudioProbe](NativeXuAudioProbe/NativeXuAudioProbe.csproj) | Native extension-unit (XU) and AT-command audio probe. |
| [Sussudio.HdrLab](HdrLab/Sussudio.HdrLab/Sussudio.HdrLab.csproj) | WinRT P010 capture lab for testing HDR-capable video sources. |
| [Sussudio.FfmpegEncodeLab](HdrLab/Sussudio.FfmpegEncodeLab/Sussudio.FfmpegEncodeLab.csproj) | FFmpeg encode and validation harness for HDR lab captures. |

[RtkIoShim](RtkIoShim/rtk_io_shim.cpp) is a standalone C++ DLL build. Its
[build.bat](RtkIoShim/build.bat) requires an x64 Visual Studio Developer Command
Prompt and produces the `RTK_IO` shim outside the C# solution build.

## Shared source

[Common](Common/) and [DiagnosticSession](DiagnosticSession/) do not have
separate `.csproj` files. Both `ssctl` and `McpServer` compile these folders
directly via `Compile Include` globs:

- `Common/` provides shared snapshot formatting and the PresentMon wrapper.
- `DiagnosticSession/` handles scenario registration, execution, metrics, and reporting.

Because both tools share these files, rebuild and validate both `ssctl` and
`McpServer` after any change. Automation wire contracts live in the separately
referenced [Sussudio.Automation.Contracts](../Sussudio.Automation.Contracts/)
project.

[Common/PresentMon/PresentMonProbe.cs](Common/PresentMon/PresentMonProbe.cs) is
maintained wrapper code; the optional PresentMon binary downloaded into
`tools/PresentMon/` is a local external dependency.

`NativeXuAudioProbe` explicitly links the production capture model and native
XU service files listed in its project file, keeping its device model in lockstep
with the app. The probe supplies a lightweight `Trace` logging adapter suited to
a console host, while the desktop app owns its file logger and background writer.

## Operational scripts

Existing entry-point paths stay stable for callers and release documentation.

| Workflow | Entry points |
| --- | --- |
| Build and release | [stage-builds.ps1](stage-builds.ps1), [reliability-gates.ps1](reliability-gates.ps1), [package-github-release.ps1](package-github-release.ps1) |
| Release support | [release/release-helpers.ps1](release/release-helpers.ps1), [release/test-release-helpers.ps1](release/test-release-helpers.ps1) |
| Live automation | [send-automation-command.ps1](send-automation-command.ps1), [automation-snapshot-smoke.ps1](automation-snapshot-smoke.ps1), [capture-rewrite-live-baseline.ps1](capture-rewrite-live-baseline.ps1) |
| Recording validation | [validate_hdr.ps1](validate_hdr.ps1), [verify-dedicated-libav-recording.ps1](verify-dedicated-libav-recording.ps1) |

The packaging entry point loads its adjacent `release/` helpers. Place new
operational helpers beside the tool or workflow they support, and place
repository analysis or measurement scripts under `scripts/<purpose>/`.
