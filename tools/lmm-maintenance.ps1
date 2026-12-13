param(
  [Parameter(Mandatory = $true)]
  [ValidateSet('PrepareBuild', 'RegisterTemp', 'CompleteTemp', 'FailTemp', 'CreateWorktree', 'CompleteWorktree', 'RegisterBuilder', 'AssertBuilderOwned', 'DockerBeforeTest', 'DockerAfterTest', 'PruneBackups', 'PreviewBackups', 'Preview', 'PreviewDiskAudit', 'PruneArtifacts')]
  [string]$Action,
  [string]$TempPath = '',
  [string]$WorktreeName = '',
  [string]$WorktreeRef = '',
  [string]$BackupRoot = 'D:\自用软件\备份目录\本地媒体管理器',
  [switch]$IsolatedBackupFixture,
  [int]$KeepVersions = 10,
  [double]$MinimumFreeGiB = 2,
  [int]$KeepReleaseArtifacts = 3,
  [switch]$ConfirmPrune,
  [switch]$IncludeDesktop,
  [string]$DesktopRoot = "$env:USERPROFILE\Desktop"
)

$ErrorActionPreference = 'Stop'
$gitRoot = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($gitRoot)) { throw 'Unable to resolve the LMM Git worktree root.' }
$repoRoot = [System.IO.Path]::GetFullPath($gitRoot).TrimEnd('\')
$tempRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'tmp')).TrimEnd('\')
$stateRoot = Join-Path $tempRoot '.lmm-maintenance'
$registryPath = Join-Path $stateRoot 'managed-temp.json'
$worktreeRegistryPath = Join-Path $stateRoot 'managed-worktrees.json'
$builderMarkerPath = Join-Path $stateRoot 'lmm-test-builder.json'
$logPath = Join-Path $stateRoot 'cleanup.jsonl'
$composePath = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'docker\compose.test.yml'))

foreach ($required in @((Join-Path $repoRoot 'VERSION'), (Join-Path $repoRoot '.git'), (Join-Path $repoRoot 'tools\build-release-all.ps1'))) {
  if (-not (Test-Path -LiteralPath $required)) { throw "Not an LMM worktree: missing $required" }
}

function Test-PathWithin([string]$Parent, [string]$Child) {
  $parentFull = [System.IO.Path]::GetFullPath($Parent).TrimEnd('\') + '\'
  $childFull = [System.IO.Path]::GetFullPath($Child)
  return $childFull.StartsWith($parentFull, [System.StringComparison]::OrdinalIgnoreCase)
}

function Write-MaintenanceLog([string]$ActionName, [string]$Target, [string]$Reason, [string]$Result, [long]$Bytes = 0) {
  New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null
  if ((Test-Path -LiteralPath $logPath) -and (Get-Item -LiteralPath $logPath).Length -gt 2MB) {
    Move-Item -LiteralPath $logPath -Destination ($logPath + '.1') -Force
  }
  $row = [ordered]@{ timestamp = [DateTime]::UtcNow.ToString('o'); action = $ActionName; target = $Target; reason = $Reason; result = $Result; bytes = $Bytes }
  Add-Content -LiteralPath $logPath -Value ($row | ConvertTo-Json -Compress) -Encoding UTF8
}

function Read-Registry {
  if (-not (Test-Path -LiteralPath $registryPath)) { return @() }
  return @(Get-Content -LiteralPath $registryPath -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Save-Registry($Entries) {
  New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null
  $json = ConvertTo-Json -InputObject @($Entries) -Depth 6
  [System.IO.File]::WriteAllText($registryPath, $json, [System.Text.UTF8Encoding]::new($false))
}

function Read-WorktreeRegistry {
  if (-not (Test-Path -LiteralPath $worktreeRegistryPath)) { return @() }
  return @(Get-Content -LiteralPath $worktreeRegistryPath -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Save-WorktreeRegistry($Entries) {
  New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null
  [System.IO.File]::WriteAllText($worktreeRegistryPath, (ConvertTo-Json -InputObject @($Entries) -Depth 6), [System.Text.UTF8Encoding]::new($false))
}

function Get-NewWorktreePath([string]$Name) {
  if ($Name -notmatch '^lmm-temp-[a-z0-9][a-z0-9-]{1,47}$') { throw 'Temporary worktree name must start with lmm-temp- and contain only lowercase letters, numbers, or hyphens.' }
  $parent = [System.IO.Path]::GetFullPath('D:\自用软件\构建目录').TrimEnd('\')
  if (-not (Test-Path -LiteralPath $parent -PathType Container)) { throw "LMM build directory missing: $parent" }
  $full = [System.IO.Path]::GetFullPath((Join-Path $parent $Name))
  if ([System.IO.Path]::GetDirectoryName($full).TrimEnd('\') -ne $parent) { throw "Refusing worktree outside LMM build directory: $full" }
  return $full
}

function Assert-ManagedTemp([string]$Path) {
  $full = [System.IO.Path]::GetFullPath($Path)
  if (-not (Test-PathWithin $tempRoot $full)) { throw "Refusing path outside LMM tmp/: $full" }
  if ([System.IO.Path]::GetDirectoryName($full).TrimEnd('\') -ne $tempRoot) { throw "Refusing nested or parent temp path: $full" }
  if ([System.IO.Path]::GetFileName($full) -notmatch '^(fnpack-staging|fnpack-work|fnos-web-release|fpk-web-verify)-[0-9]+\.[0-9]+\.[0-9]+-[0-9]+$') {
    throw "Refusing unrecognized LMM build temp name: $full"
  }
  if ((Test-Path -LiteralPath $full) -and ((Get-Item -LiteralPath $full -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
    throw "Refusing reparse-point build temp: $full"
  }
  return $full
}

function Remove-CompletedTemp {
  $entries = @(Read-Registry)
  foreach ($entry in $entries) {
    if ([string]$entry.status -ne 'Completed') { continue }
    $full = Assert-ManagedTemp ([string]$entry.path)
    try {
      if (Test-Path -LiteralPath $full) {
        $files = @(Get-ChildItem -LiteralPath $full -File -Recurse -ErrorAction Stop)
        $bytes = [long](($files | Measure-Object -Property Length -Sum).Sum)
        Remove-Item -LiteralPath $full -Recurse -Force -ErrorAction Stop
        Write-MaintenanceLog 'RemoveCompletedTemp' $full 'Successful LMM build output was verified; generated staging is reproducible.' 'Removed' $bytes
      }
      $entry.status = 'Removed'
      Add-Member -InputObject $entry -NotePropertyName removedAt -NotePropertyValue ([DateTime]::UtcNow.ToString('o')) -Force
    } catch {
      Write-MaintenanceLog 'RemoveCompletedTemp' $full 'Automatic cleanup failed; release must not be reported as fully successful.' 'Failed'
      throw
    }
  }
  Save-Registry $entries
}

function Remove-StoppedLmmTestContainers {
  if (-not (Test-Path -LiteralPath $composePath)) { throw "LMM test Compose file missing: $composePath" }
  $ids = @(docker container ls -aq --filter 'label=com.docker.compose.project=lmm-test')
  if ($LASTEXITCODE -ne 0) { throw 'Unable to enumerate Docker containers.' }
  foreach ($id in $ids) {
    if ([string]::IsNullOrWhiteSpace([string]$id)) { continue }
    $inspectText = docker container inspect $id
    if ($LASTEXITCODE -ne 0) { throw "Unable to inspect Docker container $id" }
    $container = @($inspectText | ConvertFrom-Json)[0]
    $labels = $container.Config.Labels
    $configFilesProperty = $labels.PSObject.Properties['com.docker.compose.project.config_files']
    $configFiles = if ($null -ne $configFilesProperty) { [string]$configFilesProperty.Value } else { '' }
    if ([string]::IsNullOrWhiteSpace($configFiles)) { continue }
    $isExactCompose = $false
    foreach ($configFile in $configFiles.Split(',')) {
      if ([string]::IsNullOrWhiteSpace($configFile)) { continue }
      try {
        if ([System.IO.Path]::GetFullPath($configFile.Trim()).Equals($composePath, [System.StringComparison]::OrdinalIgnoreCase)) { $isExactCompose = $true }
      } catch { }
    }
    if (-not $isExactCompose) { continue }
    if ([string]$container.State.Status -notin @('exited', 'created', 'dead')) { continue }
    $name = ([string]$container.Name).TrimStart('/')
    docker container rm $id *> $null
    if ($LASTEXITCODE -ne 0) { throw "Unable to remove stopped LMM test container: $name" }
    Write-MaintenanceLog 'DockerTestContainerCleanup' $name 'Stopped container belongs to the exact LMM test Compose file; volumes are untouched.' 'Removed'
  }
}

function Remove-UnusedLmmTestImages {
  $ids = @(docker image ls -q --filter 'label=lmm.local-test=true' --filter 'label=lmm.project=local-media-manager' | Where-Object { $_ } | Sort-Object -Unique)
  if ($LASTEXITCODE -ne 0) { throw 'Unable to enumerate labeled LMM test images.' }
  foreach ($id in $ids) {
    $inspectText = docker image inspect $id
    if ($LASTEXITCODE -ne 0) { throw "Unable to inspect LMM test image $id" }
    $image = @($inspectText | ConvertFrom-Json)[0]
    if ([string]$image.Config.Labels.'lmm.local-test' -ne 'true' -or [string]$image.Config.Labels.'lmm.project' -ne 'local-media-manager') { continue }
    $tags = @($image.RepoTags | Where-Object { $_ -and $_ -ne '<none>:<none>' })
    if ($tags.Count -gt 0) { continue }
    $users = @(docker container ls -aq --filter "ancestor=$id" | Where-Object { $_ })
    if ($LASTEXITCODE -ne 0) { throw "Unable to check containers using image $id" }
    if ($users.Count -gt 0) { continue }
    docker image rm $id *> $null
    if ($LASTEXITCODE -ne 0) { throw "Unable to remove unused LMM test image $id" }
    Write-MaintenanceLog 'DockerTestImageCleanup' $id 'Labeled LMM test image has no tags and no referencing containers; release images are excluded.' 'Removed'
  }
}

function Invoke-LmmBuilderCleanup {
  $builder = @(docker buildx ls --format '{{.Name}}' | Where-Object { $_ -eq 'lmm-test-builder' })
  if ($LASTEXITCODE -ne 0) { throw 'Unable to enumerate Docker builders.' }
  if ($builder.Count -eq 0) { return }
  Assert-LmmBuilderOwned
  docker buildx prune --builder lmm-test-builder --force --filter 'until=24h' *> $null
  if ($LASTEXITCODE -ne 0) { throw 'Unable to prune the dedicated LMM test builder cache.' }
  docker buildx stop lmm-test-builder *> $null
  if ($LASTEXITCODE -ne 0) { throw 'Unable to stop the dedicated LMM test builder.' }
  Write-MaintenanceLog 'DockerTestBuilderCleanup' 'lmm-test-builder' 'Only the dedicated LMM test builder cache older than 24 hours is pruned; shared BuildKit cache is untouched.' 'Completed'
}

function Assert-LmmBuilderOwned {
  if (-not (Test-Path -LiteralPath $builderMarkerPath -PathType Leaf)) { throw 'Existing lmm-test-builder has no LMM ownership record; refusing to touch its cache.' }
  $marker = Get-Content -LiteralPath $builderMarkerPath -Raw -Encoding UTF8 | ConvertFrom-Json
  if ([string]$marker.name -ne 'lmm-test-builder' -or [string]$marker.repository -ne $repoRoot) { throw 'LMM builder ownership record does not match this worktree.' }
}

function Get-ExpiredLmmBackups {
  $expectedRoot = if ($IsolatedBackupFixture) {
    [System.IO.Path]::GetFullPath((Join-Path $stateRoot 'isolation-backups')).TrimEnd('\')
  } else {
    [System.IO.Path]::GetFullPath('D:\自用软件\备份目录\本地媒体管理器').TrimEnd('\')
  }
  $root = [System.IO.Path]::GetFullPath($BackupRoot).TrimEnd('\')
  if (-not $root.Equals($expectedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing backup cleanup outside the configured LMM backup root: $root"
  }
  if ($KeepVersions -ne 10) { throw 'The LMM backup retention rule is fixed at 10 versions.' }
  if (-not (Test-Path -LiteralPath $root -PathType Container)) { throw "LMM backup root missing: $root" }

  $managed = @(Get-ChildItem -LiteralPath $root -Directory | Where-Object {
    $_.Name -match '^v[0-9]\.[0-9]\.[0-9]$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'deploy-summary.json') -PathType Leaf)
  } | ForEach-Object {
    [pscustomobject]@{ Directory = $_; Version = [version]($_.Name.Substring(1)) }
  } | Sort-Object Version -Descending)

  return @($managed | Select-Object -Skip $KeepVersions)
}

function Remove-ExpiredLmmBackups {
  $expired = @(Get-ExpiredLmmBackups)
  $root = [System.IO.Path]::GetFullPath($BackupRoot).TrimEnd('\')
  foreach ($backup in $expired) {
    $candidate = [System.IO.Path]::GetFullPath($backup.Directory.FullName)
    if (-not (Test-PathWithin $root $candidate) -or [System.IO.Path]::GetDirectoryName($candidate).TrimEnd('\') -ne $root) {
      throw "Refusing backup path outside LMM backup root: $candidate"
    }
    if ((Get-Item -LiteralPath $candidate -Force).Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
      throw "Refusing reparse-point backup: $candidate"
    }
    $files = @(Get-ChildItem -LiteralPath $candidate -File -Recurse -ErrorAction Stop)
    $bytes = [long](($files | Measure-Object -Property Length -Sum).Sum)
    Remove-Item -LiteralPath $candidate -Recurse -Force -ErrorAction Stop
    Write-MaintenanceLog 'PruneBackups' $candidate 'LMM release retention: keeping the newest 10 complete versioned backups.' 'Removed' $bytes
  }
}

switch ($Action) {
  'PrepareBuild' {
    Remove-CompletedTemp
    $drive = [System.IO.DriveInfo]::new([System.IO.Path]::GetPathRoot($repoRoot))
    $freeGiB = [math]::Round($drive.AvailableFreeSpace / 1GB, 2)
    Write-MaintenanceLog 'PrepareBuild' $repoRoot "Checked free space; minimum=${MinimumFreeGiB}GiB" 'Checked' ([long]$drive.AvailableFreeSpace)
    Write-Output "LMM_FREE_SPACE_GIB=$freeGiB"
    if ($freeGiB -lt $MinimumFreeGiB) { throw "Insufficient free space for an LMM build: ${freeGiB}GiB available; minimum ${MinimumFreeGiB}GiB." }
  }
  'RegisterTemp' {
    $full = Assert-ManagedTemp $TempPath
    if (-not (Test-Path -LiteralPath $full -PathType Container)) { throw "Managed build temp does not exist: $full" }
    $entries = @(Read-Registry | Where-Object { [string]$_.path -ne $full })
    $entries += [pscustomobject]@{ path = $full; status = 'Started'; registeredAt = [DateTime]::UtcNow.ToString('o'); processId = $PID }
    Save-Registry $entries
    Write-MaintenanceLog 'RegisterTemp' $full 'Generated by this LMM build invocation; failures retain the directory.' 'Started'
  }
  'CompleteTemp' {
    $full = Assert-ManagedTemp $TempPath
    $entries = @(Read-Registry)
    $entry = $entries | Where-Object { [string]$_.path -eq $full } | Select-Object -Last 1
    if ($null -eq $entry -or [string]$entry.status -ne 'Started') { throw "Build temp has no active LMM ownership record: $full" }
    $entry.status = 'Completed'
    Add-Member -InputObject $entry -NotePropertyName completedAt -NotePropertyValue ([DateTime]::UtcNow.ToString('o')) -Force
    Save-Registry $entries
    Remove-CompletedTemp
  }
  'FailTemp' {
    if ([string]::IsNullOrWhiteSpace($TempPath)) { break }
    $full = Assert-ManagedTemp $TempPath
    $entries = @(Read-Registry)
    $entry = $entries | Where-Object { [string]$_.path -eq $full } | Select-Object -Last 1
    if ($null -ne $entry) { $entry.status = 'Failed'; Add-Member -InputObject $entry -NotePropertyName failedAt -NotePropertyValue ([DateTime]::UtcNow.ToString('o')) -Force; Save-Registry $entries }
    Write-MaintenanceLog 'FailTemp' $full 'Failed build staging retained for diagnosis.' 'Retained'
  }
  'CreateWorktree' {
    $full = Get-NewWorktreePath $WorktreeName
    if ($WorktreeRef -notmatch '^[0-9a-f]{40}$') { throw 'Temporary worktree requires a full existing Git commit SHA.' }
    if (Test-Path -LiteralPath $full) { throw "Temporary worktree target already exists: $full" }
    $commit = (git -C $repoRoot rev-parse --verify "$WorktreeRef^{commit}").Trim()
    if ($LASTEXITCODE -ne 0 -or $commit -ne $WorktreeRef) { throw "Unknown LMM worktree source commit: $WorktreeRef" }
    $entries = @(Read-WorktreeRegistry)
    if (@($entries | Where-Object { [string]$_.path -eq $full }).Count -gt 0) { throw "Temporary worktree name was already registered: $full" }
    git -C $repoRoot worktree add --detach $full $commit
    if ($LASTEXITCODE -ne 0) { throw "Failed to create temporary LMM worktree: $full" }
    $entries += [pscustomobject]@{ path = $full; initialHead = $commit; status = 'Active'; createdAt = [DateTime]::UtcNow.ToString('o') }
    Save-WorktreeRegistry $entries
    Write-MaintenanceLog 'CreateWorktree' $full 'New LMM temporary worktree registered with its initial commit; pre-existing worktrees are excluded.' 'Registered'
    Write-Output "LMM_TEMP_WORKTREE=$full"
  }
  'CompleteWorktree' {
    $full = Get-NewWorktreePath $WorktreeName
    $entries = @(Read-WorktreeRegistry)
    $entry = $entries | Where-Object { [string]$_.path -eq $full -and [string]$_.status -eq 'Active' } | Select-Object -Last 1
    if ($null -eq $entry) { throw "Worktree is not an active LMM-owned temporary worktree: $full" }
    if (-not (Test-Path -LiteralPath (Join-Path $full '.git') -PathType Leaf)) { throw "Temporary Git worktree marker missing: $full" }
    $head = (git -C $full rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $head -ne [string]$entry.initialHead) { throw "Temporary worktree has new commits and must be reviewed: $full" }
    $changes = @(git -C $full status --porcelain=v1 --untracked-files=all --ignored)
    if ($LASTEXITCODE -ne 0 -or $changes.Count -gt 0) { throw "Temporary worktree has local files or changes and must be reviewed: $full" }
    git -C $repoRoot worktree remove -- $full
    if ($LASTEXITCODE -ne 0) { throw "Could not safely remove the registered temporary worktree: $full" }
    $entry.status = 'Removed'
    Add-Member -InputObject $entry -NotePropertyName removedAt -NotePropertyValue ([DateTime]::UtcNow.ToString('o')) -Force
    Save-WorktreeRegistry $entries
    Write-MaintenanceLog 'CompleteWorktree' $full 'Registered worktree has the original commit and no local or ignored files; Git removed it without force.' 'Removed'
  }
  'RegisterBuilder' {
    if (Test-Path -LiteralPath $builderMarkerPath) { throw 'LMM test builder already has an ownership record.' }
    $builders = @(docker buildx ls --format '{{.Name}}' | Where-Object { $_ -eq 'lmm-test-builder' })
    if ($LASTEXITCODE -ne 0 -or $builders.Count -eq 0) { throw 'The dedicated LMM test builder does not exist.' }
    New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null
    $marker = [ordered]@{ name = 'lmm-test-builder'; repository = $repoRoot; createdAt = [DateTime]::UtcNow.ToString('o') }
    [System.IO.File]::WriteAllText($builderMarkerPath, ($marker | ConvertTo-Json -Compress), [System.Text.UTF8Encoding]::new($false))
    Write-MaintenanceLog 'RegisterBuilder' 'lmm-test-builder' 'Created by the LMM local Docker test script; shared builders are excluded.' 'Registered'
  }
  'AssertBuilderOwned' { Assert-LmmBuilderOwned }
  'DockerBeforeTest' { Remove-StoppedLmmTestContainers; Remove-UnusedLmmTestImages }
  'DockerAfterTest' { Remove-StoppedLmmTestContainers; Remove-UnusedLmmTestImages; Invoke-LmmBuilderCleanup }
  'PruneBackups' { Remove-ExpiredLmmBackups }
  'PreviewBackups' {
    $expiredBackups = @(Get-ExpiredLmmBackups)
    foreach ($backup in $expiredBackups) {
      $files = @(Get-ChildItem -LiteralPath $backup.Directory.FullName -File -Recurse -ErrorAction Stop)
      [pscustomobject]@{ Version = $backup.Version.ToString(); Path = $backup.Directory.FullName; Bytes = [long](($files | Measure-Object -Property Length -Sum).Sum) }
    }
    if ($expiredBackups.Count -eq 0) { Write-Output 'No complete managed backups exceed the 10-version retention rule.' }
  }
  'Preview' {
    $entries = @(Read-Registry)
    $entries | Select-Object path,status,registeredAt,completedAt,failedAt
    @(Read-WorktreeRegistry) | Select-Object path,initialHead,status,createdAt,removedAt
    Write-Output "LOG=$logPath"
    Write-Output 'DockerVolumes=protected'
    Write-Output 'ReleaseImages=protected'
    Write-Output 'SharedBuildKitCache=protected'
  }
  'PreviewDiskAudit' {
    if ($KeepReleaseArtifacts -lt 2) { throw 'KeepReleaseArtifacts must be at least 2.' }
    $artifactsDir = Join-Path $repoRoot 'artifacts\fnos-release'
    $releaseGroups = @{}
    if (Test-Path -LiteralPath $artifactsDir -PathType Container) {
      foreach ($f in @(Get-ChildItem -LiteralPath $artifactsDir -File)) {
        if ($f.Name -match '^(?:localmediamanager-images-|localmediamanager-|build-|release-summary-|ledger-snippets-)([0-9]\.[0-9]\.[0-9])\.(?:tar|fpk|log|json|md)$') {
          $v = $Matches[1]
          if (-not $releaseGroups.ContainsKey($v)) { $releaseGroups[$v] = New-Object System.Collections.Generic.List[object] }
          $releaseGroups[$v].Add($f)
        }
      }
    }
    $sortedVersions = @($releaseGroups.Keys | Sort-Object { [version]$_ } -Descending)
    $keptVersions = @($sortedVersions | Select-Object -First $KeepReleaseArtifacts)
    $expiredVersions = @($sortedVersions | Select-Object -Skip $KeepReleaseArtifacts)
    $expiredBytes = [long]0
    foreach ($ev in $expiredVersions) {
      $expiredBytes += [long](($releaseGroups[$ev] | Measure-Object -Property Length -Sum).Sum)
    }

    $desktopFolders = @()
    if (Test-Path -LiteralPath $DesktopRoot -PathType Container) {
      $desktopFolders = @(Get-ChildItem -LiteralPath $DesktopRoot -Directory | Where-Object { $_.Name -match '^LocalMediaManager-([0-9]\.[0-9]\.[0-9])$' } | ForEach-Object {
        [pscustomobject]@{ Dir = $_; Ver = [version]$Matches[1]; VerStr = $Matches[1] }
      } | Sort-Object Ver -Descending)
    }
    $expiredDesktop = @($desktopFolders | Select-Object -Skip $KeepReleaseArtifacts)
    $danglingImages = @(docker image ls -q -f 'dangling=true' 2>$null | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $tmpStagingCount = if (Test-Path -LiteralPath $tempRoot -PathType Container) {
      @(Get-ChildItem -LiteralPath $tempRoot -Directory | Where-Object { $_.Name -match '^(fnpack-staging|fnpack-work|fnos-web-release|fpk-web-verify)-' }).Count
    } else { 0 }

    Write-Output ("DISK_AUDIT_KEEP_VERSIONS={0}" -f ($keptVersions -join ','))
    Write-Output ("DISK_AUDIT_EXPIRED_ARTIFACT_VERSIONS={0} (files={1}, sizeMiB={2:F2})" -f $(if ($expiredVersions.Count -gt 0) { $expiredVersions -join ',' } else { 'none' }), @($expiredVersions | ForEach-Object { $releaseGroups[$_] }).Count, ($expiredBytes / 1MB))
    Write-Output ("DISK_AUDIT_EXPIRED_DESKTOP_DIRS={0}" -f $(if ($expiredDesktop.Count -gt 0) { ($expiredDesktop | ForEach-Object { $_.VerStr }) -join ',' } else { 'none' }))
    Write-Output "DISK_AUDIT_TMP_STAGING_DIRS=$tmpStagingCount"
    Write-Output "DISK_AUDIT_DANGLING_DOCKER_IMAGES=$($danglingImages.Count)"
    Write-Output 'PROTECTED=UserData,DockerVolumes,MediaFiles,LockedFfmpegRuntime,TaggedReleaseImages'
  }
  'PruneArtifacts' {
    if ($KeepReleaseArtifacts -lt 2) { throw 'KeepReleaseArtifacts must be at least 2.' }
    $artifactsDir = Join-Path $repoRoot 'artifacts\fnos-release'
    $releaseGroups = @{}
    if (Test-Path -LiteralPath $artifactsDir -PathType Container) {
      foreach ($f in @(Get-ChildItem -LiteralPath $artifactsDir -File)) {
        if ($f.Name -match '^(?:localmediamanager-images-|localmediamanager-|build-|release-summary-|ledger-snippets-)([0-9]\.[0-9]\.[0-9])\.(?:tar|fpk|log|json|md)$') {
          $v = $Matches[1]
          if (-not $releaseGroups.ContainsKey($v)) { $releaseGroups[$v] = New-Object System.Collections.Generic.List[object] }
          $releaseGroups[$v].Add($f)
        }
      }
    }
    $sortedVersions = @($releaseGroups.Keys | Sort-Object { [version]$_ } -Descending)
    $expiredVersions = @($sortedVersions | Select-Object -Skip $KeepReleaseArtifacts)
    $desktopFolders = @()
    if (Test-Path -LiteralPath $DesktopRoot -PathType Container) {
      $desktopFolders = @(Get-ChildItem -LiteralPath $DesktopRoot -Directory | Where-Object { $_.Name -match '^LocalMediaManager-([0-9]\.[0-9]\.[0-9])$' } | ForEach-Object {
        [pscustomobject]@{ Dir = $_; Ver = [version]$Matches[1]; VerStr = $Matches[1] }
      } | Sort-Object Ver -Descending)
    }
    $expiredDesktop = @($desktopFolders | Select-Object -Skip $KeepReleaseArtifacts)

    if (-not $ConfirmPrune) {
      & $PSCommandPath -Action PreviewDiskAudit -KeepReleaseArtifacts $KeepReleaseArtifacts -DesktopRoot $DesktopRoot
      Write-Output 'DRY_RUN_ONLY=TRUE (pass -ConfirmPrune to remove expired release artifacts and dangling Docker layers)'
      break
    }

    $freedBytes = [long]0
    foreach ($ev in $expiredVersions) {
      foreach ($f in $releaseGroups[$ev]) {
        $full = [IO.Path]::GetFullPath($f.FullName)
        if (-not (Test-PathWithin $artifactsDir $full)) { throw "Refusing artifact outside ${artifactsDir}: $full" }
        if ($f.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing reparse-point artifact: $full" }
        $freedBytes += $f.Length
        Remove-Item -LiteralPath $full -Force -ErrorAction Stop
        Write-MaintenanceLog 'PruneArtifacts' $full "Expired release artifact older than newest $KeepReleaseArtifacts versions." 'Removed' $f.Length
      }
    }

    if ($IncludeDesktop) {
      $desktopFullRoot = [IO.Path]::GetFullPath($DesktopRoot)
      foreach ($d in $expiredDesktop) {
        $dFull = [IO.Path]::GetFullPath($d.Dir.FullName)
        if (-not (Test-PathWithin $desktopFullRoot $dFull)) { throw "Refusing desktop dir outside ${desktopFullRoot}: $dFull" }
        if ($d.Dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing reparse-point desktop dir: $dFull" }
        $files = @(Get-ChildItem -LiteralPath $dFull -File -Recurse -ErrorAction SilentlyContinue)
        $bytes = [long](($files | Measure-Object -Property Length -Sum).Sum)
        $freedBytes += $bytes
        Remove-Item -LiteralPath $dFull -Recurse -Force -ErrorAction Stop
        Write-MaintenanceLog 'PruneArtifacts' $dFull "Expired desktop deliverable folder older than newest $KeepReleaseArtifacts versions." 'Removed' $bytes
      }
    }

    Remove-CompletedTemp
    Remove-StoppedLmmTestContainers
    Remove-UnusedLmmTestImages
    docker image prune -f *> $null
    if ($LASTEXITCODE -ne 0) { throw 'docker image prune -f failed' }
    Write-Output ("PRUNE_ARTIFACTS=PASS (freedMiB={0:F2}, keptVersions={1})" -f ($freedBytes / 1MB), $KeepReleaseArtifacts)
  }
}
