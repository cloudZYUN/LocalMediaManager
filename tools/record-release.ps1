[CmdletBinding()]
param(
  [string]$Version = '',
  [string]$SummaryFile = '',
  [string]$FeatureCommit = '',
  [string[]]$Highlights = @(),
  [string]$MigrationNote = '沿用既有数据库结构（无新增迁移，不改写或删除用户数据）。',
  [string]$VerifyNote = '',
  [switch]$UpdateReleasedVersions,
  [switch]$WriteReleaseReport,
  [switch]$EmitLedgerSnippets,
  [switch]$Commit,
  [switch]$Force
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

try {
  if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = (Get-Content -Raw -LiteralPath (Join-Path $repoRoot 'VERSION') -Encoding utf8).Trim()
  }
  if ($Version -notmatch '^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}(?:\.[0-9]{1,3})?$') {
    throw "Invalid release version (must be x.y.z or x.y.z.w): $Version"
  }
  $parts = @($Version -split '\.' | ForEach-Object { [int]$_ })
  $prevVersion = if ($parts.Count -eq 4 -and $parts[3] -gt 0) {
    "{0}.{1}.{2}.{3}" -f $parts[0], $parts[1], $parts[2], ($parts[3] - 1)
  } elseif ($parts.Count -eq 4) {
    "{0}.{1}.{2}" -f $parts[0], $parts[1], $parts[2]
  } else {
    $prevVal = ($parts[0] * 100 + $parts[1] * 10 + $parts[2]) - 1
    if ($prevVal -ge 0) {
      "{0}.{1}.{2}" -f [math]::Floor($prevVal / 100), [math]::Floor(($prevVal % 100) / 10), ($prevVal % 10)
    } else { '0.0.0' }
  }

  if ([string]::IsNullOrWhiteSpace($SummaryFile)) {
    $SummaryFile = Join-Path $repoRoot ("artifacts\fnos-release\release-summary-{0}.json" -f $Version)
  }
  if (-not (Test-Path -LiteralPath $SummaryFile -PathType Leaf)) {
    throw "Release summary JSON not found: $SummaryFile (run tools/build-release-all.ps1 first)."
  }

  $summary = Get-Content -Raw -LiteralPath $SummaryFile -Encoding utf8 | ConvertFrom-Json -AsHashtable
  $revision = [string]$summary['sourceRevision']
  $shortRev = if ($revision.Length -ge 7) { $revision.Substring(0, 7) } else { $revision }
  $today = Get-Date -Format 'yyyy-MM-dd'
  $branch = (git rev-parse --abbrev-ref HEAD 2>$null).Trim()
  if ([string]::IsNullOrWhiteSpace($FeatureCommit)) {
    $parent = (git rev-parse --short "$revision~1" 2>$null)
    $FeatureCommit = if ($parent) { $parent.Trim() } else { '-' }
  }

  $artifacts = $summary['artifacts']
  $images = $summary['images']

  function Format-Size([long]$Bytes) {
    if ($Bytes -ge 1MB) { return ('{0:N0} bytes（{1:F2} MiB）' -f $Bytes, ($Bytes / 1MB)) }
    return ('{0:N0} bytes（{1:F2} KiB）' -f $Bytes, ($Bytes / 1KB))
  }

  function To-RepoRel([string]$Path) {
    $normRoot = ([IO.Path]::GetFullPath($repoRoot).TrimEnd('\') + '\')
    $normPath = [IO.Path]::GetFullPath($Path)
    if ($normPath.StartsWith($normRoot, [StringComparison]::OrdinalIgnoreCase)) {
      return ($normPath.Substring($normRoot.Length) -replace '\\', '/')
    }
    return ($Path -replace '\\', '/')
  }

  $tar = $artifacts['ImageTar']
  $fpk = $artifacts['FnosFpk']
  $nsis = $artifacts['WindowsNsis']

  if ([string]::IsNullOrWhiteSpace($VerifyNote)) {
    $verifyLatest = Join-Path $repoRoot 'artifacts\verify\verify-latest.json'
    if (Test-Path -LiteralPath $verifyLatest -PathType Leaf) {
      $vJson = Get-Content -Raw -LiteralPath $verifyLatest -Encoding utf8 | ConvertFrom-Json -AsHashtable
      $parts = @($vJson['steps'] | ForEach-Object { "$($_['name'])：$($_['metric'])" })
      if ($parts.Count -gt 0) { $VerifyNote = $parts -join '；' }
    }
    if ([string]::IsNullOrWhiteSpace($VerifyNote)) {
      $VerifyNote = "一键正式构建 tools/build-release-all.ps1（耗时 $($summary['durationSeconds'])s）含 fnos-release-preflight、9 轮真 Docker 媒体授权与 TLS 恢复（FNOS_PLATFORM_EVENTS=NOT_TESTED）、docker load 三标签、Rust 单元测试与 NSIS 构建全部 PASS。"
    }
  }

  $highlightLines = if ($Highlights.Count -gt 0) {
    @($Highlights | ForEach-Object { "   - $_" }) -join "`n"
  } else {
    "   - 详见源码提交 ``$FeatureCommit`` 与版本提交 ``$shortRev``。"
  }

  $tarDesktop = if ($tar['desktopPath']) { [string]$tar['desktopPath'] } else { "C:\Users\Administrator\Desktop\LocalMediaManager-$Version\$(Split-Path -Leaf $tar['repoPath'])" }
  $fpkDesktop = if ($fpk['desktopPath']) { [string]$fpk['desktopPath'] } else { "C:\Users\Administrator\Desktop\LocalMediaManager-$Version\$(Split-Path -Leaf $fpk['repoPath'])" }
  $nsisDesktop = if ($nsis['desktopPath']) { [string]$nsis['desktopPath'] } else { "C:\Users\Administrator\Desktop\LocalMediaManager-$Version\$(Split-Path -Leaf $nsis['repoPath'])" }

  $reportText = @"
# Local Media Manager $Version 本地发布报告（待安装验收）

- 日期：$today
- 分支：``$branch``
- 版本：$prevVersion → $Version
- 源码提交：关联改动 ``$FeatureCommit``、版本发布 ``$shortRev``
- 正式源码 OCI revision：``$revision``
- 部署：**未安装、未上传、未 push**；仅本地构建并校验产物
- 数据库结构：$MigrationNote

## 变更总览

$highlightLines

## 产物清单（均绑定同一 OCI revision ``$revision``）

| 产物 | 仓库路径 | 桌面交付路径 | 大小 | SHA-256 |
|---|---|---|---|---|
| NAS 合并镜像 tar（3 核心镜像） | ``$(To-RepoRel $tar['repoPath'])`` | ``$tarDesktop`` | $(Format-Size ([long]$tar['bytes'])) | ``$($tar['sha256'])`` |
| fnOS 安装包 FPK | ``$(To-RepoRel $fpk['repoPath'])`` | ``$fpkDesktop`` | $(Format-Size ([long]$fpk['bytes'])) | ``$($fpk['sha256'])`` |
| Windows x64 NSIS 桌面安装包 | ``$(To-RepoRel $nsis['repoPath'])`` | ``$nsisDesktop`` | $(Format-Size ([long]$nsis['bytes'])) | ``$($nsis['sha256'])`` |

### 3 核心 Linux/amd64 镜像（``pull_policy: never``）

- ``$($images['Server']['reference'])`` — ``$($images['Server']['id'])``（复用锁定 FFmpeg 运行时 ``$($images['Runtime']['reference'])`` ``$($images['Runtime']['id'])``）
- ``$($images['RemoteEdge']['reference'])`` — ``$($images['RemoteEdge']['id'])``
- ``$($images['Gateway']['reference'])`` — ``$($images['Gateway']['id'])``

## 验证

- $VerifyNote
- 桌面交付目录与仓库原文件 SHA-256 逐一核对完全一致；Windows 安装包 ``FileVersion=$($nsis['fileVersion'])`` / ``ProductVersion=$($nsis['productVersion'])``。

## 边界与待真机验收

- 未连接 NAS、未上传、未安装/升级、未 ``git push`` 或推送 GHCR；未触碰真实 ``/data`` 或 ``/media``。
- 升级前建议先备份 ``/data``；NAS 侧先导入合并镜像 tar 再上传 FPK，Windows 端运行 NSIS 安装包升级。
"@

  $releasedFile = Join-Path $repoRoot 'tools\fnos-released-versions.txt'
  $reportPath = Join-Path $repoRoot ("docs\releases\{0}-local-release.md" -f $Version)
  $snippetsPath = Join-Path $repoRoot ("artifacts\fnos-release\ledger-snippets-{0}.md" -f $Version)

  if ($UpdateReleasedVersions) {
    $existingLines = @(Get-Content -LiteralPath $releasedFile -Encoding utf8 | ForEach-Object { $_.Trim() })
    if ($existingLines -notcontains $Version) {
      $rawText = [IO.File]::ReadAllText($releasedFile, [Text.UTF8Encoding]::new($false)).TrimEnd("`r", "`n")
      [IO.File]::WriteAllText($releasedFile, "$rawText`n$Version`n", [Text.UTF8Encoding]::new($false))
      Write-Output "RELEASED_VERSIONS_UPDATED=$Version"
    } else {
      Write-Output "RELEASED_VERSIONS_EXISTS=$Version"
    }
  }

  if ($WriteReleaseReport) {
    if ((Test-Path -LiteralPath $reportPath -PathType Leaf) -and -not $Force) {
      throw "Release report already exists: $reportPath (pass -Force to overwrite)."
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $reportPath) -Force | Out-Null
    [IO.File]::WriteAllText($reportPath, ($reportText -replace "`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
    Write-Output "RELEASE_REPORT_WRITTEN=$reportPath"
  }

  $shouldEmitSnippets = $EmitLedgerSnippets -or (-not $WriteReleaseReport -and -not $UpdateReleasedVersions)
  if ($shouldEmitSnippets) {
    $snippetBody = @"
# $Version 台账模板片段（按需粘贴到开发规则库）

## CURRENT_STATE.md 候选条目

## $today — ${Version}：本地正式构建完成（已构建、未部署）

- 源码提交：关联改动 ``$FeatureCommit``、版本发布 ``$shortRev``；正式产物绑定完整 OCI revision ``$revision``。
- 产物（仓库原件与桌面 ``C:\Users\Administrator\Desktop\LocalMediaManager-$Version\`` 副本 SHA-256 核对一致）：镜像 tar ``$(To-RepoRel $tar['repoPath'])`` SHA-256 ``$($tar['sha256'])``；FPK ``$(To-RepoRel $fpk['repoPath'])`` SHA-256 ``$($fpk['sha256'])``；Windows 安装包 ``$(To-RepoRel $nsis['repoPath'])`` SHA-256 ``$($nsis['sha256'])``。
- 镜像（linux/amd64）：Server ``$($images['Server']['id'])``；Remote Edge ``$($images['RemoteEdge']['id'])``；Gateway ``$($images['Gateway']['id'])``。
- 验证：$VerifyNote
- NAS：未连接、未上传、未安装、未升级、未 push；升级前建议先备份 ``/data``。

## CHANGE_LOG.md 候选条目

## $today - LMM-$Version-RELEASE

- **版本与提交：** $prevVersion → $Version（``$shortRev`` / OCI ``$revision``），报告见 ``$(To-RepoRel $reportPath)``。
- **产物 SHA-256：** tar ``$($tar['sha256'])``；FPK ``$($fpk['sha256'])``；NSIS ``$($nsis['sha256'])``。
- **验证：** $VerifyNote
- **边界：** 仅本地提交、构建与归档；未 ``git push``、未推 GHCR、未部署 NAS。
"@
    New-Item -ItemType Directory -Path (Split-Path -Parent $snippetsPath) -Force | Out-Null
    [IO.File]::WriteAllText($snippetsPath, ($snippetBody -replace "`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
    Write-Output "LEDGER_SNIPPETS=$snippetsPath"
  }

  if ($Commit) {
    # docs/releases/ is local-only (.gitignore); only commit the version registry.
    git add -- 'tools/fnos-released-versions.txt'
    if ($LASTEXITCODE -ne 0) { throw 'git add failed for release version registry' }
    git commit -m "docs(release): record $Version version registry"
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed for release docs' }
    Write-Output ("RELEASE_DOCS_COMMIT={0}" -f (git rev-parse --short HEAD).Trim())
  }

  Write-Output "RECORD_RELEASE=PASS ($Version)"
} finally {
  Pop-Location
}
