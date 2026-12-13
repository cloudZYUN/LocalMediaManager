[CmdletBinding()]
param(
  [string]$Version = '',
  [string]$OutputDirectory = 'artifacts\fnos-release',
  [string]$DesktopRoot = "$env:USERPROFILE\Desktop",
  [string]$Builder = 'desktop-linux',
  [switch]$RunFullTests,
  [switch]$SkipFnosPackage,
  [switch]$SkipDesktopPackage,
  [switch]$SkipDockerLoadCheck,
  [switch]$SkipDesktopCopy,
  [switch]$SkipCleanup
)

$ErrorActionPreference = 'Stop'
$scriptStart = Get-Date
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
$shimDir = $null
$origPath = $env:PATH

try {
  if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = (Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'VERSION') -Encoding utf8).Trim()
  }
  if ($Version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') {
    throw "Invalid release version (must be x.y.z with single digits): $Version"
  }

  $cargoBin = Join-Path $env:USERPROFILE '.cargo\bin'
  if ((Test-Path -LiteralPath $cargoBin -PathType Container) -and ($env:PATH -notlike "*$cargoBin*")) {
    $env:PATH = "$cargoBin;$env:PATH"
  }

  if (-not (Get-Command pnpm.cmd -ErrorAction SilentlyContinue)) {
    $nodeExe = (Get-Command node.exe -ErrorAction Stop).Source
    $preferredPnpm = Join-Path $env:LOCALAPPDATA 'node\corepack\v1\pnpm\11.3.0\bin\pnpm.cjs'
    $pnpmCjs = $null
    if (Test-Path -LiteralPath $preferredPnpm -PathType Leaf) {
      $pnpmCjs = $preferredPnpm
    } else {
      $corepackPnpmRoot = Join-Path $env:LOCALAPPDATA 'node\corepack\v1\pnpm'
      if (Test-Path -LiteralPath $corepackPnpmRoot -PathType Container) {
        $candidate = Get-ChildItem -Path $corepackPnpmRoot -Filter 'pnpm.cjs' -File -Recurse -ErrorAction SilentlyContinue |
          Sort-Object FullName -Descending |
          Select-Object -First 1
        if ($candidate) { $pnpmCjs = $candidate.FullName }
      }
    }
    if (-not $pnpmCjs) {
      throw 'pnpm.cmd not found on PATH and no corepack pnpm.cjs cache found under LOCALAPPDATA.'
    }
    $shimDir = Join-Path $env:TEMP ('lmm-pnpm-shim-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $shimDir -Force | Out-Null
    $shimCmdPath = Join-Path $shimDir 'pnpm.cmd'
    $shimBody = "@echo off`r`n`"$nodeExe`" `"$pnpmCjs`" %*`r`n"
    [IO.File]::WriteAllText($shimCmdPath, $shimBody, [Text.ASCIIEncoding]::new())
    $env:PATH = "$shimDir;$env:PATH"
  }

  $outputRoot = Join-Path $repoRoot $OutputDirectory
  New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
  $logPath = Join-Path $outputRoot ("build-{0}.log" -f $Version)
  [IO.File]::WriteAllText($logPath, ("=== Local Media Manager Release Build $Version ($(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) ===`r`n"), [Text.UTF8Encoding]::new($false))

  $gateLines = New-Object System.Collections.Generic.List[string]
  $gatePattern = '^(LMM_|SERVER_|IMAGE_|FINAL_FPK_|COMPOSE_|WEB_|FNOS_|NATIVE_CONTROLLER_|RELEASE_|VERSION_SYNC=)'

  function Append-BuildLog([string]$Text) {
    [IO.File]::AppendAllText($logPath, $Text + "`r`n", [Text.UTF8Encoding]::new($false))
  }

  function Invoke-LoggedStep {
    param(
      [Parameter(Mandatory)][string]$Name,
      [Parameter(Mandatory)][scriptblock]$Command
    )
    $stepStart = Get-Date
    Append-BuildLog "`r`n--- [$Name] ($(Get-Date -Format 'HH:mm:ss')) ---"
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $captured = @()
    $stepFailed = $false
    $failureMessage = ''
    try {
      $global:LASTEXITCODE = 0
      $captured = @(& $Command 2>&1)
      $rc = $LASTEXITCODE
      foreach ($item in $captured) {
        $line = [string]$item
        Append-BuildLog $line
        if ($line -match $gatePattern -and -not $gateLines.Contains($line)) {
          $gateLines.Add($line)
        }
      }
      if ($null -ne $rc -and $rc -ne 0) {
        $stepFailed = $true
        $failureMessage = "$Name failed with exit code $rc"
      }
    } catch {
      $stepFailed = $true
      $failureMessage = "$Name threw an exception: $($_.Exception.Message)"
      Append-BuildLog $failureMessage
    } finally {
      $ErrorActionPreference = $prevPref
    }

    if ($stepFailed) {
      Write-Host "[FAIL] $Name" -ForegroundColor Red
      Write-Host "--- Last 50 lines of $logPath ---" -ForegroundColor Yellow
      Get-Content -LiteralPath $logPath -Tail 50 | ForEach-Object { Write-Host $_ }
      throw $failureMessage
    }

    $elapsed = [math]::Round(((Get-Date) - $stepStart).TotalSeconds, 1)
    Write-Output ("[OK] {0} ({1}s)" -f $Name, $elapsed)
  }

  # 1. Pre-flight guards
  . (Join-Path $PSScriptRoot 'fnos-release-guard.ps1')
  $head = (git rev-parse HEAD).Trim()
  if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40}$') {
    throw "git rev-parse HEAD failed: $head"
  }
  Invoke-LoggedStep -Name 'Release Pre-flight Guards' -Command {
    Assert-LmmSourceRevisionIsHead $head
    Assert-LmmReleaseTreeClean
    Assert-LmmVersionUnused $Version
    Write-Output "RELEASE_GUARD=PASS ($Version @ $head)"
  }

  # 2. Optional full automated test suite
  if ($RunFullTests) {
    Invoke-LoggedStep -Name 'Bridge Unit Tests' -Command {
      dotnet test 'backend\LocalMediaManager.Bridge.Tests\LocalMediaManager.Bridge.Tests.csproj' --verbosity minimal
    }
    Invoke-LoggedStep -Name 'RemoteEdge Unit Tests' -Command {
      dotnet test 'remote-edge\LocalMediaManager.RemoteEdge.Tests\LocalMediaManager.RemoteEdge.Tests.csproj' --verbosity minimal
    }
    Invoke-LoggedStep -Name 'TypeScript & Frontend Unit Tests' -Command {
      node .\node_modules\typescript\bin\tsc --noEmit --noUnusedLocals
      if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
      node --experimental-strip-types --test tests/*.test.ts
      if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
      node tests/webview-diagnostic.test.mjs
    }
  }

  $serverImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:$Version"
  $edgeImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:$Version"
  $gatewayImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:$Version"
  $runtimeImage = 'lmm-server-runtime:ffmpeg-current'

  $artifactsSummary = [ordered]@{}
  $imagesSummary = [ordered]@{}

  # 3. fnOS Images + Tar + FPK + Preflight (before Tauri build keeps tree clean)
  if (-not $SkipFnosPackage) {
    Invoke-LoggedStep -Name 'FFmpeg Runtime Lock Check' -Command {
      pwsh -NoProfile -File 'tools\build-lmm-runtime.ps1' -Builder $Builder
    }
    Invoke-LoggedStep -Name "Docker Build Server ($Version)" -Command {
      docker buildx build --builder $Builder --load --platform linux/amd64 -f docker/Dockerfile `
        --build-arg "SOURCE_REVISION=$head" --build-arg "RELEASE_VERSION=$Version" -t $serverImage .
    }
    Invoke-LoggedStep -Name "Docker Build RemoteEdge ($Version)" -Command {
      docker buildx build --builder $Builder --load --platform linux/amd64 -f remote-edge/Dockerfile `
        --build-arg "SOURCE_REVISION=$head" --build-arg "RELEASE_VERSION=$Version" -t $edgeImage .
    }
    Invoke-LoggedStep -Name "Docker Build Gateway ($Version)" -Command {
      pwsh -NoProfile -File 'tools\build-lmm-gateway.ps1' -Version $Version -Builder $Builder
    }
    Invoke-LoggedStep -Name "Build fnOS Image Tar ($Version)" -Command {
      pwsh -NoProfile -File 'tools\build-fnos-image-tar.ps1' -Version $Version -OutputDirectory $OutputDirectory -SourceRevision $head
    }
    Invoke-LoggedStep -Name "Build fnOS FPK ($Version)" -Command {
      pwsh -NoProfile -File 'tools\build-fnos-fpk.ps1' -Version $Version -OutputDirectory $OutputDirectory -SourceRevision $head
    }

    $tarPath = Join-Path $outputRoot ("localmediamanager-images-{0}.tar" -f $Version)
    $fpkPath = Join-Path $outputRoot ("localmediamanager-{0}.fpk" -f $Version)

    Invoke-LoggedStep -Name "fnOS Release Preflight & Auth Regression" -Command {
      pwsh -NoProfile -File 'tools\fnos-release-preflight.ps1' -FpkFile $fpkPath -ImageTar $tarPath -SourceRevision $head
    }

    if (-not $SkipDockerLoadCheck) {
      Invoke-LoggedStep -Name "Verify docker load Offline Tar" -Command {
        $loadOut = @(docker load -i $tarPath)
        $loadText = $loadOut -join "`n"
        foreach ($ref in @($serverImage, $edgeImage, $gatewayImage)) {
          if ($loadText -notmatch [regex]::Escape($ref)) {
            throw "docker load output did not confirm expected tag: $ref`n$loadText"
          }
        }
        $loadOut
        Write-Output 'IMAGE_TAR_DOCKER_LOAD=PASS'
      }
    }

    $imagesSummary['Runtime'] = @{
      reference = $runtimeImage
      id = (docker image inspect $runtimeImage --format '{{.Id}}').Trim()
    }
    $imagesSummary['Server'] = @{
      reference = $serverImage
      id = (docker image inspect $serverImage --format '{{.Id}}').Trim()
    }
    $imagesSummary['RemoteEdge'] = @{
      reference = $edgeImage
      id = (docker image inspect $edgeImage --format '{{.Id}}').Trim()
    }
    $imagesSummary['Gateway'] = @{
      reference = $gatewayImage
      id = (docker image inspect $gatewayImage --format '{{.Id}}').Trim()
    }

    $tarItem = Get-Item -LiteralPath $tarPath
    $artifactsSummary['ImageTar'] = [ordered]@{
      repoPath = $tarItem.FullName
      bytes = $tarItem.Length
      sha256 = (Get-FileHash -LiteralPath $tarItem.FullName -Algorithm SHA256).Hash
      desktopPath = $null
    }
    $fpkItem = Get-Item -LiteralPath $fpkPath
    $artifactsSummary['FnosFpk'] = [ordered]@{
      repoPath = $fpkItem.FullName
      bytes = $fpkItem.Length
      sha256 = (Get-FileHash -LiteralPath $fpkItem.FullName -Algorithm SHA256).Hash
      desktopPath = $null
    }
  }

  # 4. Windows Desktop Build (Rust lib test + Web + Bridge + Migration + Tauri NSIS)
  $vsDev = 'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\vcvars64.bat'
  $hasVsDev = Test-Path -LiteralPath $vsDev -PathType Leaf
  if (-not $SkipDesktopPackage) {
    Invoke-LoggedStep -Name 'Tauri Rust Lib Tests' -Command {
      if ($hasVsDev) {
        $cmdLine = 'call "{0}" && cargo test --manifest-path src-tauri\Cargo.toml --lib' -f $vsDev
        cmd.exe /d /s /c $cmdLine
      } else {
        cargo test --manifest-path src-tauri\Cargo.toml --lib
      }
    }
    Invoke-LoggedStep -Name 'Web Production Build' -Command {
      pnpm.cmd build:web
    }
    Invoke-LoggedStep -Name 'Bridge Publish (win-x64)' -Command {
      pnpm.cmd bridge:publish
    }
    Invoke-LoggedStep -Name 'Migration Publish & Bridge Slim Verification (win-x64)' -Command {
      pnpm.cmd migration:publish
      if ($LASTEXITCODE -ne 0) { throw 'migration:publish failed.' }
      $bridgeDir = Join-Path $repoRoot 'src-tauri\resources\bridge'
      $migSql = Join-Path $bridgeDir 'migrations\0001_InitialSchema.sql'
      if (-not (Test-Path -LiteralPath $migSql -PathType Leaf)) {
        throw "Bundled migration SQL missing: $migSql"
      }
      $extraneous = Get-ChildItem -LiteralPath $bridgeDir -Recurse -File |
        Where-Object { $_.Extension -in '.pdb', '.lib' -or $_.Name -ieq 'web.config' -or $_.Name -ieq 'LocalMediaManager.Migration.exe' }
      if (@($extraneous).Count -gt 0) {
        throw "Unexpected publish artifacts in resources\bridge: $($extraneous.FullName -join ', ')"
      }
      $staleMigDlls = Get-ChildItem -LiteralPath (Join-Path $repoRoot 'src-tauri\resources\migration') -Recurse -File -Filter '*.dll' -ErrorAction SilentlyContinue
      if (@($staleMigDlls).Count -gt 0) {
        throw "Stale DLLs remain in resources\migration: $($staleMigDlls.FullName -join ', ')"
      }
    }
    Invoke-LoggedStep -Name "Tauri Release NSIS Build ($Version)" -Command {
      if ($hasVsDev) {
        $cmdLine = 'call "{0}" && pnpm.cmd tauri:build' -f $vsDev
        cmd.exe /d /s /c $cmdLine
      } else {
        pnpm.cmd tauri:build
      }
    }

    $nsisPath = Join-Path $repoRoot ("src-tauri\target\release\bundle\nsis\Local Media Manager_{0}_x64-setup.exe" -f $Version)
    if (-not (Test-Path -LiteralPath $nsisPath -PathType Leaf)) {
      throw "Missing NSIS installer: $nsisPath"
    }
    $nsisItem = Get-Item -LiteralPath $nsisPath
    $verInfo = $nsisItem.VersionInfo
    $artifactsSummary['WindowsNsis'] = [ordered]@{
      repoPath = $nsisItem.FullName
      bytes = $nsisItem.Length
      sha256 = (Get-FileHash -LiteralPath $nsisItem.FullName -Algorithm SHA256).Hash
      fileVersion = $verInfo.FileVersion
      productVersion = $verInfo.ProductVersion
      desktopPath = $null
    }
  }

  # 5. Copy deliverables to Desktop and verify SHA-256
  if (-not $SkipDesktopCopy -and $artifactsSummary.Count -gt 0) {
    $desktopTargetDir = Join-Path $DesktopRoot ("LocalMediaManager-{0}" -f $Version)
    Invoke-LoggedStep -Name "Copy & Verify Desktop Artifacts ($desktopTargetDir)" -Command {
      New-Item -ItemType Directory -Path $desktopTargetDir -Force | Out-Null
      foreach ($key in @($artifactsSummary.Keys)) {
        $entry = $artifactsSummary[$key]
        $src = $entry['repoPath']
        $dst = Join-Path $desktopTargetDir (Split-Path -Leaf $src)
        Copy-Item -LiteralPath $src -Destination $dst -Force
        $dstHash = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash
        if ($dstHash -ne $entry['sha256']) {
          throw "Desktop SHA-256 mismatch for ${dst}: expected=$($entry['sha256']) actual=$dstHash"
        }
        $entry['desktopPath'] = $dst
        Write-Output "DESKTOP_COPY_SHA256=PASS ($dst -> $dstHash)"
      }
    }
  }

  # 6. Prune dangling Docker build layers (never volumes or tagged images)
  if (-not $SkipCleanup -and -not $SkipFnosPackage) {
    Invoke-LoggedStep -Name 'Docker Dangling Layer Cleanup' -Command {
      docker image prune -f
    }
  }

  $totalSeconds = [math]::Round(((Get-Date) - $scriptStart).TotalSeconds, 1)
  $summary = [ordered]@{
    version = $Version
    sourceRevision = $head
    durationSeconds = $totalSeconds
    logPath = $logPath
    gates = @($gateLines)
    images = $imagesSummary
    artifacts = $artifactsSummary
  }
  $summaryPath = Join-Path $outputRoot ("release-summary-{0}.json" -f $Version)
  [IO.File]::WriteAllText($summaryPath, ($summary | ConvertTo-Json -Depth 6) + "`n", [Text.UTF8Encoding]::new($false))

  Write-Output ''
  Write-Output "=== Release Build Complete: $Version ($($totalSeconds)s) ==="
  Write-Output "Revision : $head"
  Write-Output "Summary  : $summaryPath"
  Write-Output "Log      : $logPath"
  foreach ($key in $artifactsSummary.Keys) {
    $a = $artifactsSummary[$key]
    Write-Output ("Artifact [{0}]: {1} ({2} bytes, SHA256={3})" -f $key, $a['repoPath'], $a['bytes'], $a['sha256'])
    if ($a['desktopPath']) {
      Write-Output ("  Desktop : {0}" -f $a['desktopPath'])
    }
  }
} finally {
  $env:PATH = $origPath
  if ($shimDir -and (Test-Path -LiteralPath $shimDir)) {
    Remove-Item -LiteralPath $shimDir -Recurse -Force -ErrorAction SilentlyContinue
  }
  Pop-Location
}
