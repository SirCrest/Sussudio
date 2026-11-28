using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Sussudio.Models;
using Sussudio.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpServer.Tools;
[McpServerToolType]
// MCP tools for changing capture settings such as resolution, FPS, HDR, codec,
// bitrate, and decoder count.
public static class CaptureSettingsTools
{
    [McpServerTool, Description("Apply the provided capture settings in order: resolution, frame rate, video format override, recording format, quality, custom bitrate, preset, split-encode mode, and MJPEG decoder count. Stops at the first failure; earlier changes remain applied.")]
    public static async Task<CallToolResult> configure_capture(
        PipeClient pipeClient,
        [Description("Recording resolution, such as 3840x2160.")] string? resolution = null,
        [Description("Frame rate in fps, such as 60.")] double? frameRate = null,
        [Description("Video format override, such as Auto, MJPG, NV12, or P010.")] string? videoFormat = null,
        [Description("Recording format, such as HEVC, AV1, or H.264.")] string? format = null,
        [Description("Quality preset, such as High.")] string? quality = null,
        [Description("Custom bitrate in Mbps.")] double? bitrateMbps = null,
        [Description("Encoder preset, such as P5 or Quality.")] string? preset = null,
        [Description("Split-encode mode, such as Auto or ForcedOn.")] string? splitEncodeMode = null,
        [Description("Number of parallel MJPEG decode threads to use in CPU MJPEG mode.")] int? mjpegDecoderCount = null,
        CancellationToken cancellationToken = default)
        => await ToolCommandFormatter.ExecuteBatchResultAsync(
                pipeClient,
                "No capture setting changes requested.",
                cancellationToken,
                ToolCommandFormatter.Optional(AutomationCommandKind.SetResolution, AutomationPayloadKeys.Resolution, resolution),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetFrameRate, AutomationPayloadKeys.FrameRate, frameRate),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetVideoFormat, AutomationPayloadKeys.VideoFormat, videoFormat),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetRecordingFormat, AutomationPayloadKeys.Format, format),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetQuality, AutomationPayloadKeys.Quality, quality),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetCustomBitrate, AutomationPayloadKeys.BitrateMbps, bitrateMbps),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetPreset, AutomationPayloadKeys.Preset, preset),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetSplitEncodeMode, AutomationPayloadKeys.SplitEncodeMode, splitEncodeMode),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetMjpegDecoderCount, AutomationPayloadKeys.DecoderCount, mjpegDecoderCount))
            .ConfigureAwait(false);

}

[McpServerToolType]
// MCP tools for refreshing and selecting capture/audio/microphone devices.
public static class DeviceTools
{
    [McpServerTool, Description("Apply the requested device changes in order: refresh the device list, select the capture device, select the audio input, select the microphone, and toggle custom audio input. Stops at the first failure; earlier changes remain applied.")]
    public static async Task<CallToolResult> configure_device(
        PipeClient pipeClient,
        [Description("Capture device ID to select.")] string? deviceId = null,
        [Description("Capture device name to select when the ID is unknown.")] string? deviceName = null,
        [Description("Audio input device ID to select.")] string? audioDeviceId = null,
        [Description("Audio input device name to select when the ID is unknown.")] string? audioDeviceName = null,
        [Description("Microphone device ID to select.")] string? microphoneDeviceId = null,
        [Description("Microphone device name to select when the ID is unknown.")] string? microphoneDeviceName = null,
        [Description("Refresh the device list before applying selections.")] bool refresh = false,
        [Description("Enable or disable custom audio input.")] bool? customAudioInput = null,
        CancellationToken cancellationToken = default)
        => await ToolCommandFormatter.ExecuteBatchResultAsync(
                pipeClient,
                "No device configuration changes requested.",
                cancellationToken,
                ToolCommandFormatter.Optional(
                    AutomationCommandKind.RefreshDevices,
                    refresh),
                ToolCommandFormatter.Optional(
                    AutomationCommandKind.SelectDevice,
                    !string.IsNullOrWhiteSpace(deviceId) || !string.IsNullOrWhiteSpace(deviceName),
                    new Dictionary<string, object?>
                    {
                        [AutomationPayloadKeys.DeviceId] = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId,
                        [AutomationPayloadKeys.DeviceName] = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName
                    }),
                ToolCommandFormatter.Optional(
                    AutomationCommandKind.SelectAudioInputDevice,
                    !string.IsNullOrWhiteSpace(audioDeviceId) || !string.IsNullOrWhiteSpace(audioDeviceName),
                    new Dictionary<string, object?>
                    {
                        [AutomationPayloadKeys.DeviceId] = string.IsNullOrWhiteSpace(audioDeviceId) ? null : audioDeviceId,
                        [AutomationPayloadKeys.DeviceName] = string.IsNullOrWhiteSpace(audioDeviceName) ? null : audioDeviceName
                    }),
                ToolCommandFormatter.Optional(
                    AutomationCommandKind.SelectMicrophoneDevice,
                    !string.IsNullOrWhiteSpace(microphoneDeviceId) || !string.IsNullOrWhiteSpace(microphoneDeviceName),
                    new Dictionary<string, object?>
                    {
                        [AutomationPayloadKeys.DeviceId] = string.IsNullOrWhiteSpace(microphoneDeviceId) ? null : microphoneDeviceId,
                        [AutomationPayloadKeys.DeviceName] = string.IsNullOrWhiteSpace(microphoneDeviceName) ? null : microphoneDeviceName
                    }),
                ToolCommandFormatter.Optional(
                    AutomationCommandKind.SetCustomAudioInput,
                    customAudioInput.HasValue,
                    customAudioInput.HasValue ? new Dictionary<string, object?> { [AutomationPayloadKeys.Enabled] = customAudioInput.Value } : null))
            .ConfigureAwait(false);
}

[McpServerToolType]
// MCP tools for reading selectable device, format, codec, and UI options.
public static class CaptureOptionsTools
{
    [McpServerTool(UseStructuredContent = true), Description("Get structured capture options and current selections, including devices, audio inputs, formats, resolutions, frame rates, presets, split encode modes, video formats, and UI-facing automation state.")]
    public static async Task<CallToolResult> get_capture_options(PipeClient pipeClient, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var response = await pipeClient.SendCommandAsync(AutomationCommandKind.GetCaptureOptions, cancellationToken: cancellationToken).ConfigureAwait(false);
        return McpToolResultFactory.FromStructuredResponse(response, "Data", "Capture options data was not available.");
    }
}

[McpServerToolType]
// MCP tools for pipeline/debug knobs that affect capture and preview behavior.
public static class PipelineSettingsTools
{
    [McpServerTool, Description("Apply the provided pipeline settings in order: HDR, true HDR preview, audio capture, audio preview, microphone recording, microphone volume, and output path. Stops at the first failure; earlier changes remain applied.")]
    public static async Task<CallToolResult> configure_pipeline(
        PipeClient pipeClient,
        [Description("Enable or disable HDR recording.")] bool? hdrEnabled = null,
        [Description("Enable or disable audio capture.")] bool? audioEnabled = null,
        [Description("Enable or disable live audio monitoring.")] bool? audioPreviewEnabled = null,
        [Description("Enable or disable microphone recording.")] bool? microphoneEnabled = null,
        [Description("Selected microphone endpoint volume percentage from 0 to 100.")] double? microphoneVolumePercent = null,
        [Description("Enable or disable true HDR preview (direct GPU HDR presentation). Stop preview before changing.")] bool? trueHdrPreviewEnabled = null,
        [Description("Output folder path for recordings.")] string? outputPath = null,
        CancellationToken cancellationToken = default)
        => await ToolCommandFormatter.ExecuteBatchResultAsync(
                pipeClient,
                "No pipeline setting changes requested.",
                cancellationToken,
                ToolCommandFormatter.Optional(AutomationCommandKind.SetHdrEnabled, AutomationPayloadKeys.Enabled, hdrEnabled),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetTrueHdrPreviewEnabled, AutomationPayloadKeys.Enabled, trueHdrPreviewEnabled),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetAudioEnabled, AutomationPayloadKeys.Enabled, audioEnabled),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetAudioPreviewEnabled, AutomationPayloadKeys.Enabled, audioPreviewEnabled),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetMicrophoneEnabled, AutomationPayloadKeys.Enabled, microphoneEnabled),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetMicrophoneVolume, AutomationPayloadKeys.MicrophoneVolumePercent, microphoneVolumePercent),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetOutputPath, AutomationPayloadKeys.OutputPath, outputPath))
            .ConfigureAwait(false);

    [McpServerTool, Description("Set the capture device audio input mode to HDMI or analog.")]
    public static async Task<CallToolResult> configure_audio_mode(
        PipeClient pipeClient,
        [Description("Audio mode: hdmi or analog.")] string mode,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(mode))
        {
            return McpToolResultFactory.FromText("Audio mode is required. Expected hdmi or analog.", isError: true);
        }

        var payload = new Dictionary<string, object?> { [AutomationPayloadKeys.Mode] = mode.ToLowerInvariant() };
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(pipeClient, AutomationCommandKind.SetDeviceAudioMode, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool, Description("Set the analog audio input gain (0-100%).")]
    public static async Task<CallToolResult> configure_analog_gain(
        PipeClient pipeClient,
        [Description("Gain percentage from 0 to 100.")] double gainPercent,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?> { [AutomationPayloadKeys.Gain] = gainPercent };
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(pipeClient, AutomationCommandKind.SetAnalogAudioGain, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

}

[McpServerToolType]
public static class WindowTools
{
    [McpServerTool, Description("Control the application window: minimize, maximize, restore, close (requires arm_close), snap_left, snap_right, snap_top_left, snap_top_right, snap_bottom_left, snap_bottom_right, center, move (requires x and y), or resize (requires width and height).")]
    public static async Task<CallToolResult> window_action(
        PipeClient pipeClient,
        [Description("Window action: minimize, maximize, restore, close, snap_left, snap_right, snap_top_left, snap_top_right, snap_bottom_left, snap_bottom_right, center, move, or resize.")] string action,
        [Description("Arm window close before sending a close action.")] bool armClose = false,
        [Description("X position in pixels (required for move).")] int? x = null,
        [Description("Y position in pixels (required for move).")] int? y = null,
        [Description("Width in pixels (required for resize).")] int? width = null,
        [Description("Height in pixels (required for resize).")] int? height = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<string>();

        // Normalize snake_case to PascalCase for enum parsing (e.g. snap_left -> SnapLeft)
        var normalizedAction = string.Join("", action.Trim().Split('_').Select(p =>
            p.Length > 0 ? char.ToUpperInvariant(p[0]) + p.Substring(1).ToLowerInvariant() : p));

        var actionPayload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Action] = normalizedAction
        };

        if (armClose && string.Equals(normalizedAction, "Close", StringComparison.Ordinal))
        {
            var actionId = Guid.NewGuid().ToString("N");
            var armPayload = new Dictionary<string, object?>
            {
                [AutomationPayloadKeys.Armed] = true,
                [AutomationPayloadKeys.ActionId] = actionId
            };
            actionPayload[AutomationPayloadKeys.ActionId] = actionId;
            var armResponse = await pipeClient.SendCommandAsync(AutomationCommandKind.ArmClose, armPayload, cancellationToken: cancellationToken).ConfigureAwait(false);
            results.Add(ToolCommandFormatter.FormatCommandResponse(armResponse, AutomationCommandKind.ArmClose));
            if (!Sussudio.Tools.AutomationSnapshotFormatter.IsSuccess(armResponse))
            {
                return McpToolResultFactory.FromText(string.Join(Environment.NewLine, results), isError: true);
            }
        }

        if (x.HasValue) actionPayload[AutomationPayloadKeys.X] = x.Value;
        if (y.HasValue) actionPayload[AutomationPayloadKeys.Y] = y.Value;
        if (width.HasValue) actionPayload[AutomationPayloadKeys.Width] = width.Value;
        if (height.HasValue) actionPayload[AutomationPayloadKeys.Height] = height.Value;

        var actionResponse = await pipeClient.SendCommandAsync(AutomationCommandKind.WindowAction, actionPayload, cancellationToken: cancellationToken).ConfigureAwait(false);
        results.Add(ToolCommandFormatter.FormatCommandResponse(actionResponse, AutomationCommandKind.WindowAction));

        return McpToolResultFactory.FromResponse(actionResponse, string.Join(Environment.NewLine, results));
    }

    [McpServerTool, Description("Enter or exit full-screen mode.")]
    public static async Task<CallToolResult> set_full_screen(
        PipeClient pipeClient,
        [Description("True to enter full-screen mode, false to exit.")] bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(
                pipeClient,
                AutomationCommandKind.SetFullScreenEnabled,
                new Dictionary<string, object?> { [AutomationPayloadKeys.Enabled] = enabled },
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerTool, Description("Open the current recordings output folder in File Explorer.")]
    public static async Task<CallToolResult> open_recordings_folder(PipeClient pipeClient, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(
                pipeClient,
                AutomationCommandKind.OpenRecordingsFolder,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

}

[McpServerToolType]
// MCP tools for UI-only settings such as stats visibility and overlay state.
public static class UiSettingsTools
{
    [McpServerTool, Description("Apply the provided UI settings in order: show-all compatibility acknowledgement (no-op), preview monitoring volume, and stats panel visibility. Stops at the first failure; earlier changes remain applied.")]
    public static async Task<CallToolResult> configure_ui(
        PipeClient pipeClient,
        [Description("Compatibility setting. Show-all capture options are always enabled; provided values are acknowledged as a no-op.")] bool? showAllCaptureOptions = null,
        [Description("Preview monitoring volume percentage from 0 to 100.")] double? previewVolumePercent = null,
        [Description("Show or hide the performance stats panel.")] bool? statsVisible = null,
        CancellationToken cancellationToken = default)
        => await ToolCommandFormatter.ExecuteBatchResultAsync(
                pipeClient,
                "No UI setting changes requested.",
                cancellationToken,
                ToolCommandFormatter.Optional(AutomationCommandKind.SetShowAllCaptureOptions, AutomationPayloadKeys.Enabled, showAllCaptureOptions),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetPreviewVolume, AutomationPayloadKeys.PreviewVolumePercent, previewVolumePercent),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetStatsVisible, AutomationPayloadKeys.Visible, statsVisible))
            .ConfigureAwait(false);

    [McpServerTool, Description("Show or hide the settings shelf.")]
    public static async Task<CallToolResult> configure_settings_panel(
        PipeClient pipeClient,
        [Description("True to show the settings shelf, false to hide it.")] bool visible,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?> { [AutomationPayloadKeys.Visible] = visible };
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(pipeClient, AutomationCommandKind.SetSettingsVisible, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool, Description("Show or hide the live frame-time graph overlay.")]
    public static async Task<CallToolResult> configure_frametime_graph(
        PipeClient pipeClient,
        [Description("True to show the frame-time graph overlay, false to hide it.")] bool visible,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?> { [AutomationPayloadKeys.Visible] = visible };
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(pipeClient, AutomationCommandKind.SetFrameTimeOverlayVisible, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool, Description("Show or hide the Flashback timeline panel.")]
    public static async Task<CallToolResult> configure_flashback_timeline(
        PipeClient pipeClient,
        [Description("True to show the Flashback timeline, false to hide it.")] bool visible,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?> { [AutomationPayloadKeys.Visible] = visible };
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(pipeClient, AutomationCommandKind.SetFlashbackTimelineVisible, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool, Description("Show or hide a specific stats section by name.")]
    public static async Task<CallToolResult> configure_stats_section(
        PipeClient pipeClient,
        [Description("Section name (for example Capture, Audio, Pipeline, Recording, Flashback, Performance, Memory, Preview, or Source).")] string section,
        [Description("True to show the section, false to hide it.")] bool visible,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Section] = section,
            [AutomationPayloadKeys.Visible] = visible
        };
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(pipeClient, AutomationCommandKind.SetStatsSectionVisible, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}

[McpServerToolType]
// MCP tools for starting and stopping the live preview.
public static class PreviewTools
{
    [McpServerTool, Description("Start or stop the live preview.")]
    public static async Task<CallToolResult> control_preview(
        PipeClient pipeClient,
        [Description("True to start preview, false to stop.")] bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Enabled] = enabled
        };

        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(
                pipeClient,
                AutomationCommandKind.SetPreviewEnabled,
                payload,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }
}

[McpServerToolType]
// MCP tools for starting and stopping user recordings.
public static class RecordingTools
{
    [McpServerTool, Description("Start or stop recording.")]
    public static async Task<CallToolResult> control_recording(
        PipeClient pipeClient,
        [Description("True to start recording, false to stop.")] bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Enabled] = enabled
        };

        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(
                pipeClient,
                AutomationCommandKind.SetRecordingEnabled,
                payload,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }
}

[McpServerToolType]
// MCP wait helper for polling automation conditions until the app reaches a
// requested observable state.
public static class WaitTools
{
    private const int ResponseTimeoutBufferMs = 5000;

    [McpServerTool, Description("Wait until a condition is met or the timeout expires. Conditions: PreviewFramesActive, PreviewRendererHealthy, AudioSignalPresent, RecordingFileGrowing, RecordingStopped, VerificationReady, HdrModeApplied, PerformancePerfectionMet, HdrVerificationReady, AudioFramesFlowing, and VideoFramesFlowing.")]
    public static async Task<CallToolResult> wait_for_condition(
        PipeClient pipeClient,
        [Description("Condition name to wait for.")] string condition,
        [Description("Timeout in milliseconds (default: 10000).")] int timeoutMs = 10000,
        [Description("Polling interval in milliseconds (default: 250).")] int pollMs = 250,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Condition] = condition,
            [AutomationPayloadKeys.TimeoutMs] = timeoutMs,
            [AutomationPayloadKeys.PollMs] = pollMs
        };

        var responseTimeoutMs = GetWaitForConditionResponseTimeoutMs(timeoutMs);
        var response = await pipeClient.SendCommandAsync(AutomationCommandKind.WaitForCondition, payload, responseTimeoutMs, cancellationToken: cancellationToken).ConfigureAwait(false);

        var builder = new StringBuilder();
        builder.AppendLine(AutomationSnapshotFormatter.IsSuccess(response) ? "Condition result: MET" : "Condition result: NOT MET");
        builder.AppendLine($"Message: {AutomationSnapshotFormatter.Get(response, "Message", "No message.")}");

        if (response.TryGetProperty("Data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            builder.AppendLine($"Condition: {AutomationSnapshotFormatter.Get(data, "condition")}");
            builder.AppendLine($"Met: {AutomationSnapshotFormatter.Get(data, "met")}");
            builder.AppendLine($"TimeoutMs: {AutomationSnapshotFormatter.Get(data, "timeoutMs")}");
            builder.AppendLine($"PollMs: {AutomationSnapshotFormatter.Get(data, "pollMs")}");
        }

        return McpToolResultFactory.FromResponse(response, builder.ToString().TrimEnd());
    }

    internal static int GetWaitForConditionResponseTimeoutMs(int timeoutMs)
    {
        var requestedResponseTimeoutMs = (long)timeoutMs + ResponseTimeoutBufferMs;
        var catalogResponseTimeoutMs = AutomationPipeProtocol.GetDefaultResponseTimeout(AutomationCommandKind.WaitForCondition);
        var responseTimeoutMs = Math.Max(requestedResponseTimeoutMs, catalogResponseTimeoutMs);
        return responseTimeoutMs > int.MaxValue
            ? int.MaxValue
            : (int)responseTimeoutMs;
    }
}

[McpServerToolType]
// MCP tools for Flashback timeline playback, export, and backend settings.
public static class FlashbackTools
{
    [McpServerTool, Description("Enable or disable the Flashback rolling buffer. Disable it before dedicated LibAv recording verification.")]
    public static async Task<CallToolResult> flashback_enabled(
        PipeClient pipeClient,
        [Description("True to enable Flashback, false to disable it.")] bool enabled,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(
                pipeClient,
                AutomationCommandKind.SetFlashbackEnabled,
                payload: new Dictionary<string, object?> { [AutomationPayloadKeys.Enabled] = enabled },
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerTool, Description("Restart Flashback to apply deferred settings. This clears the current rolling buffer.")]
    public static async Task<CallToolResult> flashback_apply(PipeClient pipeClient, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(
                pipeClient,
                AutomationCommandKind.RestartFlashback,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerTool, Description("Apply the provided Flashback settings in order: rolling-buffer duration, then GPU decode. Stops at the first failure; earlier changes remain applied. Call flashback_apply to restart Flashback when needed.")]
    public static async Task<CallToolResult> flashback_settings(
        PipeClient pipeClient,
        [Description("Rolling-buffer duration in minutes. Allowed values: 1, 2, 5, 10, 15, or 30.")] int? bufferMinutes = null,
        [Description("True to enable Flashback GPU decode, false to disable it.")] bool? gpuDecode = null,
        CancellationToken cancellationToken = default)
        => await ToolCommandFormatter.ExecuteBatchResultAsync(
                pipeClient,
                "No Flashback setting changes requested.",
                cancellationToken,
                ToolCommandFormatter.Optional(AutomationCommandKind.SetFlashbackBufferMinutes, AutomationPayloadKeys.Minutes, bufferMinutes),
                ToolCommandFormatter.Optional(AutomationCommandKind.SetFlashbackGpuDecode, AutomationPayloadKeys.Enabled, gpuDecode))
            .ConfigureAwait(false);

    [McpServerTool, Description("List all Flashback buffer segments with their file paths, durations, and frame counts.")]
    public static async Task<CallToolResult> flashback_segments(PipeClient pipeClient, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var response = await pipeClient.SendCommandAsync(AutomationCommandKind.FlashbackGetSegments, cancellationToken: cancellationToken).ConfigureAwait(false);

        var builder = new StringBuilder();
        builder.AppendLine(ToolCommandFormatter.FormatCommandResponse(response, AutomationCommandKind.FlashbackGetSegments));

        if (response.TryGetProperty("Data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            builder.AppendLine($"Data: {data}");
        }

        return McpToolResultFactory.FromResponse(response, builder.ToString().TrimEnd());
    }

    [McpServerTool, Description("Control Flashback playback and markers: play, pause, go_live, seek, begin_scrub, update_scrub, end_scrub, set_in_point, set_out_point, or clear_in_out_points.")]
    public static async Task<CallToolResult> flashback_action(
        PipeClient pipeClient,
        [Description("Action: play, pause, go_live, seek, begin_scrub, update_scrub, end_scrub, set_in_point, set_out_point, or clear_in_out_points.")] string action,
        [Description("Position in milliseconds (required for seek, begin_scrub, and update_scrub; optional for end_scrub).")] double? positionMs = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(action))
        {
            return McpToolResultFactory.FromText(
                "Flashback action is required. Expected play, pause, go_live, seek, begin_scrub, update_scrub, end_scrub, set_in_point, set_out_point, or clear_in_out_points.",
                isError: true);
        }

        var normalizedAction = action.Replace("_", "-").ToLowerInvariant();
        if (!AutomationFlashbackValidation.ValidActionNames.Contains(normalizedAction))
        {
            return McpToolResultFactory.FromText(
                "Flashback action must be one of: play, pause, go_live, seek, begin_scrub, update_scrub, end_scrub, set_in_point, set_out_point, clear_in_out_points.",
                isError: true);
        }

        if (AutomationFlashbackValidation.RequiresPositionMs(normalizedAction) && !positionMs.HasValue)
        {
            return McpToolResultFactory.FromText("Flashback seek, begin_scrub, and update_scrub require positionMs.", isError: true);
        }

        var payload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Action] = normalizedAction
        };

        if (positionMs.HasValue)
        {
            try
            {
                AutomationFlashbackValidation.ValidatePositionMs(positionMs.Value);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return McpToolResultFactory.FromText(ex.Message, isError: true);
            }

            payload[AutomationPayloadKeys.PositionMs] = positionMs.Value;
        }

        return await ToolCommandFormatter.ExecuteAndFormatResultAsync(
                pipeClient,
                AutomationCommandKind.FlashbackAction,
                payload: payload,
                detail: normalizedAction,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerTool, Description("Export the Flashback rolling buffer to an MP4 file (either the most recent N seconds or the active in/out selection). Refuses to overwrite an existing file; choose a destination path that does not exist.")]
    public static async Task<CallToolResult> flashback_export(
        PipeClient pipeClient,
        [Description("Number of recent seconds to export from the buffer (default: 300).")] double seconds = 300,
        [Description("Output file path (default: temp/flashback_export_<timestamp>.mp4).")] string? outputPath = null,
        [Description("True to export the active in/out selection instead of the most recent N seconds.")] bool useSelectionRange = false,
        [Description("Deprecated compatibility flag. Existing destination files are never overwritten, even when true.")] bool force = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(seconds) || seconds <= 0 || seconds > TimeSpan.MaxValue.TotalSeconds)
        {
            return McpToolResultFactory.FromText(
                "Flashback export seconds must be finite, greater than zero, and within TimeSpan range.",
                isError: true);
        }

        outputPath ??= $"temp/flashback_export_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";

        var payload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Seconds] = seconds,
            [AutomationPayloadKeys.OutputPath] = outputPath,
            [AutomationPayloadKeys.UseSelectionRange] = useSelectionRange,
            [AutomationPayloadKeys.Force] = force
        };

        var response = await pipeClient.SendCommandAsync(AutomationCommandKind.FlashbackExport, payload, cancellationToken: cancellationToken).ConfigureAwait(false);

        var builder = new StringBuilder();
        builder.AppendLine(ToolCommandFormatter.FormatCommandResponse(response, AutomationCommandKind.FlashbackExport));
        builder.AppendLine(useSelectionRange
            ? $"Requested: selected range -> {outputPath}"
            : $"Requested: {seconds}s -> {outputPath}");

        if (response.TryGetProperty("Data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var failureKind = AutomationSnapshotFormatter.Get(data, "FailureKind", string.Empty);
            if (!string.IsNullOrWhiteSpace(failureKind))
            {
                builder.AppendLine($"FailureKind: {failureKind}");
            }

            builder.AppendLine($"Data: {data}");
        }

        return McpToolResultFactory.FromResponse(response, builder.ToString().TrimEnd());
    }
}

[McpServerToolType]
// MCP tools for verifying recordings and exported Flashback files.
public static class VerificationTools
{
    [McpServerTool, Description("Run ffprobe validation on the most recent recording, checking codec, resolution, and HDR metadata parity.")]
    public static async Task<CallToolResult> verify_recording(PipeClient pipeClient, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var response = await pipeClient.SendCommandAsync(AutomationCommandKind.VerifyLastRecording, cancellationToken: cancellationToken).ConfigureAwait(false);
        var message = AutomationSnapshotFormatter.Get(response, "Message", "No message.");

        if (!TryGetVerification(response, out var verification))
        {
            return McpToolResultFactory.FromResponse(response, message);
        }

        return McpToolResultFactory.FromResponse(response, BuildRecordingVerificationText(response, verification, message));
    }

    [McpServerTool, Description("Run programmatic assertions against the current application state snapshot. Each assertion specifies a field name, operator (eq, neq, gt, gte, lt, lte, or contains), and expected value.")]
    public static async Task<CallToolResult> assert_snapshot(
        PipeClient pipeClient,
        [Description("JSON array of assertion objects with field, op, and value properties.")] string assertions,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParseAssertionArray(assertions, out var parsedAssertions, out var parseError))
        {
            return McpToolResultFactory.FromText(parseError, isError: true);
        }

        var payload = new Dictionary<string, object?>
        {
            [AutomationPayloadKeys.Assertions] = parsedAssertions
        };

        var response = await pipeClient.SendCommandAsync(AutomationCommandKind.AssertSnapshot, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        return McpToolResultFactory.FromResponse(response, BuildSnapshotAssertionText(response));
    }

    [McpServerTool, Description("Run ffprobe validation on an arbitrary media file, checking codec, resolution, and HDR metadata.")]
    public static async Task<CallToolResult> verify_file(
        PipeClient pipeClient,
        [Description("Absolute path to the media file to verify.")] string filePath,
        [Description("Optional verifier profile, such as flashback-export for Flashback exports whose codec may differ from the selected recording format.")] string? verificationProfile = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new Dictionary<string, object?> { [AutomationPayloadKeys.FilePath] = filePath };
        if (!string.IsNullOrWhiteSpace(verificationProfile))
        {
            payload[AutomationPayloadKeys.VerificationProfile] = verificationProfile;
        }

        var response = await pipeClient.SendCommandAsync(AutomationCommandKind.VerifyFile, payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        var message = AutomationSnapshotFormatter.Get(response, "Message", "No message.");

        if (!TryGetVerification(response, out var verification))
        {
            return McpToolResultFactory.FromResponse(response, message);
        }

        return McpToolResultFactory.FromResponse(response, BuildFileVerificationText(filePath, response, verification, message));
    }

    private static bool TryParseAssertionArray(string assertions, out JsonElement parsedAssertions, [NotNullWhen(false)] out string? error)
    {
        parsedAssertions = default;
        error = null;

        if (string.IsNullOrWhiteSpace(assertions))
        {
            error = "The assertions parameter must be a JSON array string.";
            return false;
        }

        try
        {
            using var assertionsDocument = JsonDocument.Parse(assertions);
            if (assertionsDocument.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "The assertions parameter must be a JSON array string.";
                return false;
            }

            parsedAssertions = assertionsDocument.RootElement.Clone();
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid assertions JSON: {ex.Message}";
            return false;
        }
    }

    private static bool TryGetVerification(JsonElement response, out JsonElement verification)
    {
        verification = default;

        if (response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("Data", out var data) &&
            data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("Verification", out verification) &&
            verification.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        if (response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("Snapshot", out var snapshot) &&
            snapshot.ValueKind == JsonValueKind.Object &&
            snapshot.TryGetProperty("LastVerification", out verification) &&
            verification.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        return false;
    }

    private static string BuildRecordingVerificationText(JsonElement response, JsonElement verification, string message)
    {
        var builder = new StringBuilder();
        builder.AppendLine(AutomationSnapshotFormatter.IsSuccess(response) ? "== Recording Verification: PASS ==" : "== Recording Verification: FAIL ==");
        builder.AppendLine($"Message: {message}");
        builder.AppendLine($"Output: {AutomationSnapshotFormatter.Get(verification, "OutputPath")} | Exists: {AutomationSnapshotFormatter.Get(verification, "FileExists")} | Size: {AutomationSnapshotFormatter.Get(verification, "FileSizeBytes")} bytes");
        builder.AppendLine($"Mode: {AutomationSnapshotFormatter.Get(verification, "VerificationMode")} | Codec: {AutomationSnapshotFormatter.Get(verification, "DetectedVideoCodec")} | Pixel Format: {AutomationSnapshotFormatter.Get(verification, "DetectedPixelFormat")}");
        builder.AppendLine($"Resolution: {AutomationSnapshotFormatter.Get(verification, "DetectedWidth")} x {AutomationSnapshotFormatter.Get(verification, "DetectedHeight")} | FPS: {AutomationSnapshotFormatter.Get(verification, "DetectedFrameRate")}");
        builder.AppendLine($"HDR: Level={AutomationSnapshotFormatter.Get(verification, "HdrVerificationLevel")} Metadata={AutomationSnapshotFormatter.Get(verification, "HdrMetadataPresent")} Colorimetry={AutomationSnapshotFormatter.Get(verification, "HdrColorimetryValid")} Mastering={AutomationSnapshotFormatter.Get(verification, "HdrMasteringMetadataPresent")}");
        builder.AppendLine(FormatJsonArrayList(verification, "Mismatches", "Mismatches"));

        return builder.ToString().TrimEnd();
    }

    private static string BuildSnapshotAssertionText(JsonElement response)
    {
        var builder = new StringBuilder();
        builder.AppendLine(AutomationSnapshotFormatter.IsSuccess(response) ? "Snapshot assertions: PASS" : "Snapshot assertions: FAIL");
        builder.AppendLine($"Message: {AutomationSnapshotFormatter.Get(response, "Message", "No message.")}");

        if (response.TryGetProperty("Data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            builder.AppendLine($"Assertions: {AutomationSnapshotFormatter.Get(data, "assertions")}");
            builder.AppendLine($"Passed: {AutomationSnapshotFormatter.Get(data, "passed")}");

            if (data.TryGetProperty("failures", out var failures) && failures.ValueKind == JsonValueKind.Array)
            {
                builder.AppendLine(FormatJsonArrayList(failures, "Failures"));
            }
        }

        return builder.ToString().TrimEnd();
    }

    private static string BuildFileVerificationText(string filePath, JsonElement response, JsonElement verification, string message)
    {
        var builder = new StringBuilder();
        builder.AppendLine(AutomationSnapshotFormatter.IsSuccess(response) ? "== File Verification: PASS ==" : "== File Verification: FAIL ==");
        builder.AppendLine($"Message: {message}");
        builder.AppendLine($"File: {filePath} | Exists: {AutomationSnapshotFormatter.Get(verification, "FileExists")} | Size: {AutomationSnapshotFormatter.Get(verification, "FileSizeBytes")} bytes");
        builder.AppendLine($"Codec: {AutomationSnapshotFormatter.Get(verification, "DetectedVideoCodec")} | Pixel Format: {AutomationSnapshotFormatter.Get(verification, "DetectedPixelFormat")}");
        builder.AppendLine($"Resolution: {AutomationSnapshotFormatter.Get(verification, "DetectedWidth")} x {AutomationSnapshotFormatter.Get(verification, "DetectedHeight")} | FPS: {AutomationSnapshotFormatter.Get(verification, "DetectedFrameRate")}");

        return builder.ToString().TrimEnd();
    }

    private static string FormatJsonArrayList(JsonElement parent, string propertyName, string label)
    {
        if (parent.TryGetProperty(propertyName, out var values) && values.ValueKind == JsonValueKind.Array)
        {
            return FormatJsonArrayList(values, label);
        }

        return $"{label}: None";
    }

    private static string FormatJsonArrayList(JsonElement values, string label)
    {
        var valueList = values.EnumerateArray()
            .Select(value => value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        return valueList.Count == 0
            ? $"{label}: None"
            : $"{label}: {string.Join("; ", valueList)}";
    }
}
