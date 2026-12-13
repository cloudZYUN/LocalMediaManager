import AddRoundedIcon from '@mui/icons-material/AddRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import DeleteSweepRoundedIcon from '@mui/icons-material/DeleteSweepRounded'
import EditRoundedIcon from '@mui/icons-material/EditRounded'
import ExpandMoreRoundedIcon from '@mui/icons-material/ExpandMoreRounded'
import FolderCopyRoundedIcon from '@mui/icons-material/FolderCopyRounded'
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded'
import PhotoCameraRoundedIcon from '@mui/icons-material/PhotoCameraRounded'
import PlaylistAddRoundedIcon from '@mui/icons-material/PlaylistAddRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import StorageRoundedIcon from '@mui/icons-material/StorageRounded'
import WarningAmberRoundedIcon from '@mui/icons-material/WarningAmberRounded'
import { Alert, Autocomplete, Box, Button, ButtonBase, Card, CardContent, Checkbox, Chip, Collapse, Dialog, DialogActions, DialogContent, DialogTitle, Divider, FormControlLabel, IconButton, LinearProgress, Link, ListItemIcon, ListItemText, Menu, MenuItem, Popover, Stack, Switch, TextField, Tooltip, Typography } from '@mui/material'
import { alpha } from '@mui/material/styles'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { appAlert } from '@/components/AppConfirmDialog'
import { AuthorizedDirectoryDialog } from '@/components/AuthorizedDirectoryDialog'
import { LibraryMissingCleanupDialog } from '@/components/LibraryMissingCleanupDialog'
import { EmptyState, HealthMeter, StatCard } from '@/components/ProductComponents'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { SidecarImportDialog } from '@/components/workspace/SidecarImportDialog'
import { RemoteConnectionManagerDialog } from '@/components/RemoteConnectionManagerDialog'
import { StorageLayoutMigrationDialog } from '@/components/workspace/StorageLayoutMigrationDialog'
import { WorkspacePage, refreshAction } from '@/components/workspace/Workspace'
import { HelpTip } from '@/components/HelpTip'
import { bridge } from '@/services/bridge'
import { serialPoll } from '@/services/serialPoll'
import { showToast } from '@/services/toast'
import { isWebClient, clientCapabilities } from '@/services/clientPlatform'
import { describeFolder, selectFolder, openFnosAppSettings } from '@/services/pathPicker'
import { useVisiblePathMappings } from '@/services/visiblePath'
import { isMediaDirectoryUnavailableError, NAS_MEDIA_ROOT } from '@/services/mediaLibraryDirectory'
import type { LibraryDeletePreview, LibraryFolderInput, LibraryInput, MediaLibrary, TaskItem } from '@/types/media'
import type { MediaDirectoryListing, RuntimeStorageInfo } from '@/types/settings'
import { remoteProtocolLabel, type RemoteConnection } from '@/types/remoteStorage'

const blankFolder = (path = ''): LibraryFolderInput => ({ path, includeSubfolders: true, enabled: true, scanMode: 'normal', excludePatterns: [] })
const blankLibrary = (): LibraryInput => ({ name: '', description: '', enabled: true, folders: [blankFolder()], libraryType: 'Standard', sourceType: 'LocalStorage', storageType: 'local', riskControlEnabled: true, readRemoteNfo: false, networkPolicy: 'direct', scanSchedule: 'manual', storageLayoutMode: 'centralized', autoImportLocalSidecar: false })
const maxSourceFolders = 5
const isCloudLibrary = (library: Pick<MediaLibrary, 'storageType'>) => {
  const storage = (library.storageType ?? 'local').trim().toLowerCase()
  return storage === 'cloud_mount' || storage === 'remote_cloud'
}

function scanStageLabel(value?: string) {
  if (!value) return '处理中'
  return ({
    Pending: '排队中',
    Preparing: '准备中',
    Running: '扫描中',
    Scanning: '扫描中',
    FetchingMetadata: '同步信息',
    Retrying: '重试中',
    Paused: '已暂停',
    Completed: '已完成',
    Failed: '失败',
    Cancelled: '已取消',
  } as Record<string, string>)[value] ?? value
}

export default function LibrariesPage() {
  const navigate = useNavigate()
  const [libraries, setLibraries] = useState<MediaLibrary[]>()
  const [error, setError] = useState('')
  const [editor, setEditor] = useState<{ id?: number; value: LibraryInput }>()
  const [editorError, setEditorError] = useState('')
  const [deleting, setDeleting] = useState<LibraryDeletePreview>()
  const removeExclusiveOnDelete = true
  const [purgeMissingLibrary, setPurgeMissingLibrary] = useState<{ id: number; name: string }>()
  const [sidecarLibrary, setSidecarLibrary] = useState<{ id: number; name: string }>()
  const [busy, setBusy] = useState(false)
  const [scanning, setScanning] = useState<number | 'all'>()
  const [activeScans, setActiveScans] = useState<TaskItem[]>([])
  const [orphanMovieCount, setOrphanMovieCount] = useState(0)
  const [orphanPreview, setOrphanPreview] = useState<{
    orphanMovieCount: number
    orphanFileCount: number
    totalCount: number
    confirmationToken: string
    items: Array<{ movieId: number; code: string; title: string; mediaFileId: number; filePath: string; staleLibraryId: number; willRemoveMovie: boolean }>
    message: string
  }>()
  const [orphanBusy, setOrphanBusy] = useState(false)
  const hadActiveScansRef = useRef(false)
  const { isMobile } = useMobileLayout()
  const [cardMenu, setCardMenu] = useState<{ anchor: HTMLElement; library: MediaLibrary }>()
  const [cloudShotLibrary, setCloudShotLibrary] = useState<{ id: number; name: string; libraryType: MediaLibrary['libraryType']; movieCount: number }>()
  const [cloudShotMode, setCloudShotMode] = useState<'cover' | 'normal'>('cover')
  const [cloudShotMaxCount, setCloudShotMaxCount] = useState<number>(50)
  const [cloudShotBusy, setCloudShotBusy] = useState(false)
  const [migrationTarget, setMigrationTarget] = useState<{ libraryId: number; libraryName: string; targetMode: 'centralized' | 'per_movie_folder'; lockedTarget: boolean }>()
  const [runtimeStorage, setRuntimeStorage] = useState<RuntimeStorageInfo>()

  const load = useCallback(() => { setError(''); return bridge.libraries().then(setLibraries).catch((reason: Error) => setError(reason.message)) }, [])
  useEffect(() => { void load() }, [load])
  useEffect(() => {
    if (!isWebClient() && !clientCapabilities().isRemoteServer) return
    void bridge.runtimeStorage().then(setRuntimeStorage).catch(() => undefined)
  }, [])

  const loadActiveScans = useCallback(async (signal?: AbortSignal) => {
    try {
      const page = await bridge.tasksPage(20, 0, 'active', 'Scan', signal)
      if (signal?.aborted) return
      setActiveScans(page.items)
      if (hadActiveScansRef.current && page.items.length === 0) {
        hadActiveScansRef.current = false
        void load()
      } else if (page.items.length > 0) {
        hadActiveScansRef.current = true
      }
    } catch { /* ignore transient poll failure */ }
  }, [load])
  useEffect(() => {
    const controller = new AbortController()
    void loadActiveScans(controller.signal)
    return () => controller.abort()
  }, [loadActiveScans])
  useEffect(() => {
    if (activeScans.length === 0) return
    const controller = new AbortController()
    const stop = serialPoll(() => loadActiveScans(controller.signal), 2500)
    return () => { controller.abort(); stop() }
  }, [activeScans.length, loadActiveScans])

  useEffect(() => { void bridge.orphanMovieRecordCount().then(result => setOrphanMovieCount(result.count)).catch(() => setOrphanMovieCount(0)) }, [libraries])
  const startCloudShotBatch = async () => {
    if (!cloudShotLibrary || cloudShotBusy) return
    setCloudShotBusy(true)
    try {
      const result = await bridge.enqueueCloudLibraryScreenshots(cloudShotLibrary.id, cloudShotMode, cloudShotMaxCount)
      showToast({ message: result.message, severity: 'success' })
      setCloudShotLibrary(undefined)
    } catch (reason) {
      showToast({ message: (reason as Error).message, severity: 'error' })
    } finally {
      setCloudShotBusy(false)
    }
  }
  const totals = useMemo(() => ({
    movies: libraries?.[0]?.uniqueMovieCount ?? 0,
    missing: libraries?.reduce((sum, item) => sum + Math.max(item.missingCount, item.missingFileCount ?? 0), 0) ?? 0,
    folders: libraries?.reduce((sum, item) => sum + item.folders.length, 0) ?? 0,
  }), [libraries])

  const openEdit = (library: MediaLibrary) => { setEditorError(''); setEditor({ id: library.id, value: {
    name: library.name,
    description: library.description || '',
    enabled: library.enabled,
    libraryType: library.storageType === 'cloud_mount' || library.storageType === 'remote_cloud'
      ? (library.libraryType === 'Imported' ? 'Standard' : library.libraryType)
      : library.libraryType,
    sourceType: library.sourceType,
    storageType: library.storageType ?? 'local',
    riskControlEnabled: library.riskControlEnabled !== false,
    readRemoteNfo: library.readRemoteNfo === true,
    networkPolicy: library.networkPolicy ?? 'direct',
    remoteConnectionId: library.remoteConnectionId,
    remoteRootPath: library.remoteRootPath ?? '',
    scanSchedule: library.scanSchedule ?? 'manual',
    storageLayoutMode: library.storageType === 'cloud_mount' || library.storageType === 'remote_cloud'
      ? 'centralized'
      : library.effectiveStorageLayoutMode === 'per_movie_folder' ? 'per_movie_folder' : 'centralized',
    autoImportLocalSidecar: library.storageType === 'cloud_mount' || library.storageType === 'remote_cloud'
      ? false
      : library.autoImportLocalSidecar === true,
    folders: (() => {
      const mapped = library.folders.slice(0, maxSourceFolders).map(folder => ({ path: folder.path, enabled: true, includeSubfolders: folder.includeSubfolders, scanMode: 'normal' as const, excludePatterns: folder.excludePatterns || [] }))
      if (library.storageType === 'remote_cloud' && mapped.length === 0 && library.remoteRootPath?.trim()) {
        return [{ path: library.remoteRootPath.trim(), enabled: true, includeSubfolders: true, scanMode: 'normal' as const, excludePatterns: [] }]
      }
      return mapped
    })(),
  } }) }
  const updateEditor = (value: Partial<LibraryInput>) => setEditor(current => current ? ({ ...current, value: { ...current.value, ...value } }) : current)
  const updateFolder = (index: number, value: Partial<LibraryFolderInput>) => setEditor(current => current ? ({ ...current, value: { ...current.value, folders: current.value.folders.map((folder, folderIndex) => folderIndex === index ? { ...folder, ...value } : folder) } }) : current)
  const save = async () => {
    if (!editor) return
    setBusy(true); setEditorError(''); setError('')
    try {
      const clean = normalizeLibraryInput(editor.value)
      const previous = editor.id ? libraries?.find(item => item.id === editor.id) : undefined
      const result = editor.id ? await bridge.updateLibrary(editor.id, clean) : await bridge.createLibrary(clean)
      const wasPerMovie = previous?.effectiveStorageLayoutMode === 'per_movie_folder'
      const nowPerMovie = clean.libraryType === 'Standard' && clean.storageLayoutMode === 'per_movie_folder'
      const switchedMode = Boolean(previous && previous.movieCount > 0 && clean.libraryType === 'Standard' && wasPerMovie !== nowPerMovie)
      showToast({ message: result.message, severity: 'success' })
      setEditor(undefined); setEditorError(''); await load()
      if (clean.storageType === 'remote_cloud') {
        hadActiveScansRef.current = true
        void loadActiveScans()
      }
      if (switchedMode) {
        setMigrationTarget({
          libraryId: result.id,
          libraryName: clean.name,
          targetMode: nowPerMovie ? 'per_movie_folder' : 'centralized',
          lockedTarget: true,
        })
      }
    }
    catch (reason) { setEditorError((reason as Error).message) }
    finally { setBusy(false) }
  }
  const scan = async (libraryId: number, fullScan: boolean, forceRefresh = fullScan) => {
    setScanning(libraryId); setError('')
    try {
      const result = await bridge.scanLibrary(libraryId, fullScan, true, forceRefresh)
      showToast({ message: `${result.message}（任务 #${result.taskId}）`, severity: 'info' })
      hadActiveScansRef.current = true
      void loadActiveScans()
    }
    catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setScanning(undefined) }
  }
  const scanAll = async (fullScan: boolean, forceRefresh = false) => {
    setScanning('all'); setError('')
    try {
      const result = await bridge.scanAllLibraries(fullScan, true, forceRefresh || fullScan)
      showToast({ message: `${result.message}（任务 #${result.taskId}）`, severity: 'info' })
      hadActiveScansRef.current = true
      void loadActiveScans()
    }
    catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setScanning(undefined) }
  }
  const previewDelete = async (libraryId: number) => { setError(''); try { setDeleting(await bridge.previewDeleteLibrary(libraryId)) } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) } }
  const confirmDelete = async () => {
    if (!deleting) return
    setBusy(true); setError('')
    try { const result = await bridge.deleteLibrary(deleting.libraryId, deleting.confirmationToken, removeExclusiveOnDelete); showToast({ message: result.message, severity: 'success' }); setDeleting(undefined); await load() }
    catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(false) }
  }

  const enabledLibraryCount = useMemo(() => libraries?.filter(item => item.enabled).length ?? 0, [libraries])
  const hasRemoteCloudLibraries = Boolean(libraries?.some(item => item.storageType === 'remote_cloud'))
  const activeAllScan = useMemo(() => activeScans.find(task => task.libraryId == null), [activeScans])
  const allScanBusy = scanning === 'all' || Boolean(activeAllScan)

  const stats = libraries && <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(3, minmax(0, 1fr))', sm: 'repeat(auto-fit,minmax(190px,1fr))' }, gap: { xs: 0.6, sm: 1.5 } }}>
    <StatCard dense label="媒体库" value={libraries.length} icon={<StorageRoundedIcon/>}/>
    <StatCard dense label="去重影片" value={totals.movies} icon={<StorageRoundedIcon/>} tone="success.main"/>
    <StatCard dense label="文件缺失" value={totals.missing} icon={<WarningAmberRoundedIcon/>} tone="warning.main"/>
  </Box>

  return <WorkspacePage headerMaxWidth={false} title="媒体库" description={hasRemoteCloudLibraries ? '统一增量或全量扫描全部已启用媒体库；远程网盘库可在卡片上单独强制刷新云端。跨库移动文件会在单次扫描内自动重链，保留全部标签、演员与评分。' : '统一增量或全量扫描全部已启用媒体库；跨库移动文件会在单次扫描内自动重链，保留全部标签、演员与评分。'} stats={stats} loading={!libraries && !error} error={error}
    primaryActions={[
      { key: 'scan-all-inc', label: activeAllScan ? '总扫描中…' : '增量扫描', icon: <RefreshRoundedIcon/>, variant: 'outlined', disabled: enabledLibraryCount === 0 || allScanBusy, onClick: () => void scanAll(false) },
      { key: 'scan-all-full', label: '全量扫描', variant: 'outlined', disabled: enabledLibraryCount === 0 || allScanBusy, onClick: () => void scanAll(true) },
      { key: 'new', label: '新建媒体库', icon: <AddRoundedIcon/>, variant: 'outlined', onClick: () => { setEditorError(''); setEditor({ value: blankLibrary() }) } },
      refreshAction(() => void load()),
    ]}>
    {activeAllScan && <Card variant="outlined" sx={{ mb: 2, borderColor: 'primary.main' }}><CardContent sx={{ py: 1.5, '&:last-child': { pb: 1.5 } }}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', mb: .75 }}>
        <Typography variant="body2" color="primary.main" sx={{ fontWeight: 750 }}>
          {activeAllScan.name}：{scanStageLabel(activeAllScan.stage || activeAllScan.status)}{activeAllScan.totalItems > 0 ? `（${activeAllScan.completedItems}/${activeAllScan.totalItems}）` : ''}
        </Typography>
        <Button size="small" onClick={() => navigate('/tasks')}>查看任务中心</Button>
      </Stack>
      <LinearProgress variant={activeAllScan.progress > 0 ? 'determinate' : 'indeterminate'} value={Math.max(0, Math.min(100, activeAllScan.progress))}/>
    </CardContent></Card>}
    {orphanMovieCount > 0 && <Alert severity="warning" sx={{ mb: 1.5 }} action={<Button color="inherit" size="small" disabled={orphanBusy} onClick={async () => {
      setOrphanBusy(true)
      try {
        const preview = await bridge.previewOrphanMovieRecords()
        if (preview.totalCount === 0) {
          setOrphanMovieCount(0)
          showToast({ message: preview.message, severity: 'info' })
        } else {
          setOrphanPreview(preview)
        }
      } catch (reason) {
        showToast({ message: (reason as Error).message, severity: 'error' })
      } finally {
        setOrphanBusy(false)
      }
    }}>预览并清理残留记录</Button>}>发现 {orphanMovieCount} 条已删除媒体库的残留数据库记录（绝不触碰源文件与未归属历史影片）</Alert>}
    <Dialog open={Boolean(orphanPreview)} onClose={() => !orphanBusy && setOrphanPreview(undefined)} maxWidth="sm" fullWidth>
      <DialogTitle>预览清理已删除媒体库的残留记录</DialogTitle>
      <DialogContent>
        {orphanPreview && (
          <Stack spacing={1.25} sx={{ mt: 0.5 }}>
            <Alert severity="info">{orphanPreview.message}</Alert>
            <Typography variant="body2" color="text.secondary">
              失效文件记录：{orphanPreview.orphanFileCount} 条 · 无有效归属残留影片：{orphanPreview.orphanMovieCount} 部
            </Typography>
            {orphanPreview.items.length > 0 && (
              <Box sx={{ maxHeight: 240, overflowY: 'auto', border: '1px solid', borderColor: 'divider', borderRadius: 1.5, p: 1 }}>
                <Stack spacing={0.75}>
                  {orphanPreview.items.map(item => (
                    <Box key={item.mediaFileId} sx={{ pb: 0.5, borderBottom: '1px dashed', borderColor: 'divider', '&:last-child': { borderBottom: 'none', pb: 0 } }}>
                      <Typography variant="caption" sx={{ fontWeight: 700, display: 'block' }}>
                        {item.code || `#${item.movieId}`} {item.title ? `· ${item.title}` : ''}{item.willRemoveMovie ? '（将移除影片记录）' : '（仅移除失效文件记录）'}
                      </Typography>
                      <Typography variant="caption" color="text.secondary" sx={{ wordBreak: 'break-all', display: 'block' }}>
                        {item.filePath}
                      </Typography>
                    </Box>
                  ))}
                </Stack>
              </Box>
            )}
          </Stack>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setOrphanPreview(undefined)} disabled={orphanBusy}>取消</Button>
        <Button variant="contained" color="warning" disabled={orphanBusy || !orphanPreview?.confirmationToken} onClick={async () => {
          if (!orphanPreview?.confirmationToken) return
          setOrphanBusy(true)
          try {
            const result = await bridge.cleanupOrphanMovieRecords(orphanPreview.confirmationToken)
            setOrphanPreview(undefined)
            setOrphanMovieCount(0)
            showToast({ message: result.message, severity: 'success' })
            await load()
          } catch (reason) {
            showToast({ message: (reason as Error).message, severity: 'error' })
          } finally {
            setOrphanBusy(false)
          }
        }}>
          {orphanBusy ? '清理中…' : '确认仅清理数据库记录'}
        </Button>
      </DialogActions>
    </Dialog>
    <SidecarImportDialog open={Boolean(sidecarLibrary)} initialLibraryId={sidecarLibrary?.id} initialLibraryName={sidecarLibrary?.name} onClose={() => setSidecarLibrary(undefined)} onCompleted={() => void load()}/>
    {libraries && (libraries.length ? <Stack spacing={1.5}>{libraries.map(library => {
      const missingFileCount = library.missingFileCount ?? library.missingCount
      const staleSecondaryCount = Math.max(0, missingFileCount - library.missingCount)
      const health = Math.round((library.movieCount - library.missingCount) / Math.max(1, library.movieCount) * 100)
      const remoteServerMode = isWebClient() || clientCapabilities().isRemoteServer
      const sourceLabel = library.storageType === 'remote_cloud'
        ? '远程网盘'
        : library.storageType === 'cloud_mount'
          ? '网盘挂载'
          : library.sourceType === 'RemoteMount'
            ? '远程挂载'
            : remoteServerMode ? 'NAS 本地' : '本机本地'
      const online = library.availabilityStatus !== 'Offline'
      const activeScan = activeScans.find(task => task.libraryId === library.id)
      return <Card key={library.id}><CardContent>
        <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'start', gap: { xs: 1, md: 2 }, mb: { xs: 1, md: 2 }, flexWrap: 'wrap' }}>
          <Box sx={{ display: 'flex', gap: { xs: 1, md: 1.5 }, alignItems: 'center' }}><Box sx={{ width: { xs: 34, md: 46 }, height: { xs: 34, md: 46 }, flexShrink: 0, borderRadius: 2, bgcolor: 'action.hover', display: 'grid', placeItems: 'center' }}><StorageRoundedIcon color="primary" sx={{ fontSize: { xs: 20, md: 24 } }}/></Box><Box sx={{ minWidth: 0 }}><Stack direction="row" spacing={.6} sx={{ alignItems: 'center' }}><Typography variant="h6" sx={{ fontWeight: { xs: 750, md: 800 } }}>{library.name}</Typography>{library.availabilityStatus === 'Offline' && <Tooltip title="上次检查不可访问，请重新扫描或修复远程连接"><Box component="span" sx={{ width: 8, height: 8, borderRadius: '50%', bgcolor: 'error.main', flexShrink: 0 }}/></Tooltip>}</Stack><Typography variant="body2" color="text.secondary">{library.libraryType === 'Standard' ? '标准影片库' : library.libraryType === 'Imported' ? '只读资料库' : library.libraryType === 'Folder' ? '文件夹媒体库' : '普通媒体库'} · {sourceLabel} · {library.description || '媒体库'} · {library.movieCount} 部影片</Typography></Box></Box>
          <Stack direction="row" spacing={{ xs: 0.65, md: 1 }} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
            <StatusBadge tone={library.enabled ? 'success' : 'neutral'} label={library.enabled ? '已启用' : '已停用'}/>
            <StatusBadge tone={online ? 'success' : 'warning'} label={online ? '在线' : '离线'}/>
            {library.libraryType === 'Standard' && library.effectiveStorageLayoutMode === 'per_movie_folder' && (
              <Chip size="small" variant="outlined" color="primary" label="自动归档影片" sx={{ fontWeight: 600 }}/>
            )}
            <Button size="small" variant="outlined" onClick={() => navigate(`/media?libraryId=${library.id}&libraryName=${encodeURIComponent(library.name)}`)}>查看影片</Button>
            {library.storageType === 'remote_cloud' && (
              <Tooltip title="绕过 OpenList 目录缓存，强制向云端重新获取该媒体库的最新目录并同步增删">
                <span>
                  <Button
                    size="small"
                    variant="outlined"
                    disabled={!library.enabled || scanning === library.id || Boolean(activeAllScan)}
                    onClick={() => void scan(library.id, true, true)}
                  >
                    强制刷新云端
                  </Button>
                </span>
              </Tooltip>
            )}
            {isCloudLibrary(library) && (
              <Tooltip title="低速批量截封面 / 截图（全局单并发防风控，适合网盘库补封面）">
                <span>
                  <Button
                    size="small"
                    variant="outlined"
                    startIcon={<PhotoCameraRoundedIcon/>}
                    disabled={!library.enabled || library.movieCount === 0 || busy}
                    onClick={() => {
                      setCloudShotMode('cover')
                      setCloudShotMaxCount(50)
                      setCloudShotLibrary({ id: library.id, name: library.name, libraryType: library.libraryType, movieCount: library.movieCount })
                    }}
                  >
                    低速截图
                  </Button>
                </span>
              </Tooltip>
            )}
            {!isMobile && library.libraryType === 'Imported' && (
              <Tooltip title="重新只读扫描原目录中的 .nfo 与图片并安全复制到本软件存储（原影片不复制移动）">
                <span>
                  <Button size="small" variant="outlined" startIcon={<FolderCopyRoundedIcon/>} disabled={!library.enabled || busy} onClick={() => setSidecarLibrary({ id: library.id, name: library.name })}>
                    刷新本地资料
                  </Button>
                </span>
              </Tooltip>
            )}
            <Tooltip title="单库扫描、编辑与清理">
              <IconButton size="small" aria-label={`更多媒体库操作：${library.name}`} onClick={(event) => setCardMenu({ anchor: event.currentTarget, library })}>
                <MoreVertRoundedIcon fontSize="small"/>
              </IconButton>
            </Tooltip>
          </Stack>
        </Box>
        {activeScan && <Box sx={{ mb: 2 }}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', mb: .5 }}>
            <Typography variant="caption" color="primary.main" sx={{ fontWeight: 700 }}>
              {activeScan.status === 'Paused' ? '已暂停' : '正在防风控低速扫描'}：{scanStageLabel(activeScan.stage || activeScan.status) || activeScan.name}{activeScan.totalItems > 0 ? `（${activeScan.completedItems}/${activeScan.totalItems}）` : ''}
            </Typography>
            <Stack direction="row" spacing={.5}>
              {activeScan.status === 'Paused'
                ? <Button size="small" onClick={() => void bridge.resumeTask(activeScan.id).then(() => loadActiveScans()).catch(reason => showToast({ message: (reason as Error).message, severity: 'error' }))}>继续扫描</Button>
                : <Button size="small" color="inherit" onClick={() => void bridge.cancelTask(activeScan.id).then(() => loadActiveScans()).catch(reason => showToast({ message: (reason as Error).message, severity: 'error' }))}>停止扫描</Button>}
              <Button size="small" onClick={() => navigate('/tasks')}>查看任务</Button>
            </Stack>
          </Stack>
          {activeScan.status === 'Paused' && activeScan.errorMessage && <Typography variant="caption" color="warning.main" sx={{ display: 'block', mb: .5 }}>{activeScan.errorMessage}</Typography>}
          <LinearProgress variant={activeScan.progress > 0 ? 'determinate' : 'indeterminate'} value={Math.max(0, Math.min(100, activeScan.progress))}/>
        </Box>}
        {!online && <Alert severity="warning" sx={{ mb: 2 }}>{library.sourceType === 'RemoteMount' ? '远程媒体库上次扫描时不可访问' : 'NAS 本地目录上次扫描时不可访问'}，已跳过该次扫描；现有影片不会删除，已入库影片仍可播放。请重新扫描以更新状态。</Alert>}
        <HealthMeter
          label="文件可用率"
          value={library.movieCount === 0 && library.missingCount === 0 ? 0 : health}
          detail={library.movieCount === 0 && library.missingCount === 0
            ? '暂无影片'
            : library.missingCount > 0 && staleSecondaryCount > 0
              ? `${library.missingCount} 部缺失 · ${staleSecondaryCount} 条失效副文件`
              : library.missingCount > 0
                ? `${library.missingCount} 个缺失`
                : staleSecondaryCount > 0
                  ? `${staleSecondaryCount} 条失效副文件记录`
                  : '0 个缺失'}
          tone={library.movieCount === 0 && library.missingCount === 0
            ? 'neutral'
            : health > 95 && staleSecondaryCount === 0 ? 'success' : health > 80 ? 'warning' : 'error'}
          detailColor={library.missingCount > 0 ? 'warning.main' : undefined}
          action={library.missingCount > 0
            ? <Button size="small" variant="outlined" color="warning" disabled={busy} onClick={() => setPurgeMissingLibrary({ id: library.id, name: library.name })} sx={{ minWidth: 0, px: 1, py: 0.25, fontSize: '0.72rem' }}>清理缺失</Button>
            : undefined}
        />
      </CardContent></Card>
    })}</Stack> : <EmptyState title="没有媒体库" description="新建媒体库并添加至少一个绝对路径来源文件夹，即可开始扫描。"/>)}
    <LibraryEditor
      editor={editor}
      editorError={editorError}
      busy={busy}
      fnosManaged={Boolean(runtimeStorage?.fnosManaged)}
      existingMovieCount={editor?.id ? (libraries?.find(item => item.id === editor.id)?.movieCount ?? 0) : 0}
      previousPerMovie={editor?.id ? (libraries?.find(item => item.id === editor.id)?.effectiveStorageLayoutMode === 'per_movie_folder') : false}
      setEditor={(value) => { if (!value) setEditorError(''); setEditor(value) }}
      updateEditor={updateEditor}
      updateFolder={updateFolder}
      save={save}
    />
    <Dialog open={Boolean(deleting)} onClose={busy ? undefined : () => setDeleting(undefined)} fullWidth maxWidth="sm">
      <DialogTitle>删除媒体库</DialogTitle>
      {deleting && <DialogContent dividers>
        <Alert severity="warning" sx={{ mb: 2 }}>将删除媒体库“{deleting.name}”</Alert>
        <Alert severity="info" icon={false} sx={{ mb: 1.5 }}>不会删除硬盘或网盘上的原始视频文件，仅移除软件内的媒体库与对应记录。</Alert>
        <Typography variant="body2">
          {deleting.sharedMovieCount > 0
            ? `将移除仅属于本库的 ${deleting.exclusiveMovieCount} 部影片记录；另外 ${deleting.sharedMovieCount} 部在其他媒体库仍有文件的影片会保留（仅清理本库的文件关联）。`
            : `将同时移除本库的 ${deleting.exclusiveMovieCount} 部影片记录。`}
        </Typography>
      </DialogContent>}
      <DialogActions sx={{ flexWrap: 'wrap', gap: 1 }}><Button onClick={() => setDeleting(undefined)} disabled={busy}>取消</Button><Button color="error" variant="contained" onClick={() => void confirmDelete()} disabled={busy}>{busy ? '删除中…' : '删除媒体库'}</Button></DialogActions>
    </Dialog>
    <LibraryMissingCleanupDialog
      open={Boolean(purgeMissingLibrary)}
      library={purgeMissingLibrary}
      onClose={() => setPurgeMissingLibrary(undefined)}
      onCompleted={(result) => {
        setPurgeMissingLibrary(undefined)
        showToast({ message: result.message, severity: 'success' })
        void load()
      }}
    />
    <Menu anchorEl={cardMenu?.anchor} open={Boolean(cardMenu)} onClose={() => setCardMenu(undefined)}>
      {cardMenu && [
        <MenuItem key="inc-scan" disabled={!cardMenu.library.enabled || scanning === cardMenu.library.id || Boolean(activeAllScan)} onClick={() => { const id = cardMenu.library.id; setCardMenu(undefined); void scan(id, false) }}>
          <ListItemIcon sx={{ minWidth: 32 }}><RefreshRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary="单库增量扫描"/>
        </MenuItem>,
        <MenuItem key="full-scan" disabled={!cardMenu.library.enabled || scanning === cardMenu.library.id || Boolean(activeAllScan)} onClick={() => { const id = cardMenu.library.id; setCardMenu(undefined); void scan(id, true) }}>
          <ListItemIcon sx={{ minWidth: 32 }}><RefreshRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary="单库全量扫描"/>
        </MenuItem>,
        ...(cardMenu.library.libraryType === 'Imported' ? [
          <MenuItem key="import-sidecar" disabled={!cardMenu.library.enabled || busy} onClick={() => { const lib = cardMenu.library; setCardMenu(undefined); setSidecarLibrary({ id: lib.id, name: lib.name }) }}>
            <ListItemIcon sx={{ minWidth: 32 }}><FolderCopyRoundedIcon fontSize="small"/></ListItemIcon>
            <ListItemText primary="刷新本地资料"/>
          </MenuItem>,
        ] : []),
        ...(cardMenu.library.libraryType === 'Standard' && !isCloudLibrary(cardMenu.library) ? [
          <MenuItem key="layout-migrate" onClick={() => { const lib = cardMenu.library; setCardMenu(undefined); setMigrationTarget({ libraryId: lib.id, libraryName: lib.name, targetMode: lib.effectiveStorageLayoutMode === 'per_movie_folder' ? 'per_movie_folder' : 'centralized', lockedTarget: true }) }}>
            <ListItemIcon sx={{ minWidth: 32 }}><FolderCopyRoundedIcon fontSize="small"/></ListItemIcon>
            <ListItemText primary="整理文件"/>
          </MenuItem>,
        ] : []),
        <MenuItem key="purge-missing" disabled={(cardMenu.library.missingCount === 0 && (cardMenu.library.missingFileCount ?? cardMenu.library.missingCount) === 0) || busy} onClick={() => { const lib = cardMenu.library; setCardMenu(undefined); setPurgeMissingLibrary({ id: lib.id, name: lib.name }) }}>
          <ListItemIcon sx={{ minWidth: 32 }}><DeleteSweepRoundedIcon fontSize="small" color="warning"/></ListItemIcon>
          <ListItemText primary="清理缺失记录"/>
        </MenuItem>,
        <Divider key="div"/>,
        <MenuItem key="edit" onClick={() => { const lib = cardMenu.library; setCardMenu(undefined); openEdit(lib) }}>
          <ListItemIcon sx={{ minWidth: 32 }}><EditRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary="编辑媒体库"/>
        </MenuItem>,
        <MenuItem key="delete" onClick={() => { const id = cardMenu.library.id; setCardMenu(undefined); void previewDelete(id) }}>
          <ListItemIcon sx={{ minWidth: 32 }}><DeleteOutlineRoundedIcon fontSize="small" color="error"/></ListItemIcon>
          <ListItemText primary="删除媒体库" sx={{ color: 'error.main' }}/>
        </MenuItem>,
      ]}
    </Menu>
    <Dialog open={Boolean(cloudShotLibrary)} onClose={cloudShotBusy ? undefined : () => setCloudShotLibrary(undefined)} fullWidth maxWidth="sm">
      <DialogTitle>网盘低速批量截封面 / 截图</DialogTitle>
      {cloudShotLibrary && <DialogContent dividers>
        <Alert severity="info" sx={{ mb: 2 }}>针对「{cloudShotLibrary.name}」尚无截图的影片低速排队处理：全局强制单并发串行、部间冷却 6 秒、帧间间隔 600ms，遇到 403/429 或连续读取失败将自动熔断暂停整个队列以保护网盘账号。</Alert>
        <Stack spacing={2}>
          <TextField select label="截图模式" value={cloudShotMode} onChange={event => setCloudShotMode(event.target.value as 'cover' | 'normal')} disabled={cloudShotBusy}>
            <MenuItem value="cover">仅截封面（推荐 · 每部 1 帧，请求最少，适合普通库 / 文件夹库补封面）</MenuItem>
            <MenuItem value="normal">低速截图（每部最多 4 帧，顺序抽帧不做回填）</MenuItem>
          </TextField>
          <TextField select label="本次最多入队" value={cloudShotMaxCount} onChange={event => setCloudShotMaxCount(Number(event.target.value))} disabled={cloudShotBusy}>
            <MenuItem value={20}>20 部</MenuItem>
            <MenuItem value={50}>50 部（推荐）</MenuItem>
            <MenuItem value={100}>100 部</MenuItem>
          </TextField>
        </Stack>
      </DialogContent>}
      <DialogActions>
        <Button onClick={() => setCloudShotLibrary(undefined)} disabled={cloudShotBusy}>取消</Button>
        <Button variant="contained" onClick={() => void startCloudShotBatch()} disabled={cloudShotBusy}>{cloudShotBusy ? '提交中…' : '开始低速排队'}</Button>
      </DialogActions>
    </Dialog>
    <StorageLayoutMigrationDialog
      open={Boolean(migrationTarget)}
      libraryId={migrationTarget?.libraryId}
      libraryName={migrationTarget?.libraryName}
      initialTargetMode={migrationTarget?.targetMode}
      lockedTarget={migrationTarget?.lockedTarget}
      onClose={() => setMigrationTarget(undefined)}
      onLaunched={() => void load()}
    />
  </WorkspacePage>
}

function normalizeLibraryInput(input: LibraryInput): LibraryInput {
  const name = input.name.trim()
  if (!name) throw new Error('媒体库名称不能为空。')
  const sourceFolders = input.folders.slice(0, maxSourceFolders)
  const folders = sourceFolders
    .map(folder => ({
      ...folder,
      enabled: true,
      scanMode: 'normal' as const,
      path: folder.path.trim(),
      excludePatterns: (folder.excludePatterns || []).map(pattern => pattern.trim()).filter(Boolean),
    }))
    .filter(folder => folder.path.length > 0)
  if (input.storageType === 'remote_cloud') {
    if (!input.remoteConnectionId) throw new Error('请选择远程网盘连接。')
    const remoteFolders = folders.length > 0
      ? folders
      : (input.remoteRootPath?.trim()
          ? [{ path: input.remoteRootPath.trim(), enabled: true, includeSubfolders: true, scanMode: 'normal' as const, excludePatterns: [] }]
          : [])
    if (remoteFolders.length === 0) throw new Error('远程网盘库至少需要添加一个目录。')
    const normalizedRemoteFolders = remoteFolders.map(folder => {
      const raw = folder.path.replace(/\\+/g, '/').trim()
      const prefixed = raw.startsWith('/') ? raw : `/${raw}`
      const cleanPath = prefixed.replace(/\/+$/g, '') || '/'
      return { ...folder, path: cleanPath }
    })
    const seenRemote = new Set<string>()
    for (const folder of normalizedRemoteFolders) {
      const key = folder.path.toLocaleLowerCase()
      if (seenRemote.has(key)) throw new Error(`远程网盘目录重复：${folder.path}`)
      seenRemote.add(key)
    }
    const libraryType = input.libraryType === 'Imported' ? 'Standard' : input.libraryType
    return {
      ...input,
      name,
      description: input.description?.trim(),
      libraryType,
      folders: normalizedRemoteFolders,
      remoteRootPath: normalizedRemoteFolders[0].path,
      storageLayoutMode: 'centralized',
      autoImportLocalSidecar: false,
    }
  }
  if (folders.length === 0) throw new Error('媒体库至少需要一个来源文件夹。')
  const seen = new Set<string>()
  for (const folder of folders) {
    const key = folder.path.replace(/[\\/]+$/g, '').toLocaleLowerCase()
    if (seen.has(key)) throw new Error(`来源文件夹重复：${folder.path}`)
    seen.add(key)
  }
  const networkStorage = input.storageType === 'cloud_mount'
  const libraryType = networkStorage && input.libraryType === 'Imported' ? 'Standard' : input.libraryType
  return {
    ...input,
    name,
    description: input.description?.trim(),
    libraryType,
    folders,
    storageLayoutMode: networkStorage
      ? 'centralized'
      : libraryType === 'Standard'
        ? (input.storageLayoutMode === 'per_movie_folder' ? 'per_movie_folder' : 'centralized')
        : 'inherit',
    autoImportLocalSidecar: !networkStorage && libraryType === 'Standard' && input.autoImportLocalSidecar === true,
  }
}

function LibraryEditor({ editor, editorError, busy, fnosManaged, existingMovieCount, previousPerMovie, setEditor, updateEditor, updateFolder, save }: { editor?: { id?: number; value: LibraryInput }; editorError?: string; busy: boolean; fnosManaged?: boolean; existingMovieCount: number; previousPerMovie: boolean; setEditor: (value?: { id?: number; value: LibraryInput }) => void; updateEditor: (value: Partial<LibraryInput>) => void; updateFolder: (index: number, value: Partial<LibraryFolderInput>) => void; save: () => void }) {
  const storageMode = editor?.value.storageType ?? 'local'
  const networkStorage = storageMode === 'cloud_mount' || storageMode === 'remote_cloud'
  const webClient = isWebClient() || clientCapabilities().isRemoteServer
  const canInAppAuthorize = Boolean(fnosManaged && isWebClient())
  const [remoteManagerOpen, setRemoteManagerOpen] = useState(false)
  const [remoteConnections, setRemoteConnections] = useState<RemoteConnection[]>([])
  const [remoteDialogMode, setRemoteDialogMode] = useState<'browse' | 'edit'>('browse')
  const [remoteBrowseIndex, setRemoteBrowseIndex] = useState<number | undefined>(undefined)
  useEffect(() => { if (editor?.value.storageType === 'remote_cloud') void bridge.remoteConnections().then(setRemoteConnections).catch(() => setRemoteConnections([])) }, [editor?.value.storageType, remoteManagerOpen])
  const mappingsVersion = useVisiblePathMappings()
  const [folderLabels, setFolderLabels] = useState<Record<number, string>>({})
  const [pickerError, setPickerError] = useState('')
  const [directoryPicker, setDirectoryPicker] = useState<{ index?: number; listing: MediaDirectoryListing }>()
  const [moreOpen, setMoreOpen] = useState(false)
  const editorOpen = Boolean(editor)
  const selectedRemoteConnection = remoteConnections.find(item => item.id === editor?.value.remoteConnectionId)
  const scheduleLabel = editor?.value.scanSchedule === 'daily' ? '每天' : editor?.value.scanSchedule === 'weekly' ? '每周' : '仅手动'
  const moreSettingsLabel = networkStorage
    ? `更多可选设置（网络策略：${editor?.value.networkPolicy === 'proxy' ? '代理' : '直连'} · 定时扫：${scheduleLabel} · 备注说明）`
    : '更多可选设置（备注说明 · 文件排除规则）'
  useEffect(() => {
    setMoreOpen(false)
  }, [editorOpen, editor?.id])
  const libraryTypeOptions: Array<{
    value: LibraryInput['libraryType']
    title: string
    badge?: string
    subtitle: string
  }> = [
    {
      value: 'Standard',
      title: '标准影片库',
      subtitle: '有番号影片（日韩、FC2）· 自动识别番号 · 在线同步资料 · 不移动原影片位置',
    },
    {
      value: 'Imported',
      title: '只读资料库',
      badge: 'Emby / MDCX / Kodi',
      subtitle: '只读扫描原目录 · 原影片不复制移动 · .nfo 与海报剧照复制到本软件存储 · 不自动同步',
    },
    {
      value: 'Local',
      title: '普通媒体库',
      subtitle: networkStorage
        ? '无番号单部视频 · 直接平铺浏览 · 详情页可按需截图 · 自定义标签与封面'
        : '无番号单部视频 · 直接平铺浏览 · 自动截图 · 自定义标签与封面',
    },
    {
      value: 'Folder',
      title: '文件夹媒体库',
      subtitle: '目录合集 · 逐集浏览 · 主播/主题/AI短剧、剧集 · 自动识别外挂字幕',
    },
  ]
  const [layoutPreviewAnchor, setLayoutPreviewAnchor] = useState<HTMLElement | null>(null)
  const folderPathsKey = editor ? editor.value.folders.map(folder => folder.path).join('\0') : ''
  const editorFoldersRef = useRef(editor?.value.folders)
  editorFoldersRef.current = editor?.value.folders
  useEffect(() => {
    let active = true
    const folders = editorFoldersRef.current
    if (!folders) { setFolderLabels({}); return () => { active = false } }
    void Promise.all(folders.map(async (folder, index) => [index, folder.path ? await describeFolder(folder.path) : '尚未选择'] as const))
      .then(entries => { if (active) setFolderLabels(Object.fromEntries(entries)) })
    return () => { active = false }
  }, [folderPathsKey, mappingsVersion])
  const applySelectedFolder = (index: number | undefined, path: string, displayName: string) => {
    if (!editor) return
    if (index === undefined) {
      const newIndex = editor.value.folders.length
      setFolderLabels(current => ({ ...current, [newIndex]: displayName }))
      updateEditor({ folders: [...editor.value.folders, { ...blankFolder(), path }] })
    } else {
      setFolderLabels(current => ({ ...current, [index]: displayName }))
      updateFolder(index, { path })
    }
  }
  const authorizeFnosFolder = async (index?: number) => {
    if (!editor) return
    if (index === undefined && editor.value.folders.length >= maxSourceFolders) {
      await appAlert({ title: '文件夹数量已达上限', message: `一个媒体库最多只能添加 ${maxSourceFolders} 个来源文件夹。` })
      return
    }
    setPickerError('')
    try {
      await openFnosAppSettings()
      setPickerError('已打开飞牛「应用设置」，请切换到「可访问的文件」添加或勾选媒体目录并点击保存；系统约 10～15 秒自动挂载，完成后点击「添加目录」即可在列表中选择。')
    } catch (reason) {
      setPickerError((reason as Error).message)
    }
  }
  const chooseFolder = async (index?: number) => {
    if (!editor) return
    if (index === undefined && editor.value.folders.length >= maxSourceFolders) {
      await appAlert({ title: '文件夹数量已达上限', message: `一个媒体库最多只能添加 ${maxSourceFolders} 个来源文件夹。` })
      return
    }
    try {
      setPickerError('')
      if (webClient) {
        try {
          const listing = await bridge.mediaDirectories(NAS_MEDIA_ROOT)
          setDirectoryPicker({ index, listing })
          return
        } catch (reason) {
          if (isMediaDirectoryUnavailableError(reason)) {
            if (canInAppAuthorize) {
              await authorizeFnosFolder(index)
              return
            }
            setPickerError((reason as Error).message || '当前媒体目录尚未授权。请在飞牛「应用设置 → 可访问的文件」中添加或勾选顶层媒体目录并点击保存（约 10～15 秒自动同步挂载），然后点击「添加目录」刷新选择；标准 Docker 部署请检查 Compose 中的 /media-roots 挂载。')
            return
          }
          throw reason
        }
      }
      const selected = await selectFolder({ purpose: 'media-library', title: '选择媒体文件夹' })
      if (!selected) return
      applySelectedFolder(index, selected.path, selected.displayName)
    } catch (reason) {
      setPickerError((reason as Error).message)
    }
  }
  const selectCurrentDirectory = (selectedPath: string, name: string) => {
    if (!directoryPicker) return
    applySelectedFolder(directoryPicker.index, selectedPath, name)
    setDirectoryPicker(undefined)
  }
  return <>
  <Dialog open={Boolean(editor)} onClose={busy ? undefined : () => setEditor(undefined)} fullWidth maxWidth="md">
    <DialogTitle sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 1.5, pr: 2.5 }}>
      <Box component="span" sx={{ fontWeight: 800 }}>{editor?.id ? '编辑媒体库' : '新建媒体库'}</Box>
      {editor && (
        <FormControlLabel
          sx={{ mr: 0 }}
          control={<Switch size="small" checked={editor.value.enabled} onChange={event => updateEditor({ enabled: event.target.checked })}/>}
          label={<Typography variant="body2" sx={{ fontWeight: 600 }}>启用媒体库</Typography>}
        />
      )}
    </DialogTitle>
    {editor && <DialogContent dividers><Stack spacing={2}>
      {editorError && <Alert severity="error">{editorError}</Alert>}
      <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'minmax(0, 1.85fr) minmax(0, 1fr)' }, gap: 1.5 }}>
        <TextField size="small" label="名称" placeholder="例如：Emby 已整理影片" value={editor.value.name} onChange={event => updateEditor({ name: event.target.value })} required fullWidth/>
        <TextField size="small" select label="来源类型" value={editor.value.storageType ?? 'local'} onChange={event => {
          const storageType = event.target.value as NonNullable<LibraryInput['storageType']>
          const toNetwork = storageType === 'cloud_mount' || storageType === 'remote_cloud'
          updateEditor({
            storageType,
            sourceType: storageType === 'local' ? 'LocalStorage' : 'RemoteMount',
            libraryType: toNetwork && editor.value.libraryType === 'Imported' ? 'Standard' : editor.value.libraryType,
            storageLayoutMode: toNetwork ? 'centralized' : editor.value.storageLayoutMode,
            autoImportLocalSidecar: toNetwork ? false : editor.value.autoImportLocalSidecar,
            folders: storageType === 'remote_cloud'
              ? (editor.value.remoteRootPath?.trim() ? [{ ...blankFolder(), path: editor.value.remoteRootPath.trim() }] : [])
              : (editor.value.folders.length ? editor.value.folders : [blankFolder()]),
          })
        }} required fullWidth>
          <MenuItem value="local">{webClient ? '本地磁盘 / NAS 本地' : '本地磁盘'}</MenuItem>
          <MenuItem value="cloud_mount">网盘挂载目录</MenuItem>
          <MenuItem value="remote_cloud">远程网盘</MenuItem>
        </TextField>
      </Box>
      {(editor.value.storageType ?? 'local') === 'local' && editor.value.folders.some(folder => /CloudNAS|CloudDrive|115|rclone|openlist|alist|webdav/i.test(folder.path)) && <Alert severity="warning" action={<Button color="inherit" size="small" onClick={() => updateEditor({ storageType: 'cloud_mount', sourceType: 'RemoteMount' })}>一键切为网盘挂载</Button>}>该路径看起来是网盘挂载目录，建议切换为「网盘挂载目录」以启用防风控扫描。</Alert>}
      {(editor.value.storageType ?? 'local') === 'cloud_mount' && <Alert severity="info">防风控低速扫描：自动跳过探针、自动截帧与文件哈希，支持单库按需低速截封面，掉线时不会误删记录。</Alert>}
      {(editor.value.storageType ?? 'local') === 'remote_cloud' && <>
        <Alert severity="info">远程网盘由后端安全保存凭据，不改动网盘原文件；更换目录保存后将自动重新扫描。</Alert>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'flex-start' } }}>
          <TextField
            select
            size="small"
            fullWidth
            label="远程网盘连接"
            required
            value={editor.value.remoteConnectionId ?? ''}
            onChange={event => {
              const nextId = Number(event.target.value)
              const connection = remoteConnections.find(item => item.id === nextId)
              const switching = editor.value.remoteConnectionId !== nextId
              const defaultRoot = connection?.rootPath?.trim() || '/'
              updateEditor({
                remoteConnectionId: nextId,
                ...(connection && (switching || editor.value.folders.length === 0)
                  ? {
                      remoteRootPath: defaultRoot,
                      folders: [{ ...blankFolder(), path: defaultRoot }],
                    }
                  : {}),
              })
            }}
            helperText={remoteConnections.length === 0 ? '尚未保存远程连接，请先点击右侧「管理连接」新建。' : undefined}
          >
            {remoteConnections.map(connection => (
              <MenuItem key={connection.id} value={connection.id}>{`${connection.name} · ${remoteProtocolLabel(connection.protocol)}（默认根：${connection.rootPath || '/'}）`}</MenuItem>
            ))}
          </TextField>
          <Button variant="outlined" size="small" sx={{ flexShrink: 0 }} onClick={() => { setRemoteDialogMode('edit'); setRemoteManagerOpen(true) }}>
            管理连接
          </Button>
        </Stack>
      </>}
      <Stack spacing={1}>
        <Typography variant="body2" sx={{ fontWeight: 700 }}>
          媒体库类型 <Box component="span" sx={{ color: 'error.main' }}>*</Box>
        </Typography>
        <Box
          role="radiogroup"
          aria-label="媒体库类型"
          sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(2, minmax(0, 1fr))', md: 'repeat(3, minmax(0, 1fr))' }, gap: 1.25 }}
        >
          {libraryTypeOptions.filter(option => !networkStorage || option.value !== 'Imported').map(option => {
            const selected = editor.value.libraryType === option.value
            return (
              <ButtonBase
                key={option.value}
                role="radio"
                aria-checked={selected}
                onClick={() => updateEditor({ libraryType: option.value })}
                sx={theme => ({
                  display: 'flex',
                  flexDirection: 'column',
                  alignItems: 'flex-start',
                  textAlign: 'left',
                  p: 1.5,
                  borderRadius: 2,
                  border: '1.5px solid',
                  borderColor: selected ? theme.palette.primary.main : theme.palette.divider,
                  bgcolor: selected ? alpha(theme.palette.primary.main, 0.08) : theme.palette.background.paper,
                  transition: 'border-color 150ms ease, background-color 150ms ease',
                  '&:hover': {
                    borderColor: selected ? theme.palette.primary.main : theme.palette.text.secondary,
                  },
                })}
              >
                <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', mb: 0.5 }}>
                  <Typography variant="subtitle2" sx={{ fontWeight: 800, color: selected ? 'primary.main' : 'text.primary' }}>
                    {option.title}
                  </Typography>
                  {option.badge && (
                    <Chip
                      size="small"
                      label={option.badge}
                      color={selected ? 'primary' : 'default'}
                      variant="outlined"
                      sx={{ height: 20, fontSize: '0.7rem', fontWeight: 600 }}
                    />
                  )}
                </Stack>
                <Typography variant="caption" color="text.secondary" sx={{ lineHeight: 1.5 }}>
                  {option.subtitle}
                </Typography>
              </ButtonBase>
            )
          })}
        </Box>
        {!networkStorage && editor.value.libraryType === 'Imported' && (
          <Alert severity="info">
            仅只读扫描原目录，原影片不复制、不移动，绝不修改、重命名或删除原目录任何文件；不自动联网同步，匹配到的 .nfo（完整保留手工编辑内容）与海报/背景图/剧照会复制到本软件受控存储目录用于浏览与管理。
          </Alert>
        )}
        {!networkStorage && editor.value.libraryType === 'Standard' && (
          <Box sx={{ p: 1.5, borderRadius: 2, border: 1, borderColor: 'divider' }}>
            <FormControlLabel
              sx={{ m: 0 }}
              control={
                <Switch
                  checked={editor.value.storageLayoutMode === 'per_movie_folder'}
                  onChange={(_, checked) => updateEditor({ storageLayoutMode: checked ? 'per_movie_folder' : 'centralized' })}
                />
              }
              label={<Typography variant="body2" sx={{ fontWeight: 700 }}>自动归档影片（移动影片源文件）</Typography>}
            />
            <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.75, lineHeight: 1.5 }}>
              {editor.value.storageLayoutMode === 'per_movie_folder'
                ? '开启：同步后自动把原片与封面/NFO/字幕统一整理到当前媒体库的 <编号>/ 文件夹（兼容 Emby / Jellyfin / Kodi / 飞牛影视）。'
                : '关闭（默认）：不移动原片，同步资源按 Emby 规范保存在软件资源目录（后续放入影片即可直接识别）。'}
              {' '}
              <Link
                component="button"
                type="button"
                underline="hover"
                onClick={(event) => setLayoutPreviewAnchor(current => current ? null : event.currentTarget)}
                sx={{ fontSize: 'inherit', fontWeight: 600, verticalAlign: 'baseline' }}
              >
                目录格式
              </Link>
            </Typography>
            <Popover
              open={Boolean(layoutPreviewAnchor)}
              anchorEl={layoutPreviewAnchor}
              onClose={() => setLayoutPreviewAnchor(null)}
              anchorOrigin={{ vertical: 'top', horizontal: 'center' }}
              transformOrigin={{ vertical: 'bottom', horizontal: 'center' }}
              slotProps={{
                paper: {
                  sx: {
                    maxWidth: 340,
                    px: 1.5,
                    py: 1.15,
                    borderRadius: 2,
                    bgcolor: theme => theme.palette.mode === 'dark' ? '#1e293b' : '#0f172a',
                    color: '#f8fafc',
                    boxShadow: 6,
                  },
                },
              }}
            >
              <Box sx={{ whiteSpace: 'pre-line', fontSize: '0.78rem', lineHeight: 1.55 }}>
                <Typography variant="caption" sx={{ display: 'block', fontWeight: 700, color: '#93c5fd', mb: 0.4 }}>
                  {editor.value.storageLayoutMode === 'per_movie_folder'
                    ? '示例目录：当前媒体库 / ABC-123 /'
                    : '示例目录：软件资源目录 / ABC-123 /'}
                </Typography>
                {(editor.value.storageLayoutMode === 'per_movie_folder'
                  ? [
                    '• ABC-123.mp4（影片原文件）',
                    '• ABC-123.nfo（NFO 元数据）',
                    '• poster.jpg（海报）',
                    '• fanart.jpg（背景图）',
                    '• thumb.jpg（缩略图）',
                    '• extrafanart/（剧照、预览图、截图与 GIF 动图）',
                    '• ABC-123.srt（同目录外挂字幕）',
                    '• 影片墙裁切图（wallcrop）保留在软件资源目录',
                  ]
                  : [
                    '• poster.jpg（海报）',
                    '• thumb.jpg（缩略图）',
                    '• fanart.jpg（背景图）',
                    '• ABC-123-wallcrop.jpg（影片墙裁切图）',
                    '• extrafanart/（剧照、预览图、截图与 GIF 动图）',
                    '• ABC-123.nfo（NFO 元数据，对齐原视频名）',
                    '• ABC-123.srt（托管外挂字幕，同目录存放）',
                    '• 与 Emby / Jellyfin / Kodi / 飞牛影视规范一致，后续放入影片即可直接识别',
                  ]
                ).join('\n')}
              </Box>
              <Box sx={{ mt: 0.75, pt: 0.75, borderTop: '1px solid rgba(248,250,252,0.2)' }}>
                <Typography
                  variant="caption"
                  sx={{
                    display: 'block',
                    fontWeight: 700,
                    color: editor.value.storageLayoutMode === 'per_movie_folder' ? '#fde68a' : '#86efac',
                    lineHeight: 1.55,
                  }}
                >
                  {editor.value.storageLayoutMode === 'per_movie_folder'
                    ? '注意：会移动影片原文件到当前媒体库 / <编号> / 文件夹'
                    : '注意：不移动影片原文件位置（原片保留在原文件夹不动，适合做种 / 只读盘）'}
                </Typography>
              </Box>
            </Popover>
            {existingMovieCount > 0 && previousPerMovie !== (editor.value.storageLayoutMode === 'per_movie_folder') && (
              <Alert severity={editor.value.storageLayoutMode === 'per_movie_folder' ? 'warning' : 'info'} sx={{ mt: 1 }}>
                {editor.value.storageLayoutMode === 'per_movie_folder'
                  ? '保存后将自动预览并创建后台迁移任务，把当前库已有影片和图片/NFO 移动整理为「自动归档影片」。'
                  : '保存后将预览并可创建后台任务把图片与 NFO 搬回软件集中目录（原视频和同目录字幕保持不动）。'}
              </Alert>
            )}
            <Divider sx={{ my: 1.25 }}/>
            <FormControlLabel
              sx={{ m: 0 }}
              control={
                <Switch
                  checked={editor.value.autoImportLocalSidecar === true}
                  onChange={(_, checked) => updateEditor({ autoImportLocalSidecar: checked })}
                />
              }
              label={<Typography variant="body2" sx={{ fontWeight: 700 }}>扫描时自动导入本地 NFO / 图片</Typography>}
            />
            <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.5, lineHeight: 1.5 }}>
              开启后，每次扫描新增影片或全量扫描完成时，会自动将同目录已有的 .nfo 与海报/背景图/剧照导入到数据库（非覆盖模式，保留已有与手工锁定资料，不改动源视频文件）。
            </Typography>
          </Box>
        )}
      </Stack>
      {storageMode === 'remote_cloud' && <Stack spacing={1}>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
          <Typography variant="body2" sx={{ fontWeight: 700 }}>媒体文件夹</Typography>
          <Button
            size="small"
            variant="outlined"
            startIcon={<PlaylistAddRoundedIcon/>}
            disabled={!editor.value.remoteConnectionId || editor.value.folders.length >= maxSourceFolders}
            onClick={() => { setRemoteBrowseIndex(undefined); setRemoteDialogMode('browse'); setRemoteManagerOpen(true) }}
          >
            添加目录 ({editor.value.folders.length}/{maxSourceFolders})
          </Button>
        </Stack>
        {!editor.value.remoteConnectionId ? (
          <Card variant="outlined" sx={{ px: 1.5, py: 1.25 }}>
            <Typography variant="body2" color="text.secondary">请先选择上方远程网盘连接，或点击「管理连接」新建后再添加目录。</Typography>
          </Card>
        ) : editor.value.folders.length === 0 ? (
          <Card variant="outlined" sx={{ px: 1.5, py: 1.25 }}>
            <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
              <Typography variant="body2" color="text.secondary">尚未添加网盘目录，请点击「添加目录」从网盘中选择要扫描的文件夹。</Typography>
              <Button size="small" variant="outlined" startIcon={<PlaylistAddRoundedIcon/>} onClick={() => { setRemoteBrowseIndex(undefined); setRemoteDialogMode('browse'); setRemoteManagerOpen(true) }}>
                添加目录
              </Button>
            </Stack>
          </Card>
        ) : (
          editor.value.folders.map((folder, index) => (
            <Card key={`${folder.path}-${index}`} variant="outlined" sx={{ px: 1.5, py: 1 }}>
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.25} sx={{ alignItems: { sm: 'center' } }}>
                <Box sx={{ minWidth: 0, flex: 1 }}>
                  <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                    位置 <Box component="span" sx={{ color: 'error.main' }}>*</Box>
                  </Typography>
                  <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                    <Typography variant="body2" sx={{ fontFamily: 'ui-monospace, monospace', fontWeight: 700, wordBreak: 'break-all', minWidth: 0 }}>
                      {folder.path || '/'}
                    </Typography>
                    {selectedRemoteConnection && (
                      <Chip
                        size="small"
                        variant="outlined"
                        color="info"
                        label={`${selectedRemoteConnection.name} · ${remoteProtocolLabel(selectedRemoteConnection.protocol)}`}
                        sx={{ height: 20, fontSize: '0.7rem', fontWeight: 700 }}
                      />
                    )}
                  </Stack>
                </Box>
                <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', flexShrink: 0 }}>
                  <Button
                    size="small"
                    variant="outlined"
                    onClick={() => { setRemoteBrowseIndex(index); setRemoteDialogMode('browse'); setRemoteManagerOpen(true) }}
                  >
                    更换
                  </Button>
                  <Tooltip title="删除目录">
                    <span>
                      <IconButton
                        size="small"
                        aria-label="删除远程网盘目录"
                        color="error"
                        disabled={editor.value.folders.length === 1}
                        onClick={() => {
                          const nextFolders = editor.value.folders.filter((_, folderIndex) => folderIndex !== index)
                          updateEditor({ folders: nextFolders, remoteRootPath: nextFolders[0]?.path ?? '' })
                        }}
                      >
                        <DeleteOutlineRoundedIcon fontSize="small"/>
                      </IconButton>
                    </span>
                  </Tooltip>
                </Stack>
              </Stack>
            </Card>
          ))
        )}
        {editor.value.folders.length >= maxSourceFolders && <Typography variant="caption" color="text.secondary">一个媒体库最多只能添加 {maxSourceFolders} 个目录。</Typography>}
      </Stack>}
      {storageMode !== 'remote_cloud' && <Stack spacing={1}>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
          <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
            <Typography variant="body2" sx={{ fontWeight: 700 }}>媒体文件夹</Typography>
            {webClient && <HelpTip title="Web / NAS 模式会浏览容器中已挂载的 /media-roots 目录；fnOS 推荐在应用内点击「授权新媒体目录」一次性授权顶层媒体根目录（自动同步挂载，无需手动重启应用），标准 Docker 请在 Compose 中挂载到 /media-roots/<名称>。" />}
          </Stack>
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
            {canInAppAuthorize && (
              <Button size="small" variant="outlined" onClick={() => void authorizeFnosFolder(editor.value.folders.length === 1 && !editor.value.folders[0].path ? 0 : undefined)}>
                应用内授权新目录
              </Button>
            )}
            <Button
              size="small"
              variant="outlined"
              startIcon={<PlaylistAddRoundedIcon/>}
              disabled={editor.value.folders.length >= maxSourceFolders}
              onClick={() => void chooseFolder()}
            >
              添加目录 ({editor.value.folders.length}/{maxSourceFolders})
            </Button>
          </Stack>
        </Stack>
        {pickerError && <Alert severity="warning" action={canInAppAuthorize ? <Button size="small" color="inherit" onClick={() => void authorizeFnosFolder(editor.value.folders.length === 1 && !editor.value.folders[0].path ? 0 : undefined)}>授权媒体目录</Button> : undefined}>{pickerError}</Alert>}
        {editor.value.folders.map((folder, index) => (
          <Card key={index} variant="outlined" sx={{ px: 1.5, py: 1 }}>
            <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.25} sx={{ alignItems: { sm: 'center' } }}>
              <Box sx={{ minWidth: 0, flex: 1 }}>
                <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                  位置 <Box component="span" sx={{ color: 'error.main' }}>*</Box>
                </Typography>
                <Typography
                  variant="body2"
                  color={folder.path ? 'text.primary' : 'text.secondary'}
                  sx={{ fontWeight: folder.path ? 600 : 400, wordBreak: 'break-all' }}
                >
                  {folderLabels[index] ?? (folder.path ? '正在读取位置…' : '尚未选择')}
                </Typography>
              </Box>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexShrink: 0, flexWrap: 'wrap' }}>
                <Button size="small" variant="outlined" onClick={() => void chooseFolder(index)}>
                  {folder.path ? '更换' : '选择文件夹'}
                </Button>
                <FormControlLabel
                  sx={{ mr: 0 }}
                  control={<Checkbox size="small" checked={folder.includeSubfolders} onChange={event => updateFolder(index, { includeSubfolders: event.target.checked })}/>}
                  label={<Typography variant="body2">包含子目录</Typography>}
                />
                <Tooltip title="删除来源">
                  <span>
                    <IconButton size="small" aria-label="删除来源文件夹" color="error" disabled={editor.value.folders.length === 1} onClick={() => updateEditor({ folders: editor.value.folders.filter((_, folderIndex) => folderIndex !== index) })}>
                      <DeleteOutlineRoundedIcon fontSize="small"/>
                    </IconButton>
                  </span>
                </Tooltip>
              </Stack>
            </Stack>
          </Card>
        ))}
        {editor.value.folders.length >= maxSourceFolders && <Typography variant="caption" color="text.secondary">一个媒体库最多只能添加 {maxSourceFolders} 个来源文件夹。</Typography>}
      </Stack>}
      <Box sx={{ borderTop: '1px solid', borderColor: 'divider', pt: 0.75 }}>
        <Button
          size="small"
          color="inherit"
          onClick={() => setMoreOpen(open => !open)}
          endIcon={<ExpandMoreRoundedIcon sx={{ transform: moreOpen ? 'rotate(180deg)' : 'none', transition: 'transform 150ms ease' }}/>}
          sx={{ px: 0.5, fontWeight: 600 }}
        >
          {moreSettingsLabel}
        </Button>
        <Collapse in={moreOpen} unmountOnExit={false}>
          <Stack spacing={1.5} sx={{ pt: 1.5 }}>
            {storageMode === 'remote_cloud' && (
              <TextField size="small" select label="此库网络策略" value={editor.value.networkPolicy ?? 'direct'} onChange={event => updateEditor({ networkPolicy: event.target.value as 'direct' | 'proxy' })}>
                <MenuItem value="direct">直连（默认）</MenuItem>
                <MenuItem value="proxy">走代理（PikPak 等海外网盘）</MenuItem>
              </TextField>
            )}
            {(storageMode === 'remote_cloud' || storageMode === 'cloud_mount') && (
              <TextField size="small" select label="定时全量扫" value={editor.value.scanSchedule ?? 'manual'} onChange={event => updateEditor({ scanSchedule: event.target.value as 'manual' | 'daily' | 'weekly' })} helperText="按计划执行全量扫描以同步新增与删除，仍使用缓存目录列举不强刷云端以防风控">
                <MenuItem value="manual">仅手动</MenuItem>
                <MenuItem value="daily">每天</MenuItem>
                <MenuItem value="weekly">每周</MenuItem>
              </TextField>
            )}
            <TextField size="small" label="说明" placeholder="例如：已用 MDCX / Emby 整理好的片库" value={editor.value.description || ''} onChange={event => updateEditor({ description: event.target.value })} fullWidth/>
            {storageMode !== 'remote_cloud' && editor.value.folders.map((folder, index) => (
              <Autocomplete
                key={`exclude-${index}`}
                multiple
                freeSolo
                size="small"
                options={[]}
                noOptionsText="输入规则后按回车添加"
                value={folder.excludePatterns}
                onChange={(_, value) => updateFolder(index, { excludePatterns: value.map(v => v.trim()).filter(Boolean) })}
                onBlur={(event) => {
                  const inputEl = event.target as HTMLInputElement | null
                  const pending = inputEl?.value?.trim()
                  if (pending && !folder.excludePatterns.includes(pending)) {
                    updateFolder(index, { excludePatterns: [...folder.excludePatterns, pending] })
                  }
                }}
                renderInput={(params) => (
                  <TextField
                    {...params}
                    label={editor.value.folders.length > 1 ? `排除规则（来源 ${index + 1}）` : '排除规则'}
                    helperText="例如 sample*、*.txt 或 trailers/*"
                  />
                )}
              />
            ))}
          </Stack>
        </Collapse>
      </Box>
    </Stack></DialogContent>}
    <DialogActions sx={{ flexWrap: 'wrap', gap: 1 }}><Button onClick={() => setEditor(undefined)} disabled={busy}>取消</Button><Button variant="contained" onClick={() => void save()} disabled={busy}>{busy ? '保存中…' : '保存'}</Button></DialogActions>
  </Dialog>
  <RemoteConnectionManagerDialog
    open={remoteManagerOpen}
    initialId={editor?.value.remoteConnectionId}
    initialPath={
      remoteBrowseIndex !== undefined
        ? (editor?.value.folders[remoteBrowseIndex]?.path || selectedRemoteConnection?.rootPath || '/')
        : (selectedRemoteConnection?.rootPath || '/')
    }
    initialMode={remoteDialogMode}
    networkPolicy={editor?.value.networkPolicy}
    onClose={() => setRemoteManagerOpen(false)}
    onConnectionsChanged={() => void bridge.remoteConnections().then(setRemoteConnections).catch(() => undefined)}
    onSelect={(connection, path) => {
      const cleanPath = (path || '/').replace(/\\+/g, '/').replace(/\/+$/g, '') || '/'
      const switchingConnection = editor?.value.remoteConnectionId !== undefined && editor.value.remoteConnectionId !== connection.id
      const currentFolders = switchingConnection ? [] : (editor?.value.folders ?? [])
      let nextFolders: LibraryFolderInput[]
      if (remoteBrowseIndex !== undefined && remoteBrowseIndex < currentFolders.length) {
        nextFolders = currentFolders.map((item, idx) => idx === remoteBrowseIndex ? { ...item, path: cleanPath } : item)
      } else {
        const exists = currentFolders.some(item => item.path.toLocaleLowerCase() === cleanPath.toLocaleLowerCase())
        nextFolders = exists
          ? currentFolders
          : [...currentFolders, { ...blankFolder(), path: cleanPath }].slice(0, maxSourceFolders)
      }
      updateEditor({
        remoteConnectionId: connection.id,
        folders: nextFolders,
        remoteRootPath: nextFolders[0]?.path || cleanPath,
      })
      setRemoteBrowseIndex(undefined)
      setRemoteManagerOpen(false)
    }}
  />
  <AuthorizedDirectoryDialog open={Boolean(directoryPicker)} title="选择媒体文件夹" fnosManaged={fnosManaged} initialListing={directoryPicker?.listing} onClose={() => setDirectoryPicker(undefined)} onSelect={selectCurrentDirectory}/>
  </>
}
