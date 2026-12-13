[CmdletBinding()]
param(
  [string]$Version = "",
  [string]$Builder = 'desktop-linux'
)

# Builds the versioned, single-platform fnOS Gateway image
#   ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:<VERSION>
# from docker/gateway.Dockerfile (pinned upstream nginx). Run on the clean
# release commit, alongside the Server and Remote Edge release builds.
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = (Get-Content -Raw 'VERSION').Trim() }
if ($Version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') { throw "Invalid release version: $Version" }
if ($Version -ne (Get-Content -Raw 'VERSION').Trim()) { throw "Gateway version must equal VERSION: $Version" }
$revision = (git rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $revision -notmatch '^[0-9a-f]{40}$') { throw 'Cannot identify source revision.' }
. (Join-Path $PSScriptRoot 'fnos-release-guard.ps1')
Assert-LmmReleaseTreeClean

$dockerfile = Join-Path (Get-Location) 'docker\gateway.Dockerfile'
if (-not (Test-Path -LiteralPath $dockerfile -PathType Leaf)) { throw "Gateway Dockerfile missing: $dockerfile" }
$image = "ghcr.io/xiaoxuan19911030-commits/localmediamanager-gateway:$Version"
$context = Join-Path (Get-Location) 'docker'
docker buildx build --builder $Builder --load --platform linux/amd64 -f $dockerfile `
  --build-arg "SOURCE_REVISION=$revision" --build-arg "RELEASE_VERSION=$Version" -t $image $context
if ($LASTEXITCODE -ne 0) { throw 'Gateway image build failed.' }

$info = @(docker image inspect $image | ConvertFrom-Json)
if ($info.Count -ne 1) { throw 'Gateway image inspect returned no image.' }
if ([string]$info[0].Os -ne 'linux' -or [string]$info[0].Architecture -ne 'amd64') { throw 'Gateway image platform mismatch.' }
if ([string]$info[0].Config.Labels.'org.opencontainers.image.revision' -ne $revision) { throw 'Gateway image revision label mismatch.' }
if ([string]$info[0].Config.Labels.'org.opencontainers.image.version' -ne $Version) { throw 'Gateway image version label mismatch.' }
Write-Output 'LMM_GATEWAY_BUILD=PASS'
Write-Output "LMM_GATEWAY_IMAGE=$image"
Write-Output "LMM_GATEWAY_IMAGE_ID=$($info[0].Id)"
