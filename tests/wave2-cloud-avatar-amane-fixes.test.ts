import test from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

const repoRoot = resolve(import.meta.dirname, '..')
const read = (relativePath: string) => readFileSync(resolve(repoRoot, relativePath), 'utf8')

test('MovieDetailPage hero wrapper no longer clips the DetailImageRail overflow (#1)', () => {
  const source = read('src/pages/MovieDetailPage.tsx')
  assert.doesNotMatch(source, /overflow:\s*'clip'/)
  assert.match(source, /<DetailImageRail/)
})

test('ActorAvatarCropDialog exposes an interactive 4:5 portrait cropper without circle overlays or circle preview (#1 & #2)', () => {
  const source = read('src/components/ActorAvatarCropDialog.tsx')

  assert.match(source, /export interface NormalizedCropRect/)
  assert.match(source, /export interface ActorAvatarCropperProps/)
  assert.match(source, /onConfirm: \(crop: NormalizedCropRect\) => void \| Promise<void>/)

  // Natural image dimensions drive normalized crop coordinates and a locked 4:5 portrait box.
  assert.match(source, /const CROP_ASPECT = 4 \/ 5/)
  assert.match(source, /image\.naturalWidth/)
  assert.match(source, /image\.naturalHeight/)
  assert.match(source, /const maxCropPixelWidth = Math\.min\(natural\.width, natural\.height \* CROP_ASPECT\)/)
  assert.match(source, /const maxCropPixelHeight = maxCropPixelWidth \/ CROP_ASPECT/)
  assert.match(source, /preferredSourceUrl\.startsWith\('blob:'\)/)

  // Pointer drag with capture + wheel/slider zoom.
  assert.match(source, /onPointerDown=\{beginDrag\}/)
  assert.match(source, /setPointerCapture\(event\.pointerId\)/)
  assert.match(source, /addEventListener\('wheel', onWheel, \{ passive: false \}\)/)
  assert.match(source, /<Slider/)
  assert.match(source, /min=\{MIN_SCALE \* 100\}/)
  assert.match(source, /max=\{MAX_SCALE \* 100\}/)

  // Four-quadrant dim mask, NO circular guide ring, NO circular preview, single 128x160 4:5 card preview.
  assert.match(source, /const maskSx/)
  assert.doesNotMatch(source, /borderRadius: '50%'/)
  assert.doesNotMatch(source, /圆形头像/)
  assert.match(source, /const PREVIEW_CARD_WIDTH = 128/)
  assert.match(source, /const PREVIEW_CARD_HEIGHT = 160/)
  assert.match(source, /previewBackground\(PREVIEW_CARD_WIDTH, PREVIEW_CARD_HEIGHT\)/)
  assert.match(source, /重置选框/)
  assert.match(source, /重新选图/)
  assert.match(source, /保存裁切头像/)
  assert.match(source, /disabled=\{!loaded \|\| busy\}/)

  assert.match(source, /onConfirm\(crop\)/)
})

test('ActorDetailPage routes both cover picker and uploaded avatars through the 4:5 cropper with blob cleanup (#2 & #3)', () => {
  const source = read('src/pages/ActorDetailPage.tsx')

  assert.match(source, /import \{ ActorAvatarCropper, type NormalizedCropRect \} from '@\/components\/ActorAvatarCropDialog'/)
  assert.match(source, /import \{ commitActorAvatarSelection, pickActorAvatarForCrop, type PendingActorAvatarSelection \} from '@\/services\/imageReplacement'/)
  assert.match(source, /const \[selectedCoverMovie, setSelectedCoverMovie\] = useState<MediaItem>\(\)/)
  assert.match(source, /const \[pendingAvatarUpload, setPendingAvatarUpload\] = useState<PendingActorAvatarSelection>\(\)/)
  assert.match(source, /URL\.revokeObjectURL\(previewUrl\)/)
  assert.match(source, /selectedCoverMovie \? '调整头像裁切区域' : '从关联作品封面选用头像'/)
  assert.match(source, /<ActorAvatarCropper/)
  assert.match(source, /imageUrl=\{selectedCoverMovie\.coverUrl \|\| ''\}/)
  assert.match(source, /imageUrl=\{pendingAvatarUpload\.previewUrl\}/)
  assert.match(source, /onBack=\{\(\) => setSelectedCoverMovie\(undefined\)\}/)
  assert.match(source, /onBack=\{\(\) => void uploadAvatar\(\)\}/)
  assert.match(source, /onConfirm=\{\(crop\) => void pickMovieCoverAsAvatar\(selectedCoverMovie, crop\)\}/)
  assert.match(source, /onConfirm=\{\(crop\) => void confirmUploadedAvatar\(crop\)\}/)
  assert.match(source, /onClick=\{\(\) => setSelectedCoverMovie\(item\)\}/)
  assert.match(source, /const pickMovieCoverAsAvatar = async \(movie: MediaItem, crop\?: NormalizedCropRect\)/)
  assert.match(source, /bridge\.setActorAvatarFromMovie\(actor\.id, movie\.dataId, crop\)/)
  assert.match(source, /setSelectedCoverMovie\(undefined\)/)

  // The cropper normalizes the selection as { x, y, width, height }; bridge forwards cropX/cropY/cropWidth/cropHeight for cover, upload, and replace.
  const bridgeSource = read('src/services/bridge.ts')
  assert.match(bridgeSource, /cropX: crop\.x, cropY: crop\.y, cropWidth: crop\.width, cropHeight: crop\.height/)
  assert.match(bridgeSource, /form\.append\('cropX', String\(crop\.x\)\)/)
  assert.match(bridgeSource, /form\.append\('cropHeight', String\(crop\.height\)\)/)

  const orphanPanel = read('src/components/workspace/OrphanResourcePanel.tsx')
  assert.match(orphanPanel, /minWidth: 340, width: \{ md: 380, lg: 460 \}/)

  const organizer = read('src/pages/OrganizerPage.tsx')
  assert.match(organizer, /自动跳过网盘与挂载库以防风控/)
})

test('LibrariesPage moves force refresh onto remote_cloud cards and externalizes remote connection + directory selection (#7 & #8)', () => {
  const source = read('src/pages/LibrariesPage.tsx')

  // #7: global toolbar action removed; per-card force refresh rendered next to 查看影片.
  assert.doesNotMatch(source, /scan-all-force/)
  assert.match(source, /const scan = async \(libraryId: number, fullScan: boolean, forceRefresh = fullScan\)/)
  assert.match(source, /bridge\.scanLibrary\(libraryId, fullScan, true, forceRefresh\)/)
  assert.match(source, /查看影片[\s\S]{0,1200}强制刷新云端/)
  assert.match(source, /onClick=\{\(\) => void scan\(library\.id, true, true\)\}/)
  assert.match(source, /绕过 OpenList 目录缓存/)

  // #8: scheduled scan label + cloud_mount guidance.
  assert.doesNotMatch(source, /定时增量扫/)
  assert.match(source, /label="定时全量扫"/)
  assert.match(source, /按计划执行全量扫描以同步新增与删除，仍使用缓存目录列举不强刷云端以防风控/)
  assert.match(source, /自动截帧与文件哈希，支持单库按需低速截封面/)

  // #8: typed remote connections, outer selector, manage button, externalized folder picker.
  assert.match(source, /import \{ remoteProtocolLabel, type RemoteConnection \} from '@\/types\/remoteStorage'/)
  assert.match(source, /useState<RemoteConnection\[\]>\(\[\]\)/)
  assert.match(source, /const \[remoteDialogMode, setRemoteDialogMode\] = useState<'browse' \| 'edit'>\('browse'\)/)
  assert.match(source, /label="远程网盘连接"/)
  assert.match(source, /默认根：\$\{connection\.rootPath \|\| '\/'\}/)
  assert.match(source, /管理连接/)
  assert.doesNotMatch(source, /定时增量扫/)
  assert.match(source, /请先选择上方远程网盘连接，或点击「管理连接」新建后再添加目录/)
  assert.match(source, /媒体文件夹/)
  assert.match(source, /添加目录 \(\{editor\.value\.folders\.length\}\/\{maxSourceFolders\}\)/)
  assert.match(source, /setRemoteBrowseIndex\(undefined\); setRemoteDialogMode\('browse'\); setRemoteManagerOpen\(true\)/)
  assert.match(source, /setRemoteDialogMode\('edit'\); setRemoteManagerOpen\(true\)/)
  assert.match(source, /initialMode=\{remoteDialogMode\}/)
  assert.match(source, /onConnectionsChanged=\{\(\) => void bridge\.remoteConnections\(\)\.then\(setRemoteConnections\)\.catch\(\(\) => undefined\)\}/)

  const manager = read('src/components/RemoteConnectionManagerDialog.tsx')
  assert.match(manager, /initialMode\?: 'browse' \| 'edit' \| 'manage'/)
  assert.match(manager, /onConnectionsChanged\?: \(\) => void/)
  assert.match(manager, /initialMode === 'edit' \|\| initialMode === 'manage'/)
  assert.match(manager, /onConnectionsChanged\?\.\(\)/)
  assert.match(manager, /label="默认根目录"/)
  assert.match(manager, /新建媒体库时默认从该目录开始浏览，具体子目录在媒体库外层选择/)
})

test('SettingsPage exposes Amane 单次等待超时（秒） and 最大同步并发数 inputs (#10)', () => {
  const source = read('src/pages/SettingsPage.tsx')
  assert.match(source, /单次等待超时（秒）/)
  assert.match(source, /最大同步并发数/)
})

test('RuntimeLogsSection, AutomationSection, Amane defaults, WSL tip, and TasksPage wrapping match 3.6.x polish', () => {
  const settings = read('src/pages/SettingsPage.tsx')
  // Amane desktop default URL and enabled-first status badge
  assert.doesNotMatch(settings, /http:\/\/amane:8000\//)
  assert.match(settings, /baseUrl: 'http:\/\/127\.0\.0\.1:18086\/'/)
  assert.match(settings, /const amaneStatusLabel = !amane\.enabled/)
  // RuntimeLogsSection simplified labels and removed recentErrorCount card
  assert.doesNotMatch(settings, /label="近期报错 \/ 警告"/)
  assert.doesNotMatch(settings, /普通档（推荐）/)
  assert.doesNotMatch(settings, /详细档（排障）/)
  assert.doesNotMatch(settings, /清理旧日志/)
  assert.match(settings, /清理日志/)
  // AutomationSection keeps allPlans for run labels and syncs planEnabled on save
  assert.match(settings, /automationRunLabel\(item, allPlans\)/)
  assert.match(settings, /await bridge\.automationPlanEnabled\(targetPlan\.id, true\)/)
  assert.match(settings, /自动跳过网盘与挂载库以防风控/)
  // WSL offline install tip + CN GHCR mirror fallback mention
  assert.match(settings, /wsl\.x64\.msi/)
  assert.match(settings, /ghcr\.nju\.edu\.cn/)

  const tasks = read('src/pages/TasksPage.tsx')
  assert.match(tasks, /overflowWrap: 'anywhere'/)
})
