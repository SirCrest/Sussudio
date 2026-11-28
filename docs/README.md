# Documentation

This directory holds Sussudio's architecture references, operational guides, and
dated engineering investigations.

## Active references

- [Agent map](architecture/AGENT_MAP.md) — Subsystem layout, file ownership, and runtime invariants.
- [Automation contracts](architecture/AUTOMATION_CONTRACTS.md) — Named-pipe JSON protocol, authentication, and command consumers.
- [Performance telemetry](architecture/performance-telemetry.md) — Histograms, frame tracing, sensors, tuning knobs, agent senses (audio probe and UI automation), and experiment playbooks.
- [Portable prerelease process](release-process.md) — Reliability gates, Azure Artifact Signing, FFmpeg manifest checks, and GitHub release steps.
- [Architecture cleanup plan](architecture/cleanup-plan.md) — Refactoring guardrails, open structural priorities, and rationale for retained large files.
- [Defragmentation policy](architecture/Sussudio-Defragmentation-Goal.md) — File-size and partial-class standards, paired with the [generated baseline](architecture/Sussudio-Defragmentation-Baseline.generated.md).

## Related guides outside `docs/`

- [Repository overview](../README.md) — Features, requirements, and build commands.
- [Agent guide](../AGENTS.md) — Engineering standards, testing policy, validation, and dead-surface checks.
- [Tooling guide](../tools/README.md) — `ssctl`, MCP server, hardware probes, shared sources, and operational scripts.
- [AutomationClient usage](../tools/AutomationClient/README.md) — Low-level named-pipe CLI examples.
- [Test suite guide](../tests/Sussudio.Tests/MIGRATION.md) — xUnit layout, `net8.0` targeting constraints, and remaining test cleanup.

## Roadmap

- [Stream Deck plugin scope](stream-deck-plugin-scope.md) — Planned named-pipe protocol and authentication contract for a future Stream Deck plugin.

## Research and audits (point-in-time)

Dated investigations and audits kept for historical context and open follow-ups:

- [Preview performance implementation (2026-09-04)](research/preview-performance-2026-09-04.md) — Native compositor frame-time graph, shared stats sampler, and bounded input-view cache.
- [Latency and frame-time research (2026-09-28)](research/latency-frame-time-2026-09-28.md) — Code-level pipeline latency audit, OS/library adoption notes, and implemented low-risk fixes.
- [Flashback responsiveness research (2026-10-02)](research/flashback-responsiveness-2026-10-02.md) — 4K60 HEVC scrub/play/pause measurements, A/V drift diagnosis, and Phases A–D implementations.
- [Test suite audit (2026-10-02)](research/test-suite-audit-2026-10-02.md) — Classification of the xUnit suite, mutation checks, and pruning results.
