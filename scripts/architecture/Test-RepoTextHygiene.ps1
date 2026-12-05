<#
.SYNOPSIS
Fails when tracked text files are corrupted or documentation points at files that do not exist.

.DESCRIPTION
Run from the repository root; scripts\validate.ps1 runs it as the "text-hygiene" step and
artifacts/text-hygiene.json records the result. Checks, over `git ls-files`:

  encoding     text files decode as strict UTF-8 (catches mojibake and lossy PowerShell rewrites)
  ps1-bom      a .ps1 containing non-ASCII bytes carries a BOM, because Windows PowerShell 5.1
               reads BOM-less files as the ANSI code page and silently corrupts them
  ps1-parse    every .ps1 parses under the running PowerShell with zero syntax errors
  md-link      relative markdown links resolve to a tracked file or directory
  md-path      backticked repo paths in markdown (Sussudio/, tools/, docs/, scripts/, tests/,
               Sussudio.Automation.Contracts/) name something that exists, ignoring globs,
               placeholders and bin/obj output
#>

param(
    [string]$Root = (Get-Location).Path,
    [string]$OutputJson = "artifacts/text-hygiene.json"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$Root = (Resolve-Path -LiteralPath $Root).Path

$textExtensions = @('.cs', '.ps1', '.md', '.json', '.xaml', '.csproj', '.props', '.targets', '.slnx',
    '.yml', '.yaml', '.txt', '.editorconfig', '.bat', '.hlsl', '.def', '.cpp', '.h')

$tracked = @(& git -C $Root -c core.quotepath=off ls-files | Where-Object { $_ })
if ($LASTEXITCODE -ne 0) { throw "git ls-files failed" }
$trackedSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($t in $tracked) { [void]$trackedSet.Add($t.Replace([string][char]92, '/').TrimEnd('/')) }

$strictUtf8 = [System.Text.UTF8Encoding]::new($false, $true)
# Downloaded or built locally and never tracked, so docs may name them.
$localOnlyPaths = @('tools/PresentMon/')

$findings = [System.Collections.Generic.List[object]]::new()
function Add-Finding([string]$Check, [string]$File, [string]$Detail) {
    $findings.Add([pscustomobject]@{ check = $Check; file = $File; detail = $Detail })
}

function Test-RepoPathExists([string]$RelativePath) {
    $normalized = $RelativePath.Replace([string][char]92, '/').TrimEnd('/')
    if ($trackedSet.Contains($normalized)) { return $true }
    $prefix = $normalized + '/'
    foreach ($t in $trackedSet) { if ($t.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return $true } }
    return $false
}

foreach ($relative in $tracked) {
    $extension = [System.IO.Path]::GetExtension($relative).ToLowerInvariant()
    $name = [System.IO.Path]::GetFileName($relative)
    if ($textExtensions -notcontains $extension -and $name -ne '.editorconfig') { continue }
    $full = Join-Path $Root $relative
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
    $bytes = [System.IO.File]::ReadAllBytes($full)

    $text = $null
    try { $text = $strictUtf8.GetString($bytes) }
    catch { Add-Finding 'encoding' $relative 'not valid UTF-8'; continue }
    if ($text.Contains([char]0xFFFD)) { Add-Finding 'encoding' $relative 'contains U+FFFD replacement character' }

    if ($extension -eq '.ps1') {
        $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
        $nonAscii = $false
        foreach ($b in $bytes) { if ($b -gt 0x7F) { $nonAscii = $true; break } }
        if ($nonAscii -and -not $hasBom) { Add-Finding 'ps1-bom' $relative 'non-ASCII content without a UTF-8 BOM (Windows PowerShell 5.1 reads it as ANSI)' }

        $tokens = $null; $errors = $null
        [void][System.Management.Automation.Language.Parser]::ParseInput($text, [ref]$tokens, [ref]$errors)
        foreach ($e in $errors) { Add-Finding 'ps1-parse' $relative ("line {0}: {1}" -f $e.Extent.StartLineNumber, $e.Message) }
    }

    if ($extension -eq '.md') {
        $directory = (Split-Path -Parent $relative).Replace([string][char]92, '/')
        foreach ($m in [regex]::Matches($text, '\]\(([^)\s]+)\)')) {
            $target = $m.Groups[1].Value
            if ($target -match '^(https?:|mailto:|#)') { continue }
            $target = ($target -split '#')[0]
            if (-not $target) { continue }
            $combined = if ($directory) { "$directory/$target" } else { $target }
            $resolved = [System.IO.Path]::GetFullPath((Join-Path $Root $combined))
            $repoRelative = $resolved.Substring($Root.Length).TrimStart('\', '/')
            if (-not (Test-RepoPathExists $repoRelative)) { Add-Finding 'md-link' $relative "link target does not exist: $target" }
        }
        foreach ($m in [regex]::Matches($text, '`((?:Sussudio|Sussudio\.Automation\.Contracts|tools|docs|scripts|tests)/[^`\s]+)`')) {
            $path = $m.Groups[1].Value
            if ($path -match '[*{}<>]|(^|/)(bin|obj)(/|$)|\.\.\.') { continue }
            if ($localOnlyPaths -contains $path) { continue }
            if (-not (Test-RepoPathExists $path)) { Add-Finding 'md-path' $relative "backticked path does not exist: $path" }
        }
    }
}

$result = [pscustomobject]@{
    schemaVersion = 1
    generatedUtc  = (Get-Date).ToUniversalTime().ToString('o')
    filesChecked  = $tracked.Count
    total         = $findings.Count
    findings      = @($findings)
}
$outPath = Join-Path $Root $OutputJson
$outDir = Split-Path -Parent $outPath
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }
$result | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $outPath -Encoding utf8

foreach ($f in $findings) { Write-Host ("[{0}] {1}: {2}" -f $f.check, $f.file, $f.detail) }
Write-Host ("text-hygiene: {0} finding(s) across {1} tracked files" -f $findings.Count, $tracked.Count)
if ($findings.Count -gt 0) { exit 1 }
exit 0
