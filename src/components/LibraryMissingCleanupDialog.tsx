import { Alert, Box, Button, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle, Stack, Typography } from '@mui/material'
import { useEffect, useState } from 'react'
import { bridge } from '@/services/bridge'
import type { LibraryMissingCleanupPreview } from '@/types/media'

export function LibraryMissingCleanupDialog({
  open,
  library,
  onClose,
  onCompleted,
}: {
  open: boolean
  library?: { id: number; name: string }
  onClose: () => void
  onCompleted: (result: { removedFiles: number; removedMovies: number; message: string }) => void
}) {
  const [preview, setPreview] = useState<LibraryMissingCleanupPreview>()
  const [loading, setLoading] = useState(false)
  const [executing, setExecuting] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    if (!open || !library) {
      setPreview(undefined)
      setError('')
      setLoading(false)
      setExecuting(false)
      return
    }
    let active = true
    setLoading(true)
    setError('')
    void bridge.previewLibraryMissingCleanup(library.id)
      .then(result => { if (active) setPreview(result) })
      .catch((reason: Error) => { if (active) setError(reason.message) })
      .finally(() => { if (active) setLoading(false) })
    return () => { active = false }
  }, [open, library?.id])

  const execute = async () => {
    if (!library || !preview || executing || preview.missingFileCount === 0) return
    setExecuting(true)
    setError('')
    try {
      const result = await bridge.cleanupLibraryMissing(library.id, preview.confirmationToken)
      onCompleted({ removedFiles: result.removedFiles, removedMovies: result.removedMovies, message: result.message })
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '清理缺失记录失败。')
    } finally {
      setExecuting(false)
    }
  }

  return <Dialog open={open} onClose={executing ? undefined : onClose} fullWidth maxWidth="sm">
    <DialogTitle>清理缺失记录</DialogTitle>
    <DialogContent dividers>
      {loading && <Stack direction="row" spacing={1} sx={{ alignItems: 'center', py: 2 }}><CircularProgress size={20}/><Typography variant="body2">正在统计本库缺失记录…</Typography></Stack>}
      {error && <Alert severity="error">{error}</Alert>}
      {preview && !loading && <>
        <Typography variant="body2" sx={{ mb: 1.25 }}>
          媒体库「{preview.name}」当前有 <Box component="span" sx={{ fontWeight: 800, color: 'warning.main' }}>{preview.missingFileCount}</Box> 条失效文件关联，涉及 <Box component="span" sx={{ fontWeight: 800 }}>{preview.affectedMovies}</Box> 部影片。
        </Typography>
        <Typography variant="body2" sx={{ mb: 1.25 }}>
          其中 <Box component="span" sx={{ fontWeight: 800, color: 'error.main' }}>{preview.orphanMovies}</Box> 部影片已无任何可用副本；确认后将只清理这些影片的数据库记录。
        </Typography>
        <Alert severity="warning" sx={{ mb: 1.25 }}>
          仅清理数据库记录，不会删除硬盘或网盘上的任何源文件。仍有可用副本的影片会保留全部元数据、评分、收藏和标签。
        </Alert>
        <Stack spacing={0.75}>{preview.warnings.map((warning, index) => <Typography key={index} variant="caption" color="text.secondary">• {warning}</Typography>)}</Stack>
      </>}
    </DialogContent>
    <DialogActions>
      <Button onClick={onClose} disabled={executing}>取消</Button>
      <Button color="error" variant="contained" onClick={() => void execute()} disabled={loading || executing || !preview || preview.missingFileCount === 0}>
        {executing ? '清理中…' : `确认清理 ${preview?.missingFileCount ?? 0} 条缺失记录`}
      </Button>
    </DialogActions>
  </Dialog>
}
