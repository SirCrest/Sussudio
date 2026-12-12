using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Sussudio.Services.Runtime;

// Persisted user preferences. Missing nullable values mean "use current app
// defaults" so new settings can be added without breaking older installs.
public class UserSettings
{
    public string? SelectedDeviceId { get; set; }
    public string? OutputPath { get; set; }
    public string? SelectedRecordingFormat { get; set; }
    public string? SelectedQuality { get; set; }
    public string? SelectedPreset { get; set; }
    public string? SelectedSplitEncodeMode { get; set; }
    public double? CustomBitrateMbps { get; set; }
    public bool? IsHdrEnabled { get; set; }
    public bool? IsAudioEnabled { get; set; }
    public bool? IsAudioPreviewEnabled { get; set; }
    public bool? IsCustomAudioInputEnabled { get; set; }
    public string? SelectedAudioInputDeviceId { get; set; }
    public bool? IsMicrophoneEnabled { get; set; }
    public string? SelectedMicrophoneDeviceId { get; set; }
    public double? MicrophoneVolume { get; set; }
    public double? PreviewVolume { get; set; }
    public bool? IsStatsVisible { get; set; }
    public string? SelectedDeviceAudioMode { get; set; }
    public double? AnalogAudioGainPercent { get; set; }
    public bool? FlashbackGpuDecode { get; set; }
    public int? FlashbackBufferMinutes { get; set; }
    public string? SelectedVideoFormat { get; set; }
    public bool? MjpegGpuDecode { get; set; }
}

[JsonSerializable(typeof(UserSettings))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class SettingsJsonContext : JsonSerializerContext;

// LocalAppData settings store for the WinUI app. Load is forgiving and Save is
// serialized so UI updates cannot corrupt the JSON file.
public static class SettingsService
{
    private static readonly object _lock = new();
    private static int _startupPrewarmStarted;
    private static Task<(UserSettings Settings, bool LoadedFromFile)>? _prewarmedLoadTask;

    internal static void BeginStartupPrewarm()
    {
        if (Interlocked.Exchange(ref _startupPrewarmStarted, 1) != 0)
        {
            return;
        }

        _prewarmedLoadTask = Task.Run(() =>
        {
            var loaded = LoadWithPresence();
            StartupTiming.MarkOnce("prewarm_settings_done");
            return loaded;
        });
    }

    internal static string? TryPeekPrewarmedSelectedDeviceId()
    {
        var task = Volatile.Read(ref _prewarmedLoadTask);
        return task is { IsCompletedSuccessfully: true }
            ? task.Result.Settings.SelectedDeviceId
            : null;
    }

    internal static bool TryTakePrewarmedLoad(out UserSettings settings, out bool loadedFromFile)
    {
        var task = Interlocked.Exchange(ref _prewarmedLoadTask, null);
        if (task == null)
        {
            settings = null!;
            loadedFromFile = false;
            return false;
        }

        var loaded = task.GetAwaiter().GetResult();
        settings = loaded.Settings;
        loadedFromFile = loaded.LoadedFromFile;
        return true;
    }

    private static string GetSettingsDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sussudio");

    private static string GetSettingsFilePath()
        => Path.Combine(GetSettingsDirectory(), "settings.json");

    public static UserSettings Load()
        => LoadWithPresence().Settings;

    internal static (UserSettings Settings, bool LoadedFromFile) LoadWithPresence()
    {
        var settingsFilePath = GetSettingsFilePath();
        lock (_lock)
        {
            return LoadFromFileWithPresence(settingsFilePath);
        }
    }

    internal static UserSettings LoadFromFile(string settingsFilePath)
        => LoadFromFileWithPresence(settingsFilePath).Settings;

    internal static string Serialize(UserSettings settings)
        => JsonSerializer.Serialize(settings, SettingsJsonContext.Default.UserSettings);

    private static (UserSettings Settings, bool LoadedFromFile) LoadFromFileWithPresence(string settingsFilePath)
    {
        try
        {
            if (!File.Exists(settingsFilePath))
            {
                Logger.Log("SETTINGS_LOAD: no settings file found, using defaults.");
                return (new UserSettings(), false);
            }

            var json = File.ReadAllText(settingsFilePath);
            var settings = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.UserSettings);
            if (settings == null)
            {
                Logger.Log("SETTINGS_LOAD: deserialization returned null, using defaults.");
                return (new UserSettings(), false);
            }

            Logger.Log($"SETTINGS_LOAD: loaded from {settingsFilePath}");
            return (settings, true);
        }
        catch (Exception ex)
        {
            Logger.Log($"SETTINGS_LOAD: failed to load ({ex.GetType().Name}: {ex.Message}), using defaults.");
            return (new UserSettings(), false);
        }
    }

    public static bool Save(UserSettings settings, out string failure)
    {
        var settingsFilePath = GetSettingsFilePath();
        lock (_lock)
        {
            return SaveToFile(settings, settingsFilePath, out failure);
        }
    }

    internal static bool SaveToFile(UserSettings settings, string settingsFilePath, out string failure)
    {
        failure = string.Empty;
        try
        {
            var settingsDirectory = Path.GetDirectoryName(settingsFilePath);
            if (!string.IsNullOrWhiteSpace(settingsDirectory))
            {
                Directory.CreateDirectory(settingsDirectory);
            }

            var json = JsonSerializer.Serialize(settings, SettingsJsonContext.Default.UserSettings);
            var tempPath = settingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, settingsFilePath, overwrite: true);
            Logger.Log($"SETTINGS_SAVE: saved to {settingsFilePath}");
            return true;
        }
        catch (Exception ex)
        {
            failure = $"{ex.GetType().Name}: {ex.Message}";
            Logger.Log($"SETTINGS_SAVE: failed ({failure})");
            return false;
        }
    }
}
