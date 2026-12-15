import TranslateRoundedIcon from '@mui/icons-material/TranslateRounded'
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
  LinearProgress,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Typography,
} from '@mui/material'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { bridge, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { showToast } from '@/services/toast'
import type { MediaLibrary } from '@/types/media'
import type {
  AiBatchTranslateLatestState,
  AiBatchTranslateTaskResult,
  AiBatchTranslateTaskSnapshot,
  AiUntranslatedMovieCandidate,
} from '@/types/settings'

interface AiBatchTranslateDialogProps {
  open: boolean
  configured: boolean
  onClose: () => void
  onCompleted?: () => void
}

export function AiBatchTranslateDialog({ open, configured, onClose, onCompleted }: AiBatchTranslateDialogProps) {
  const [libraries, setLibraries] = useState<MediaLibrary[]>([])
  const [libraryId, setLibraryId] = useState<string>('all')
  const [query, setQuery] = useState('')
  const [appliedQuery, setAppliedQuery] = useState('')

  const [movieItems, setMovieItems] = useState<AiUntranslatedMovieCandidate[]>([])
  const [movieTotal, setMovieTotal] = useState(0)
  const [selectedMovieIds, setSelectedMovieIds] = useState<Set<number>>(new Set())

  const [translateTitle, setTranslateTitle] = useState(true)
  const [translateDescription, setTranslateDescription] = useState(true)

  const [loading, setLoading] = useState(false)
  const [starting, setStarting] = useState(false)
  const [activeTask, setActiveTask] = useState<AiBatchTranslateTaskSnapshot | null>(null)
  const [lastFinishedTask, setLastFinishedTask] = useState<AiBatchTranslateTaskSnapshot | null>(null)
  const [taskResult, setTaskResult] = useState<AiBatchTranslateTaskResult | null>(null)
  const [error, setError] = useState('')
  const loadSeqRef = useRef(0)
  const prevActiveIdRef = useRef<number | null>(null)

  const running = Boolean(activeTask)

  const loadCandidates = useCallback(async (libValue: string, queryText: string) => {
    const seq = ++loadSeqRef.current
    setLoading(true)
    setError('')
    try {
      const parsedLib = libValue === 'all' ? undefined : Number(libValue)
      const trimmed = queryText.trim() || undefined
      const movieRes = await bridge.aiTranslateCandidates({
        libraryId: parsedLib && Number.isFinite(parsedLib) ? parsedLib : undefined,
        query: trimmed,
        limit: 100,
        offset: 0,
      })
      if (seq !== loadSeqRef.current) return
      setAppliedQuery(queryText.trim())
      setMovieItems(movieRes.items)
      setMovieTotal(movieRes.total)
      setSelectedMovieIds(new Set())
    } catch (reason) {
      if (seq !== loadSeqRef.current) return
      setError(reason instanceof Error ? reason.message : '加载待翻译候选列表失败。')
    } finally {
      if (seq === loadSeqRef.current) setLoading(false)
    }
  }, [])

  const applyLatestState = useCallback((state: AiBatchTranslateLatestState) => {
    const wasRunningId = prevActiveIdRef.current
    const nextActive = state.activeTask ?? null
    prevActiveIdRef.current = nextActive?.id ?? null

    setActiveTask(nextActive)
    setLastFinishedTask(state.latestFinishedTask ?? null)
    setTaskResult(state.result ?? null)

    if (!nextActive && state.latestFinishedTask?.status === 'Failed' && state.latestFinishedTask.errorMessage) {
      setError(state.latestFinishedTask.errorMessage)
    }

    if (wasRunningId !== null && !nextActive) {
      window.dispatchEvent(new CustomEvent(LMM_DATA_CHANGED_EVENT))
      onCompleted?.()
      if (state.latestFinishedTask?.status === 'Completed') {
        showToast({ message: state.latestFinishedTask.summary || 'AI 一键翻译已完成。', severity: 'success' })
        void loadCandidates(libraryId, query)
      } else if (state.latestFinishedTask?.status === 'Cancelled') {
        showToast({ message: 'AI 一键翻译已取消，已译内容已保留。', severity: 'info' })
        void loadCandidates(libraryId, query)
      }
    }
  }, [libraryId, loadCandidates, onCompleted, query])

  const pollLatest = useCallback(async (signal?: AbortSignal) => {
    try {
      const state = await bridge.getLatestAiBatchTranslate(signal)
      applyLatestState(state)
    } catch {
      // Ignore transient poll errors while dialog is open.
    }
  }, [applyLatestState])

  useEffect(() => {
    if (!open) return
    setError('')
    bridge.libraries()
      .then((libs) => {
        const standardLibs = libs.filter(lib => lib.enabled && (lib.libraryType ?? 'Standard') === 'Standard')
        setLibraries(standardLibs)
        setLibraryId(prev => (prev === 'all' || standardLibs.some(l => String(l.id) === prev)) ? prev : 'all')
      })
      .catch(() => {})
    void loadCandidates(libraryId, query)
    void pollLatest()
  }, [open]) // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    if (!open || !running) return
    const controller = new AbortController()
    const timer = window.setInterval(() => {
      void pollLatest(controller.signal)
    }, 1500)
    return () => {
      controller.abort()
      window.clearInterval(timer)
    }
  }, [open, pollLatest, running])

  const allMoviesSelected = useMemo(
    () => movieItems.length > 0 && movieItems.every(item => selectedMovieIds.has(item.movieId)),
    [movieItems, selectedMovieIds],
  )

  const toggleAllMovies = () => {
    setSelectedMovieIds(allMoviesSelected ? new Set() : new Set(movieItems.map(i => i.movieId)))
  }

  const toggleOneMovie = (movieId: number) => {
    setSelectedMovieIds((prev) => {
      const next = new Set(prev)
      if (next.has(movieId)) next.delete(movieId)
      else next.add(movieId)
      return next
    })
  }

  const anyTargetChecked = translateTitle || translateDescription
  const effectiveSelectedMovieIds = useMemo(
    () => anyTargetChecked ? movieItems.filter(i => selectedMovieIds.has(i.movieId)).map(i => i.movieId) : [],
    [anyTargetChecked, movieItems, selectedMovieIds],
  )
  const allScopeEstimate = anyTargetChecked ? movieTotal : 0
  const selectedScopeCount = effectiveSelectedMovieIds.length
  const selectedScopeLabel = selectedScopeCount === 0
    ? '仅翻译已勾选 (0)'
    : `仅翻译已勾选 (${selectedScopeCount} 部影片)`

  const startTranslate = async (scope: 'all' | 'selected') => {
    if (running || starting || !anyTargetChecked) return
    if (scope === 'selected' && selectedScopeCount === 0) return
    if (scope === 'all' && allScopeEstimate === 0) return

    setStarting(true)
    setError('')
    try {
      const parsedLib = libraryId === 'all' ? undefined : Number(libraryId)
      const started = await bridge.startAiBatchTranslate({
        scope,
        libraryId: parsedLib && Number.isFinite(parsedLib) ? parsedLib : undefined,
        query: appliedQuery || undefined,
        movieIds: scope === 'selected' && effectiveSelectedMovieIds.length > 0 ? effectiveSelectedMovieIds : undefined,
        translateTitle,
        translateDescription,
        translateActorName: false,
        translateActorDescription: false,
      })
      prevActiveIdRef.current = started.id
      setActiveTask(started)
      if (started.alreadyRunning) {
        showToast({ message: '已有 AI 一键翻译任务在后台运行，已自动接管进度展示。', severity: 'info' })
      } else {
        showToast({ message: started.summary || '已启动后台 AI 一键翻译任务，关闭弹窗也会继续执行。', severity: 'info' })
      }
      void pollLatest()
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '启动 AI 翻译任务失败。')
    } finally {
      setStarting(false)
    }
  }

  const cancelTask = async () => {
    if (!activeTask) return
    try {
      await bridge.cancelTask(activeTask.id)
      showToast({ message: '已请求取消 AI 一键翻译任务，已完成条目将保留。', severity: 'info' })
      void pollLatest()
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '取消任务失败。')
    }
  }

  const progressPct = activeTask && activeTask.progressTotal > 0
    ? Math.min(100, Math.round((activeTask.progressCurrent / activeTask.progressTotal) * 100))
    : 0

  return (
    <Dialog open={open} onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 1, flexWrap: 'wrap' }}>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
          <TranslateRoundedIcon color="primary"/>
          <span>AI 一键翻译（影片标题与简介）</span>
        </Stack>
        <Typography variant="caption" color="text.secondary">
          纯简体中文翻译 · 自动保留原片名 · 后台持久执行
        </Typography>
      </DialogTitle>

      <DialogContent dividers>
        <Stack spacing={1.5}>
          {!configured && (
            <Alert severity="warning">AI 服务尚未完成配置，请先在右上角「配置 AI 服务」中填写接口与模型后再发起翻译。</Alert>
          )}
          {error && <Alert severity="error">{error}</Alert>}

          {/* Translation Target Checkboxes */}
          <Paper variant="outlined" sx={{ px: 1.5, py: 1, borderRadius: 1.5 }}>
            <Stack direction="row" spacing={1.5} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
              <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>翻译目标：</Typography>
              <FormControlLabel
                control={<Checkbox size="small" checked={translateTitle} disabled={running} onChange={e => setTranslateTitle(e.target.checked)}/>}
                label={<Typography variant="body2">影片标题</Typography>}
                sx={{ m: 0 }}
              />
              <FormControlLabel
                control={<Checkbox size="small" checked={translateDescription} disabled={running} onChange={e => setTranslateDescription(e.target.checked)}/>}
                label={<Typography variant="body2">影片简介</Typography>}
                sx={{ m: 0 }}
              />
            </Stack>
          </Paper>

          {/* Active Background Task Progress */}
          {activeTask && (
            <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 1.5, bgcolor: 'action.hover' }}>
              <Stack spacing={0.75}>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                    <CircularProgress size={14}/>
                    <Typography variant="body2" sx={{ fontWeight: 700 }}>
                      {activeTask.summary || '正在后台执行 AI 翻译…'}
                    </Typography>
                  </Stack>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                    <Typography variant="caption" color="text.secondary">
                      {activeTask.progressCurrent} / {activeTask.progressTotal} ({progressPct}%)
                    </Typography>
                    <Button size="small" color="warning" variant="outlined" onClick={() => void cancelTask()}>
                      取消任务
                    </Button>
                  </Stack>
                </Stack>
                <LinearProgress variant={activeTask.progressTotal > 0 ? 'determinate' : 'indeterminate'} value={progressPct}/>
                <Typography variant="caption" color="text.secondary">
                  任务运行在服务端后台，您可以随时关闭此弹窗并在「任务中心」或重新打开本弹窗查看实时进度。
                </Typography>
              </Stack>
            </Paper>
          )}

          {/* Filter & Search Bar */}
          <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' } }}>
            <TextField
              select
              size="small"
              label="标准媒体库"
              value={libraryId}
              disabled={running}
              onChange={(event) => {
                const next = event.target.value
                setLibraryId(next)
                void loadCandidates(next, query)
              }}
              sx={{ minWidth: 180 }}
            >
              <MenuItem value="all">全部标准媒体库</MenuItem>
              {libraries.map(lib => (
                <MenuItem key={lib.id} value={String(lib.id)}>{lib.name}</MenuItem>
              ))}
            </TextField>

            <TextField
              size="small"
              fullWidth
              label="关键词筛选"
              placeholder="按番号或片名筛选待翻译影片…"
              value={query}
              disabled={running}
              onChange={event => setQuery(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === 'Enter') void loadCandidates(libraryId, query)
              }}
            />

            <Button
              size="small"
              variant="outlined"
              disabled={loading || running}
              onClick={() => void loadCandidates(libraryId, query)}
              sx={{ flexShrink: 0, whiteSpace: 'nowrap' }}
            >
              刷新候选
            </Button>
          </Stack>

          {/* Header Bar */}
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', borderBottom: 1, borderColor: 'divider', pb: 0.75 }}>
            <Typography variant="subtitle2" sx={{ fontWeight: 700, color: 'primary.main' }}>
              待译影片 ({movieTotal})
            </Typography>
            <FormControlLabel
              control={<Checkbox size="small" checked={allMoviesSelected} indeterminate={selectedMovieIds.size > 0 && !allMoviesSelected} disabled={running || movieItems.length === 0} onChange={toggleAllMovies}/>}
              label={<Typography variant="caption" sx={{ fontWeight: 700 }}>勾选本页 ({selectedMovieIds.size}/{movieItems.length})</Typography>}
              sx={{ mr: 0.5 }}
            />
          </Stack>

          {/* Candidate List */}
          <Paper variant="outlined" sx={{ maxHeight: 260, overflowY: 'auto', borderRadius: 1.5 }}>
            {loading ? (
              <Stack direction="row" spacing={1} sx={{ py: 4, alignItems: 'center', justifyContent: 'center' }}>
                <CircularProgress size={18}/>
                <Typography variant="body2" color="text.secondary">正在扫描需要翻译的影片…</Typography>
              </Stack>
            ) : movieItems.length === 0 ? (
              <Box sx={{ py: 4, px: 2, textAlign: 'center' }}>
                <Typography variant="body2" color="text.secondary">当前筛选条件下没有检测到待翻译的外语影片标题或简介。</Typography>
              </Box>
            ) : (
              movieItems.map((item, idx) => (
                <Box key={item.movieId}>
                  {idx > 0 && <Divider/>}
                  <Stack
                    direction="row"
                    spacing={1}
                    onClick={() => !running && toggleOneMovie(item.movieId)}
                    sx={{
                      px: 1.5,
                      py: 0.85,
                      alignItems: 'flex-start',
                      cursor: running ? 'default' : 'pointer',
                      '&:hover': running ? undefined : { bgcolor: 'action.hover' },
                    }}
                  >
                    <Checkbox
                      size="small"
                      checked={selectedMovieIds.has(item.movieId)}
                      disabled={running}
                      onClick={e => e.stopPropagation()}
                      onChange={() => !running && toggleOneMovie(item.movieId)}
                      sx={{ p: 0.25, mt: 0.2 }}
                    />
                    <Stack spacing={0.25} sx={{ minWidth: 0, flex: 1 }}>
                      <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                        <Typography variant="caption" sx={{ fontFamily: 'monospace', fontWeight: 700, color: 'primary.main' }}>
                          {item.code || `#${item.movieId}`}
                        </Typography>
                        {item.titleNeedsTranslation && <Chip size="small" label="标题" color="info" variant="outlined" sx={{ height: 18, fontSize: '0.68rem' }}/>}
                        {item.descriptionNeedsTranslation && <Chip size="small" label="简介" color="secondary" variant="outlined" sx={{ height: 18, fontSize: '0.68rem' }}/>}
                        {item.libraryName && <Typography variant="caption" color="text.secondary">· {item.libraryName}</Typography>}
                      </Stack>
                      <Typography variant="body2" noWrap title={item.title}>{item.title || '（无标题）'}</Typography>
                      {item.descriptionPreview && (
                        <Typography variant="caption" color="text.secondary" noWrap title={item.descriptionPreview}>{item.descriptionPreview}</Typography>
                      )}
                    </Stack>
                  </Stack>
                </Box>
              ))
            )}
          </Paper>

          {/* Latest / Live Execution Results */}
          {taskResult && (taskResult.recentMovieResults.length > 0 || lastFinishedTask?.summary) && (
            <Paper variant="outlined" sx={{ maxHeight: 170, overflowY: 'auto', p: 1.25, borderRadius: 1.5, bgcolor: 'background.default' }}>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', mb: 0.5, flexWrap: 'wrap' }}>
                <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>
                  {running ? '实时翻译结果' : '最近一次翻译结果'}
                  {taskResult.model ? ` · ${taskResult.model}` : ''}
                </Typography>
                <Typography variant="caption" color="text.secondary">
                  影片已译 {taskResult.translatedMovies}/{taskResult.totalMovies} · {(taskResult.elapsedMs / 1000).toFixed(1)}s
                </Typography>
              </Stack>
              <Stack spacing={0.4}>
                {taskResult.recentMovieResults.slice(-15).reverse().map((r) => (
                  <Stack key={`m-${r.movieId}`} direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                    <Typography variant="caption" sx={{ fontFamily: 'monospace', fontWeight: 700, flexShrink: 0 }}>
                      {r.code || `#${r.movieId}`}
                    </Typography>
                    <Typography variant="caption" color={r.changed ? 'success.main' : 'text.secondary'} noWrap sx={{ flex: 1, textAlign: 'right' }}>
                      {r.newTitle ? `${r.newTitle} · ` : ''}{r.message}
                    </Typography>
                  </Stack>
                ))}
              </Stack>
            </Paper>
          )}
        </Stack>
      </DialogContent>

      <DialogActions sx={{ px: 2, py: 1.25, flexWrap: 'wrap', gap: 1 }}>
        <Button onClick={onClose}>
          {running ? '后台运行（关闭弹窗）' : '关闭'}
        </Button>
        <Button
          variant="outlined"
          disabled={!configured || running || starting || !anyTargetChecked || selectedScopeCount === 0}
          onClick={() => void startTranslate('selected')}
        >
          {selectedScopeLabel}
        </Button>
        <Button
          variant="contained"
          startIcon={running || starting ? <CircularProgress size={14} color="inherit"/> : <TranslateRoundedIcon/>}
          disabled={!configured || running || starting || !anyTargetChecked || allScopeEstimate === 0}
          onClick={() => void startTranslate('all')}
        >
          {running
            ? `翻译进行中 (${activeTask?.progressCurrent ?? 0}/${activeTask?.progressTotal ?? 0})`
            : `一键翻译全部 (${allScopeEstimate})`}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
