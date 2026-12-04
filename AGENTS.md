# Sussudio Agent Guide

Subsystem owners and runtime invariants: `docs/architecture/AGENT_MAP.md`.

## Hard Safety Rails

- Do not silently fall back from HDR or selected recording codecs.
- Do not reintroduce blocking waits into source-reader hot paths.
- Do not change automation command IDs, names, or wire protocol behavior without updating every consumer and test.
- Do not claim work is complete if validation was skipped or failed.

## Failure Modes In This Repo

- The app source is under `Sussudio/`.
- Named-pipe automation is more than app plus dispatcher. Check shared contracts, `ssctl`, MCP, AutomationClient, PowerShell helper scripts, and tests.
- When trimming usings or dependencies, search for type names as well as method calls.

## Validation

After meaningful code changes run `powershell -NoProfile -File scripts\validate.ps1` (add `-ClearToolLocks` when a running tool locks build outputs) and read `artifacts/validation.json`. Automated checks do not prove live capture, audio output, HDR display correctness, or recording playback; say so when those behaviors change.
