import PlaylistAddRoundedIcon from '@mui/icons-material/PlaylistAddRounded'
import { Button, Dialog, DialogActions, DialogContent, DialogTitle, MenuItem, Stack, Typography } from '@mui/material'
import { useCallback, useEffect, useMemo, useState } from 'react'
import { useNavigate, useSearchParams } from 'react-router'
import { appConfirm } from '@/components/AppConfirmDialog'
import { CustomTagBatchAssignDialog } from '@/components/CustomTagBatchAssignDialog'
import { MovieWall, type MovieWallDefaults } from '@/components/workspace/MovieWall'
import { MovieWallContextOverlay, useMovieWallBatchControls } from '@/components/workspace/MovieWallBatchControls'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { bridge, invalidateBridgeCache, isUserStateOrPlaybackPath, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { showToast } from '@/services/toast'
import { clearCoverCropCache } from '@/services/coverCropBatch'
import { serialPoll } from '@/services/serialPoll'
import { isMetadataHealthFilter, metadataHealthFilters } from '@/features/metadataHealth'
import type { FilteredMovieSyncResult, MovieGroup } from '@/types/media'

const numericParam = (params: URLSearchParams, name: string) => {
  const value = Number(params.get(name) || 0)
  return Number.isFinite(value) && value > 0 ? value : undefined
}

export default function MediaPage() {
  const navigate = useNavigate()
  const [params] = useSearchParams()
  const category = useMemo(() => {
    const actorId = numericParam(params, 'actorId')
    const directorId = numericParam(params, 'directorId')
    const movieTagId = numericParam(params, 'movieTagId')
    const customTagId = numericParam(params, 'customTagId')
    const genreId = numericParam(params, 'genreId')
    const seriesId = numericParam(params, 'seriesId')
    const studioId = numericParam(params, 'studioId')
    const libraryId = numericParam(params, 'libraryId')
    const recentDays = numericParam(params, 'recentDays')
    const health = params.get('health')
    const healthFilter = isMetadataHealthFilter(health) ? health : undefined
    const label = actorId ? `演员：${params.get('actorName') || actorId}` :
      directorId ? `导演：${params.get('directorName') || directorId}` :
      movieTagId ? `影片标签：${params.get('movieTagName') || movieTagId}` :
      customTagId ? `自定义标签：${params.get('customTagName') || customTagId}` :
      genreId ? `标签：${params.get('genreName') || genreId}` :
      seriesId ? `系列：${params.get('seriesName') || seriesId}` :
      studioId ? `厂商：${params.get('studioName') || studioId}` :
      libraryId ? `媒体库：${params.get('libraryName') || libraryId}` :
      recentDays ? `最近 ${recentDays} 天新增` : ''
    return { defaults: { actorId, directorId, movieTagId, customTagId, genreId, seriesId, studioId, libraryId, recentDays, metadataStatus: healthFilter, fileStatus: healthFilter === 'missing-media' ? 'missing' : undefined } satisfies MovieWallDefaults, label: healthFilter ? metadataHealthFilters[healthFilter] : label }
  }, [params])
  const setNotice = useCallback((msg: string) => { if (msg) showToast({ message: msg, severity: 'info' }) }, [])
  const [syncLaunchSummary, setSyncLaunchSummary] = useState<{ previewCount: number; result: FilteredMovieSyncResult }>()
  const [reloadSignal, setReloadSignal] = useState(0)
  const [syncTaskIds, setSyncTaskIds] = useState<number[]>([])
  const [groupDialog, setGroupDialog] = useState<{ group?: MovieGroup; busy: boolean }>()
  const [assignTagMoviesOpen, setAssignTagMoviesOpen] = useState(false)
  const refresh = useCallback(() => {
    invalidateBridgeCache('/api/search/advanced')
    invalidateBridgeCache('/api/libraries/')
    setReloadSignal((value) => value + 1)
  }, [])
  useEffect(() => {
    const onDataChanged = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      if (isUserStateOrPlaybackPath(path)) return
      refresh()
    }
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    return () => window.removeEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
  }, [refresh])
  const trackSyncTasks = (taskIds?: number[]) => {
    if (taskIds?.length) setSyncTaskIds((current) => Array.from(new Set([...current, ...taskIds])))
  }
  const controls = useMovieWallBatchControls({
    resetKey: JSON.stringify(category.defaults),
    onNotice: setNotice,
    onBatchUpdated: refresh,
    enableEditEscape: true,
    hasBlockingModal: Boolean(groupDialog) || Boolean(syncLaunchSummary) || assignTagMoviesOpen,
    onSyncTasksCreated: trackSyncTasks,
    onFilteredSyncLaunched: (previewCount, result) => setSyncLaunchSummary({ previewCount, result }),
    confirmFilteredSyncMessage: (count) => `当前筛选匹配 ${count} 部影片。已有任务将复用，不符合入队条件的影片会列明原因。继续提交？`,
  })
  const { selected, setSelected, setEditMode } = controls
  useEffect(() => {
    if (!syncTaskIds.length) {
      return
    }
    const controller = new AbortController()
    let lastSucceeded = 0
    const poll = async () => {
      let active = 0, succeeded = 0, failed = 0
      for (let offset = 0; offset < syncTaskIds.length; offset += 5000) {
        const progress = await bridge.syncBatchProgress(syncTaskIds.slice(offset, offset + 5000), controller.signal)
        active += progress.active
        succeeded += progress.succeeded
        failed += progress.failed
      }
      if (controller.signal.aborted) return
      if (succeeded > lastSucceeded) {
        clearCoverCropCache()
        refresh()
      }
      lastSucceeded = succeeded
      if (active === 0) {
        const finishedIds = new Set(syncTaskIds)
        setSyncTaskIds((current) => current.filter((id) => !finishedIds.has(id)))
        setNotice(`同步任务结束：成功 ${succeeded} 项，失败 ${failed} 项。影片墙已刷新。`)
        clearCoverCropCache()
        refresh()
      }
    }
    void poll().catch(() => undefined)
    const stop = serialPoll(poll, 4000)
    return () => { controller.abort(); stop() }
  }, [refresh, syncTaskIds])
  const createMovieGroup = async () => {
    if (selected.length < 2 || !(await appConfirm({ title: '创建影片聚合组', message: `将 ${selected.length} 部影片创建为聚合组？原影片和实体文件都会保留。`, confirmText: '创建聚合组' }))) return
    try {
      const result = await bridge.createMovieGroup(selected, selected[0])
      setNotice(result.message); setSelected([]); setEditMode(false); refresh()
    } catch (reason) { setNotice((reason as Error).message) }
  }
  const openMovieGroup = async () => {
    const movieId = selected[0]
    if (!movieId) return
    try {
      const groups = await bridge.movieGroups(movieId)
      if (!groups.length) { setNotice('所选影片尚未加入聚合组。'); return }
      setGroupDialog({ group: groups[0], busy: false })
    } catch (reason) { setNotice((reason as Error).message) }
  }
  const appendMovieGroup = async () => {
    if (selected.length < 2 || !(await appConfirm({ title: '追加到已有聚合组', message: '将所选影片追加到已有聚合组？原影片和实体文件都会保留。', confirmText: '确认追加' }))) return
    try {
      const groups = await bridge.movieGroups(selected[0])
      if (!groups.length) { setNotice('所选第一部影片尚未加入聚合组，请先创建聚合。'); return }
      const result = await bridge.addMovieGroupMembers(groups[0].id, selected.slice(1), groups[0].canonicalMovieId)
      setNotice(result.message); setSelected([]); setEditMode(false); refresh()
    } catch (reason) { setNotice((reason as Error).message) }
  }
  const removeGroupMember = async (group: MovieGroup, movieId: number) => {
    if (!(await appConfirm({ title: '移出聚合组', message: '解除后不会删除影片或实体文件，确定继续吗？', confirmText: '确认解除', tone: 'warning' }))) return
    setGroupDialog({ group, busy: true })
    try {
      const result = await bridge.removeMovieGroupMember(group.id, movieId)
      setNotice(result.message)
      const groups = await bridge.movieGroups(group.canonicalMovieId)
      setGroupDialog(groups[0] ? { group: groups[0], busy: false } : undefined); refresh()
    } catch (reason) { setNotice((reason as Error).message); setGroupDialog({ group, busy: false }) }
  }

  return <>
    <MovieWall key={JSON.stringify(category.defaults)} collapsibleToolbar title="影片墙" description={(total) => `共 ${total} 部影片`} stateKey={Object.values(category.defaults).some((value) => value !== undefined) ? `lmm.movieWall.media:${JSON.stringify(category.defaults)}` : 'lmm.movieWall.media'} defaults={category.defaults} defaultLabel={category.label && !category.defaults.metadataStatus ? <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}><StatusBadge tone="info" label={category.label}/>{category.defaults.customTagId && <Button size="small" variant="outlined" startIcon={<PlaylistAddRoundedIcon sx={{ fontSize: 15 }}/>} onClick={() => setAssignTagMoviesOpen(true)} sx={{ minHeight: 22, py: 0, px: 0.9, fontSize: '0.72rem' }}>添加影片到此标签</Button>}<Button size="small" variant="text" onClick={() => navigate('/media')} sx={{ minHeight: 22, py: 0, px: 0.75, fontSize: '0.72rem', minWidth: 0 }}>查看全部</Button></Stack> : undefined}
      selectable={controls.editMode} selectedIds={selected} onSelect={controls.handleSelectMovie} onContextMenu={controls.openContextMenu}
      onOpenItem={controls.handleOpenMovie} reloadSignal={reloadSignal}
      primaryActions={controls.buildPrimaryActions}
      batchBar={controls.renderBatchBar}
      emptyTitle="暂无影片" emptyDescription="当前媒体库还没有可展示的影片。"/>
    <MovieWallContextOverlay controls={controls} showSingleRename
      extraBatchMenuAfterRename={[
        <MenuItem key="group-create" onClick={() => { controls.closeContextMenu(); void createMovieGroup() }} disabled={selected.length < 2}>创建影片聚合</MenuItem>,
        <MenuItem key="group-append" onClick={() => { controls.closeContextMenu(); void appendMovieGroup() }} disabled={selected.length < 2}>追加到已有聚合</MenuItem>,
        <MenuItem key="group-view" onClick={() => { controls.closeContextMenu(); void openMovieGroup() }} disabled={selected.length !== 1}>查看聚合成员</MenuItem>,
      ]}/>
    <Dialog open={Boolean(syncLaunchSummary)} onClose={() => setSyncLaunchSummary(undefined)} fullWidth maxWidth="sm">
      <DialogTitle>本次筛选同步提交结果</DialogTitle>
      <DialogContent dividers>
        {syncLaunchSummary && <Stack spacing={1}>
          <Typography>提交时匹配 {syncLaunchSummary.result.count + (syncLaunchSummary.result.reused ?? 0) + (syncLaunchSummary.result.skipped ?? 0) + (syncLaunchSummary.result.failed ?? 0)} 部影片；新建 {syncLaunchSummary.result.count} 项，复用已有任务 {syncLaunchSummary.result.reused ?? 0} 项，跳过 {syncLaunchSummary.result.skipped ?? 0} 项，未创建 {syncLaunchSummary.result.failed ?? 0} 项。</Typography>
          {syncLaunchSummary.previewCount !== syncLaunchSummary.result.count + (syncLaunchSummary.result.reused ?? 0) + (syncLaunchSummary.result.skipped ?? 0) + (syncLaunchSummary.result.failed ?? 0)
            && <Typography color="warning.main">确认前预览为 {syncLaunchSummary.previewCount} 部；提交时筛选数据已变化，请以提交结果为准。</Typography>}
          <Typography variant="body2" color="text.secondary">任务中心顶部统计的是全部可见历史任务，不代表本批新建数。任务完成后才会更新影片资料状态。</Typography>
          {(syncLaunchSummary.result.issues ?? []).slice(0, 10).map(issue => <Typography key={issue.movieId} variant="body2">影片 {issue.movieId}：{issue.reason}</Typography>)}
          {(syncLaunchSummary.result.issues?.length ?? 0) > 10 && <Typography variant="body2" color="text.secondary">其余 {syncLaunchSummary.result.issues!.length - 10} 项原因已计入上方汇总。</Typography>}
        </Stack>}
      </DialogContent>
      <DialogActions><Button onClick={() => setSyncLaunchSummary(undefined)}>关闭</Button><Button onClick={() => { setSyncLaunchSummary(undefined); navigate('/tasks') }}>查看任务中心</Button></DialogActions>
    </Dialog>
    <Dialog open={Boolean(groupDialog)} onClose={() => !groupDialog?.busy && setGroupDialog(undefined)} fullWidth maxWidth="sm">
      <DialogTitle>影片聚合成员</DialogTitle>
      <DialogContent dividers>
        <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>解除聚合只移除关系，不删除影片数据或实体文件。</Typography>
        <Stack spacing={.75}>{groupDialog?.group?.members.map(member => <Stack key={member.movieId} direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}><Typography>{member.code || `影片 ${member.movieId}`} {member.title ? `· ${member.title}` : ''}</Typography><Button size="small" color="warning" disabled={groupDialog.busy} onClick={() => groupDialog.group && void removeGroupMember(groupDialog.group, member.movieId)}>解除</Button></Stack>)}</Stack>
      </DialogContent>
      <DialogActions><Button onClick={() => setGroupDialog(undefined)} disabled={groupDialog?.busy}>关闭</Button></DialogActions>
    </Dialog>
    <CustomTagBatchAssignDialog
      open={assignTagMoviesOpen && Boolean(category.defaults.customTagId)}
      tag={category.defaults.customTagId ? { id: category.defaults.customTagId, name: params.get('customTagName') || String(category.defaults.customTagId) } : null}
      initialLibraryId={category.defaults.libraryId ?? 0}
      onClose={() => setAssignTagMoviesOpen(false)}
      onAssigned={refresh}
    />
  </>
}
