# AutomationClient

Lightweight command-line transport for Sussudio's named-pipe automation API. For
day-to-day operator and agent workflows, prefer `ssctl` (see [tools/README.md](../README.md)).

## Build

```powershell
dotnet build tools/AutomationClient/AutomationClient.csproj -c Debug
```

## Usage

```powershell
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command GetSnapshot --token codex-local --pretty
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command SetPreviewEnabled --token codex-local --payload '{"enabled":true}'
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command SetFrameRate --token codex-local --payload-kv frameRate=60
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command SetVideoFormat --token codex-local --payload-kv videoFormat=MJPG
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command GetLogTail --token codex-local --payload-kv maxEntries=50 --payload-kv exclude=NATIVEXU_AT --pretty
```

## Notes

- Commands can be passed either by name (`GetSnapshot`) or by numeric ID; `AutomationClient` resolves names to the server's wire IDs automatically.
- `--payload` expects a valid JSON object string.
- `--payload-kv` can be repeated for shell-friendly, quote-safe parameters (`enabled=true`, `frameRate=60`, `format=HEVC (MP4)`).
- Pass `--pipe` / `-p` to override `SUSSUDIO_AUTOMATION_PIPE` and the default `SussudioAutomation` pipe.
