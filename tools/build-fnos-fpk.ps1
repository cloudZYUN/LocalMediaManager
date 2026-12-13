param(
  [string]$Version = "",
  [string]$Fnpack = ".codex-temp\fnpack-1.2.3-linux-amd64",
  [string]$OutputDirectory = "artifacts\fnpack-installfix",
  [string]$SourceRevision = ""
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = (Get-Content -Raw 'VERSION').Trim() }
if ($Version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') { throw "Invalid release version (must be x.y.z with single digits): $Version" }
$sourceWorktree = (Get-Location).Path
if ([string]::IsNullOrWhiteSpace($SourceRevision)) { $SourceRevision = (git rev-parse HEAD).Trim() }
if ($SourceRevision -notmatch '^[0-9a-f]{40}$') { throw "Invalid full source revision: $SourceRevision" }
. (Join-Path $PSScriptRoot 'fnos-release-guard.ps1')
if ($Version -ne (Get-Content -Raw 'VERSION').Trim()) { throw "FPK version must equal VERSION: $Version" }
Assert-LmmSourceRevisionIsHead $SourceRevision
Assert-LmmVersionUnused $Version
$maintenance = Join-Path (Get-Location) 'tools\lmm-maintenance.ps1'
if (-not (Test-Path -LiteralPath $maintenance -PathType Leaf)) { throw "LMM maintenance module missing: $maintenance" }
& $maintenance -Action PrepareBuild
$syncScript = Join-Path (Get-Location) 'tools\sync-version.ps1'
if (-not (Test-Path -LiteralPath $syncScript)) { throw "Version sync script missing: $syncScript" }
& $syncScript
# sync-version must be a no-op on a release commit; any change means the
# commit did not carry consistent version markers or Compose template.
Assert-LmmReleaseTreeClean
Assert-LmmComposeSingleSource (Join-Path (Get-Location) 'fnos\app\docker\docker-compose.yaml') (Join-Path (Get-Location) 'fnos\cmd\media-auth.compose.yaml')
$source = (Resolve-Path 'fnos').Path
$webSource = Join-Path $source 'app\docker\web'
if (-not (Test-Path (Join-Path $webSource 'index.html'))) { throw "Web source missing: $webSource" }
$webBuildOutput = Join-Path (Get-Location) ("tmp\fnos-web-release-{0}-{1}" -f $Version, (Get-Date -Format 'yyyyMMddHHmmssfff'))
if (Test-Path -LiteralPath $webBuildOutput) { throw "Web build output already exists: $webBuildOutput" }
New-Item -ItemType Directory -Path (Split-Path -Parent $webBuildOutput) -Force | Out-Null
try {
Push-Location $sourceWorktree
try {
  & pnpm.cmd exec tsc --noEmit
  if ($LASTEXITCODE -ne 0) { throw 'fnOS Web TypeScript check failed' }
  & pnpm.cmd exec vite build --base /app/localmediamanager/ --manifest --outDir $webBuildOutput --emptyOutDir
  if ($LASTEXITCODE -ne 0) { throw 'clean fnOS Web build failed' }
}
finally {
  Pop-Location
}
$webIndex = Join-Path $webBuildOutput 'index.html'
if (-not (Test-Path -LiteralPath $webIndex -PathType Leaf)) { throw "Clean Web build output missing: $webIndex" }
$viteManifestPath = Join-Path $webBuildOutput '.vite\manifest.json'
if (-not (Test-Path -LiteralPath $viteManifestPath -PathType Leaf)) { throw "Vite asset manifest missing: $viteManifestPath" }
function ConvertTo-LmmHashtable($value) {
  if ($null -eq $value) { return $null }
  if ($value -is [System.Collections.IDictionary]) { $h=@{}; foreach($k in $value.Keys){ $h[[string]$k]=ConvertTo-LmmHashtable $value[$k] }; return $h }
  if ($value -is [System.Collections.IEnumerable] -and $value -isnot [string]) { return @($value | ForEach-Object { ConvertTo-LmmHashtable $_ }) }
  if ($value -is [pscustomobject]) { $h=@{}; foreach($p in $value.PSObject.Properties){ $h[$p.Name]=ConvertTo-LmmHashtable $p.Value }; return $h }
  return $value
}
$viteManifest = ConvertTo-LmmHashtable (Get-Content -Raw -Encoding utf8 $viteManifestPath | ConvertFrom-Json)
$manifestKeys = @($viteManifest.Keys)
$assetFileCount = 0
$dynamicImportCount = 0
foreach ($entry in $viteManifest.Values) {
  foreach ($reference in @($entry.file) + @($entry.css) + @($entry.assets)) {
    if ($reference -isnot [string] -or [string]::IsNullOrWhiteSpace([string]$reference)) { continue }
    if ([IO.Path]::IsPathRooted([string]$reference) -or ([string]$reference).Split('/') -contains '..') {
      throw "Unsafe Vite asset manifest path: $reference"
    }
    $referencedFile = Join-Path $webBuildOutput ([string]$reference -replace '/', '\')
    if (-not (Test-Path -LiteralPath $referencedFile -PathType Leaf)) {
      throw "Vite asset manifest references missing output: $reference"
    }
    $assetFileCount++
  }
  foreach ($importKey in @($entry.imports) + @($entry.dynamicImports)) {
    if ($importKey -isnot [string] -or [string]::IsNullOrWhiteSpace([string]$importKey)) { continue }
    if ($manifestKeys -notcontains [string]$importKey) { throw "Vite import is absent from manifest: $importKey" }
    if ($entry.dynamicImports -contains $importKey) { $dynamicImportCount++ }
  }
}
$assetOutput = Join-Path $webBuildOutput 'assets'
$outputScripts = @(Get-ChildItem -LiteralPath $assetOutput -Filter '*.js' -File -Recurse)
$manifestScriptPaths = @($viteManifest.Values | ForEach-Object { $_.file } | Where-Object { $_ -match '\.js$' })
if ($outputScripts.Count -ne $manifestScriptPaths.Count) {
  throw "Vite JS output is not fully represented in the manifest: output=$($outputScripts.Count) manifest=$($manifestScriptPaths.Count)"
}
$viteManifestDirectory = Join-Path $webBuildOutput '.vite'
Remove-Item -LiteralPath $viteManifestDirectory -Recurse -Force
$webText = Get-Content -Raw -Encoding utf8 $webIndex
$webRevision = [regex]::Match($webText, 'name="lmm-revision" content="([0-9a-f]{40})"').Groups[1].Value
if ($webRevision -ne $SourceRevision) { if ($webRevision -notmatch '^[0-9a-f]{40}$') { throw "Web revision is invalid: actual=$webRevision source=$webIndex" }; Write-Output "WEB_REVISION_SAVEPOINT=PASS ($webRevision)" }
$fnpackExe = (Resolve-Path $Fnpack).Path
if ($fnpackExe.EndsWith('.exe', [StringComparison]::OrdinalIgnoreCase)) {
  throw 'Root native files require Linux fnpack and a Linux staging filesystem; Windows fnpack is not permitted.'
}
$endpoint = docker context inspect --format '{{.Endpoints.docker.Host}}'
if ($LASTEXITCODE -ne 0 -or $endpoint -ne 'npipe:////./pipe/dockerDesktopLinuxEngine' -or $env:DOCKER_HOST) {
  throw 'Use the local Docker Desktop Linux context without a DOCKER_HOST override.'
}
$outputRoot = Join-Path (Get-Location) $OutputDirectory
$staging = Join-Path (Get-Location) ("tmp\fnpack-staging-{0}-{1}" -f $Version, (Get-Date -Format 'yyyyMMddHHmmss'))
$output = Join-Path $outputRoot ("localmediamanager-{0}.fpk" -f $Version)

if (Test-Path -LiteralPath $staging) { throw "Staging already exists: $staging" }
if (Test-Path -LiteralPath $output) { throw "Output already exists: $output" }

New-Item -ItemType Directory -Path $staging | Out-Null
& $maintenance -Action RegisterTemp -TempPath $staging
$packageVerified = $false
trap {
  if (-not $packageVerified) {
    try { & $maintenance -Action FailTemp -TempPath $staging } catch { }
  }
  throw
}
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $staging -Recurse -Force
# Keep local Python test caches in the worktree, outside the release payload.
foreach ($cache in @(Get-ChildItem -LiteralPath $staging -Directory -Recurse -Filter '__pycache__')) {
  $cachePath = [IO.Path]::GetFullPath($cache.FullName)
  if (-not $cachePath.StartsWith($staging + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unsafe staging cache path: $cachePath"
  }
  Remove-Item -LiteralPath $cachePath -Recurse -Force
}
$stagingWeb = Join-Path $staging 'app\docker\web'
$stagingWebParent = Split-Path -Parent $stagingWeb
if (-not $stagingWebParent.StartsWith($staging, [StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe Web staging path: $stagingWeb" }
if (Test-Path -LiteralPath $stagingWeb) { Remove-Item -LiteralPath $stagingWeb -Recurse -Force }
New-Item -ItemType Directory -Path $stagingWeb -Force | Out-Null
Get-ChildItem -LiteralPath $webBuildOutput | Copy-Item -Destination $stagingWeb -Recurse -Force
Remove-Item -LiteralPath $webBuildOutput -Recurse -Force
$stagedUiConfigPath = Join-Path $staging 'app\ui\config'
$stagedUiConfig = ConvertTo-LmmHashtable (Get-Content -Raw -Encoding utf8 $stagedUiConfigPath | ConvertFrom-Json)
$stagedMainUi = $stagedUiConfig['.url']['localmediamanager.main']
if ($stagedMainUi['gatewayPrefix'] -ne '/app/localmediamanager' -or $stagedMainUi['url'] -notmatch '^/app/localmediamanager/$') {
  throw 'fnOS app URL configuration does not match the stable Gateway entry path'
}
$stagedMainUi['url'] = "/app/localmediamanager/?lmm=$Version"
[IO.File]::WriteAllText($stagedUiConfigPath, ($stagedUiConfig | ConvertTo-Json -Depth 12) + "`n", [Text.UTF8Encoding]::new($false))
$stagingIndex = Join-Path $stagingWeb 'index.html'
$stagingText = Get-Content -Raw -Encoding utf8 $stagingIndex
$stagingRevision = [regex]::Match($stagingText, 'name="lmm-revision" content="([0-9a-f]{40})"').Groups[1].Value
if ($stagingRevision -ne $SourceRevision) { throw "FPK staging Web revision mismatch: expected=$SourceRevision actual=$stagingRevision" }
Write-Output "SOURCE_WORKTREE=$sourceWorktree"
Write-Output "WEB_BUILD_OUTPUT=$webBuildOutput"
Write-Output "FPK_STAGING_DIR=$staging"
Write-Output "FPK_OUTPUT=$output"
Write-Output "WEB_REVISION=$webRevision"
Write-Output "WEB_MANIFEST_ASSET_REFERENCES=$assetFileCount"
Write-Output "WEB_DYNAMIC_IMPORTS=$dynamicImportCount"
Write-Output "FNOS_APP_URL=$($stagedMainUi['url'])"
Write-Output "FPK_STAGING_WEB_INDEX_SHA256=$((Get-FileHash $stagingIndex -Algorithm SHA256).Hash)"

$required = @(
  'app\docker\docker-compose.yaml'
  'cmd\media_auth_controller.py'
  'cmd\scraper_deploy_controller.py'
  'cmd\image_preflight.py'
  'cmd\image_retention.py'
  'cmd\media-auth.compose.yaml'
  'cmd\data_source_guard.py'
  'config\privilege'
)
foreach ($relativePath in $required) {
  $candidate = Join-Path $staging $relativePath
  if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
    throw "PRE_FNPACK_REQUIRED_FILE_MISSING: $candidate"
  }
  if ((Get-Item -LiteralPath $candidate).Length -eq 0) {
    throw "PRE_FNPACK_REQUIRED_FILE_EMPTY: $candidate"
  }
}

Write-Output "FNPACK_WORKING_DIRECTORY=$staging"
if ((Get-Content -Raw -Encoding utf8 (Join-Path $staging 'config\privilege') | ConvertFrom-Json).defaults.'run-as' -ne 'root') {
  throw 'Native media controller requires the approved root lifecycle declaration.'
}
Assert-LmmComposeSingleSource (Join-Path $staging 'app\docker\docker-compose.yaml') (Join-Path $staging 'cmd\media-auth.compose.yaml')
foreach ($retired in @('cmd\image_update_controller.py', 'cmd\lifecycle_preflight.py', 'app\docker\docker-compose.media-template.yaml',
                       'app\docker\scraper-proxy', 'app\docker\xray-egress')) {
  if (Test-Path -LiteralPath (Join-Path $staging $retired)) { throw "PRE_FNPACK_RETIRED_FILE_PRESENT: $retired" }
}
Write-Output 'PRE_FNPACK_APP_DOCKER_COMPOSE=PASS'
$fnpackWork = Join-Path (Get-Location) ("tmp\fnpack-work-{0}-{1}" -f $Version, (Get-Date -Format 'yyyyMMddHHmmssfff'))
$verifyDir = Join-Path (Get-Location) ("tmp\fpk-web-verify-{0}-{1}" -f $Version, (Get-Date -Format 'yyyyMMddHHmmssfff'))
New-Item -ItemType Directory -Path $fnpackWork | Out-Null
try {
  Push-Location $fnpackWork
  $linuxBuilder = (Resolve-Path (Join-Path $PSScriptRoot 'fnos-linux-package.sh')).Path
  docker run --rm --pull never --network none --read-only --cap-drop ALL --security-opt no-new-privileges `
    --tmpfs '/work:rw,exec,mode=755,size=1g' `
    --tmpfs '/tmp:rw,noexec,nosuid,mode=1777,size=1g' `
    --mount "type=bind,source=$staging,target=/source,readonly" `
    --mount "type=bind,source=$fnpackExe,target=/tool/fnpack,readonly" `
    --mount "type=bind,source=$linuxBuilder,target=/builder.sh,readonly" `
    --mount "type=bind,source=$fnpackWork,target=/output" `
    alpine:3.21 sh /builder.sh build
  if ($LASTEXITCODE -ne 0) { throw 'fnpack build failed' }
  $built = Join-Path $fnpackWork 'localmediamanager.fpk'
  if (-not (Test-Path -LiteralPath $built -PathType Leaf)) {
    throw "fnpack output not found: $built"
  }
  Move-Item -LiteralPath $built -Destination $output
}
finally {
  Pop-Location
  if (Test-Path -LiteralPath $fnpackWork) { Remove-Item -LiteralPath $fnpackWork -Recurse -Force }
}
New-Item -ItemType Directory -Path $verifyDir | Out-Null
try {
  tar -xf $output -C $verifyDir
  $appTgz = Join-Path $verifyDir 'app.tgz'
  if (-not (Test-Path $appTgz)) { throw 'FPK app.tgz missing' }
  $appDir = Join-Path $verifyDir 'app'
  New-Item -ItemType Directory -Path $appDir | Out-Null
  tar -xzf $appTgz -C $appDir
  $finalWeb = Join-Path $appDir 'docker\web'
  $finalIndex = Join-Path $finalWeb 'index.html'
  $finalText = Get-Content -Raw -Encoding utf8 $finalIndex
  $finalRevision = [regex]::Match($finalText, 'name="lmm-revision" content="([0-9a-f]{40})"').Groups[1].Value
  if ($finalRevision -ne $SourceRevision) { throw "Final FPK Web revision mismatch: expected=$SourceRevision actual=$finalRevision" }
  $finalIndexHash = (Get-FileHash $finalIndex -Algorithm SHA256).Hash
  $stagingIndexHash = (Get-FileHash $stagingIndex -Algorithm SHA256).Hash
  if ($finalIndexHash -ne $stagingIndexHash) { throw "Final FPK index hash mismatch: staging=$stagingIndexHash final=$finalIndexHash" }
  Write-Output "FINAL_FPK_WEB_REVISION=$finalRevision"
  Write-Output "FINAL_FPK_WEB_INDEX_SHA256=$finalIndexHash"
  Write-Output 'FINAL_FPK_WEB_CONTENT=PASS'
}
finally {
  if (Test-Path $verifyDir) { Remove-Item -LiteralPath $verifyDir -Recurse -Force }
}
$packageVerified = $true
try { & $maintenance -Action CompleteTemp -TempPath $staging } catch { Write-Warning ("FPK_TEMP_CLEANUP_RECORD_MISSING: " + $_.Exception.Message); if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force } }
Write-Output "FINAL_FPK=$output"
}
finally {
  if (Test-Path -LiteralPath $webBuildOutput) {
    Remove-Item -LiteralPath $webBuildOutput -Recurse -Force -ErrorAction SilentlyContinue
  }
}
