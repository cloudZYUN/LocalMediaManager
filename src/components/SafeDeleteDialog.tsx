import { Alert, Box, Button, Checkbox, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle, FormControlLabel, Stack, Typography } from '@mui/material'
import { useEffect, useRef, useState } from 'react'
import type { SafeDeleteLaunchResult, SafeDeletePreview, SafeDeletePreviewCommand } from '@/types/media'
import { bridge } from '@/services/bridge'

export function SafeDeleteDialog({ command, onClose, onLaunched }: {
  command?: SafeDeletePreviewCommand
  onClose: () => void
  onLaunched: (result: SafeDeleteLaunchResult) => void
}) {
  const [preview, setPreview] = useState<SafeDeletePreview>()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [batchCloudConfirmed, setBatchCloudConfirmed] = useState(false)
  const executeStartedAt = useRef(0)
  const userVisibleStartedAt = useRef(0)
  const downgraded = preview?.downgradedToDatabaseOnly === true

  useEffect(() => {
    setPreview(undefined)
    setBusy(false)
    setError('')
    setBatchCloudConfirmed(false)
    if (!command) return
    let active = true
    setBusy(true); setError('')
    void bridge.previewSafeDelete(command)
      .then((result) => {
        if (!active) return
        setPreview(result)
      })
      .catch((reason: Error) => { if (active) setError(reason.message) })
      .finally(() => { if (active) setBusy(false) })
    return () => { active = false }
  }, [command])

  const execute = async (deleteOriginal = downgraded ? false : preview?.deletesOriginalMedia === true) => {
    if (!preview || !command) return
    setBusy(true); setError('')
    executeStartedAt.current = performance.now()
    userVisibleStartedAt.current = executeStartedAt.current
    try {
      const result = await bridge.executeSafeDelete(command, preview.confirmationToken, deleteOriginal)
      const executeRequestMs = Math.round(performance.now() - executeStartedAt.current)
      if (!command.preserveMovies) {
        window.dispatchEvent(new CustomEvent('lmm:delete-submitted', { detail: { taskId: result.taskId, movieIds: command.movieIds, startedAt: userVisibleStartedAt.current, executeRequestMs } }))
      }
      onLaunched(result)
    } catch (reason) {
      setError((reason as Error).message)
    } finally {
      setBusy(false)
    }
  }

  const isSingleMediaFile = Boolean(command?.preserveMovies && command?.mediaFileIds?.length)
  const deletesOriginalMedia = command?.mode === 'permanent' || command?.mode === 'media'
  const plannedVideos = preview?.items.flatMap((item) => item.files.filter((file) => file.kind === 'Video' && file.willDelete)) ?? []
  const cloudOpenListVideos = plannedVideos.filter((file) => file.status === 'CloudOpenList')
  const cloudOpenListPaths = Array.from(new Set(cloudOpenListVideos.map((file) => file.path)))
  const cloudOpenListPathSet = new Set(cloudOpenListPaths)
  const cloudRetainedCount = preview?.items.flatMap((item) => item.files.filter((file) => file.kind === 'Video' && file.status === 'CloudRetained')).length ?? 0
  const existingVideoPaths = Array.from(new Set(plannedVideos.filter((file) => file.exists).map((file) => file.path)))
  const actualFileCount = existingVideoPaths.length
  const localFileCount = existingVideoPaths.filter((p) => !cloudOpenListPathSet.has(p)).length
  const hasCloudOpenListDelete = cloudOpenListPaths.length > 0
  const isBatchCloudDelete = hasCloudOpenListDelete && ((command?.movieIds.length ?? 0) > 1 || cloudOpenListPaths.length > 1)
  const missingRecordOnly = command?.mode === 'permanent' && Boolean(preview) && actualFileCount === 0
  const cloudRetainedOnly = missingRecordOnly && cloudRetainedCount > 0
  const operation = isSingleMediaFile
    ? (command?.mode === 'permanent' ? '永久删除关联文件' : '将关联文件移入系统回收站')
    : (command?.mode === 'permanent'
      ? (hasCloudOpenListDelete && localFileCount === 0 ? '删除网盘原始影片' : '永久删除原始影片')
      : command?.mode === 'media'
        ? '移入系统回收站'
        : '仅从资料库移除')

  return <Dialog open={Boolean(command)} onClose={busy ? undefined : onClose} maxWidth="sm" fullWidth>
    <DialogTitle>{downgraded ? '仅清理数据库记录（不动硬盘文件）' : `${operation}？`}</DialogTitle>
    <DialogContent dividers>
      <Stack spacing={2}>
        {downgraded && <Alert severity="warning">
          <Typography variant="body2" sx={{ fontWeight: 800 }}>系统已将本次操作降级为仅清理数据库记录，不会删除或移动硬盘上的原始视频文件。</Typography>
          {preview?.downgradeReason && <Typography variant="body2" sx={{ mt: 0.5 }}>原因：{preview.downgradeReason}</Typography>}
        </Alert>}
        {downgraded && preview?.items.some(item => item.files.some(file => file.status === 'Downgraded')) && <Stack spacing={0.5}>
          {preview.items.flatMap(item => item.files.filter(file => file.status === 'Downgraded').map(file => <Typography key={`${item.movieId}:${file.path}`} variant="caption" color="text.secondary">• {file.path}（仅数据库记录，已跳过磁盘操作）</Typography>))}
        </Stack>}
        {!downgraded && isBatchCloudDelete && (
          <Alert severity="error">
            <Typography variant="body2" sx={{ fontWeight: 800 }}>
              批量删除网盘原文件提醒：本次将通过 OpenList 删除 {cloudOpenListPaths.length} 个网盘原文件！
            </Typography>
            <Typography variant="body2" sx={{ mt: 0.5 }}>
              115 等网盘通常移入网盘回收站，部分网盘为不可逆删除；提交后无法从本软件撤销。如只想删除软件记录，请点下方「仅从软件移除记录（保留原文件）」。
            </Typography>
          </Alert>
        )}
        {!downgraded && hasCloudOpenListDelete && !isBatchCloudDelete && (
          <Alert severity="warning">
            <Typography variant="body2" sx={{ fontWeight: 700 }}>
              将通过 OpenList 删除网盘原文件（115 等网盘通常移入网盘回收站，部分网盘为不可逆删除）。如只需删除软件记录，请点下方「仅从软件移除记录（保留原文件）」。
            </Typography>
          </Alert>
        )}
        <Typography>{downgraded ? '本次只会清理资料库中的影片/文件记录，原始视频文件完整保留；重新扫描可重新导入。' : isSingleMediaFile
          ? (command?.mode === 'permanent'
            ? '将永久删除选中的关联视频文件及该文件记录，影片本体、评分、收藏、标签及其他关联文件均会保留。'
            : '会将选中的关联视频文件移入系统回收站并移除该文件记录，影片本体、评分、收藏与标签均会保留。')
          : command?.mode === 'permanent'
            ? (hasCloudOpenListDelete
              ? (localFileCount > 0
                ? '选中的本地磁盘与 OpenList 网盘原始影片文件及对应资料库记录将被删除，此操作无法从本软件撤销。'
                : '选中的 OpenList 网盘原始影片文件及对应资料库记录将被删除，此操作无法从本软件撤销。')
              : '原始影片文件和对应资料库记录将永久删除，此操作不可恢复。')
            : command?.mode === 'media'
              ? '原始影片文件会移入系统回收站；成功后才移除资料库记录。当前 Server 不支持回收站时不会删除任何内容。'
              : '只移除资料库记录，原始影片文件保留；重新扫描可重新导入影片，但手工资料不保证恢复。'}</Typography>
        {(command?.movieIds.length ?? 0) > 1 && <Typography variant="body2" color="text.secondary">已选择 {command?.movieIds.length} 部影片</Typography>}
        {preview && deletesOriginalMedia && !downgraded && <Typography variant="body2" sx={{ fontWeight: 700 }}>
          {missingRecordOnly
            ? (cloudRetainedOnly
              ? `预检结果：${preview.movieCount} 部影片（当前网盘/挂载类型不支持直接删远端文件，仅清理软件资料库记录，保留原视频文件）。`
              : isSingleMediaFile
                ? '预检结果：无现存目标视频文件（仅清理该失效关联文件记录，影片本体及评分标签保留）。'
                : `预检结果：${preview.movieCount} 部影片，无现存原始视频文件（仅彻底清理资料库记录、评分与标签，不触碰磁盘文件）。`)
            : (isSingleMediaFile
              ? `预检结果：${actualFileCount} 个目标视频文件将${hasCloudOpenListDelete ? '通过 OpenList 删除' : command?.mode === 'permanent' ? '永久删除' : '移入系统回收站'}，影片及其他版本保留。`
              : hasCloudOpenListDelete
                ? `预检结果：${preview.movieCount} 部影片，将删除 ${cloudOpenListPaths.length} 个网盘原文件${localFileCount > 0 ? `及 ${localFileCount} 个本地文件` : ''}${preview.movieCount > 1 && plannedVideos.length < preview.movieCount ? '；其余已缺失或保留项仅清理记录' : ''}。`
                : `预检结果：${preview.movieCount} 部影片，${actualFileCount} 个现存原始视频文件将${command?.mode === 'permanent' ? '永久删除' : '移入系统回收站'}${preview.movieCount > 1 && plannedVideos.length < preview.movieCount ? '；其余已缺失记录将一并清理' : ''}。`)}
        </Typography>}
        {preview && deletesOriginalMedia && !downgraded && existingVideoPaths.length > 0 && (
          <Box sx={{ maxHeight: 160, overflowY: 'auto', px: 1.25, py: 0.85, borderRadius: 1.5, border: '1px solid', borderColor: 'divider', bgcolor: 'action.hover' }}>
            <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700, display: 'block', mb: 0.5 }}>
              即将影响的文件路径（共 {existingVideoPaths.length} 个）：
            </Typography>
            <Stack spacing={0.35}>
              {existingVideoPaths.slice(0, 30).map((filePath) => (
                <Typography key={filePath} variant="caption" color="text.secondary" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>
                  • {cloudOpenListPathSet.has(filePath) ? '[网盘 OpenList] ' : ''}{filePath}
                </Typography>
              ))}
              {existingVideoPaths.length > 30 && (
                <Typography variant="caption" color="text.secondary">… 另有 {existingVideoPaths.length - 30} 个文件</Typography>
              )}
            </Stack>
          </Box>
        )}
        {!downgraded && isBatchCloudDelete && (
          <FormControlLabel
            control={<Checkbox checked={batchCloudConfirmed} onChange={(event) => setBatchCloudConfirmed(event.target.checked)} color="error" size="small" />}
            label={<Typography variant="body2" sx={{ fontWeight: 700, color: 'error.main' }}>我已核对待删列表，确认通过 OpenList 批量删除 {cloudOpenListPaths.length} 个网盘原文件</Typography>}
          />
        )}
        {preview?.warnings.map((warning) => <Typography key={warning} variant="body2" color="text.secondary">{warning}</Typography>)}
        {busy && <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
          <CircularProgress size={18}/>
          <Typography variant="body2">{preview ? '正在提交删除任务…' : isSingleMediaFile ? '正在检查目标文件…' : '正在检查所选影片…'}</Typography>
        </Stack>}
        {error && <Alert severity="error">{error}</Alert>}
        {downgraded && <Typography variant="caption" color="text.secondary">确认后只删除数据库记录，不执行任何原始文件删除；不会出现 409 阻塞。</Typography>}
      </Stack>
    </DialogContent>
    <DialogActions sx={{ flexWrap: 'wrap', gap: 1 }}>
      <Button onClick={onClose} disabled={busy}>取消</Button>
      {!downgraded && deletesOriginalMedia && !missingRecordOnly && (
        <Button variant="outlined" color="warning" disabled={busy || !preview} onClick={() => void execute(false)}>
          {hasCloudOpenListDelete ? '仅从软件移除记录（保留网盘文件）' : '仅从软件移除记录（保留硬盘源文件）'}
        </Button>
      )}
      <Button
        variant="contained"
        color={downgraded ? 'warning' : 'error'}
        disabled={busy || !preview || (isBatchCloudDelete && !batchCloudConfirmed)}
        onClick={() => void execute()}
      >
        {downgraded
          ? '确认仅清理数据库记录'
          : command?.mode === 'permanent'
            ? (missingRecordOnly
              ? (isSingleMediaFile ? '确认清理文件记录' : `确认清理 ${preview?.movieCount ?? 0} 条资料库记录`)
              : hasCloudOpenListDelete
                ? (localFileCount > 0 ? `确认删除 ${actualFileCount} 个文件（含 ${cloudOpenListPaths.length} 个网盘文件）` : `确认删除 ${cloudOpenListPaths.length} 个网盘原文件`)
                : `确认永久删除 ${actualFileCount} 个视频文件`)
            : deletesOriginalMedia ? '确认移入系统回收站' : '确认仅移除资料'}
      </Button>
    </DialogActions>
  </Dialog>
}
