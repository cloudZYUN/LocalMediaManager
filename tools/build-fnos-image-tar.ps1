param(
  [string]$Version = "",
  [string]$OutputDirectory = "artifacts\fnos-release",
  [string]$ComposeFile = "fnos\app\docker\docker-compose.yaml",
  [string]$ServerImage = "",
  [string]$EdgeImage = "",
  [string]$SourceRevision = ""
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = (Get-Content -Raw 'VERSION').Trim() }
if ($Version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') { throw "Invalid release version (must be x.y.z with single digits): $Version" }
if ([string]::IsNullOrWhiteSpace($ServerImage)) { $ServerImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-server:$Version" }
if ([string]::IsNullOrWhiteSpace($EdgeImage)) { $EdgeImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:$Version" }
$GatewayImage = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:$Version"
if ([string]::IsNullOrWhiteSpace($SourceRevision)) {
  $SourceRevision = (git rev-parse HEAD).Trim()
  if ($LASTEXITCODE -ne 0) { throw 'git rev-parse HEAD failed' }
}
if ($SourceRevision -notmatch '^[0-9a-f]{40}$') { throw "Invalid full source revision: $SourceRevision" }
if (-not (Test-Path -LiteralPath $ComposeFile -PathType Leaf)) { throw "Compose file missing: $ComposeFile" }
$maintenance = Join-Path (Get-Location) 'tools\lmm-maintenance.ps1'
if (-not (Test-Path -LiteralPath $maintenance -PathType Leaf)) { throw "LMM maintenance module missing: $maintenance" }
& $maintenance -Action PrepareBuild
. (Join-Path $PSScriptRoot 'fnos-release-guard.ps1')
if ($Version -ne (Get-Content -Raw 'VERSION').Trim()) { throw "Image tar version must equal VERSION: $Version" }
Assert-LmmSourceRevisionIsHead $SourceRevision
Assert-LmmReleaseTreeClean
Assert-LmmVersionUnused $Version
Set-LmmComposeValidationEnvironment
Assert-LmmComposeSingleSource (Resolve-Path $ComposeFile).Path (Join-Path (Get-Location) 'fnos\cmd\media-auth.compose.yaml')

$composeJson = docker compose -f $ComposeFile config --format json
if ($LASTEXITCODE -ne 0) { throw 'fnOS Compose config failed' }
function ConvertTo-LmmHashtable($value) {
  if ($null -eq $value) { return $null }
  if ($value -is [System.Collections.IDictionary]) {
    $h=@{}; foreach($k in $value.Keys){ $h[[string]$k]=ConvertTo-LmmHashtable $value[$k] }; return $h
  }
  if ($value -is [System.Collections.IEnumerable] -and $value -isnot [string]) {
    return @($value | ForEach-Object { ConvertTo-LmmHashtable $_ })
  }
  if ($value -is [pscustomobject]) {
    $h=@{}; foreach($p in $value.PSObject.Properties){ $h[$p.Name]=ConvertTo-LmmHashtable $p.Value }; return $h
  }
  return $value
}
$compose = ConvertTo-LmmHashtable ($composeJson | ConvertFrom-Json)
# Offline bundle = core LMM images only (Server, Gateway nginx, Remote Edge).
# Independently deployed services are never bundled or loaded by this package.
Assert-LmmCoreComposeConfig $compose $Version
$services = $compose['services']
$serviceImages = @(
  foreach ($service in $services.GetEnumerator()) {
    $reference = [string]$service.Value['image']
    if ([string]::IsNullOrWhiteSpace($reference)) { throw "Compose service has no image: $($service.Key)" }
    if ($reference.Contains('@')) { throw "Offline image references must use loadable tags: $($service.Key)=$reference" }
    $slash = $reference.LastIndexOf('/')
    $colon = $reference.LastIndexOf(':')
    if ($colon -le $slash) { throw "Compose image must have an explicit tag: $($service.Key)=$reference" }
    [pscustomobject]@{ Service = [string]$service.Key; Reference = $reference }
  }
)
$references = @($serviceImages | Select-Object -ExpandProperty Reference -Unique)
$serverReference = [string]$services['localmediamanager-server']['image']
$edgeReference = [string]$services['localmediamanager-remote-edge']['image']
if ($serverReference -ne $ServerImage) { throw "Compose Server image mismatch: expected=$ServerImage actual=$serverReference" }
if ($edgeReference -ne $EdgeImage) { throw "Compose Remote Edge image mismatch: expected=$EdgeImage actual=$edgeReference" }
if ([string]$services['localmediamanager-gateway-proxy']['image'] -ne $GatewayImage) { throw "Compose Gateway image mismatch: expected=$GatewayImage" }
if ($references.Count -ne 3) { throw "Compose image set must be exactly the 3 core images: $($references.Count)" }

function Get-ComposeImage([string]$Reference, [switch]$ReleaseImage) {
  $json = docker image inspect $Reference
  if ($LASTEXITCODE -ne 0) { throw "Required Compose image is unavailable: $Reference" }
  $item = @($json | ConvertFrom-Json)[0]
  if ($null -eq $item) { throw "Image inspect returned no data: $Reference" }
  if ([string]$item.Os -ne 'linux' -or [string]$item.Architecture -ne 'amd64') {
    throw "Compose image platform mismatch: $Reference expected=linux/amd64 actual=$($item.Os)/$($item.Architecture)"
  }
  if (@($item.RepoTags) -notcontains $Reference) { throw "Compose image tag is missing or not loadable: $Reference" }
  if ($ReleaseImage) {
    $revision = [string]$item.Config.Labels.'org.opencontainers.image.revision'
    if ($revision -ne $SourceRevision) { throw "Release image revision mismatch: $Reference expected=$SourceRevision actual=$revision" }
    $imageVersion = [string]$item.Config.Labels.'org.opencontainers.image.version'
    if ($imageVersion -ne $Version) { throw "Release image version mismatch: $Reference expected=$Version actual=$imageVersion" }
  }
  return $item
}

$imageInfos = @{}
foreach ($reference in $references) {
  $imageInfos[$reference] = Get-ComposeImage $reference -ReleaseImage:($reference -in @($ServerImage, $EdgeImage, $GatewayImage))
}
Assert-LmmServerUsesLockedRuntime $imageInfos[$ServerImage]
Write-Output 'SERVER_LOCKED_FFMPEG_RUNTIME=PASS'

$outputRoot = Join-Path (Get-Location) $OutputDirectory
$output = Join-Path $outputRoot ("localmediamanager-images-{0}.tar" -f $Version)
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
if (Test-Path -LiteralPath $output) { throw "Output already exists: $output" }

docker image save --output $output @references
if ($LASTEXITCODE -ne 0) { throw 'docker image save failed' }
# Refuse archives whose index references blobs that are not inside them
# (fnOS silently skips such images on import).
Assert-LmmImageTarComplete $output

$audit = Join-Path $env:TEMP ('lmm-image-tar-audit-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $audit -Force | Out-Null
try {
  tar -xf $output -C $audit manifest.json
  if ($LASTEXITCODE -ne 0) { throw 'image tar manifest extraction failed' }
  $manifestJson = Get-Content -Raw (Join-Path $audit 'manifest.json')
  $manifest = @(ConvertFrom-Json -InputObject $manifestJson | ForEach-Object { $_ })
  $tags = @($manifest | ForEach-Object { @($_.RepoTags) } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
  if ($tags.Count -ne $references.Count) { throw "image tar tag count mismatch: expected=$($references.Count) actual=$($tags.Count)" }
  foreach ($reference in $references) {
    if ($tags -notcontains $reference) { throw "image tar is missing expected loadable tag: $reference" }
  }
  foreach ($tag in $tags) {
    if ($references -notcontains $tag) { throw "image tar contains unexpected tag: $tag" }
  }
  foreach ($entry in $manifest) {
    $entryTags = @($entry.RepoTags | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($entryTags.Count -eq 0) { throw 'image tar contains an untagged image' }
    $configJson = tar -xOf $output ([string]$entry.Config)
    if ($LASTEXITCODE -ne 0) { throw "image tar config is unreadable: $($entry.Config)" }
    $savedConfig = $configJson | ConvertFrom-Json
    if ([string]$savedConfig.os -ne 'linux' -or [string]$savedConfig.architecture -ne 'amd64') {
      throw "image tar platform mismatch: $($entryTags -join ',')"
    }
    foreach ($tag in $entryTags) {
      if ($tag -in @($ServerImage, $EdgeImage, $GatewayImage)) {
        $savedRevision = [string]$savedConfig.config.Labels.'org.opencontainers.image.revision'
        $savedVersion = [string]$savedConfig.config.Labels.'org.opencontainers.image.version'
        if ($savedRevision -ne $SourceRevision) { throw "image tar release revision mismatch: $tag" }
        if ($savedVersion -ne $Version) { throw "image tar release version mismatch: $tag" }
      }
    }
  }
}
finally {
  if (Test-Path -LiteralPath $audit) { Remove-Item -LiteralPath $audit -Recurse -Force }
}

$hash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash
Write-Output 'IMAGE_TAR_BUILD=PASS'
Write-Output 'IMAGE_TAR_CONTENTS=PASS'
Write-Output "IMAGE_COUNT=$($references.Count)"
Write-Output "IMAGE_TAR=$output"
Write-Output "IMAGE_TAR_SHA256=$hash"
Write-Output "SOURCE_REVISION=$SourceRevision"
foreach ($serviceImage in $serviceImages) {
  Write-Output "SERVICE_IMAGE=$($serviceImage.Service) $($serviceImage.Reference) $($imageInfos[$serviceImage.Reference].Id)"
}
