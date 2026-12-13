param(
  [string]$ComposeFile = "fnos\app\docker\docker-compose.yaml",
  [string]$FpkFile = "",
  [string]$ImageTar = "",
  [string]$ServerImage = "",
  [string]$EdgeImage = "",
  [string]$SourceRevision = "",
  [switch]$VerifyRegistryBackup
)
$ErrorActionPreference = 'Stop'
$version = (Get-Content -Raw 'VERSION').Trim()
if ($version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') { throw "Invalid VERSION (must be x.y.z with single digits): $version" }
if ([string]::IsNullOrWhiteSpace($ServerImage)) {
  $ServerImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:$version"
}
if ([string]::IsNullOrWhiteSpace($EdgeImage)) {
  if (-not $version) { $version = (Get-Content -Raw 'VERSION').Trim() }
  $EdgeImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:$version"
}
$GatewayImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:$version"
if ([string]::IsNullOrWhiteSpace($SourceRevision)) {
  $SourceRevision = (git rev-parse HEAD).Trim()
  if ($LASTEXITCODE -ne 0) { throw 'git rev-parse HEAD failed' }
}
if ($SourceRevision -notmatch '^[0-9a-f]{40}$') { throw "Invalid full source revision: $SourceRevision" }
if (-not (Test-Path $ComposeFile)) { throw "Compose not found: $ComposeFile" }
. (Join-Path $PSScriptRoot 'fnos-release-guard.ps1')
Assert-LmmSourceRevisionIsHead $SourceRevision
Assert-LmmReleaseTreeClean
Assert-LmmVersionUnused $version
function ConvertTo-LmmHashtable($value) {
  if ($null -eq $value) { return $null }
  if ($value -is [System.Collections.IDictionary]) { $h=@{}; foreach($k in $value.Keys){ $h[[string]$k]=ConvertTo-LmmHashtable $value[$k] }; return $h }
  if ($value -is [System.Collections.IEnumerable] -and $value -isnot [string]) { return @($value | ForEach-Object { ConvertTo-LmmHashtable $_ }) }
  if ($value -is [pscustomobject]) { $h=@{}; foreach($p in $value.PSObject.Properties){ $h[$p.Name]=ConvertTo-LmmHashtable $p.Value }; return $h }
  return $value
}Set-LmmComposeValidationEnvironment
Assert-LmmComposeSingleSource (Resolve-Path $ComposeFile).Path (Join-Path (Get-Location) 'fnos\cmd\media-auth.compose.yaml')
Write-Output 'RELEASE_TREE_CLEAN=PASS'
Write-Output 'RELEASE_VERSION_UNUSED=PASS'
Write-Output 'COMPOSE_SINGLE_SOURCE=PASS'
$env:TRIM_DATA_ACCESSIBLE_PATHS = '/vol1/1000/A'
$json = docker compose -f $ComposeFile config --format json
if ($LASTEXITCODE -ne 0) { throw 'docker compose config failed' }
$cfg = ConvertTo-LmmHashtable ($json | ConvertFrom-Json)
Assert-LmmCoreComposeConfig $cfg $version
Write-Output 'COMPOSE_CORE_SERVICES_ONLY=PASS'
$serviceImages = @(
  foreach ($service in $cfg['services'].GetEnumerator()) {
    $reference = [string]$service.Value['image']
    if ([string]::IsNullOrWhiteSpace($reference)) { throw "Compose service has no image: $($service.Key)" }
    if ($reference.Contains('@')) { throw "Offline image references must use loadable tags: $($service.Key)=$reference" }
    $slash = $reference.LastIndexOf('/')
    $colon = $reference.LastIndexOf(':')
    if ($colon -le $slash) { throw "Compose image must have an explicit tag: $($service.Key)=$reference" }
    if ($reference.Substring($colon + 1) -eq 'latest') { throw "Compose image must not use latest with lifecycle pull control: $($service.Key)=$reference" }
    [pscustomobject]@{ Service = [string]$service.Key; Reference = $reference }
  }
)
$expectedImageTags = @($serviceImages | Select-Object -ExpandProperty Reference -Unique)
$serverReference = [string]$cfg['services']['localmediamanager-server']['image']
$edgeReference = [string]$cfg['services']['localmediamanager-remote-edge']['image']
if ($expectedImageTags -notcontains $ServerImage -or $serverReference -ne $ServerImage) { throw 'Compose Server image does not match the release image tag' }
if ($expectedImageTags -notcontains $EdgeImage -or $edgeReference -ne $EdgeImage) { throw 'Compose Remote Edge image does not match the release image tag' }
if ($expectedImageTags.Count -lt 3) { throw "Compose image set is unexpectedly small: $($expectedImageTags.Count)" }
foreach ($serviceImage in $serviceImages) {
  if ([string]$cfg['services'][$serviceImage.Service]['pull_policy'] -ne 'never') {
    throw "Compose pull policy must be never (images are imported before the FPK): $($serviceImage.Service)"
  }
}
$volumes = @($cfg['services']['localmediamanager-server']['volumes'] | ForEach-Object { $_ }) + @($cfg['services']['localmediamanager-gateway-proxy']['volumes'] | ForEach-Object { $_ })
foreach ($v in $volumes) {
  if (-not $v.target.StartsWith('/')) { throw "invalid container target: $($v.target)" }
  if ([string]::IsNullOrWhiteSpace($v.source)) { throw "empty volume source for $($v.target)" }
}
$dataMounts = @($volumes | Where-Object { $_.target -eq '/data' })
if ($dataMounts.Count -ne 1) { throw '/data mount must be unique' }
$unauthorizedMediaMounts = @($volumes | Where-Object { $_.target -eq '/media' })
if ($unauthorizedMediaMounts.Count -ne 0) { throw 'unauthorized baseline must not create a false /media mount' }
if ($json -match '/var/packages/localmediamanager/target|fnos-test') { throw 'forbidden release reference found' }

function Get-ComposeImageInfo([string]$Reference, [switch]$ReleaseImage) {
  $inspectJson = docker image inspect $Reference
  if ($LASTEXITCODE -ne 0) { throw "Compose image is not available locally: $Reference" }
  $item = @($inspectJson | ConvertFrom-Json)[0]
  if ($null -eq $item) { throw "image inspect returned no data: $Reference" }
  if ([string]$item.Os -ne 'linux' -or [string]$item.Architecture -ne 'amd64') { throw "release image platform mismatch: $Reference" }
  if (@($item.RepoTags) -notcontains $Reference) { throw "release image tag is missing: $Reference" }
  if ($ReleaseImage) {
    $revision = [string]$item.Config.Labels.'org.opencontainers.image.revision'
    if ($revision -ne $SourceRevision) { throw "release image revision mismatch: $Reference expected=$SourceRevision actual=$revision" }
    $imageVersion = [string]$item.Config.Labels.'org.opencontainers.image.version'
    if ($imageVersion -ne $version) { throw "release image version mismatch: $Reference expected=$version actual=$imageVersion" }
  }
  return $item
}

$composeImageInfos = @{}
foreach ($reference in $expectedImageTags) {
  $item = Get-ComposeImageInfo $reference -ReleaseImage:($reference -in @($ServerImage, $EdgeImage, $GatewayImage))
  $composeImageInfos[$reference] = $item
  Write-Output "IMAGE=$reference"
  Write-Output "IMAGE_ID=$($item.Id)"
  if ($reference -in @($ServerImage, $EdgeImage, $GatewayImage)) {
    Write-Output "IMAGE_REVISION=$($item.Config.Labels.'org.opencontainers.image.revision')"
  }
}
Write-Output 'COMPOSE_IMAGES=PASS'
if ($ImageTar) {
  $resolvedTar = (Resolve-Path $ImageTar).Path
  Assert-LmmImageTarComplete $resolvedTar
  $tarAudit = Join-Path $env:TEMP ('lmm-release-tar-' + [guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Path $tarAudit -Force | Out-Null
  try {
    tar -xf $resolvedTar -C $tarAudit manifest.json
    if ($LASTEXITCODE -ne 0) { throw 'image tar manifest extraction failed' }
    $tarManifestJson = Get-Content -Raw (Join-Path $tarAudit 'manifest.json')
    $tarManifest = @(ConvertFrom-Json -InputObject $tarManifestJson | ForEach-Object { $_ })
    $tarTags = @($tarManifest | ForEach-Object { @($_.RepoTags) } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
    if ($tarTags.Count -ne $expectedImageTags.Count) { throw "image tar tag count mismatch: expected=$($expectedImageTags.Count) actual=$($tarTags.Count)" }
    foreach ($tag in $expectedImageTags) { if ($tarTags -notcontains $tag) { throw "image tar is missing expected loadable tag: $tag" } }
    foreach ($tag in $tarTags) { if ($expectedImageTags -notcontains $tag) { throw "image tar contains unexpected tag: $tag" } }
    foreach ($entry in $tarManifest) {
      $entryTags = @($entry.RepoTags | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
      if ($entryTags.Count -eq 0) { throw 'image tar contains an untagged image' }
      $savedConfigJson = tar -xOf $resolvedTar ([string]$entry.Config)
      if ($LASTEXITCODE -ne 0) { throw "image tar config is unreadable: $($entry.Config)" }
      $savedConfig = $savedConfigJson | ConvertFrom-Json
      if ([string]$savedConfig.os -ne 'linux' -or [string]$savedConfig.architecture -ne 'amd64') {
        throw "image tar platform mismatch: $($entryTags -join ',')"
      }
      foreach ($tag in $entryTags) {
        if ($tag -in @($ServerImage, $EdgeImage, $GatewayImage)) {
          $savedRevision = [string]$savedConfig.config.Labels.'org.opencontainers.image.revision'
          $savedVersion = [string]$savedConfig.config.Labels.'org.opencontainers.image.version'
          if ($savedRevision -ne $SourceRevision) { throw "image tar release revision mismatch: $tag" }
          if ($savedVersion -ne $version) { throw "image tar release version mismatch: $tag" }
        }
      }
    }
    Write-Output "IMAGE_TAR=$resolvedTar"
    Write-Output "IMAGE_TAR_SHA256=$((Get-FileHash -LiteralPath $resolvedTar -Algorithm SHA256).Hash)"
    Write-Output 'IMAGE_TAR_CONTENTS=PASS'
  }
  finally {
    if (Test-Path -LiteralPath $tarAudit) { Remove-Item -LiteralPath $tarAudit -Recurse -Force }
  }
}
if ($VerifyRegistryBackup) {
  docker buildx imagetools inspect $ServerImage *> $null
  if ($LASTEXITCODE -ne 0) { throw "registry backup inspect failed: $ServerImage" }
  docker buildx imagetools inspect $EdgeImage *> $null
  if ($LASTEXITCODE -ne 0) { throw "registry backup inspect failed: $EdgeImage" }
  Write-Output 'REGISTRY_BACKUP=PASS'
}
Write-Output 'COMPOSE_CONFIG=PASS'
Write-Output 'VOLUME_CHECK=PASS'
Write-Output 'LOCAL_RELEASE_IMAGES=PASS'
Write-Output "COMPOSE_IMAGE_COUNT=$($expectedImageTags.Count)"
if ($FpkFile) {
  $resolvedFpk = (Resolve-Path $FpkFile).Path
  $fpkAudit = Join-Path $env:TEMP ('lmm-final-fpk-' + [guid]::NewGuid().ToString('N'))
  $payload = Join-Path $fpkAudit 'app'
  New-Item -ItemType Directory -Path $payload -Force | Out-Null
  try {
    tar -xzf $resolvedFpk -C $fpkAudit
    if ($LASTEXITCODE -ne 0) { throw 'final FPK archive extraction failed' }
    $archiveListing = @(tar -tvzf $resolvedFpk)
    if ($LASTEXITCODE -ne 0) { throw 'final FPK metadata listing failed' }
    foreach ($protectedEntry in @('cmd', 'cmd/media_auth_controller.py', 'cmd/scraper_deploy_controller.py', 'cmd/media-auth.compose.yaml')) {
      $escapedEntry = [regex]::Escape($protectedEntry)
      $rows = @($archiveListing | Where-Object { $_ -match "\s(?:\./)?$escapedEntry/?$" })
      if ($rows.Count -ne 1) { throw "FINAL_FPK_NATIVE_METADATA_MISSING: $protectedEntry" }
      $fields = $rows[0].Trim() -split '\s+'
      $mode = $fields[0]
      if ($mode.Length -ne 10 -or $mode[0] -notin @('-', 'd') -or $mode[5] -eq 'w' -or $mode[8] -eq 'w' -or
          $fields[2] -notin @('0', 'root') -or $fields[3] -notin @('0', 'root')) {
        throw "FINAL_FPK_NATIVE_UNSAFE_PERMISSIONS: $protectedEntry"
      }
    }
    $appArchive = Join-Path $fpkAudit 'app.tgz'
    if (-not (Test-Path -LiteralPath $appArchive -PathType Leaf)) { throw 'final FPK is missing app.tgz' }
    tar -xzf $appArchive -C $payload
    if ($LASTEXITCODE -ne 0) { throw 'final FPK app payload extraction failed' }
    foreach ($nativeFile in @('cmd/media_auth_controller.py', 'cmd/scraper_deploy_controller.py', 'cmd/image_preflight.py', 'cmd/image_retention.py', 'cmd/data_source_guard.py', 'cmd/lifecycle_timing.py', 'cmd/media-auth.compose.yaml', 'cmd/main', 'cmd/install_init', 'cmd/install_callback', 'cmd/upgrade_init', 'cmd/upgrade_callback', 'cmd/config_callback', 'config/privilege')) {
      $nativePath = Join-Path $fpkAudit $nativeFile
      if (-not (Test-Path -LiteralPath $nativePath -PathType Leaf) -or (Get-Item -LiteralPath $nativePath).Length -eq 0) {
        throw "FINAL_FPK_MISSING_NATIVE_FILE: $nativeFile"
      }
      if ((Get-FileHash -LiteralPath $nativePath).Hash -ne (Get-FileHash -LiteralPath (Join-Path 'fnos' $nativeFile)).Hash) {
        throw "FINAL_FPK_STALE_NATIVE_FILE: $nativeFile"
      }
    }
    if ((Get-Content -Raw -Encoding utf8 (Join-Path $fpkAudit 'config/privilege') | ConvertFrom-Json).defaults.'run-as' -ne 'root') {
      throw 'FINAL_FPK_NATIVE_ROOT_DECLARATION_MISSING'
    }
    if ((Get-Content -Raw -Encoding utf8 (Join-Path $fpkAudit 'cmd/media-auth.compose.yaml')) -cne
        (Get-Content -Raw -Encoding utf8 (Join-Path $payload 'docker/docker-compose.yaml'))) {
      throw 'FINAL_FPK_NATIVE_TEMPLATE_MISMATCH'
    }
    Write-Output 'FINAL_FPK_NATIVE_CONTROLLER_CONTENT=PASS'
    $finalCompose = Join-Path $payload 'docker\docker-compose.yaml'
    if (-not (Test-Path -LiteralPath $finalCompose -PathType Leaf)) {
      throw 'FINAL_FPK_MISSING_APP_DOCKER_COMPOSE: app/docker/docker-compose.yaml'
    }
    $composeInfo = Get-Item -LiteralPath $finalCompose
    if ($composeInfo.Length -eq 0) { throw 'FINAL_FPK_APP_DOCKER_COMPOSE_EMPTY' }
    $composeText = Get-Content -Raw -Encoding utf8 $finalCompose
    foreach ($retired in @('cmd/image_update_controller.py', 'cmd/lifecycle_preflight.py')) {
      if (Test-Path -LiteralPath (Join-Path $fpkAudit $retired)) { throw "FINAL_FPK_RETIRED_NATIVE_FILE: $retired" }
    }
    foreach ($retired in @('docker\docker-compose.media-template.yaml', 'docker\scraper-proxy', 'docker\xray-egress')) {
      if (Test-Path -LiteralPath (Join-Path $payload $retired)) { throw "FINAL_FPK_RETIRED_PAYLOAD: $retired" }
    }
    foreach ($forbiddenService in @('amane:', 'metatube:', 'scraper-proxy:', 'xray-egress:')) {
      if ($composeText -match [regex]::Escape($forbiddenService)) { throw "FINAL_FPK_NON_CORE_SERVICE: $forbiddenService" }
    }
    $finalWeb = Join-Path $payload 'docker\web'
    $finalUiConfigPath = Join-Path $payload 'ui\config'
    if (-not (Test-Path -LiteralPath $finalUiConfigPath -PathType Leaf)) { throw 'FINAL_FPK_UI_CONFIG_MISSING' }
    $finalUiConfig = ConvertTo-LmmHashtable (Get-Content -Raw -Encoding utf8 $finalUiConfigPath | ConvertFrom-Json)
    $finalMainUi = $finalUiConfig['.url']['localmediamanager.main']
    if ($finalMainUi['gatewayPrefix'] -ne '/app/localmediamanager' -or $finalMainUi['url'] -ne "/app/localmediamanager/?lmm=$version") {
      throw "FINAL_FPK_UI_ENTRY_NOT_VERSIONED: expected=/app/localmediamanager/?lmm=$version actual=$($finalMainUi['url'])"
    }
    Write-Output 'FINAL_FPK_VERSIONED_WEBVIEW_ENTRY=PASS'
    $finalWebIndex = Join-Path $finalWeb 'index.html'
    if (-not (Test-Path -LiteralPath $finalWebIndex -PathType Leaf)) { throw 'FINAL_FPK_WEB_INDEX_MISSING' }
    $finalWebText = Get-Content -Raw -Encoding utf8 $finalWebIndex
    $finalWebVersion = [regex]::Match($finalWebText, 'name="lmm-version" content="([0-9]+\.[0-9]+\.[0-9]+)"').Groups[1].Value
    $finalWebRevision = [regex]::Match($finalWebText, 'name="lmm-revision" content="([0-9a-f]{40})"').Groups[1].Value
    if ($finalWebVersion -ne $version) { throw "FINAL_FPK_WEB_VERSION_MISMATCH: expected=$version actual=$finalWebVersion" }
    if ($finalWebRevision -ne $SourceRevision) { throw "FINAL_FPK_WEB_REVISION_MISMATCH: expected=$SourceRevision actual=$finalWebRevision" }
    $finalWebAssets = Join-Path $finalWeb 'assets'
    $entryMatch = [regex]::Match($finalWebText, 'src="/app/localmediamanager/(assets/[^" ]+\.js)"')
    if (-not $entryMatch.Success) { throw 'FINAL_FPK_WEB_ENTRY_SCRIPT_MISSING' }
    $entryScript = Join-Path $finalWeb ($entryMatch.Groups[1].Value -replace '/', '\')
    if (-not (Test-Path -LiteralPath $entryScript -PathType Leaf)) { throw 'FINAL_FPK_WEB_ENTRY_SCRIPT_NOT_FOUND' }
    $entryBundles = @(Get-ChildItem -LiteralPath $finalWebAssets -Filter 'index-*.js' -File)
    if ($entryBundles.Count -ne 1 -or $entryBundles[0].FullName -ne (Resolve-Path -LiteralPath $entryScript).Path) {
      throw "FINAL_FPK_WEB_STALE_ENTRY_BUNDLES: expected one referenced entry, found=$($entryBundles.Count)"
    }
    if (Test-Path -LiteralPath (Join-Path $finalWeb '.vite\manifest.json')) { throw 'FINAL_FPK_MUST_NOT_EXPOSE_VITE_MANIFEST' }
    $libraryBundles = @(Get-ChildItem -LiteralPath $finalWebAssets -Filter 'LibrariesPage-*.js' -File)
    if ($libraryBundles.Count -ne 1) { throw "FINAL_FPK_WEB_LAZY_LIBRARY_CHUNKS: expected one clean LibrariesPage chunk, found=$($libraryBundles.Count)" }
    foreach ($asset in Get-ChildItem -LiteralPath $finalWebAssets -File -Recurse) {
      if ($asset.Extension -notin @('.js', '.css', '.svg', '.woff', '.woff2', '.json')) { continue }
      if ($asset.Name -notmatch '-[A-Za-z0-9_-]{8,}\.[^.]+$') { throw "FINAL_FPK_UNHASHED_WEB_ASSET: $($asset.Name)" }
    }
    $entryScriptText = Get-Content -Raw -LiteralPath $entryScript
    if ($entryScriptText -match '\.tasks\(') { throw 'FINAL_FPK_WEB_LEGACY_TASK_API_CALL_FOUND' }
    $tasksBundles = @(Get-ChildItem -LiteralPath $finalWebAssets -Filter 'TasksPage-*.js' -File)
    if ($tasksBundles.Count -ne 1 -or (Get-Content -Raw -LiteralPath $tasksBundles[0].FullName) -notmatch 'tasksPage') {
      throw 'FINAL_FPK_WEB_TASKS_PAGE_NOT_PAGINATED'
    }
    $bridgeBundles = @(Get-ChildItem -LiteralPath $finalWebAssets -Filter 'bridge-*.js' -File)
    if ($bridgeBundles.Count -ne 1) { throw "FINAL_FPK_WEB_BRIDGE_BUNDLES: expected one bridge chunk, found=$($bridgeBundles.Count)" }
    $bridgeScriptText = Get-Content -Raw -LiteralPath $bridgeBundles[0].FullName
    if ($bridgeScriptText -notmatch '/api/tasks/page' -or $bridgeScriptText -notmatch 'tasksPage') {
      throw 'FINAL_FPK_WEB_PAGINATED_TASK_API_MISSING'
    }
    Write-Output 'FINAL_FPK_WEB_SINGLE_ENTRY_BUNDLE=PASS'
    Write-Output 'FINAL_FPK_WEB_TASKS_PAGINATION=PASS'
    docker compose -f $finalCompose config *> $null
    if ($LASTEXITCODE -ne 0) { throw 'final FPK app/docker/docker-compose.yaml config failed' }
    $composeHash = (Get-FileHash -LiteralPath $finalCompose -Algorithm SHA256).Hash
    $embeddedImages = @(Get-ChildItem -LiteralPath $payload -Recurse -File | Where-Object { $_.Name -match 'localmediamanager-images-.*\.tar$|release-images\.tar' })
    if ($embeddedImages.Count -ne 0) { throw 'final FPK must not contain Docker image archives' }
    Write-Output 'FINAL_FPK_CONTAINS_APP_DOCKER_COMPOSE=PASS'
    Write-Output 'FINAL_FPK_APP_DOCKER_COMPOSE_CONFIG=PASS'
    Write-Output 'FINAL_FPK_EXCLUDES_DOCKER_IMAGES=PASS'
    Write-Output 'FINAL_FPK_MEDIA_AUTHORIZATION_FILES=PASS'
    Write-Output 'FINAL_FPK_CORE_SERVICES_ONLY=PASS'
    Write-Output "FINAL_FPK_APP_DOCKER_COMPOSE_SIZE=$($composeInfo.Length)"
    Write-Output "FINAL_FPK_APP_DOCKER_COMPOSE_SHA256=$composeHash"
    Write-Output 'FINAL_FPK_APP_DOCKER_COMPOSE_HEAD_BEGIN'
    Get-Content -LiteralPath $finalCompose -TotalCount 30
    Write-Output 'FINAL_FPK_APP_DOCKER_COMPOSE_HEAD_END'
  }
  finally {
    if (Test-Path -LiteralPath $fpkAudit) { Remove-Item -LiteralPath $fpkAudit -Recurse -Force }
  }
  Write-Output "FPK=$resolvedFpk"
}

# Native lifecycle requires Linux identity/locks, not Windows bash mocks.
# The regression below exercises production controller with real Docker.

& (Join-Path $PSScriptRoot 'fnos-media-authorization-regression.ps1') -ServerImage $ServerImage
if ($LASTEXITCODE -ne 0) { throw 'fnOS media authorization regression failed' }
