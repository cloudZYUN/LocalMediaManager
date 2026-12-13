import FolderCopyRoundedIcon from '@mui/icons-material/FolderCopyRounded'
import {
  Alert,
  Box,
  Button,
  Checkbox,
  Chip,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Divider,
  FormControlLabel,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Typography,
} from '@mui/material'
import { useEffect, useState } from 'react'
import { useNavigate } from 'react-router'
import { bridge } from '@/services/bridge'
import { showToast } from '@/services/toast'
import type {
  MediaStorageLayoutMode,
  StorageLayoutMigrationLaunchResult,
  StorageLayoutMigrationPreview,
} from '@/types/settings'

interface StorageLayoutMigrationDialogProps {
  open: boolean
  libraryId?: number
  libraryName?: string
  initialTargetMode?: MediaStorageLayoutMode
  lockedTarget?: boolean
  onClose: () => void
  onLaunched?: (result: StorageLayoutMigrationLaunchResult) => void
}

export function StorageLayoutMigrationDialog({
  open,
  libraryId,
  libraryName,
  initialTargetMode = 'per_movie_folder',
  lockedTarget = false,
  onClose,
  onLaunched,
}: StorageLayoutMigrationDialogProps) {
  const navigate = useNavigate()
  const [targetMode, setTargetMode] = useState<MediaStorageLayoutMode>(initialTargetMode)
  const [skipConflicts, setSkipConflicts] = useState(true)
  const [previewing, setPreviewing] = useState(false)
  const [executing, setExecuting] = useState(false)
  const [preview, setPreview] = useState<StorageLayoutMigrationPreview>()
  const [error, setError] = useState('')

  useEffect(() => {
    if (!open) return
    setTargetMode(initialTargetMode)
    setSkipConflicts(true)
    setPreview(undefined)
    setError('')
  }, [open, libraryId, initialTargetMode])

  // A locked target always follows the library's current effective layout mode.
  const effectiveTargetMode: MediaStorageLayoutMode = lockedTarget ? initialTargetMode : targetMode

  useEffect(() => {
    if (!open || !libraryId) return
    let active = true
    setPreviewing(true)
    setError('')
    setPreview(undefined)
    void bridge.previewStorageLayoutMigration({
      libraryId,
      targetMode: effectiveTargetMode,
      includeVideos: effectiveTargetMode === 'per_movie_folder',
    })
      .then((res) => {
        if (active) setPreview(res)
      })
      .catch((reason: Error) => {
        if (active) setError(reason.message || '生成文件整理预检失败。')
      })
      .finally(() => {
        if (active) setPreviewing(false)
      })
    return () => { active = false }
  }, [open, libraryId, effectiveTargetMode])

  const runExecute = async () => {
    if (!preview || executing) return
    setExecuting(true)
    setError('')
    try {
      const result = await bridge.executeStorageLayoutMigration({
        libraryId: preview.libraryId,
        targetMode: (preview.targetMode === 'per_movie_folder' ? 'per_movie_folder' : 'centralized'),
        includeVideos: preview.includeVideos,
        confirmationToken: preview.confirmationToken,
        skipConflicts,
      })
      showToast({
        message: result.message,
        severity: 'success',
        actionLabel: '任务中心',
        onAction: () => navigate('/tasks'),
      })
      onLaunched?.(result)
      onClose()
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '启动目录迁移任务失败。')
    } finally {
      setExecuting(false)
    }
  }

  const alreadyCompliantOnly = Boolean(preview && preview.actionableMovies === 0 && preview.conflictMovies === 0)

  return (
    <Dialog open={open} onClose={executing ? undefined : onClose} maxWidth="sm" fullWidth>
      <DialogTitle sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        <FolderCopyRoundedIcon color="primary"/>
        <span>{libraryName ? `整理「${libraryName}」文件` : '整理媒体库文件'}</span>
      </DialogTitle>

      <DialogContent dividers>
        <Stack spacing={1.75}>
          {lockedTarget ? (
            <Typography variant="body2" color="text.secondary">
              {effectiveTargetMode === 'per_movie_folder'
                ? '当前库已开启「自动归档影片（移动影片源文件）」，将扫描并把未归位的视频原文件连同图片、NFO 与字幕移动整理至各自「<编号>/」规范目录。'
                : '当前库未开启移动影片，原视频与原目录保持不动；将检查软件资源目录中的图片、NFO 与托管字幕，把命名或位置不规范的文件整理为 Emby 规范格式。'}
            </Typography>
          ) : (
            <TextField
              select
              size="small"
              label="整理目标"
              value={targetMode}
              disabled={previewing || executing}
              onChange={(event) => setTargetMode(event.target.value as MediaStorageLayoutMode)}
            >
              <MenuItem value="per_movie_folder">整理为「自动归档影片」（移动影片源文件）</MenuItem>
              <MenuItem value="centralized">切回「不移动原片」（仅搬回图片与 NFO）</MenuItem>
            </TextField>
          )}

          {error && <Alert severity="error">{error}</Alert>}

          {previewing && (
            <Stack direction="row" spacing={1.25} sx={{ py: 2.5, alignItems: 'center', justifyContent: 'center' }}>
              <CircularProgress size={18}/>
              <Typography variant="body2" color="text.secondary">正在扫描需要整理的文件…</Typography>
            </Stack>
          )}

          {preview && !previewing && (
            <Stack spacing={1.5}>
              {preview.warnings.map(w => (
                <Alert key={w} severity="warning">{w}</Alert>
              ))}

              <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                <Chip size="small" color="primary" label={`待整理 ${preview.actionableMovies} 部`}/>
                <Chip size="small" color="success" variant="outlined" label={`已规范 ${preview.alreadyCompliantMovies} 部`}/>
                {preview.videoMoves > 0 && <Chip size="small" variant="outlined" label={`移动视频 ${preview.videoMoves}`}/>}
                {(preview.autoMergedAssets ?? 0) > 0 && <Chip size="small" color="info" variant="outlined" label={`自动合并重复图片/NFO：${preview.autoMergedAssets} 项`}/>}
                {preview.conflictMovies > 0 && <Chip size="small" color="error" label={`冲突 ${preview.conflictMovies} 部`}/>}
              </Stack>

              {preview.conflictMovies > 0 && (
                <FormControlLabel
                  control={<Checkbox size="small" checked={skipConflicts} onChange={e => setSkipConflicts(e.target.checked)}/>}
                  label={<Typography variant="body2">跳过存在冲突的影片，安全迁移其余合规影片</Typography>}
                />
              )}

              {alreadyCompliantOnly ? (
                <Alert severity="success">
                  {effectiveTargetMode === 'per_movie_folder'
                    ? '当前库所有影片与资源均已符合「自动归档影片」规范，无需整理。'
                    : '当前库所有媒体资源均已符合 Emby 规范，无需整理。'}
                </Alert>
              ) : (
                <Paper variant="outlined" sx={{ maxHeight: 240, overflowY: 'auto', borderRadius: 1.5 }}>
                  {preview.items.map((item, idx) => (
                    <Box key={item.movieId}>
                      {idx > 0 && <Divider/>}
                      <Stack spacing={0.35} sx={{ px: 1.5, py: 1 }}>
                        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                          <Typography variant="caption" sx={{ fontFamily: 'monospace', fontWeight: 700 }}>
                            {item.code}
                          </Typography>
                          <Chip
                            size="small"
                            label={item.hasConflict ? '冲突' : item.action === 'Migrate' ? '待迁移' : '已合规'}
                            color={item.hasConflict ? 'error' : item.action === 'Migrate' ? 'primary' : 'success'}
                            variant="outlined"
                            sx={{ height: 20, fontSize: '0.68rem' }}
                          />
                        </Stack>
                        {item.conflict && (
                          <Typography variant="caption" color="error.main">{item.conflict}</Typography>
                        )}
                        {(item.autoMergedAssets ?? 0) > 0 && (
                          <Typography variant="caption" color="info.main">自动合并 {item.autoMergedAssets} 项重复旁路文件</Typography>
                        )}
                        {item.sampleMoves.map(m => (
                          <Typography key={m} variant="caption" color="text.secondary" noWrap title={m}>
                            {m}
                          </Typography>
                        ))}
                      </Stack>
                    </Box>
                  ))}
                </Paper>
              )}
            </Stack>
          )}
        </Stack>
      </DialogContent>

      <DialogActions sx={{ px: 2.5, py: 1.5 }}>
        {alreadyCompliantOnly ? (
          <Button variant="contained" onClick={onClose}>完成</Button>
        ) : (
          <>
            <Button onClick={onClose} disabled={executing}>稍后整理</Button>
            <Button
              variant="contained"
              startIcon={executing ? <CircularProgress size={14} color="inherit"/> : <FolderCopyRoundedIcon/>}
              disabled={!preview || previewing || executing || (preview.conflictMovies > 0 && !skipConflicts)}
              onClick={() => void runExecute()}
            >
              {executing ? '启动中…' : '开始整理'}
            </Button>
          </>
        )}
      </DialogActions>
    </Dialog>
  )
}
