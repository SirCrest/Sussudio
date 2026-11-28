# AutomationClient

Lightweight command-line transport for Sussudio's named-pipe automation API.

## Build

```powershell
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'
$env:DOTNET_CLI_HOME=(Resolve-Path 'temp').Path
dotnet build tools/AutomationClient/AutomationClient.csproj -c Debug
```

## Usage

```powershell
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command GetSnapshot --token codex-local --pretty
```

```powershell
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command SetPreviewEnabled --token codex-local --payload '{"enabled":true}'
```

```powershell
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command SetFrameRate --token codex-local --payload-kv frameRate=60
```

```powershell
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command SetVideoFormat --token codex-local --payload-kv videoFormat=MJPG
```

```powershell
.\tools\AutomationClient\bin\Debug\net8.0\AutomationClient.exe --command GetLogTail --token codex-local --payload-kv maxEntries=50 --payload-kv exclude=NATIVEXU_AT --pretty
```

## Notes

- Commands can be passed either by name (`GetSnapshot`) or by numeric ID.
- `--payload` expects a valid JSON object string.
- `--payload-kv` can be repeated for shell-friendly, quote-safe parameters (`enabled=true`, `frameRate=60`, `format=HEVC (MP4)`).
- The server uses numeric command IDs on the wire; `AutomationClient` resolves command names automatically.
