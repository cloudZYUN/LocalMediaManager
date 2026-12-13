import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test from 'node:test'

const repoRoot = path.resolve(import.meta.dirname, '..')
const read = (rel: string) => fs.readFileSync(path.join(repoRoot, rel), 'utf8')

test('NavIcons provides custom multicolor vector icons without OS emoji glyphs', () => {
  const navIcons = read('src/components/NavIcons.tsx')
  for (const name of [
    'NavHomeIcon',
    'NavMoviesIcon',
    'NavLibrariesIcon',
    'NavActorsIcon',
    'NavTagsIcon',
    'NavFavoritesIcon',
    'NavHistoryIcon',
    'NavTasksIcon',
    'NavSettingsIcon',
    'NavMoreIcon',
  ]) {
    assert.ok(navIcons.includes(`export function ${name}`), `Missing ${name}`)
  }
  assert.doesNotMatch(navIcons, /\p{Extended_Pictographic}/u)
  assert.match(navIcons, /aria-hidden="true"/)
})

test('AppShell, SmartImage, MediaCard, and detail headers apply Scheme 2 polish without breaking fixed pagination or causing jitter', () => {
  const styles = read('src/styles.css')
  const shell = read('src/layouts/AppShell.tsx')
  const smartImage = read('src/components/SmartImage.tsx')
  const workspace = read('src/components/workspace/Workspace.tsx')
  const mediaCard = read('src/components/MediaCard.tsx')
  const movieDetail = read('src/pages/MovieDetailPage.tsx')
  const actorDetail = read('src/pages/ActorDetailPage.tsx')
  const folderDetail = read('src/pages/FolderCollectionPage.tsx')
  const homePage = read('src/pages/HomePage.tsx')

  const pageEnterMatch = styles.match(/@keyframes\s+lmmPageEnter\s*\{[\s\S]*?\n\}/)
  assert.ok(pageEnterMatch, 'Missing @keyframes lmmPageEnter')
  assert.doesNotMatch(pageEnterMatch[0], /transform\s*:/)
  assert.doesNotMatch(styles, /@keyframes\s+lmmShimmer/)
  assert.doesNotMatch(styles, /@keyframes\s+lmmImageReveal/)
  assert.match(styles, /prefers-reduced-motion:\s*reduce/)

  assert.match(shell, /from '@\/components\/NavIcons'/)
  assert.match(shell, /'&::before'/)
  assert.match(shell, /scrollbarGutter:\s*'stable'/)
  assert.match(shell, /key=\{pathname\}[\s\S]*lmmPageEnter/)
  assert.doesNotMatch(shell, /lmmPageEnter[^']*\b(both|forwards)\b/)

  assert.doesNotMatch(smartImage, /lmmShimmer|lmmImageReveal|lmm-shimmer/)
  assert.match(smartImage, /data-lmm-loaded-image/)
  assert.doesNotMatch(workspace, /lmmShimmer|lmm-shimmer/)

  assert.match(mediaCard, /media-vignette/)
  assert.doesNotMatch(mediaCard, /backdropFilter\s*:/)

  assert.match(movieDetail, /blur\(42px\)/)
  assert.match(movieDetail, /aria-hidden="true"[^>]*borderRadius:\s*\{\s*xs:\s*2,\s*md:\s*3\s*\}[^>]*overflow:\s*'hidden'/)
  assert.doesNotMatch(movieDetail, /backdropFilter:\s*'blur\(16px\)'/)
  assert.match(movieDetail, /requestAnimationFrame\(applyHeight\)/)
  assert.match(movieDetail, /Math\.abs\(prev - nextHero\) <= 1/)
  assert.match(movieDetail, /flexWrap:\s*\{\s*xs:\s*'wrap',\s*md:\s*'nowrap'\s*\}/)
  assert.match(movieDetail, /'& > \*':\s*\{\s*flex:\s*\{\s*md:\s*'1 1 auto'\s*\}/)
  assert.match(movieDetail, /'& > span > \.MuiButton-root':\s*\{\s*flex:\s*'1 1 auto'\s*\}/)
  assert.doesNotMatch(movieDetail, /'& \.MuiButton-root':\s*\{[^}]*width:\s*'100%'/)
  assert.doesNotMatch(movieDetail, /minWidth:\s*118/)
  assert.match(actorDetail, /blur\(42px\)/)
  assert.match(folderDetail, /blur\(40px\)/)

  assert.ok(!homePage.includes('今日焦点推荐'))

  const editorDialog = read('src/components/workspace/MovieMetadataEditorDialog.tsx')
  const wallBatch = read('src/components/workspace/MovieWallBatchControls.tsx')
  const settings = read('src/pages/SettingsPage.tsx')
  assert.match(editorDialog, /uploadMovieImage/)
  assert.match(editorDialog, /setScreenshotAsDisplay/)
  assert.doesNotMatch(editorDialog, /generateMovieImage/)
  assert.doesNotMatch(editorDialog, /自动截屏/)
  assert.doesNotMatch(editorDialog, /alpha\([^)]*action\./)
  assert.match(editorDialog, /saveMovieMetadataEditor/)
  assert.match(editorDialog, /previewMovieMetadataNfo/)
  assert.match(movieDetail, /MovieMetadataEditorDialog/)
  assert.doesNotMatch(movieDetail, /更多播放/)
  assert.match(movieDetail, /<Divider orientation="vertical"[\s\S]*?编辑 \/ NFO[\s\S]*?generateScreenshots/)
  assert.match(movieDetail, /generateMovieImage\(targetId,\s*'Screenshot',\s*true,\s*true\)/)
  assert.match(wallBatch, /openMetadataEditor:\s*true/)
  assert.match(wallBatch, /generateMovieImage\(item\.dataId,\s*type,\s*true,\s*true\)/)
  assert.match(settings, /label="自定义播放器"/)
  assert.match(settings, /软件内置播放器（默认）/)
  assert.match(settings, /\['S',\s*'播放器一键截图'/)

  // 3.2.6: editor image alignment, detail rail scrollbar, desktop built-in cinema player & pinned screenshots
  assert.match(editorDialog, /height:\s*32,\s*mb:\s*0\.75/)
  assert.match(editorDialog, /height:\s*140,\s*\r?\n\s*overflowX:\s*'auto'/)
  assert.match(editorDialog, /lmm:movie-images-updated/)
  assert.match(editorDialog, /置顶锁定/)

  assert.match(movieDetail, /data-testid="detail-image-rail-scrollbar"/)
  assert.match(movieDetail, /lmm:movie-images-updated/)
  assert.match(movieDetail, /置顶锁定/)

  const desktopPlayback = read('src/services/desktopPlayback.ts')
  assert.match(desktopPlayback, /dispatchBuiltInPlayback/)
  assert.match(desktopPlayback, /useCustomExternalPlayer/)

  const cinemaPlayer = read('src/components/FloatingCinemaPlayer.tsx')
  assert.match(cinemaPlayer, /export function clampFreeRect/)
  assert.match(cinemaPlayer, /crossOrigin="anonymous"/)
  assert.match(cinemaPlayer, /uploadMovieImage\(playback\.movieId,\s*'Screenshot'/)
  assert.match(cinemaPlayer, /lmm:movie-images-updated/)
  assert.match(cinemaPlayer, /aria-label="截图"/)
  assert.match(cinemaPlayer, /objectFit:\s*'contain'/)
  assert.doesNotMatch(cinemaPlayer, /MuiPopover-root/)
  assert.doesNotMatch(cinemaPlayer, /-5s|\+30s|left-rail/)
  assert.match(shell, /FloatingCinemaPlayer/)
  assert.doesNotMatch(shell, /if\s*\(!clientCapabilities\(\)\.isWeb\)\s*\{\s*setPlaybackSettingsLoaded\(true\)/)

  // 3.2.7 + 3.3.2: two-column aligned sidebar footer, BrandMark no truncation, StatCard container responsiveness,
  // detail column lg responsiveness + 修改番号 label, AutoTagBackfillDialog, compact inline task resultSummary
  assert.match(shell, />LMM<[\s\S]*buildInfo\.version/)
  assert.match(shell, /<span>服<\/span><span>务<\/span>[\s\S]*health\?\.version \?\? 'unknown'/)
  assert.doesNotMatch(shell, /已连接<\/Typography>/)
  assert.doesNotMatch(shell, /borderRadius:'50%'/)

  const brandMark = read('src/components/BrandMark.tsx')
  assert.match(brandMark, /fontSize:\s*'0\.88rem'/)

  const productComponents = read('src/components/ProductComponents.tsx')
  assert.match(productComponents, /containerType:\s*'inline-size'/)
  assert.match(productComponents, /@container \(max-width:\s*172px\)/)

  assert.match(movieDetail, /lg:\s*'minmax\(0, 1fr\) minmax\(380px, 44%\)'/)
  assert.match(movieDetail, />修改番号</)
  assert.doesNotMatch(movieDetail, /手动修改番号/)

  const autoTagDialog = read('src/components/AutoTagBackfillDialog.tsx')
  assert.match(autoTagDialog, />补全自定义标签</)
  assert.match(autoTagDialog, /category:\s*'马赛克'/)
  assert.match(autoTagDialog, /_restored/)
  const entityPage = read('src/pages/EntityPage.tsx')
  const smartOrg = read('src/pages/SmartOrganizationPage.tsx')
  assert.match(entityPage, /AutoTagBackfillDialog/)
  assert.match(entityPage, /按文件名后缀补全标签/)
  assert.match(smartOrg, /AutoTagBackfillDialog/)
  assert.match(smartOrg, /补全后缀自定义标签/)

  const tasksPage = read('src/pages/TasksPage.tsx')
  assert.match(tasksPage, /inlineResultSummary[\s\S]*Tooltip[\s\S]*borderLeft:\s*1/)

  // 3.2.8: remove objective tag mentions, keep AppShell footer color inside sx (aligned grid in 3.3.2), LibrariesPage outlined scan,
  // TasksPage swapped buttons, and streamlined one-stop SmartOrganizationPage + OrphanResourcePanel
  assert.doesNotMatch(autoTagDialog, /客观词|白虎/)
  assert.match(shell, /gridTemplateColumns:\s*'max-content minmax\(0,1fr\)'/)
  assert.match(shell, /color:'success\.main'/)
  assert.match(shell, /color:'error\.main'/)
  assert.doesNotMatch(shell, /<Typography variant="caption" color=/)

  const librariesPage = read('src/pages/LibrariesPage.tsx')
  assert.match(librariesPage, /key:\s*'scan-all-inc'[\s\S]*variant:\s*'outlined'/)

  assert.match(tasksPage, /\{mainButton\}[\s\S]*variant="contained"[\s\S]*清除所有任务/)

  assert.match(smartOrg, /MissingMoviesCleanupDialog/)
  assert.match(smartOrg, /repairSmartImages/)
  assert.match(smartOrg, /createBatchSync/)
  assert.match(smartOrg, /深度补全/)

  const orphanPanel = read('src/components/workspace/OrphanResourcePanel.tsx')
  assert.match(orphanPanel, /可安全清理/)
  assert.doesNotMatch(orphanPanel, /读取最新结果/)

  // 3.2.9: NSIS data protection, orphan denoising + live storage roots, playback anti-jitter & compat stream,
  // and localized MovieWall filters + standalone 3-zone batch bar
  const tauriConf = read('src-tauri/tauri.conf.json')
  assert.match(tauriConf, /"template":\s*"nsis\/installer\.nsi"/)
  const nsiBuf = fs.readFileSync(path.join(repoRoot, 'src-tauri/nsis/installer.nsi'))
  assert.ok(!(nsiBuf[0] === 0xef && nsiBuf[1] === 0xbb && nsiBuf[2] === 0xbf), 'installer.nsi template must be UTF-8 without BOM because Tauri prepends BOM on render')
  const nsiText = nsiBuf.toString('utf8')
  assert.match(nsiText, /^Unicode true/)
  assert.match(nsiText, /卸载仅移除程序文件/)
  assert.match(nsiText, /\$\{ElseIf\} \$R0 = 1[\s\S]*?\$\{If\} \$WixMode = 0[\s\S]*?Abort/)
  assert.doesNotMatch(nsiText, /DeleteAppData|deleteAppData/)
  assert.doesNotMatch(nsiText, /RmDir \/r "\$(LOCALAPPDATA|APPDATA)\\\$\{BUNDLEID\}"/)

  assert.doesNotMatch(orphanPanel, /'仍有引用'|label="仍有引用"|label:\s*'仍有引用'/)
  assert.match(orphanPanel, /正常在用/)

  assert.doesNotMatch(cinemaPlayer, /防抖兼容播放/)
  assert.match(cinemaPlayer, /改用本地播放器打开/)
  assert.match(cinemaPlayer, /MIN_PLAYER_WIDTH/)
  assert.match(cinemaPlayer, /startResizePointerDown/)
  assert.doesNotMatch(cinemaPlayer, /lmm\.portraitPlayerRect\.v1|computeAspectBounds/)
  assert.match(cinemaPlayer, /videoSeekPreview/)
  assert.match(cinemaPlayer, /cinema-hover-preview/)
  assert.match(cinemaPlayer, /videoSubtitles/)
  assert.match(cinemaPlayer, /SubtitlesRoundedIcon/)
  assert.match(cinemaPlayer, /preload=\{isCompatOrTranscode \? 'auto' : 'metadata'\}/)
  assert.match(cinemaPlayer, /正在加载视频/)
  assert.doesNotMatch(cinemaPlayer, /opacity:\s*paused\s*\?\s*1\s*:\s*0/)

  assert.match(mediaCard, /isInteractiveCardControl/)
  assert.match(mediaCard, /pointerDownOnControlRef/)
  assert.match(mediaCard, /disableInteractive/)

  assert.match(movieDetail, /hero-nav-zone/)
  assert.match(movieDetail, /ArrowLeft/)
  assert.match(movieDetail, /ArrowRight/)

  assert.match(settings, /openAmaneWeb/)
  assert.match(settings, /打开 Amane 网页/)
  assert.match(settings, /更新镜像（有新版）/)
  assert.match(settings, /scraperVersions/)

  assert.match(workspace, /toolbarExtra/)
  assert.match(workspace, /toolbarHighlighted/)

  const organizerPage = read('src/pages/OrganizerPage.tsx')
  assert.match(organizerPage, /视觉查重（无番号 \/ 画质对比）/)
  assert.match(organizerPage, /startVisualDuplicateScan/)

  const compatStream = read('backend/LocalMediaManager.Bridge/CompatVideoStreamService.cs')
  assert.match(compatStream, /X-Accel-Buffering/)
  assert.match(compatStream, /FlushAsync/)

  const movieWall = read('src/components/workspace/MovieWall.tsx')
  const metadataHealth = read('src/features/metadataHealth.ts')
  assert.match(movieWall, /导入时间/)
  assert.match(movieWall, /全部状态/)
  assert.match(movieWall, /缺同步标签/)
  assert.match(movieWall, /文件数量/)
  assert.match(metadataHealth, /缺同步标签/)
  assert.doesNotMatch(metadataHealth, /缺 Provider 标签|缺 Poster/)
  assert.doesNotMatch(movieWall, /缺 Provider 标签|同步当前结果|生成截图|全部数据/)
  assert.match(wallBatch, /renderBatchBar/)
  assert.match(wallBatch, /清空选择/)
  assert.match(wallBatch, /inline/)

  // 3.3.2: theme active scale without transform override, centered card play & lightbox arrows without translate drift,
  // Amane token reveal/copy + nginx X-Forwarded-Host, clipboard fallback, task progress fixed action track,
  // unified 收藏评分 + 来源评分 display
  const themeSource = read('src/themes/theme.ts')
  assert.match(themeSource, /scale:\s*'0\.92'/)
  assert.match(themeSource, /scale:\s*'0\.97'/)
  assert.doesNotMatch(themeSource, /'&:active:not\(:disabled\)':\s*\{\s*transform:/)

  assert.doesNotMatch(mediaCard, /<IconButton\s+className="media-play"[\s\S]*?translate\(-50%,-50%\)/)
  assert.match(movieDetail, /收藏评分/)
  assert.match(movieDetail, /来源评分/)
  assert.match(movieDetail, /FavoriteRatingControl/)
  assert.doesNotMatch(movieDetail, /<IconButton[^>]*aria-label="上一张大图"[\s\S]*?translateY\(-50%\)/)

  assert.match(settings, /showAmaneToken/)
  assert.match(settings, /复制 Amane API Token/)
  assert.match(settings, /copyTextToClipboard/)

  const tasksPageSource = read('src/pages/TasksPage.tsx')
  assert.match(tasksPageSource, /168px 92px minmax\(140px,0\.72fr\) minmax\(180px,1\.25fr\) minmax\(220px,1\.25fr\) 140px 104px/)
  assert.match(tasksPageSource, /justifyContent:\s*'flex-end'/)

  const nginxTemplate = read('fnos/app/docker/nginx.conf.template')
  assert.match(nginxTemplate, /proxy_set_header X-Forwarded-Host \$http_host;/)

  const homeOnboardingSource = read('src/pages/HomePage.tsx')
  assert.match(homeOnboardingSource, /4 步快速上手/)
  assert.match(homeOnboardingSource, /步骤 1 · 媒体资源目录/)
  assert.match(homeOnboardingSource, /\/settings\?section=mediaStorage/)
  assert.match(homeOnboardingSource, /不会移动或修改你的电影原文件/)
  assert.match(settings, /不会移动或修改你的电影原文件/)

  // 3.3.3: managed subtitle upload/delete in detail & player + 4-step media storage onboarding
  assert.match(movieDetail, /外挂字幕/)
  assert.match(movieDetail, /导入字幕/)
  assert.match(movieDetail, /uploadVideoSubtitle/)
  const playerSource = read('src/components/FloatingCinemaPlayer.tsx')
  assert.match(playerSource, /导入字幕/)
  assert.match(playerSource, /uploadVideoSubtitle/)

  // Optional unified external subtitle auto-management settings
  assert.match(settings, /外挂字幕统一托管/)
  assert.match(settings, /复制托管/)
  assert.match(settings, /迁移托管/)
  assert.match(settings, /确认切换为「迁移托管」？/)
  assert.match(settings, /subtitles\//)

  // Replace sticky MovieWall sync banner with global sidebar active-task badge + silent MovieWall refresh
  const mediaPage = read('src/pages/MediaPage.tsx')
  assert.doesNotMatch(mediaPage, /同步进行中：/)
  assert.match(mediaPage, /bridge\.syncBatchProgress/)
  assert.match(shell, /activeTaskCount/)
  assert.match(shell, /进行中任务/)

  // Seamless CTTS repair + HLS playback (zero black-screen seek)
  const hlsPlayerSource = read('src/services/hlsPlayer.ts')
  assert.match(hlsPlayerSource, /attachMediaSource/)
  assert.match(hlsPlayerSource, /Hls\.isSupported/)
  assert.match(playerSource, /attachMediaSource/)
  assert.match(playerSource, /原画无损/)
  assert.doesNotMatch(playerSource, /videoRenderKey/)
  assert.match(shell, /attachMediaSource/)
  assert.match(nginxTemplate, /stream\(\?:\/hls\/\[\^\/\]\+\)\?\$/)
  assert.match(nginxTemplate, /api\/media\/\[0-9\]\+\/stream\$/)
  assert.match(nginxTemplate, /proxy_buffering off;/)
  const mp4Engine = read('backend/LocalMediaManager.Bridge/Mp4CttsRepairEngine.cs')
  assert.match(mp4Engine, /NeedsCttsRepair/)
  assert.match(mp4Engine, /ParseSampleSlice/)

  // 3.3.4 E2E polish regressions: pagination height stability, custom plan removal,
  // run-now action, FFmpeg detection/NAS copy, /health before saveClientRuntime, hasCover, multi-file chip
  const adaptiveGridHook = read('src/components/workspace/useAdaptiveGridPageSize.ts')
  assert.doesNotMatch(adaptiveGridHook, /cardRect\.height/)
  assert.match(adaptiveGridHook, /nominalCardHeight/)
  assert.match(adaptiveGridHook, /lastWidth/)

  assert.match(mediaCard, /nominalCardHeight/)
  assert.match(mediaCard, /stableTop/)

  assert.doesNotMatch(settings, /自定义计划/)
  assert.match(settings, /立即执行/)
  assert.match(settings, /ffmpegLoaded/)
  assert.match(settings, /Docker \/ NAS Server 镜像默认内置 FFmpeg/)
  assert.match(settings, /const health = await fetch\(`\$\{normalized\}\/health`\)[\s\S]*saveClientRuntime/)
  assert.match(settings, /coldRetryCountRef/)

  const organizerPageSource = read('src/pages/OrganizerPage.tsx')
  assert.match(organizerPageSource, /hasCover/)

  assert.match(tasksPageSource, /\/settings\?section=automation/)
  assert.match(movieDetail, /含 \$\{playableFiles\.length\} 个视频文件/)
  assert.match(movieDetail, /buildPlaybackLabelMap/)
  assert.match(movieDetail, /文件与路径/)
  assert.match(organizerPageSource, /同片多文件排查/)
  assert.match(organizerPageSource, /一键选删旧有码/)
  assert.match(organizerPageSource, /清除误判分段标记/)

  // 3.3.5: alias & multi-chip overflow collapse + single-item ellipsis guards across detail/editor/merge views
  assert.match(actorDetail, /aliasesExpanded/)
  assert.match(actorDetail, /aliasCollapseLimit/)
  assert.match(actorDetail, /textOverflow:\s*'ellipsis'/)
  assert.match(movieDetail, /maxVisible/)
  assert.match(movieDetail, /resetKey/)
  assert.match(folderDetail, /subfoldersExpanded/)
  const actorDuplicatesDialog = read('src/components/workspace/ActorDuplicatesDialog.tsx')
  assert.match(actorDuplicatesDialog, /maxWidth:\s*'min\(100%, 360px\)'/)

  // 3.3.6 & 3.3.7: Amane cookie modal UI, deep smart organization repairs, Scheme A 20px centered badges, library-aware MovieWall sort, compact Automation table
  assert.match(settings, /testAmaneCookies/)
  assert.match(settings, /cookieDialogOpen/)
  assert.match(settings, /站点 Cookie 设置/)
  assert.match(settings, /测试全部 Cookie/)
  assert.doesNotMatch(settings, /onClick=\{\(\) => openExternalLink\(metaTube\.baseUrl\)\}/)
  assert.match(settings, /formatCompactNextRun/)
  assert.match(settings, /whiteSpace:\s*'nowrap'/)

  const smartOrgSource = read('src/pages/SmartOrganizationPage.tsx')
  assert.match(smartOrgSource, /bridge\.syncMovie\(movieId,\s*undefined,\s*true\)/)
  assert.match(smartOrgSource, /bridge\.createBatchSync\(selectedMeta,\s*true\)/)
  assert.doesNotMatch(smartOrgSource, /MetadataCompletionPage/)
  assert.match(smartOrgSource, /深度补全 \(/)
  assert.doesNotMatch(smartOrgSource, /一键深度补全缺图/)
  assert.doesNotMatch(smartOrgSource, /补全全部标准库缺图/)

  const dataCenterSource = read('src/pages/DataCenterPage.tsx')
  assert.doesNotMatch(dataCenterSource, /MetadataCompletionPage/)
  assert.doesNotMatch(dataCenterSource, /定向元数据补全/)

  const mediaCardSource = read('src/components/MediaCard.tsx')
  assert.doesNotMatch(mediaCardSource, /borderTop:\s*3/)
  assert.match(mediaCardSource, /height:\s*20/)
  assert.match(mediaCardSource, /justifyContent:\s*'center'/)

  const librariesSource = read('src/pages/LibrariesPage.tsx')
  assert.match(librariesSource, /只读资料库/)
  assert.match(librariesSource, /不移动原影片位置/)
  assert.match(librariesSource, /AI短剧、剧集/)
  assert.doesNotMatch(librariesSource, /只读保护承诺：/)

  assert.match(tasksPageSource, /168px 92px minmax\(140px,0\.72fr\) minmax\(180px,1\.25fr\) minmax\(220px,1\.25fr\) 140px 104px/)
  assert.match(shell, /gridTemplateColumns:\s*'max-content minmax\(0,1fr\)'/)

  const movieWallSource = read('src/components/workspace/MovieWall.tsx')
  assert.match(movieWallSource, /buildVisibleSortOptions/)
  assert.match(movieWallSource, /收藏评分/)

  // Item 2: library source folder limit = 5, hide 导入资料 on non-Imported libraries while retaining 刷新本地资料 on Imported
  assert.match(librariesSource, /maxSourceFolders\s*=\s*5/)
  assert.match(librariesSource, /刷新本地资料/)
  assert.doesNotMatch(librariesSource, />导入资料</)

  // Item 3 & 4 & 7 on MovieDetailPage: Chinese status labels, fileHash dedup for stills vs hero, freeSolo actor dialog
  assert.match(movieDetail, /label:\s*'封面'/)
  assert.match(movieDetail, /label:\s*'背景图'/)
  assert.doesNotMatch(movieDetail, /label:\s*'Poster'/)
  assert.doesNotMatch(movieDetail, /label:\s*'Fanart'/)
  assert.match(movieDetail, /defaultHeroHash/)
  assert.match(movieDetail, /noOptionsText="无匹配演员，按回车或点保存可直接新建"/)

  // Item 7 on MovieMetadataEditorDialog: controlled freeSolo input commit on blur & save
  assert.match(editorDialog, /actorsInput/)
  assert.match(editorDialog, /genresInput/)
  assert.match(editorDialog, /tagsInput/)
  assert.match(editorDialog, /noOptionsText="无匹配项，按回车或失焦后自动添加"/)

  // Item 8: Home completeness rule dialog + Settings streamlines away duplicate metadataHealth card + SmartOrganization ignore/unignore + Chinese labels
  assert.match(homeOnboardingSource, /MetadataHealthRulesDialog/)
  assert.match(homeOnboardingSource, /检测项/)
  assert.doesNotMatch(settings, /资料完整性检查/)
  assert.match(smartOrgSource, /ignoreMetadataIssues/)
  assert.match(smartOrgSource, /unignoreMetadataIssues/)
  assert.match(smartOrgSource, /已忽略 \(/)
  assert.match(smartOrgSource, /缺封面/)
  assert.match(smartOrgSource, /缺封面\/背景/)
  assert.match(smartOrgSource, /'背景图'/)
  assert.doesNotMatch(smartOrgSource, /缺 Poster/)
  assert.doesNotMatch(smartOrgSource, /缺 Fanart/)

  // Round-2 UAT polish assertions (preserving #8.3 task clear buttons untouched)
  assert.match(themeSource, /MuiSnackbar:\s*\{\s*defaultProps:\s*\{\s*anchorOrigin:\s*\{\s*vertical:\s*'top',\s*horizontal:\s*'center'\s*\}/)
  assert.match(tasksPageSource, /value:\s*'OrphanResourceScan',\s*label:\s*'扫描孤立资源'/)
  assert.match(tasksPageSource, /label:\s*'部分完成'/)
  assert.doesNotMatch(tasksPageSource, /label:\s*'部分错误'|label="部分错误"/)
  assert.match(tasksPageSource, /labelForTaskName/)
  assert.match(tasksPageSource, /labelForProvider/)
  assert.match(mediaCardSource, /flexWrap:\s*'nowrap'/)
  assert.match(mediaCardSource, /@media \(hover: hover\) and \(pointer: fine\)/)
  assert.match(movieDetail, /className="cover-role-badge"/)
  assert.match(movieDetail, /<Tooltip placement="top" title=\{selectedIsCloud \? .* : isReadOnlyLibrary/)
  assert.match(librariesSource, /tone=\{library\.movieCount === 0 && library\.missingCount === 0[\s\S]*?'neutral'/)
  assert.match(librariesSource, /scanStageLabel/)
  assert.doesNotMatch(settings, /`lmm-scraper`|`F12`|`\/backup-storage`|fnOS Unified Gateway|Dry Run 预检/)
  assert.match(homeOnboardingSource, /覆盖率分母：标准库/)
  assert.match(dataCenterSource, /label:\s*'来源标签'/)
  const tagCategoriesPage = read('src/pages/TagCategoriesPage.tsx')
  assert.match(tagCategoriesPage, /全部媒体库/)
  assert.doesNotMatch(tagCategoriesPage, /全部标准库/)
})
