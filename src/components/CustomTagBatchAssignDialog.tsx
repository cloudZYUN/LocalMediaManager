import CheckBoxOutlineBlankRoundedIcon from '@mui/icons-material/CheckBoxOutlineBlankRounded'
import CheckBoxRoundedIcon from '@mui/icons-material/CheckBoxRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import LocalOfferRoundedIcon from '@mui/icons-material/LocalOfferRounded'
import MovieRoundedIcon from '@mui/icons-material/MovieRounded'
import SearchRoundedIcon from '@mui/icons-material/SearchRounded'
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
  FormControlLabel,
  IconButton,
  InputAdornment,
  MenuItem,
  Pagination,
  Stack,
  Switch,
  TextField,
  Typography,
} from '@mui/material'
import { alpha, useTheme } from '@mui/material/styles'
import { useCallback, useEffect, useMemo, useState } from 'react'
import { SmartImage } from '@/components/SmartImage'
import { bridge, invalidateBridgeCache } from '@/services/bridge'
import { showToast } from '@/services/toast'
import type { MediaItem, MediaLibrary } from '@/types/media'

export interface CustomTagBatchAssignTarget {
  id: number
  name: string
  movieCount?: number
}

interface CustomTagBatchAssignDialogProps {
  open: boolean
  tag: CustomTagBatchAssignTarget | null
  initialLibraryId?: number
  onClose: () => void
  onAssigned?: (addedCount: number) => void
}

const pageSize = 24

export function CustomTagBatchAssignDialog({
  open,
  tag,
  initialLibraryId = 0,
  onClose,
  onAssigned,
}: CustomTagBatchAssignDialogProps) {
  const theme = useTheme()
  const [libraries, setLibraries] = useState<MediaLibrary[]>([])
  const [libraryId, setLibraryId] = useState<number>(initialLibraryId)
  const [input, setInput] = useState('')
  const [query, setQuery] = useState('')
  const [onlyUnassigned, setOnlyUnassigned] = useState(false)
  const [page, setPage] = useState(1)
  const [items, setItems] = useState<MediaItem[]>([])
  const [total, setTotal] = useState(0)
  const [existingMovieIds, setExistingMovieIds] = useState<Set<number>>(() => new Set())
  const [selectedIds, setSelectedIds] = useState<Set<number>>(() => new Set())
  const [loading, setLoading] = useState(false)
  const [loadingExisting, setLoadingExisting] = useState(false)
  const [submitting, setSubmitting] = useState(false)
  const [error, setError] = useState('')

  useEffect(() => {
    if (!open || !tag) return
    setLibraryId(initialLibraryId)
    setInput('')
    setQuery('')
    setOnlyUnassigned(false)
    setPage(1)
    setSelectedIds(new Set())
    setError('')
    setLoadingExisting(true)
    let active = true
    Promise.all([
      bridge.tagMovieIds(tag.id),
      bridge.libraries().catch(() => [] as MediaLibrary[]),
    ])
      .then(([tagMovies, libs]) => {
        if (!active) return
        setExistingMovieIds(new Set(tagMovies.movieIds ?? []))
        setLibraries(libs)
      })
      .catch((reason: Error) => {
        if (active) setError(reason.message || '读取标签已关联影片失败。')
      })
      .finally(() => {
        if (active) setLoadingExisting(false)
      })
    return () => { active = false }
  }, [initialLibraryId, open, tag])

  useEffect(() => {
    if (!open) return
    const timer = window.setTimeout(() => {
      setPage(1)
      setQuery(input.trim())
    }, 240)
    return () => window.clearTimeout(timer)
  }, [input, open])

  const loadMovies = useCallback((signal?: AbortSignal) => {
    if (!open || !tag) return
    setLoading(true)
    setError('')
    bridge.advancedSearch({
      query,
      libraryId: libraryId > 0 ? libraryId : undefined,
      sort: 'newest',
      limit: pageSize,
      offset: (page - 1) * pageSize,
      collapseFolders: false,
    }, signal)
      .then((res) => {
        if (signal?.aborted) return
        setItems(res.items ?? [])
        setTotal(res.total ?? 0)
      })
      .catch((reason: Error) => {
        if (signal?.aborted) return
        setError(reason.message || '加载影片列表失败。')
      })
      .finally(() => {
        if (!signal?.aborted) setLoading(false)
      })
  }, [libraryId, open, page, query, tag])

  useEffect(() => {
    if (!open || !tag) return
    const controller = new AbortController()
    loadMovies(controller.signal)
    return () => controller.abort()
  }, [loadMovies, open, tag])

  const visibleItems = useMemo(
    () => (onlyUnassigned ? items.filter((item) => !existingMovieIds.has(item.dataId)) : items),
    [existingMovieIds, items, onlyUnassigned],
  )

  const selectableOnPage = useMemo(
    () => visibleItems.filter((item) => !existingMovieIds.has(item.dataId)),
    [existingMovieIds, visibleItems],
  )

  const allPageSelected = selectableOnPage.length > 0
    && selectableOnPage.every((item) => selectedIds.has(item.dataId))

  const toggleMovie = (movieId: number) => {
    if (existingMovieIds.has(movieId) || submitting) return
    setSelectedIds((current) => {
      const next = new Set(current)
      if (next.has(movieId)) next.delete(movieId)
      else next.add(movieId)
      return next
    })
  }

  const toggleSelectPage = () => {
    if (selectableOnPage.length === 0 || submitting) return
    setSelectedIds((current) => {
      const next = new Set(current)
      if (allPageSelected) {
        for (const item of selectableOnPage) next.delete(item.dataId)
      } else {
        for (const item of selectableOnPage) next.add(item.dataId)
      }
      return next
    })
  }

  const handleConfirm = async () => {
    if (!tag || selectedIds.size === 0 || submitting) return
    const movieIds = Array.from(selectedIds)
    setSubmitting(true)
    setError('')
    try {
      const result = await bridge.updateBatchTags(movieIds, [tag.id], [])
      invalidateBridgeCache('/api/tags/groups')
      invalidateBridgeCache('/api/entities')
      invalidateBridgeCache('/api/search/advanced')
      showToast({
        message: result.message || `已为「${tag.name}」添加 ${movieIds.length} 部影片。`,
        severity: 'success',
      })
      onAssigned?.(movieIds.length)
      onClose()
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '批量添加影片失败。')
    } finally {
      setSubmitting(false)
    }
  }

  const totalPages = Math.max(1, Math.ceil(total / pageSize))

  return (
    <Dialog
      open={open && Boolean(tag)}
      onClose={() => { if (!submitting) onClose() }}
      fullWidth
      maxWidth="md"
    >
      <DialogTitle sx={{ pb: 1 }}>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', minWidth: 0 }}>
            <LocalOfferRoundedIcon color="primary" fontSize="small"/>
            <Typography variant="h6" noWrap sx={{ fontWeight: 700, fontSize: '1.05rem' }}>
              为标签「{tag?.name ?? ''}」批量添加影片
            </Typography>
            <Chip
              size="small"
              variant="outlined"
              label={loadingExisting ? '统计中…' : `当前已关联 ${existingMovieIds.size} 部`}
            />
          </Stack>
          <IconButton size="small" aria-label="关闭弹窗" disabled={submitting} onClick={onClose}>
            <CloseRoundedIcon fontSize="small"/>
          </IconButton>
        </Stack>
      </DialogTitle>

      <DialogContent dividers sx={{ display: 'flex', flexDirection: 'column', gap: 1.5, pt: 1.5 }}>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' } }}>
          <TextField
            size="small"
            fullWidth
            value={input}
            onChange={(event) => setInput(event.target.value)}
            placeholder="搜索番号、片名、演员或已有标签…"
            slotProps={{
              input: {
                startAdornment: (
                  <InputAdornment position="start">
                    <SearchRoundedIcon fontSize="small" color="action"/>
                  </InputAdornment>
                ),
                endAdornment: input ? (
                  <InputAdornment position="end">
                    <IconButton size="small" aria-label="清空搜索" onClick={() => setInput('')}>
                      <CloseRoundedIcon fontSize="small"/>
                    </IconButton>
                  </InputAdornment>
                ) : undefined,
              },
            }}
          />
          {libraries.length > 0 && (
            <TextField
              select
              size="small"
              label="媒体库"
              value={libraryId}
              onChange={(event) => {
                setLibraryId(Number(event.target.value))
                setPage(1)
              }}
              sx={{ minWidth: { sm: 165 }, flexShrink: 0 }}
            >
              <MenuItem value={0}>全部媒体库</MenuItem>
              {libraries.map((lib) => (
                <MenuItem key={lib.id} value={lib.id}>{lib.name}</MenuItem>
              ))}
            </TextField>
          )}
        </Stack>

        <Stack
          direction="row"
          spacing={1}
          useFlexGap
          sx={{ flexWrap: 'wrap', alignItems: 'center', justifyContent: 'space-between' }}
        >
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
            <Button
              size="small"
              variant="outlined"
              disabled={selectableOnPage.length === 0 || submitting}
              startIcon={allPageSelected ? <CheckBoxRoundedIcon fontSize="small"/> : <CheckBoxOutlineBlankRoundedIcon fontSize="small"/>}
              onClick={toggleSelectPage}
            >
              {allPageSelected ? '取消全选本页' : `全选本页未关联 (${selectableOnPage.length})`}
            </Button>
            {selectedIds.size > 0 && (
              <Button
                size="small"
                color="inherit"
                disabled={submitting}
                onClick={() => setSelectedIds(new Set())}
              >
                清空已选 ({selectedIds.size})
              </Button>
            )}
          </Stack>
          <FormControlLabel
            sx={{ m: 0 }}
            control={
              <Switch
                size="small"
                checked={onlyUnassigned}
                onChange={(event) => setOnlyUnassigned(event.target.checked)}
              />
            }
            label={<Typography variant="caption" color="text.secondary">仅看未关联（跨搜索保留已选）</Typography>}
          />
        </Stack>

        {error && <Alert severity="error" onClose={() => setError('')}>{error}</Alert>}

        <Box
          sx={{
            minHeight: 280,
            maxHeight: 420,
            overflowY: 'auto',
            border: 1,
            borderColor: 'divider',
            borderRadius: 1.75,
            p: 0.75,
            display: 'flex',
            flexDirection: 'column',
            gap: 0.65,
          }}
        >
          {loading ? (
            <Stack spacing={1} sx={{ alignItems: 'center', justifyContent: 'center', flex: 1, py: 6 }}>
              <CircularProgress size={26}/>
              <Typography variant="body2" color="text.secondary">正在加载影片…</Typography>
            </Stack>
          ) : visibleItems.length === 0 ? (
            <Stack spacing={0.75} sx={{ alignItems: 'center', justifyContent: 'center', flex: 1, py: 6 }}>
              <MovieRoundedIcon color="disabled" sx={{ fontSize: 32 }}/>
              <Typography variant="body2" color="text.secondary">
                {onlyUnassigned && items.length > 0
                  ? '本页影片均已关联该标签，可翻页或换关键词继续搜索。'
                  : '未找到匹配的影片。'}
              </Typography>
            </Stack>
          ) : (
            visibleItems.map((item) => {
              const alreadyAssigned = existingMovieIds.has(item.dataId)
              const checked = selectedIds.has(item.dataId)
              return (
                <Box
                  key={item.dataId}
                  onClick={() => toggleMovie(item.dataId)}
                  sx={{
                    display: 'flex',
                    alignItems: 'center',
                    gap: 1.25,
                    px: 1,
                    py: 0.75,
                    borderRadius: 1.25,
                    border: 1,
                    borderColor: checked ? 'primary.main' : 'transparent',
                    bgcolor: checked
                      ? alpha(theme.palette.primary.main, 0.08)
                      : alreadyAssigned
                        ? alpha(theme.palette.action.disabledBackground, 0.35)
                        : 'transparent',
                    opacity: alreadyAssigned ? 0.65 : 1,
                    cursor: alreadyAssigned ? 'default' : 'pointer',
                    transition: 'background-color .14s, border-color .14s',
                    '&:hover': alreadyAssigned ? undefined : {
                      bgcolor: checked ? alpha(theme.palette.primary.main, 0.12) : 'action.hover',
                    },
                  }}
                >
                  <Checkbox
                    size="small"
                    checked={alreadyAssigned || checked}
                    disabled={alreadyAssigned || submitting}
                    sx={{ p: 0.25 }}
                    onClick={(event) => event.stopPropagation()}
                    onChange={() => toggleMovie(item.dataId)}
                  />
                  <Box
                    sx={{
                      width: 60,
                      height: 40,
                      borderRadius: 1,
                      overflow: 'hidden',
                      flexShrink: 0,
                      bgcolor: 'action.hover',
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'center',
                    }}
                  >
                    {item.coverUrl ? (
                      <SmartImage src={item.coverUrl} alt={item.title || item.code} position="50% 50%"/>
                    ) : (
                      <MovieRoundedIcon fontSize="small" color="disabled"/>
                    )}
                  </Box>
                  <Box sx={{ flex: 1, minWidth: 0 }}>
                    <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', minWidth: 0 }}>
                      {item.code && (
                        <Typography variant="caption" sx={{ fontWeight: 700, color: 'primary.main', flexShrink: 0 }}>
                          {item.code}
                        </Typography>
                      )}
                      <Typography variant="body2" noWrap sx={{ fontWeight: 600, minWidth: 0 }}>
                        {item.title || item.code || `影片 #${item.dataId}`}
                      </Typography>
                    </Stack>
                    <Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>
                      {[
                        item.releaseDate?.slice(0, 10),
                        item.path ? item.path.split(/[\\/]/).slice(-2).join('/') : '',
                      ].filter(Boolean).join(' · ') || '暂无发行日期或路径信息'}
                    </Typography>
                  </Box>
                  {alreadyAssigned && (
                    <Chip size="small" label="已关联" variant="outlined" sx={{ flexShrink: 0 }}/>
                  )}
                </Box>
              )
            })
          )}
        </Box>

        {totalPages > 1 && (
          <Stack direction="row" sx={{ justifyContent: 'space-between', alignItems: 'center' }}>
            <Typography variant="caption" color="text.secondary">
              共匹配 {total} 部影片，第 {page} / {totalPages} 页
            </Typography>
            <Pagination
              size="small"
              count={totalPages}
              page={page}
              disabled={loading}
              onChange={(_, nextPage) => setPage(nextPage)}
            />
          </Stack>
        )}
      </DialogContent>

      <DialogActions sx={{ px: 2.5, py: 1.5, justifyContent: 'space-between' }}>
        <Typography variant="body2" color={selectedIds.size > 0 ? 'primary.main' : 'text.secondary'} sx={{ fontWeight: 600 }}>
          {selectedIds.size > 0 ? `已选 ${selectedIds.size} 部待添加影片` : '请勾选要添加的影片'}
        </Typography>
        <Stack direction="row" spacing={1}>
          <Button disabled={submitting} onClick={onClose}>取消</Button>
          <Button
            variant="contained"
            disabled={selectedIds.size === 0 || submitting}
            onClick={() => void handleConfirm()}
          >
            {submitting ? '正在添加…' : `确认添加 (${selectedIds.size})`}
          </Button>
        </Stack>
      </DialogActions>
    </Dialog>
  )
}
