# Diagnostic Composition Compatibility Fixtures

Golden outputs captured from `ssctl.dll` (SHA-256
`1D2C51A0AEB9D7526256008B4E1F08D667ECB5E64183AB5B8A5F4B3E8AD9D760`) before
removing the intermediate diagnostic result projection layers.

- `retained-analysis.json` — All 197 serialized result fields seeded with
  distinct deterministic values so field swaps or omissions fail immediately.
- `playback-metrics.json` — Playback metric extraction when playback was
  observed vs. unobserved, including retained counters and observed-only defaults.
- `scenarios.json` — Public scenario names in catalog order and each scenario's
  Flashback export verification filename (`null` when none).

Tests invoke managed result, metric, and catalog code only (no live session or
devices) and never regenerate these files. Update them only for an intentional
contract change.
