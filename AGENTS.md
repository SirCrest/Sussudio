# Sussudio

After code changes run `powershell -NoProfile -File scripts\validate.ps1` and read `artifacts/validation.json`. Do not claim work is complete if validation was skipped or failed.

After merging validated changes to `main` (or when delivering a stable Release build), run `powershell -NoProfile -File scripts/Update-LatestBuild.ps1` so the primary repo's `latest-build\Sussudio.exe` shortcut stays on the latest self-contained Release build. Never overwrite `latest-build` with Debug or unmerged WIP builds unless explicitly asked.
