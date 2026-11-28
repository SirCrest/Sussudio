# Automation Snapshot Compatibility Fixtures

Golden outputs captured from `BuildAutomationSnapshot` at commit `db57ef5b`
before removing its copy-only projection layers.

- **App DLL SHA-256:** `22F943F4009EB12C1C6367726F88D047E9874143C9276295C2492244C3BDAC29`
- **Snapshot projection source SHA-256:** `7921C8D90EEB76C5F9754C561359AEAD43784CE225E9A70A0458966A64EB0691`
- **Flashback projection source SHA-256:** `F98CEAA14440B7DE7BD765A91C9D96F8B38AF8CB7D70E25EE60029C4D9B7B90F`

## Files and behavior

- `populated.json` — All 797 serialized fields produced from deterministic,
  distinct values across all 18 captured inputs (varied booleans, two-element
  arrays, normalization/fallback inputs, and a fixed telemetry age).
- `defaults.json` — All 797 fields from default and nullable inputs, including
  computed defaults that differ from DTO initializers.

`AutomationSnapshotRegressionFixture.BuildResult` runs against an uninitialized
hub with explicit threshold/verification state — no providers, timers, or
devices start.

Retired fields (`RecordingCuda*`, `PreviewGpuSignal*`, `PreviewGpuPositionMs`,
`PreviewGpuPositionEventCount`) are listed in `RetiredFixtureFields` so
remaining field sequence numbers stay unchanged. `previewRuntime.StartupStrategy`
is pinned explicitly to `CpuSoftwareBitmap` because enum inputs use
`ordinal % memberCount`.

Tests compare every field by name, JSON kind, and value, and never regenerate
these files. Update them only for an intentional wire-contract change.
