# Shared fnOS release gates. Dot-source from build/preflight scripts:
#   . (Join-Path $PSScriptRoot 'fnos-release-guard.ps1')
# Every function throws on failure; there is no bypass switch.

$script:LmmCoreServices = @('localmediamanager-server', 'localmediamanager-gateway-proxy', 'localmediamanager-remote-edge')

function Assert-LmmReleaseTreeClean {
  # Release artifacts must be reproducible from one commit: no modified tracked
  # files anywhere, and no untracked files in source directories.
  $tracked = @(git status --porcelain --untracked-files=no)
  if ($LASTEXITCODE -ne 0) { throw 'git status failed' }
  if ($tracked.Count -ne 0) {
    throw "RELEASE_TREE_DIRTY: commit or revert tracked changes before building a release:`n$($tracked -join "`n")"
  }
  $untracked = @(git ls-files --others --exclude-standard -- fnos docker backend src remote-edge src-tauri/src VERSION package.json)
  if ($LASTEXITCODE -ne 0) { throw 'git ls-files failed' }
  if ($untracked.Count -ne 0) {
    throw "RELEASE_TREE_UNTRACKED_SOURCES: add or remove these files before building a release:`n$($untracked -join "`n")"
  }
}

function Assert-LmmSourceRevisionIsHead([string]$SourceRevision) {
  $head = (git rev-parse HEAD).Trim()
  if ($LASTEXITCODE -ne 0) { throw 'git rev-parse HEAD failed' }
  if ($SourceRevision -ne $head) { throw "RELEASE_REVISION_NOT_HEAD: expected HEAD=$head actual=$SourceRevision" }
}

function ConvertTo-LmmVersionNumber([string]$Version) {
  if ($Version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') {
    throw "Invalid version (must be x.y.z or x.y.z.w with numeric segments): $Version"
  }
  return [version]$Version
}

function Assert-LmmVersionUnused([string]$Version) {
  $listPath = Join-Path $PSScriptRoot 'fnos-released-versions.txt'
  if (-not (Test-Path -LiteralPath $listPath -PathType Leaf)) { throw "Released version list missing: $listPath" }
  $current = ConvertTo-LmmVersionNumber $Version
  foreach ($line in Get-Content -LiteralPath $listPath) {
    $entry = $line.Trim()
    if (-not $entry -or $entry.StartsWith('#')) { continue }
    if ((ConvertTo-LmmVersionNumber $entry) -ge $current) {
      throw "RELEASE_VERSION_ALREADY_USED: VERSION=$Version is not greater than released $entry. Increment VERSION by 0.0.1."
    }
  }
}

function Set-LmmComposeValidationEnvironment {
  # The packaged Compose requires fnOS-injected paths (${TRIM_PKGVAR:?}).
  # Use fixed placeholder paths only for local `docker compose config`.
  if (-not $env:TRIM_PKGVAR) { $env:TRIM_PKGVAR = '/var/apps/localmediamanager/var' }
  if (-not $env:TRIM_APPDEST) { $env:TRIM_APPDEST = '/var/apps/localmediamanager/target' }
}

function Assert-LmmComposeSingleSource([string]$ComposePath, [string]$TemplatePath) {
  $composeBytes = [IO.File]::ReadAllBytes($ComposePath)
  $templateBytes = [IO.File]::ReadAllBytes($TemplatePath)
  if ([Convert]::ToBase64String($composeBytes) -ne [Convert]::ToBase64String($templateBytes)) {
    throw "COMPOSE_TEMPLATE_DRIFT: $TemplatePath must be a byte-identical copy of $ComposePath (run tools\sync-version.ps1)."
  }
  $text = [Text.Encoding]::UTF8.GetString($composeBytes)
  if ($text.Contains("`r")) { throw 'COMPOSE_CRLF: fnOS Compose and its trusted template must use LF line endings.' }
  if (([regex]::Matches($text, '(?m)^      # LMM_MEDIA_VOLUME$')).Count -ne 1) { throw 'COMPOSE_MEDIA_MARKER: exactly one LMM_MEDIA_VOLUME marker is required.' }
  if (([regex]::Matches($text, '(?m)^      # LMM_STORAGE_VOLUMES$')).Count -ne 1) { throw 'COMPOSE_STORAGE_MARKER: exactly one LMM_STORAGE_VOLUMES marker is required.' }
  if ($text -notmatch '(?m)^      - "0\.0\.0\.0:47931:47931"$') { throw 'COMPOSE_EDGE_BINDING: Remote Edge must publish 0.0.0.0:47931:47931 so DHCP changes do not require a new package.' }
  if ($text -match '(?m)^      - "(?!0\.0\.0\.0:)(?:\d{1,3}\.){3}\d{1,3}:47931:47931"$') { throw 'COMPOSE_EDGE_BINDING: Remote Edge must not bind a fixed host IP.' }
  if ($text -notmatch '(?m)^      LMM_EDGE_URL:\s+https://0\.0\.0\.0:47931$') { throw 'COMPOSE_EDGE_HTTPS: Remote Edge must listen with HTTPS.' }
  if ($text -notmatch '(?m)^      LMM_EDGE_LAN_ONLY:\s+"1"$') { throw 'COMPOSE_EDGE_LAN_ONLY: Remote Edge must retain the LAN-only gate.' }
  foreach ($forbidden in @('LMM_PERSIST_ROOT', ':-/var/', '/vol1/', '/vol2/', '/vol3/', ':latest', 'fnos-test',
                           'scraper-proxy', 'metatube', 'amane', 'xray', 'LMM_DOCKER_PROVIDER', 'LMM_EXTERNAL_IMAGE_PROXY',
                           'LMM_JAVBUS_PROXY_URL', 'build:', 'image: nginx',
                           'nas-public-proxy-net', '192.168.10.21', 'WN-sol.local')) {
    if ($text.Contains($forbidden)) { throw "COMPOSE_FORBIDDEN_REFERENCE: $forbidden" }
  }
}

function Assert-LmmCoreComposeConfig([hashtable]$Config, [string]$Version) {
  $services = @($Config['services'].Keys | Sort-Object)
  $expected = @($script:LmmCoreServices | Sort-Object)
  if (($services -join ',') -ne ($expected -join ',')) {
    throw "COMPOSE_SERVICES_NOT_CORE: expected=$($expected -join ',') actual=$($services -join ',')"
  }
  foreach ($name in $services) {
    $service = $Config['services'][$name]
    if ([string]$service['pull_policy'] -ne 'never') { throw "COMPOSE_PULL_POLICY: $name must use pull_policy: never" }
  }
  $serverImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:$Version"
  $edgeImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:$Version"
  if ([string]$Config['services']['localmediamanager-server']['image'] -ne $serverImage) { throw "COMPOSE_SERVER_TAG: expected $serverImage" }
  if ([string]$Config['services']['localmediamanager-remote-edge']['image'] -ne $edgeImage) { throw "COMPOSE_EDGE_TAG: expected $edgeImage" }
  $gatewayImage = Get-LmmGatewayImage $Version
  if ([string]$Config['services']['localmediamanager-gateway-proxy']['image'] -ne $gatewayImage) { throw "COMPOSE_GATEWAY_TAG: expected $gatewayImage" }
  $dataMounts = @($Config['services']['localmediamanager-server']['volumes'] | Where-Object { $_.target -eq '/data' })
  if ($dataMounts.Count -ne 1 -or [string]$dataMounts[0].source -ne ($env:TRIM_PKGVAR.TrimEnd('/') + '/data')) {
    throw 'COMPOSE_DATA_MOUNT: /data must be exactly ${TRIM_PKGVAR}/data'
  }
}

function Assert-LmmServerUsesLockedRuntime($ImageInspectItem) {
  # The Server image must sit on the locked Debian/glibc + FFmpeg runtime, so
  # FFmpeg is never re-downloaded per release and only app layers change.
  $lockPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'docker\runtime.lock.json'
  $lock = Get-Content -Raw -LiteralPath $lockPath | ConvertFrom-Json
  $expected = @($lock.rootfsLayers)
  $actual = @($ImageInspectItem.RootFS.Layers)
  if ($expected.Count -lt 1 -or $actual.Count -le $expected.Count) { throw 'SERVER_RUNTIME_LAYERS: Server image is not built on the locked runtime' }
  for ($i = 0; $i -lt $expected.Count; $i++) {
    if ([string]$actual[$i] -ne [string]$expected[$i]) { throw "SERVER_RUNTIME_LAYERS: layer $i differs from docker\runtime.lock.json" }
  }
  if ([string]$ImageInspectItem.Config.Labels.'org.opencontainers.image.base.version' -ne [string]$lock.runtimeLock) {
    throw "SERVER_RUNTIME_LABEL: expected base.version=$($lock.runtimeLock)"
  }
}

function Get-LmmGatewayImage([string]$Version) {
  # Versioned single-platform Gateway built from docker/gateway.Dockerfile.
  return "ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:$Version"
}

function Assert-LmmImageTarComplete([string]$TarPath) {
  # Every manifest, config and layer referenced by the archive must be inside
  # the archive. Docker Desktop's containerd store can save a multi-platform
  # index while only the local platform blobs exist; fnOS then silently skips
  # that image on import (2.3.x nginx). Walk index.json recursively and the
  # legacy manifest.json and refuse any dangling reference.
  $entries = @(tar -tf $TarPath)
  if ($LASTEXITCODE -ne 0) { throw "IMAGE_TAR_UNREADABLE: $TarPath" }
  $names = @{}
  $blobs = @{}
  foreach ($entry in $entries) {
    $name = ([string]$entry).TrimStart('.', '/')
    $names[$name] = $true
    if ($name -match '^blobs/sha256/([0-9a-f]{64})$') { $blobs[$Matches[1]] = $true }
  }
  $checked = 0
  if ($names.ContainsKey('index.json')) {
    $root = ((tar -xOf $TarPath index.json) -join "`n") | ConvertFrom-Json
    $queue = [System.Collections.Generic.Queue[object]]::new()
    foreach ($descriptor in @($root.manifests)) { $queue.Enqueue($descriptor) }
    while ($queue.Count -gt 0) {
      $descriptor = $queue.Dequeue()
      $digest = ([string]$descriptor.digest) -replace '^sha256:', ''
      $mediaType = [string]$descriptor.mediaType
      if (-not $blobs.ContainsKey($digest)) {
        $platform = if ($descriptor.platform) { "$($descriptor.platform.os)/$($descriptor.platform.architecture)" } else { 'n/a' }
        throw "IMAGE_TAR_INCOMPLETE: missing blob sha256:$digest mediaType=$mediaType platform=$platform"
      }
      $checked++
      if ($mediaType -match 'image\.index|manifest\.list|image\.manifest|distribution\.manifest') {
        $document = ((tar -xOf $TarPath "blobs/sha256/$digest") -join "`n") | ConvertFrom-Json
        foreach ($child in @($document.manifests)) { if ($child) { $queue.Enqueue($child) } }
        if ($document.config) { $queue.Enqueue($document.config) }
        foreach ($layer in @($document.layers)) { if ($layer) { $queue.Enqueue($layer) } }
      }
    }
  }
  $legacy = ((tar -xOf $TarPath manifest.json) -join "`n") | ConvertFrom-Json
  foreach ($image in @($legacy)) {
    foreach ($path in @($image.Config) + @($image.Layers)) {
      if (-not $names.ContainsKey(([string]$path).TrimStart('.', '/'))) { throw "IMAGE_TAR_INCOMPLETE: manifest.json references missing $path" }
      $checked++
    }
  }
  Write-Output "IMAGE_TAR_COMPLETE=PASS references=$checked"
}
