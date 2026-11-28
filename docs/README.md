# Documentation

This directory holds Sussudio's architecture references and operational guides.

## Active references

- [Agent map](architecture/AGENT_MAP.md) — Subsystem layout, file ownership, and runtime invariants.
- [Automation contracts](architecture/AUTOMATION_CONTRACTS.md) — Named-pipe JSON protocol, authentication, and command consumers.
- [Performance telemetry](architecture/performance-telemetry.md) — Histograms, frame tracing, sensors, tuning knobs, agent senses (audio probe and UI automation), and experiment playbooks.
- [Portable prerelease process](release-process.md) — Reliability gates, Azure Artifact Signing, FFmpeg manifest checks, and GitHub release steps.

## Related guides outside `docs/`

- [Repository overview](../README.md) — Features, requirements, and build commands.
- [Agent guide](../AGENTS.md) — Engineering standards, testing policy, validation, and dead-surface checks.
- [Tooling guide](../tools/README.md) — `ssctl`, MCP server, hardware probes, shared sources, and operational scripts.
- [AutomationClient usage](../tools/AutomationClient/README.md) — Low-level named-pipe CLI examples.
- [Test suite guide](../tests/Sussudio.Tests/MIGRATION.md) — xUnit layout, `net8.0` targeting constraints, and remaining test cleanup.

## Roadmap

- [Stream Deck plugin scope](stream-deck-plugin-scope.md) — Planned named-pipe protocol and authentication contract for a future Stream Deck plugin.
