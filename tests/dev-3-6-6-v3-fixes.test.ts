import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import test from 'node:test'

const repoRoot = process.cwd()
const read = (relPath: string) => readFileSync(join(repoRoot, relPath), 'utf8')

test('MovieWallDisplayPopover links orientation to wallImageSource without blocking manual overrides', () => {
  const popover = read('src/components/workspace/MovieWallDisplayPopover.tsx')
  const card = read('src/components/MediaCard.tsx')
  assert.match(popover, /posterOrientation => apply\(\{\s*posterOrientation,\s*wallImageSource:\s*posterOrientation === 'landscape' \? 'fanart' : 'thumbnail'/)
  assert.doesNotMatch(card, /display\.posterOrientation === 'landscape' \? 'fanart'/)
  assert.match(card, /resolveDisplayCoverUrl\(item\.coverUrl,\s*display\.wallImageSource\)/)
})

test('FloatingCinemaPlayer allows built-in HLS playback when backend extracts ISO main feature', () => {
  const floating = read('src/components/FloatingCinemaPlayer.tsx')
  assert.match(floating, /const isoHasServerHls = Boolean\(/)
  assert.match(floating, /if \(isDiscImage && !isoHasServerHls\)/)
})

test('Actor health audit is wired into bridge, EntityPage badge, ActorMaintenanceDialog, Settings, and TasksPage', () => {
  const bridge = read('src/services/bridge.ts')
  const entity = read('src/pages/EntityPage.tsx')
  const dialog = read('src/components/workspace/ActorMaintenanceDialog.tsx')
  const settings = read('src/pages/SettingsPage.tsx')
  const tasks = read('src/pages/TasksPage.tsx')

  assert.match(bridge, /actorHealthAuditLatest:/)
  assert.match(bridge, /runActorHealthAudit:/)
  assert.match(bridge, /recordActorMaintenanceTask:/)
  assert.match(entity, /bridge\.actorHealthAuditLatest\(\)/)
  assert.match(entity, /Math\.max\(duplicateGroupCount,\s*healthAuditCount\)/)
  assert.match(dialog, /bridge\.recordActorMaintenanceTask\(/)
  assert.match(dialog, /bridge\.runActorHealthAudit\(\)/)
  assert.match(settings, /actor_health_audit/)
  assert.match(tasks, /ActorHealthAudit:\s*'演员健康体检'/)
  assert.match(tasks, /ActorMaintenanceFix:\s*'演员整理修复'/)
})

test('TasksPage renders SourceNoData and HealthSkipped with soft non-error diagnostic styling', () => {
  const tasks = read('src/pages/TasksPage.tsx')
  assert.match(tasks, /task\.failureCategory === 'SourceNoData' \|\| task\.failureCategory === 'NotFound'/)
  assert.match(tasks, /task\.failureCategory === 'HealthSkipped'/)
  assert.match(tasks, /InfoOutlinedIcon/)
  assert.match(tasks, /WarningAmberRoundedIcon/)
})

test('MediaCard renders compact single-line primary row without 2-line blank gap and player error wraps cleanly', () => {
  const card = read('src/components/MediaCard.tsx')
  const player = read('src/components/FloatingCinemaPlayer.tsx')
  assert.doesNotMatch(card, /height:\s*'2\.5em'/)
  assert.match(card, /<Tooltip title=\{primaryText\} placement="top"><Typography align="center" noWrap/)
  assert.match(player, /MuiAlert-message.*overflowWrap:\s*'anywhere'/)
})
