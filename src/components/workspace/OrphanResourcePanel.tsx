import CancelRoundedIcon from '@mui/icons-material/CancelRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import { Alert, Box, Button, Checkbox, Chip, Dialog, DialogActions, DialogContent, DialogTitle, FormControlLabel, Pagination, Paper, Stack, Table, TableBody, TableCell, TableContainer, TableHead, TableRow, Tooltip, Typography } from '@mui/material'
import { alpha, useTheme } from '@mui/material/styles'
import { useCallback, useEffect, useState } from 'react'
import { useNavigate } from 'react-router'
import { HelpTip } from '@/components/HelpTip'
import { EmptyState } from '@/components/ProductComponents'
import { bridge, LMM_DELETION_CHANGED_EVENT } from '@/services/bridge'
import { serialPoll } from '@/services/serialPoll'
import { showToast } from '@/services/toast'
import { formatVisiblePath, useVisiblePathMappings } from '@/services/visiblePath'
import { formatBytes } from '@/utils/format'
import { scrollMainTo } from '@/utils/mainScroll'
import { formatTaskStatusLabel } from '@/utils/taskStatusLabel'
import type { OrphanCleanPreview, OrphanResourcePage, OrphanResourceSummary, TaskItem } from '@/types/media'

const kinds: Record<string, string> = {
  Image: '图片',
  Poster: '海报',
  Fanart: '封面',
  Screenshot: '截图',
  Thumbnail: '缩略图',
  NFO: 'NFO',
  Cache: '媒体缓存',
  Metadata: '元数据存档',
  MetadataFile: '元数据文件',
}
const pageSize = 50
const isTaskActive = (task?: TaskItem) => Boolean(task && ['Pending', 'Running', 'Paused'].includes(task.status))

export default function OrphanResourcePanel() {
  const theme = useTheme()
  const navigate = useNavigate()
  useVisiblePathMappings()
  const [summary, setSummary] = useState<OrphanResourceSummary>()
  const [data, setData] = useState<OrphanResourcePage>()
  const [page, setPage] = useState(1)
  const [selected, setSelected] = useState<number[]>([])
  const [allMatching, setAllMatching] = useState(false)
  const [excluded, setExcluded] = useState<number[]>([])
  const [preview, setPreview] = useState<OrphanCleanPreview>()
  const [task, setTask] = useState<TaskItem>()
  const [trackedIds, setTrackedIds] = useState<number[]>([])
  const [previewError, setPreviewError] = useState('')
  const [busy, setBusy] = useState(false)

  const load = useCallback(async () => {
    const [snapshot, resources] = await Promise.all([
      bridge.orphanSummary(),
      bridge.orphanResources('', 'actionable', pageSize, (page - 1) * pageSize),
    ])
    setSummary(snapshot)
    setData(resources)
    if (page > 1 && resources.items.length === 0) setPage(Math.max(1, Math.ceil(resources.total / pageSize)))
    if (snapshot.taskId && ['Pending', 'Running', 'Paused'].includes(snapshot.status)) {
      setTask(await bridge.orphanTask(snapshot.taskId))
    }
  }, [page])

  useEffect(() => {
    void load().catch((e: Error) => showToast({ message: e.message, severity: 'error' }))
  }, [load])
  useEffect(() => { if (!allMatching) setSelected([]) }, [page, allMatching])
  useEffect(() => {
    if (!isTaskActive(task)) return
    const controller = new AbortController()
    const stop = serialPoll(async () => {
      try {
        const results = await Promise.all((trackedIds.length ? trackedIds : [task!.id]).map(id => bridge.orphanTask(id, controller.signal)))
        const next = results.find(item => ['Pending', 'Running', 'Paused'].includes(item.status))
          ?? results.find(item => item.status !== 'Completed')
          ?? results[0]
        if (controller.signal.aborted) return
        setTask(next)
        if (!['Pending', 'Running', 'Paused'].includes(next.status)) {
          setTrackedIds([])
          await load()
          window.dispatchEvent(new CustomEvent(LMM_DELETION_CHANGED_EVENT, { detail: { taskId: next.id } }))
          const statusLabel = formatTaskStatusLabel(next.status)
          showToast({
            message: next.errorMessage || next.resultSummary || `任务${statusLabel}`,
            severity: next.errorMessage || ['Failed', 'CompletedWithErrors'].includes(next.status)
              ? 'error'
              : next.status === 'Cancelled'
                ? 'warning'
                : 'success',
          })
        }
      } catch (e) {
        if (!controller.signal.aborted) showToast({ message: (e as Error).message, severity: 'error' })
      }
    }, 1500)
    return () => { controller.abort(); stop() }
  }, [task?.id, task?.status, trackedIds, load])

  const action = async (run: () => Promise<void>, inDialog = false) => {
    setBusy(true)
    if (inDialog) setPreviewError('')
    try { await run() }
    catch (e) {
      const message = (e as Error).message
      if (inDialog) setPreviewError(message)
      else showToast({ message, severity: 'error' })
    } finally {
      setBusy(false)
    }
  }

  const totalItems = data?.total ?? 0
  const selectedCount = allMatching ? Math.max(0, totalItems - excluded.length) : selected.length
  const actionableTotal = summary ? (summary.confirmed + summary.possible + summary.unknown) : 0
  const taskRunning = isTaskActive(task)
  const scanRunning = taskRunning && task?.type === 'OrphanResourceScan'
  const cleanRunning = taskRunning && task?.type !== 'OrphanResourceScan'
  const progressSuffix = task && task.totalItems > 0 ? ` ${Math.min(100, Math.round(task.progress))}%` : ''

  return (
    <Stack spacing={1.25}>
      <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
          <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
            <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>可安全清理孤立资源</Typography>
            <HelpTip title="仅展示未再被任何有效影片、演员或进行中任务引用的确认孤立、疑似冗余及待核查资源；正常在用文件受保护，清理前会再次核对引用关系。" />
            {summary?.stale && summary.status !== 'Never' && (
              <Tooltip title="上次扫描后媒体库或图片发生过变更，建议清理前先重新扫描">
                <Chip size="small" color="warning" variant="outlined" label="需重新扫描"/>
              </Tooltip>
            )}
            <Typography variant="caption" color="text.secondary">
              {!summary || summary.status === 'Never'
                ? '尚未执行盘点扫描'
                : `共 ${actionableTotal} 项（${formatBytes(summary.estimatedBytes, { empty: '0 MB' })}） · 正常在用 ${summary.referenced ?? 0} 项已受保护`}
            </Typography>
          </Stack>

          <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexShrink: 0, flexWrap: 'wrap' }}>
            {totalItems > 0 && (
              <Button
                variant="contained"
                size="small"
                color="error"
                startIcon={<DeleteOutlineRoundedIcon/>}
                disabled={busy || cleanRunning || !selectedCount}
                onClick={() => void action(async () => {
                  setPreviewError('')
                  setPreview(await bridge.previewOrphanCleanup(allMatching ? [] : selected, allMatching, '', excluded, true, true))
                })}
              >
                {cleanRunning ? `清理中${progressSuffix}` : `清理所选 (${selectedCount})`}
              </Button>
            )}
            <Button
              variant="outlined"
              size="small"
              startIcon={<RefreshRoundedIcon/>}
              disabled={busy || scanRunning}
              onClick={() => void action(async () => {
                const result = await bridge.scanOrphans()
                setTask(await bridge.orphanTask(result.taskId))
                showToast({ message: result.message || '已启动孤立资源扫描', severity: 'info' })
                await load()
              })}
            >
              {scanRunning ? `扫描中${progressSuffix || '…'}` : '重新扫描'}
            </Button>
            {taskRunning && task && (
              <Button
                variant="outlined"
                size="small"
                color="warning"
                startIcon={<CancelRoundedIcon/>}
                disabled={busy}
                onClick={() => void action(async () => {
                  await bridge.cancelTask(task.id, true)
                  const updated = await bridge.orphanTask(task.id)
                  setTask(updated)
                  showToast({ message: `已取消任务（${formatTaskStatusLabel(updated.status)}）`, severity: 'warning' })
                  await load()
                })}
              >
                停止
              </Button>
            )}
            <Button variant="outlined" size="small" disabled={busy} onClick={() => navigate('/tasks')}>
              任务中心
            </Button>
          </Stack>
        </Stack>

        {totalItems > 0 && (
          <Box sx={{ mt: 0.75, pt: 0.75, borderTop: 1, borderColor: 'divider' }}>
            <FormControlLabel
              sx={{ m: 0 }}
              label={<Typography variant="caption" color="text.secondary">全选全部可清理资源（{totalItems} 项）</Typography>}
              control={
                <Checkbox
                  size="small"
                  disabled={busy}
                  checked={allMatching}
                  onChange={(_, checked) => { setAllMatching(checked); setSelected([]); setExcluded([]) }}
                />
              }
            />
          </Box>
        )}
      </Paper>

      {!data?.items.length ? (
        <EmptyState title="暂无可清理的孤立资源" description="当前没有未引用的孤立图片、NFO、元数据存档或缓存文件；有效影片关联资源受保护。"/>
      ) : (
        <TableContainer component={Paper} variant="outlined" sx={{ borderRadius: 2 }}>
          <Table size="small">
            <TableHead>
              <TableRow sx={{ bgcolor: 'action.hover' }}>
                <TableCell padding="checkbox" sx={{ width: 42 }}>
                  <Checkbox
                    size="small"
                    disabled={busy}
                    checked={!allMatching && data.items.length > 0 && data.items.every(it => selected.includes(it.id))}
                    indeterminate={!allMatching && data.items.some(it => selected.includes(it.id)) && !data.items.every(it => selected.includes(it.id))}
                    onChange={(_, checked) => {
                      if (allMatching) {
                        setAllMatching(false)
                        setExcluded([])
                      }
                      const pageIds = data.items.filter(it => it.classification !== 'Referenced').map(it => it.id)
                      setSelected(prev => checked ? [...new Set([...prev, ...pageIds])] : prev.filter(id => !pageIds.includes(id)))
                    }}
                    slotProps={{ input: { 'aria-label': '全选本页孤立资源' } }}
                  />
                </TableCell>
                <TableCell sx={{ width: 105, fontWeight: 700 }}>类型</TableCell>
                <TableCell sx={{ fontWeight: 700 }}>路径 / 归属</TableCell>
                <TableCell sx={{ width: 96, fontWeight: 700 }}>大小</TableCell>
                <TableCell sx={{ minWidth: 340, width: { md: 380, lg: 460 }, fontWeight: 700, display: { xs: 'none', md: 'table-cell' } }}>说明</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {data.items.map((item) => {
                const isChecked = allMatching ? !excluded.includes(item.id) : selected.includes(item.id)
                const pathLabel = item.path ? formatVisiblePath(item.path) : `影片 ${item.originalMovieId} 的元数据存档`
                return (
                  <TableRow
                    key={item.id}
                    hover
                    sx={{
                      bgcolor: isChecked ? alpha(theme.palette.error.main, 0.05) : 'transparent',
                    }}
                  >
                    <TableCell padding="checkbox">
                      <Checkbox
                        size="small"
                        color="error"
                        checked={isChecked}
                        disabled={item.classification === 'Referenced' || busy}
                        onChange={(_, checked) => allMatching
                          ? setExcluded(ids => checked ? ids.filter(id => id !== item.id) : [...ids, item.id])
                          : setSelected(ids => checked ? [...ids, item.id] : ids.filter(id => id !== item.id))}
                        slotProps={{ input: { 'aria-label': `选择孤立资源 ${pathLabel}` } }}
                      />
                    </TableCell>
                    <TableCell>
                      <Chip size="small" variant="outlined" label={kinds[item.kind] || item.kind}/>
                    </TableCell>
                    <TableCell sx={{ maxWidth: 420 }}>
                      <Tooltip title={pathLabel}>
                        <Typography variant="body2" sx={{ overflowWrap: 'anywhere', fontWeight: 500 }}>{pathLabel}</Typography>
                      </Tooltip>
                    </TableCell>
                    <TableCell sx={{ whiteSpace: 'nowrap' }}>
                      <Typography variant="body2" color="text.secondary">{formatBytes(item.size, { empty: '0 MB' })}</Typography>
                    </TableCell>
                    <TableCell sx={{ minWidth: 340, width: { md: 380, lg: 460 }, display: { xs: 'none', md: 'table-cell' } }}>
                      <Typography variant="caption" color="text.secondary" sx={{ lineHeight: 1.5 }}>{item.reason}</Typography>
                    </TableCell>
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}

      {data && data.total > pageSize && (
        <Pagination
          count={Math.max(1, Math.ceil(data.total / pageSize))}
          page={page}
          onChange={(_, value) => { setPage(value); scrollMainTo(0, 'smooth') }}
          size="small"
        />
      )}

      <Dialog open={Boolean(preview)} onClose={busy ? undefined : () => setPreview(undefined)} fullWidth maxWidth="sm">
        <DialogTitle>永久清理孤立资源？</DialogTitle>
        <DialogContent dividers>
          <Stack spacing={1}>
            <Typography>
              确定永久清理本次选中的 {preview?.items.length ?? 0} 项孤立资源吗？预计释放 {formatBytes(preview?.estimatedBytes ?? 0, { empty: '0 MB' })}。清理前会再次核对是否被任何有效影片、演员或任务引用，一旦删除不可撤销。
            </Typography>
            {previewError && <Alert severity="error">{previewError}</Alert>}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button disabled={busy} onClick={() => setPreview(undefined)}>取消</Button>
          <Button
            color="error"
            variant="contained"
            disabled={busy || !preview}
            onClick={() => void action(async () => {
              if (!preview) return
              const result = await bridge.executeOrphanCleanup(preview.confirmationToken, preview.items.length)
              setTrackedIds(result.taskId > 0 ? result.taskIds ?? [result.taskId] : [])
              setTask(result.taskId > 0 ? await bridge.orphanTask(result.taskId) : undefined)
              showToast({ message: result.message || '已提交孤立资源清理任务', severity: 'success' })
              setPreview(undefined)
              setSelected([])
              setAllMatching(false)
              setExcluded([])
              await load()
            }, true)}
          >
            确认清理
          </Button>
        </DialogActions>
      </Dialog>
    </Stack>
  )
}
