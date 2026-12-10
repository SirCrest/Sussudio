<#
.SYNOPSIS
Publishes the self-contained x64 Release build of Sussudio and mirrors it into
the primary repository's latest-build\ directory.

.DESCRIPTION
Keeps <primary-repo>\latest-build\Sussudio.exe on the latest stable Release
build across both the main checkout and linked git worktrees.

Default behavior (direct invocation):
  - Requires a clean checkout on 'main' (or HEAD matching origin/main) unless
    -Force is passed.
  - Publishes Sussudio\Sussudio.csproj with -c Release -p:Platform=x64
    -p:PublishProfile=win-x64 (unless -SkipPublish -SourceDir is supplied).
  - Refuses to modify latest-build\ if latest-build\Sussudio.exe is running so
    an active capture/recording is never corrupted by partial DLL replacement.
  - Mirrors via robocopy /MIR and writes latest-build\build-info.json.

Automatic mode (-Auto, used by MSBuild AfterTargets="Publish" and git post-merge):
  - Silently skips (exit 0) if the checkout is not clean on 'main' or if
    latest-build\Sussudio.exe is currently running.

Hook installation (-InstallHook):
  - Installs a git post-merge hook in the primary repository's .git/hooks/
    directory that runs this script in -Auto mode after pulls/merges on 'main'.
#>

param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot),
    [string]$Destination = "",
    [string]$SourceDir = "",
    [string]$Configuration = "Release",
    [switch]$SkipPublish,
    [switch]$Restore,
    [switch]$Auto,
    [switch]$Force,
    [switch]$InstallHook
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Resolve-FullPath {
    param([Parameter(Mandatory = $true)][string]$Path)
    return [System.IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
}

function Invoke-GitCapture {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string[]]$Args
    )

    try {
        $output = & git -C $RepoRoot @Args 2>$null
        if ($LASTEXITCODE -ne 0) {
            return $null
        }
        return (($output | Out-String).Trim())
    }
    catch {
        return $null
    }
}

function Resolve-PrimaryRepoRoot {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)

    $commonDir = Invoke-GitCapture -RepoRoot $RepoRoot -Args @("rev-parse", "--path-format=absolute", "--git-common-dir")
    if (-not [string]::IsNullOrWhiteSpace($commonDir)) {
        $normalizedCommon = Resolve-FullPath -Path $commonDir
        if ([System.IO.Path]::GetFileName($normalizedCommon) -ieq ".git") {
            $parent = Split-Path -Parent $normalizedCommon
            if (-not [string]::IsNullOrWhiteSpace($parent) -and (Test-Path -LiteralPath $parent -PathType Container)) {
                return (Resolve-FullPath -Path $parent)
            }
        }
    }

    return (Resolve-FullPath -Path $RepoRoot)
}

function Get-GitContext {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)

    $commit = Invoke-GitCapture -RepoRoot $RepoRoot -Args @("rev-parse", "HEAD")
    $branch = Invoke-GitCapture -RepoRoot $RepoRoot -Args @("symbolic-ref", "--short", "-q", "HEAD")
    $originMain = Invoke-GitCapture -RepoRoot $RepoRoot -Args @("rev-parse", "--verify", "-q", "origin/main")
    $statusText = Invoke-GitCapture -RepoRoot $RepoRoot -Args @("status", "--porcelain")
    $isGitRepo = -not [string]::IsNullOrWhiteSpace($commit)
    $isClean = $isGitRepo -and [string]::IsNullOrWhiteSpace($statusText)
    $isMainBranch = ($branch -eq "main")
    $matchesOriginMain = $isGitRepo -and (-not [string]::IsNullOrWhiteSpace($originMain)) -and ($commit -eq $originMain)

    return [pscustomobject]@{
        IsGitRepo         = $isGitRepo
        Commit            = $commit
        Branch            = if ($branch) { $branch } else { "DETACHED" }
        OriginMainCommit  = $originMain
        IsClean           = $isClean
        IsMainBranch      = $isMainBranch
        MatchesOriginMain = $matchesOriginMain
    }
}

function Test-ExecutableLocked {
    param([Parameter(Mandatory = $true)][string]$ExePath)

    if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        return $false
    }

    $fullExe = Resolve-FullPath -Path $ExePath

    try {
        $procs = Get-CimInstance -ClassName Win32_Process -Filter "Name='Sussudio.exe'" -ErrorAction SilentlyContinue
        foreach ($proc in $procs) {
            if (-not [string]::IsNullOrWhiteSpace($proc.ExecutablePath)) {
                if ((Resolve-FullPath -Path $proc.ExecutablePath) -ieq $fullExe) {
                    return $true
                }
            }
        }
    }
    catch {
        # Fall back to direct file-share probe below.
    }

    try {
        $stream = [System.IO.File]::Open(
            $fullExe,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::ReadWrite,
            [System.IO.FileShare]::None)
        $stream.Dispose()
        return $false
    }
    catch [System.IO.IOException] {
        return $true
    }
    catch [System.UnauthorizedAccessException] {
        return $true
    }
}

function Install-PostMergeHook {
    param(
        [Parameter(Mandatory = $true)][string]$PrimaryRoot,
        [switch]$ForceOverwrite
    )

    $commonDir = Invoke-GitCapture -RepoRoot $PrimaryRoot -Args @("rev-parse", "--path-format=absolute", "--git-common-dir")
    if ([string]::IsNullOrWhiteSpace($commonDir)) {
        throw "Cannot install git hook: '$PrimaryRoot' is not a git repository."
    }

    $hooksDir = Join-Path (Resolve-FullPath -Path $commonDir) "hooks"
    if (-not (Test-Path -LiteralPath $hooksDir -PathType Container)) {
        New-Item -ItemType Directory -Path $hooksDir -Force | Out-Null
    }

    $hookPath = Join-Path $hooksDir "post-merge"
    $marker = "# sussudio-latest-build-hook"
    if ((Test-Path -LiteralPath $hookPath -PathType Leaf) -and -not $ForceOverwrite) {
        $existing = Get-Content -LiteralPath $hookPath -Raw
        if ($existing -notmatch [regex]::Escape($marker)) {
            throw "An existing custom post-merge hook was found at '$hookPath'. Re-run with -InstallHook -Force to overwrite it."
        }
    }

    $hookContent = @(
        "#!/bin/sh"
        $marker
        "# Auto-updates <primary-repo>/latest-build/Sussudio.exe after pulling/merging on main."
        "if [ `"`${SUSSUDIO_SKIP_LATEST_BUILD_HOOK:-0}`" = `"1`" ]; then"
        "  exit 0"
        "fi"
        "branch=`$(git symbolic-ref --short -q HEAD 2>/dev/null || true)"
        "if [ `"`$branch`" != `"main`" ]; then"
        "  exit 0"
        "fi"
        "repo_root=`$(git rev-parse --show-toplevel 2>/dev/null || true)"
        "if [ -z `"`$repo_root`" ] || [ ! -f `"`$repo_root/scripts/Update-LatestBuild.ps1`" ]; then"
        "  exit 0"
        "fi"
        "echo `"[latest-build] Updating latest-build Release binary from main...`""
        "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"`$repo_root/scripts/Update-LatestBuild.ps1`" -Root `"`$repo_root`" -Auto"
    ) -join "`n"
    $hookContent += "`n"

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($hookPath, $hookContent, $utf8NoBom)
    Write-Host "[latest-build] Installed git post-merge hook at $hookPath"
}

$Root = Resolve-FullPath -Path (Resolve-Path -LiteralPath $Root).Path
$primaryRoot = Resolve-PrimaryRepoRoot -RepoRoot $Root

if ($InstallHook) {
    Install-PostMergeHook -PrimaryRoot $primaryRoot -ForceOverwrite:$Force
    if ($SkipPublish -and [string]::IsNullOrWhiteSpace($SourceDir)) {
        exit 0
    }
}

if ([string]::IsNullOrWhiteSpace($Destination)) {
    if (-not [string]::IsNullOrWhiteSpace($env:SUSSUDIO_LATEST_BUILD_DIR)) {
        $Destination = Resolve-FullPath -Path $env:SUSSUDIO_LATEST_BUILD_DIR
    }
    else {
        $Destination = Join-Path $primaryRoot "latest-build"
    }
}
else {
    $Destination = Resolve-FullPath -Path $Destination
}

if ($Configuration -ine "Release" -and -not $Force) {
    $msg = "[latest-build] Skipping staging: configuration is '$Configuration' (Release-only policy; pass -Force to override)."
    if ($Auto) {
        Write-Host $msg
        exit 0
    }
    throw $msg
}

$git = Get-GitContext -RepoRoot $Root
$isStableTarget = $git.IsClean -and ($git.IsMainBranch -or $git.MatchesOriginMain)

if (-not $Force -and -not $isStableTarget) {
    $reason = if (-not $git.IsGitRepo) {
        "checkout is not a git repository"
    }
    elseif (-not $git.IsClean) {
        "working tree has uncommitted changes (branch='$($git.Branch)')"
    }
    else {
        "branch is '$($git.Branch)' (requires clean 'main' or HEAD matching 'origin/main')"
    }

    if ($Auto) {
        Write-Host "[latest-build] Skipping automatic staging: $reason."
        exit 0
    }
    throw "[latest-build] Refusing to stage unstable build: $reason. Pass -Force to override."
}

$targetExe = Join-Path $Destination "Sussudio.exe"
if (Test-ExecutableLocked -ExePath $targetExe) {
    $lockMsg = "[latest-build] '$targetExe' is currently running/locked; close Sussudio before updating latest-build."
    if ($Auto) {
        Write-Warning $lockMsg
        exit 0
    }
    throw $lockMsg
}

if (-not $SkipPublish) {
    $projectPath = Join-Path $Root "Sussudio\Sussudio.csproj"
    if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
        throw "Project file not found: $projectPath"
    }

    $env:MSBUILDDISABLENODEREUSE = "1"
    $publishArgs = @(
        "publish",
        $projectPath,
        "-c", $Configuration,
        "-p:Platform=x64",
        "-p:PublishProfile=win-x64",
        "-p:StageLatestBuild=false",
        "-v", "minimal"
    )
    $assetsPath = Join-Path $Root "Sussudio\obj\project.assets.json"
    if (-not $Restore -and (Test-Path -LiteralPath $assetsPath -PathType Leaf)) {
        $publishArgs += "--no-restore"
    }

    Write-Host "[latest-build] Publishing $Configuration win-x64 from $Root ..."
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    $SourceDir = Join-Path $Root "Sussudio\bin\$Configuration\net8.0-windows10.0.19041.0\win-x64\publish"
}

if ([string]::IsNullOrWhiteSpace($SourceDir)) {
    throw "SourceDir is required when -SkipPublish is specified."
}

$SourceDir = Resolve-FullPath -Path $SourceDir
$sourceExe = Join-Path $SourceDir "Sussudio.exe"
if (-not (Test-Path -LiteralPath $sourceExe -PathType Leaf)) {
    throw "Published executable not found at '$sourceExe'."
}

# Re-check lock right before mirroring to narrow the race window after publish.
if (Test-ExecutableLocked -ExePath $targetExe) {
    $lockMsg = "[latest-build] '$targetExe' became locked while publishing; close Sussudio and re-run scripts\Update-LatestBuild.ps1."
    if ($Auto) {
        Write-Warning $lockMsg
        exit 0
    }
    throw $lockMsg
}

if (-not (Test-Path -LiteralPath $Destination -PathType Container)) {
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
}

Write-Host "[latest-build] Mirroring '$SourceDir' -> '$Destination' ..."
$null = & robocopy $SourceDir $Destination /MIR /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
$robocopyCode = $LASTEXITCODE
if ($robocopyCode -ge 8) {
    throw "robocopy failed with exit code $robocopyCode syncing '$SourceDir' -> '$Destination'"
}

$hash = (Get-FileHash -LiteralPath $targetExe -Algorithm SHA256).Hash
$buildInfo = [ordered]@{
    schemaVersion     = 1
    stagedUtc         = (Get-Date).ToUniversalTime().ToString("o")
    gitCommit         = $git.Commit
    gitBranch         = $git.Branch
    workingTreeClean  = $git.IsClean
    configuration     = $Configuration
    runtimeIdentifier = "win-x64"
    sourceRoot        = $Root
    sourceDir         = $SourceDir
    exePath           = $targetExe
    exeSha256         = $hash
}
$buildInfoPath = Join-Path $Destination "build-info.json"
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($buildInfoPath, ($buildInfo | ConvertTo-Json -Depth 4) + "`n", $utf8NoBom)

$shortSha = if ($git.Commit -and $git.Commit.Length -ge 9) { $git.Commit.Substring(0, 9) } else { "unknown" }
Write-Host "[latest-build] Updated $targetExe ($Configuration, $shortSha, branch=$($git.Branch))"
exit 0
