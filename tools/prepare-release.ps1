[CmdletBinding()]
param(
  [string]$Version = '',
  [string]$Summary = 'local release',
  [switch]$Commit,
  [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
$origPath = $env:PATH

try {
  . (Join-Path $PSScriptRoot 'fnos-release-guard.ps1')

  $currentVersion = (Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'VERSION') -Encoding utf8).Trim()
  if ($currentVersion -notmatch '^([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})(?:\.([0-9]{1,3}))?$') {
    throw "Invalid current VERSION (must be x.y.z or x.y.z.w): $currentVersion"
  }

  if ([string]::IsNullOrWhiteSpace($Version)) {
    $parts = @($currentVersion -split '\.')
    if ($parts.Count -eq 4) {
      $nextVal = [int]$parts[3] + 1
      if ($nextVal -gt 999) { throw "Version overflow beyond .999 from $currentVersion" }
      $Version = "$($parts[0]).$($parts[1]).$($parts[2]).$nextVal"
    } else {
      $nextVal = ([int]$parts[0] * 100 + [int]$parts[1] * 10 + [int]$parts[2]) + 1
      if ($nextVal -gt 999) { throw "Version overflow beyond 9.9.9 from $currentVersion" }
      $d1 = [math]::Floor($nextVal / 100)
      $d2 = [math]::Floor(($nextVal % 100) / 10)
      $d3 = $nextVal % 10
      $Version = "$d1.$d2.$d3"
    }
  }

  if ($Version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') {
    throw "Invalid target Version (must be x.y.z or x.y.z.w): $Version"
  }

  Assert-LmmVersionUnused $Version

  if ($DryRun) {
    $tracked = @(git status --porcelain --untracked-files=no)
    $untracked = @(git ls-files --others --exclude-standard -- fnos docker backend src remote-edge src-tauri/src VERSION package.json)
    $treeStatus = if ($tracked.Count -eq 0 -and $untracked.Count -eq 0) { 'PASS' } else { 'DIRTY' }
    Write-Output "CURRENT_VERSION=$currentVersion"
    Write-Output "NEXT_VERSION=$Version"
    Write-Output 'RELEASE_VERSION_UNUSED=PASS'
    Write-Output "TREE_CLEAN=$treeStatus"
    Write-Output 'DRY_RUN=PASS (no files modified)'
    return
  }

  Assert-LmmReleaseTreeClean

  $cargoBin = Join-Path $env:USERPROFILE '.cargo\bin'
  if ((Test-Path -LiteralPath $cargoBin -PathType Container) -and ($env:PATH -notlike "*$cargoBin*")) {
    $env:PATH = "$cargoBin;$env:PATH"
  }

  [IO.File]::WriteAllText((Join-Path $repoRoot 'VERSION'), "$Version`n", [Text.UTF8Encoding]::new($false))
  & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'sync-version.ps1')
  if ($LASTEXITCODE -ne 0) { throw 'tools/sync-version.ps1 failed' }

  cargo metadata --manifest-path (Join-Path $repoRoot 'src-tauri\Cargo.toml') --format-version 1 > $null
  if ($LASTEXITCODE -ne 0) { throw 'cargo metadata failed while syncing src-tauri/Cargo.lock' }

  $allowedFiles = @(
    'VERSION',
    'package.json',
    'fnos/manifest',
    'fnos/app/docker/docker-compose.yaml',
    'fnos/cmd/media-auth.compose.yaml',
    'deploy/docker/docker-compose.yml',
    'src-tauri/Cargo.toml',
    'src-tauri/Cargo.lock',
    'src-tauri/tauri.conf.json'
  )

  $dirty = @(git status --porcelain)
  foreach ($line in $dirty) {
    $rel = $line.Substring(3).Trim() -replace '\\', '/'
    if ($allowedFiles -notcontains $rel) {
      throw "Unexpected modified/untracked file after version sync: $rel"
    }
  }

  $lockDiffLines = @(git diff -U0 -- 'src-tauri/Cargo.lock' | Where-Object { $_ -match '^[+-][^+-]' })
  if ($lockDiffLines.Count -ne 2 -or
      ($lockDiffLines[0] -ne "-version = `"$currentVersion`"") -or
      ($lockDiffLines[1] -ne "+version = `"$Version`"")) {
    throw "Unexpected diff in src-tauri/Cargo.lock (expected only local-media-manager $currentVersion -> $Version):`n$($lockDiffLines -join "`n")"
  }

  Write-Output "PREPARE_VERSION=$currentVersion -> $Version"
  Write-Output "CARGO_LOCK_SYNC=PASS"

  if ($Commit) {
    git add -- @allowedFiles
    if ($LASTEXITCODE -ne 0) { throw 'git add failed for version bump files' }
    $msg = "release: prepare $Version $Summary"
    git commit -m $msg
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed for version bump' }
    $head = (git rev-parse HEAD).Trim()
    Write-Output "RELEASE_COMMIT=$head"
    Write-Output "NEXT_STEP=pwsh -NoProfile -File tools\build-release-all.ps1"
  } else {
    Write-Output 'PREPARE_RELEASE=PASS (staged/uncommitted; pass -Commit to create local release commit)'
  }
} finally {
  $env:PATH = $origPath
  Pop-Location
}
