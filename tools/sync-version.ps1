param(
  [string]$VersionFile = (Join-Path $PSScriptRoot '..\VERSION')
)

$ErrorActionPreference = 'Stop'
$version = (Get-Content -Raw -LiteralPath $VersionFile).Trim()
if ($version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') {
  throw "Invalid VERSION (must be x.y.z or x.y.z.w with numeric segments): $version"
}
# npm, Cargo and Tauri require three-part semver. The fourth release segment
# remains the artifact/FPK/Compose identity.
$semver = (($version -split '\.')[0..2] -join '.')
# One version for everything: FPK manifest, Compose image tags, Web, Server,
# Remote Edge and Desktop. Image tags are never decoupled from VERSION.
if ($env:LMM_IMAGE_VERSION) { throw 'LMM_IMAGE_VERSION is no longer supported: image tags always follow VERSION.' }

function Update-Text([string]$Path, [string]$Pattern, [string]$Replacement) {
  $text = Get-Content -Raw -LiteralPath $Path -Encoding utf8
  if (-not [regex]::IsMatch($text, $Pattern)) { throw "Version marker not found: $Path" }
  $updated = [regex]::Replace($text, $Pattern, $Replacement, 1)
  if ($updated -ne $text) { [IO.File]::WriteAllText($Path, $updated, [Text.UTF8Encoding]::new($false)) }
}

Update-Text (Join-Path $PSScriptRoot '..\package.json') '"version"\s*:\s*"[^"]+"' ('"version": "' + $semver + '"')
Update-Text (Join-Path $PSScriptRoot '..\fnos\manifest') '(?m)^version\s*=\s*[^\r\n]+' ('version               = ' + $version)
Update-Text (Join-Path $PSScriptRoot '..\fnos\app\docker\docker-compose.yaml') '(?m)(image:\s*ghcr\.io/xiaoxuan19911030-commits/localmediamanager-server:)[^\s\r\n]+' ('${1}' + $version)
Update-Text (Join-Path $PSScriptRoot '..\fnos\app\docker\docker-compose.yaml') '(?m)(image:\s*ghcr\.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:)[^\s\r\n]+' ('${1}' + $version)
Update-Text (Join-Path $PSScriptRoot '..\fnos\app\docker\docker-compose.yaml') '(?m)(image:\s*ghcr\.io/xiaoxuan19911030-commits/localmediamanager-gateway:)[^\s\r\n]+' ('${1}' + $version)
# The native controller's trusted template is a byte-identical copy of the
# packaged Compose (single source of truth). Never edit it separately.
$composeSource = Join-Path $PSScriptRoot '..\fnos\app\docker\docker-compose.yaml'
$trustedTemplate = Join-Path $PSScriptRoot '..\fnos\cmd\media-auth.compose.yaml'
[IO.File]::WriteAllBytes($trustedTemplate, [IO.File]::ReadAllBytes($composeSource))
Update-Text (Join-Path $PSScriptRoot '..\src-tauri\Cargo.toml') '(?m)^version\s*=\s*"[^"]+"' ('version = "' + $semver + '"')
Update-Text (Join-Path $PSScriptRoot '..\src-tauri\tauri.conf.json') '(?m)"version"\s*:\s*"[^"]+"' ('"version": "' + $semver + '"')
$deployCompose = Join-Path $PSScriptRoot '..\deploy\docker\docker-compose.yml'
if (Test-Path -LiteralPath $deployCompose -PathType Leaf) {
  Update-Text $deployCompose '(?m)(image:\s*ghcr\.io/xiaoxuan19911030-commits/localmediamanager-server:\$\{LMM_VERSION:-)[^}]+(\})' ('${1}' + $version + '${2}')
  Update-Text $deployCompose '(?m)(image:\s*ghcr\.io/xiaoxuan19911030-commits/localmediamanager-web:\$\{LMM_VERSION:-)[^}]+(\})' ('${1}' + $version + '${2}')
  Update-Text $deployCompose '(?m)(image:\s*ghcr\.io/xiaoxuan19911030-commits/localmediamanager-remote-edge:\$\{LMM_VERSION:-)[^}]+(\})' ('${1}' + $version + '${2}')
}

Write-Output "VERSION_SYNC=PASS ($version)"
