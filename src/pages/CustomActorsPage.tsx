import AddRoundedIcon from '@mui/icons-material/AddRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import EditRoundedIcon from '@mui/icons-material/EditRounded'
import FolderOutlinedIcon from '@mui/icons-material/FolderOutlined'
import GroupsRoundedIcon from '@mui/icons-material/GroupsRounded'
import LinkRoundedIcon from '@mui/icons-material/LinkRounded'
import StarBorderRoundedIcon from '@mui/icons-material/StarBorderRounded'
import StarRoundedIcon from '@mui/icons-material/StarRounded'
import UndoRoundedIcon from '@mui/icons-material/UndoRounded'
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  Card,
  CardActionArea,
  Checkbox,
  Chip,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogContentText,
  DialogTitle,
  FormControlLabel,
  IconButton,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Tooltip,
  Typography,
} from '@mui/material'
import { forwardRef, useCallback, useEffect, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router'
import { appConfirm } from '@/components/AppConfirmDialog'
import { EmptyState } from '@/components/ProductComponents'
import { ResourceAvatar } from '@/components/ResourceAvatar'
import { UnifiedSearchField } from '@/components/UnifiedSearchField'
import { WorkspacePage, refreshAction } from '@/components/workspace/Workspace'
import { bridge, isUserStateOrPlaybackPath, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { actorAvatarUrl, prefetchActorImageTickets } from '@/services/imageResources'
import { showToast } from '@/services/toast'
import { getMainScrollTop, scrollMainTo } from '@/utils/mainScroll'
import type { CustomActorOption, LibraryFolderOption } from '@/types/media'

const CUSTOM_ACTORS_BROWSE_KEY = 'lmm:custom-actors-browse-state'
type CustomActorsBrowseState = { input?: string; query?: string; sort?: 'count' | 'name'; scrollY?: number; restoreScroll?: boolean }
const readCustomActorsBrowseState = (): CustomActorsBrowseState => {
  try { return JSON.parse(window.sessionStorage.getItem(CUSTOM_ACTORS_BROWSE_KEY) ?? '{}') as CustomActorsBrowseState }
  catch { return {} }
}

const readable = (value: string) => value && !value.includes('\uFFFD') ? value : '名称待修复'
const normalizeActorKey = (value: string) => value.normalize('NFKC').trim().toLocaleLowerCase().replace(/[\s_.\-·'’]+/g, '')
const cleanAliasesForDisplay = (name?: string, alias?: string) => {
  if (!alias?.trim()) return ''
  const primaryKey = name ? normalizeActorKey(name) : ''
  const seen = new Set<string>()
  const result: string[] = []
  for (const part of alias.split(/[,，/／]/).map(s => s.trim()).filter(Boolean)) {
    const key = normalizeActorKey(part)
    if (!key || (primaryKey && key === primaryKey) || seen.has(key)) continue
    seen.add(key)
    result.push(part)
  }
  return result.join(', ')
}

export interface CustomActorsBoardHandle {
  openCreate: () => void
  linkAll: () => void
  openMerge: () => void
  toggleMergeMode: () => void
  refresh: () => void
}

export interface CustomActorsBoardState {
  linkingAll: boolean
  actorsCount: number
  mergeMode: boolean
  selectedCount: number
  loading: boolean
  error: string
}

export interface CustomActorsBoardProps {
  query: string
  sort: 'count' | 'name'
  onTotalChange?: (count: number) => void
  onStateChange?: (state: CustomActorsBoardState) => void
  onBeforeOpenActor?: () => void
}

export const CustomActorsBoard = forwardRef<CustomActorsBoardHandle, CustomActorsBoardProps>(function CustomActorsBoard(
  { query, sort, onTotalChange, onStateChange, onBeforeOpenActor },
  ref,
) {
  const navigate = useNavigate()
  const [actors, setActors] = useState<CustomActorOption[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const setNotice = useCallback((msg: string) => { if (msg) showToast({ message: msg, severity: 'success' }) }, [])

  // Multi-select for manual merge / demote (opt-in via mergeMode so default view stays clean)
  const [mergeMode, setMergeMode] = useState(false)
  const [batchActorIds, setBatchActorIds] = useState<number[]>([])
  const [linkingAll, setLinkingAll] = useState(false)
  const [scopeFilter, setScopeFilter] = useState<'all' | 'misclassified'>('all')
  const [demoteBusy, setDemoteBusy] = useState(false)

  // Create / edit custom actor dialog state
  const [editActor, setEditActor] = useState<CustomActorOption | null>(null)
  const [creating, setCreating] = useState(false)
  const [actorName, setActorName] = useState('')
  const [actorAlias, setActorAlias] = useState('')
  const [actorGender, setActorGender] = useState('')
  const [actorDescription, setActorDescription] = useState('')
  const [autoLinkOnSave, setAutoLinkOnSave] = useState(true)
  const [selectedFolders, setSelectedFolders] = useState<LibraryFolderOption[]>([])
  const [libraryFolders, setLibraryFolders] = useState<LibraryFolderOption[]>([])
  const [foldersLoading, setFoldersLoading] = useState(false)
  const [savingEditor, setSavingEditor] = useState(false)

  // Manual merge dialog state
  const [mergeOpen, setMergeOpen] = useState(false)
  const [mergeTargetName, setMergeTargetName] = useState('')
  const [mergeBusy, setMergeBusy] = useState(false)

  // Safe delete dialog state
  const [deletePreview, setDeletePreview] = useState<{ actor: CustomActorOption; token: string; count: number } | null>(null)
  const [deleteUnlinkChecked, setDeleteUnlinkChecked] = useState(false)
  const [deleteFeedback, setDeleteFeedback] = useState<{ title: string; message: string } | null>(null)
  const [deletePending, setDeletePending] = useState(false)

  const loadSeqRef = useRef(0)
  const load = useCallback((showLoading = true) => {
    const seq = ++loadSeqRef.current
    if (showLoading) setLoading(true)
    setError('')
    bridge.actorGroups()
      .then((groups) => {
        if (seq !== loadSeqRef.current) return
        const byId = new Map<number, CustomActorOption>()
        for (const group of groups) {
          for (const actor of group.actors) {
            if (!byId.has(actor.id)) byId.set(actor.id, actor)
          }
        }
        const list = Array.from(byId.values())
        setActors(list)
        const ids = list.map(a => a.id)
        if (ids.length) void prefetchActorImageTickets(ids)
      })
      .catch((reason: Error) => { if (seq === loadSeqRef.current) setError(reason.message) })
      .finally(() => { if (seq === loadSeqRef.current) setLoading(false) })
  }, [])

  useEffect(() => {
    load(true)
    return () => {
      loadSeqRef.current += 1
    }
  }, [load])

  useEffect(() => {
    const onDataChanged = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      if (isUserStateOrPlaybackPath(path)) return
      load(false)
    }
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    return () => window.removeEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
  }, [load])

  const misclassifiedCount = useMemo(
    () => actors.filter((a) => (a.standardMovieCount ?? 0) > 0).length,
    [actors],
  )

  const filteredActors = useMemo(() => {
    const q = query.trim().toLocaleLowerCase()
    const list = actors.filter((a) => {
      if (scopeFilter === 'misclassified' && !((a.standardMovieCount ?? 0) > 0)) return false
      if (!q) return true
      const alias = cleanAliasesForDisplay(a.name, a.alias)
      return a.name.toLocaleLowerCase().includes(q) || alias.toLocaleLowerCase().includes(q)
    })
    return list.sort((a, b) => sort === 'name'
      ? a.name.localeCompare(b.name, 'zh-Hans-CN') || b.movieCount - a.movieCount
      : b.movieCount - a.movieCount || a.name.localeCompare(b.name, 'zh-Hans-CN'))
  }, [actors, query, scopeFilter, sort])

  useEffect(() => {
    const visibleIds = new Set(filteredActors.map(a => a.id))
    setBatchActorIds((curr) => {
      const pruned = curr.filter(id => visibleIds.has(id))
      return pruned.length === curr.length ? curr : pruned
    })
  }, [filteredActors])

  useEffect(() => {
    onTotalChange?.(filteredActors.length)
  }, [filteredActors.length, onTotalChange])

  useEffect(() => {
    onStateChange?.({
      linkingAll,
      actorsCount: actors.length,
      mergeMode,
      selectedCount: batchActorIds.length,
      loading,
      error,
    })
  }, [actors.length, batchActorIds.length, error, linkingAll, loading, mergeMode, onStateChange])

  const openActorDetail = (actorId: number) => {
    onBeforeOpenActor?.()
    navigate(`/actors/${actorId}`)
  }

  const toggleFavorite = (actor: CustomActorOption) => {
    const nextFavorite = !actor.isFavorite
    const prevActors = actors
    setActors(current => current.map(item => item.id === actor.id ? { ...item, isFavorite: nextFavorite } : item))
    bridge.setEntityFavorite('actor', actor.id, nextFavorite)
      .then((res) => {
        setActors(current => current.map(item => item.id === actor.id ? { ...item, isFavorite: res.favorite } : item))
        showToast({ message: nextFavorite ? `已收藏演员「${actor.name}」` : `已取消收藏演员「${actor.name}」`, severity: 'success' })
      })
      .catch((reason: Error) => {
        setActors(prevActors)
        showToast({ message: reason.message, severity: 'error' })
      })
  }

  const loadLibraryFolders = useCallback(() => {
    setFoldersLoading(true)
    bridge.actorLibraryFolders('', 400)
      .then(setLibraryFolders)
      .catch(() => setLibraryFolders([]))
      .finally(() => setFoldersLoading(false))
  }, [])

  const openCreate = () => {
    setCreating(true)
    setEditActor({ id: 0, name: '', movieCount: 0, categoryId: 0 })
    setActorName('')
    setActorAlias('')
    setActorGender('')
    setActorDescription('')
    setAutoLinkOnSave(true)
    setSelectedFolders([])
    loadLibraryFolders()
  }

  const openEdit = (actor: CustomActorOption) => {
    setCreating(false)
    setEditActor(actor)
    setActorName(readable(actor.name))
    setActorAlias(cleanAliasesForDisplay(actor.name, actor.alias))
    setActorGender('')
    setActorDescription('')
    setAutoLinkOnSave(false)
    setSelectedFolders([])
    loadLibraryFolders()
    bridge.actor(actor.id)
      .then((detail) => {
        setActorName(detail.name)
        setActorAlias(cleanAliasesForDisplay(detail.name, detail.alias))
        setActorGender(detail.gender === undefined || detail.gender === null ? '' : String(detail.gender))
        setActorDescription(detail.description ?? '')
      })
      .catch((reason: Error) => setError(reason.message))
  }

  const closeEditor = () => {
    if (savingEditor) return
    setEditActor(null)
    setCreating(false)
    setSelectedFolders([])
  }

  const saveEditor = async () => {
    const trimmedName = actorName.trim()
    if (!trimmedName || savingEditor) return
    setSavingEditor(true)
    try {
      const cleanedAlias = cleanAliasesForDisplay(trimmedName, actorAlias)
      const folderBindings = selectedFolders.map(item => ({ libraryId: item.libraryId, folderPath: item.folderPath }))
      if (creating) {
        const res = await bridge.createActor({
          name: trimmedName,
          alias: cleanedAlias || undefined,
          gender: actorGender === '' ? undefined : Number(actorGender),
          description: actorDescription.trim() || undefined,
          autoLinkMatchedMovies: autoLinkOnSave,
          folders: folderBindings.length > 0 ? folderBindings : undefined,
        })
        setNotice(res.message)
      } else if (editActor) {
        const res = await bridge.updateActor(editActor.id, {
          name: trimmedName,
          alias: cleanedAlias,
          gender: actorGender === '' ? undefined : Number(actorGender),
          description: actorDescription.trim(),
        })
        const messages = [res.message]
        if (folderBindings.length > 0) {
          const folderRes = await bridge.linkActorFolders(editActor.id, folderBindings)
          messages.push(folderRes.message)
        }
        if (autoLinkOnSave) {
          const linkRes = await bridge.linkActorMatchedMovies(editActor.id)
          messages.push(linkRes.message)
        }
        setNotice(messages.filter(Boolean).join(' '))
      }
      setEditActor(null)
      setCreating(false)
      setSelectedFolders([])
      load(false)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '保存失败。')
    } finally {
      setSavingEditor(false)
    }
  }

  const linkAllActorsMatched = async () => {
    if (linkingAll) return
    setLinkingAll(true)
    try {
      const result = await bridge.linkAllCustomActorsMatchedMovies()
      setNotice(result.message)
      if (result.linkedRelations > 0) load(false)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '批量关联失败。')
    } finally {
      setLinkingAll(false)
    }
  }

  const requestDeleteActor = (actor: CustomActorOption) => {
    setDeleteFeedback(null)
    setDeleteUnlinkChecked(false)
    bridge.previewDeleteActor(actor.id)
      .then((preview) => setDeletePreview({ actor, token: preview.confirmationToken, count: preview.affectedMovies }))
      .catch((reason: Error) => setDeleteFeedback({ title: '无法删除演员', message: reason.message }))
  }

  const confirmDeleteActor = () => {
    if (!deletePreview || deletePending) return
    const unlinkMovies = deletePreview.count > 0 && deleteUnlinkChecked
    if (deletePreview.count > 0 && !unlinkMovies) return
    setDeletePending(true)
    const target = deletePreview
    bridge.deleteActor(target.actor.id, target.token, unlinkMovies)
      .then((result) => {
        setNotice(result.message)
        setDeletePreview(null)
        setDeleteUnlinkChecked(false)
        setBatchActorIds(ids => ids.filter(id => id !== target.actor.id))
        setActors(prev => prev.filter(a => a.id !== target.actor.id))
      })
      .catch((reason: Error) => {
        setDeletePreview(null)
        setDeleteFeedback({ title: '无法删除演员', message: reason.message })
      })
      .finally(() => setDeletePending(false))
  }

  const demoteActors = async (targets: CustomActorOption[]) => {
    if (!targets.length || demoteBusy) return
    const previewNames = targets.slice(0, 5).map(a => readable(a.name)).join('、')
    const confirmed = await appConfirm({
      title: '确认转回普通演员',
      message: targets.length === 1
        ? `确定将「${readable(targets[0].name)}」从自定义演员转回普通演员吗？演员档案、别名、头像与全部关联影片都会完整保留，仅移出「自定义演员」分类。`
        : `确定将已选的 ${targets.length} 位演员（${previewNames}${targets.length > 5 ? ' 等' : ''}）从自定义演员转回普通演员吗？演员档案、别名、头像与全部关联影片都会完整保留，仅移出「自定义演员」分类。`,
      confirmText: '转回普通演员',
    })
    if (!confirmed) return
    setDemoteBusy(true)
    try {
      const result = await bridge.demoteActorsToStandard(targets.map(a => a.id))
      setNotice(result.message || `已将 ${result.demotedCount} 位演员转回普通演员。`)
      const idSet = new Set(targets.map(a => a.id))
      setBatchActorIds(ids => ids.filter(id => !idSet.has(id)))
      setActors(prev => prev.filter(a => !idSet.has(a.id)))
      load(false)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '转回普通演员失败。')
    } finally {
      setDemoteBusy(false)
    }
  }

  const openMerge = () => {
    const selectedActors = actors.filter(a => batchActorIds.includes(a.id))
    const sorted = [...selectedActors].sort((a, b) => b.movieCount - a.movieCount || a.name.length - b.name.length)
    setMergeTargetName(sorted[0]?.name ?? '')
    setMergeOpen(true)
  }

  const confirmMerge = async () => {
    if (batchActorIds.length < 2 || !mergeTargetName.trim() || mergeBusy) return
    setMergeBusy(true)
    try {
      const result = await bridge.mergeActors(batchActorIds, mergeTargetName.trim())
      setNotice(result.message)
      setMergeOpen(false)
      setBatchActorIds([])
      load(false)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : '合并失败。')
    } finally {
      setMergeBusy(false)
    }
  }

  const toggleMergeMode = () => {
    if (!mergeMode) {
      setMergeMode(true)
      return
    }
    if (batchActorIds.length >= 2) {
      openMerge()
      return
    }
    setMergeMode(false)
    setBatchActorIds([])
  }

  useImperativeHandle(ref, () => ({
    openCreate,
    linkAll: () => void linkAllActorsMatched(),
    openMerge,
    toggleMergeMode,
    refresh: () => load(true),
  }))

  if (loading && actors.length === 0) {
    return <Box sx={{ minHeight: 280, display: 'grid', placeItems: 'center' }}><CircularProgress /></Box>
  }

  return (
    <>
      {actors.length > 0 && (misclassifiedCount > 0 || scopeFilter === 'misclassified') && (
        <Stack direction="row" spacing={0.75} useFlexGap sx={{ mb: 1.5, alignItems: 'center', flexWrap: 'wrap' }}>
          <Chip
            size="small"
            clickable
            label={`全部自定义 (${actors.length})`}
            color={scopeFilter === 'all' ? 'primary' : 'default'}
            variant={scopeFilter === 'all' ? 'filled' : 'outlined'}
            onClick={() => setScopeFilter('all')}
          />
          <Chip
            size="small"
            clickable
            label={`含标准库影片 · 疑似误入 (${misclassifiedCount})`}
            color={scopeFilter === 'misclassified' ? 'warning' : 'default'}
            variant={scopeFilter === 'misclassified' ? 'filled' : 'outlined'}
            onClick={() => setScopeFilter('misclassified')}
          />
          {scopeFilter === 'misclassified' && filteredActors.length > 0 && (
            <Button
              size="small"
              variant="outlined"
              color="warning"
              disabled={demoteBusy}
              onClick={() => {
                setMergeMode(true)
                setBatchActorIds(filteredActors.map(a => a.id))
              }}
            >
              全选这 {filteredActors.length} 位疑似误入
            </Button>
          )}
        </Stack>
      )}

      {mergeMode && (
        <Alert
          severity="info"
          sx={{ mb: 2 }}
          action={
            <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap' }}>
              {batchActorIds.length >= 1 && (
                <Button
                  color="warning"
                  variant="outlined"
                  size="small"
                  startIcon={<UndoRoundedIcon fontSize="small"/>}
                  disabled={demoteBusy}
                  onClick={() => void demoteActors(actors.filter(a => batchActorIds.includes(a.id)))}
                >
                  {demoteBusy ? '处理中…' : `转回普通演员 (${batchActorIds.length})`}
                </Button>
              )}
              {batchActorIds.length >= 2 && (
                <Button color="primary" variant="contained" size="small" onClick={openMerge}>
                  合并已选 ({batchActorIds.length})
                </Button>
              )}
              <Button color="inherit" size="small" onClick={() => { setMergeMode(false); setBatchActorIds([]) }}>
                退出批量选择
              </Button>
            </Stack>
          }
        >
          {batchActorIds.length > 0
            ? `已勾选 ${batchActorIds.length} 位演员（勾选 1 位即可转回普通演员，勾选 2 位及以上可合并并保留全部别名与关联影片）。`
            : '请点击卡片左上角勾选要批量转回普通演员或合并的自定义演员。'}
        </Alert>
      )}

      {filteredActors.length > 0 ? (
        <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(3,minmax(0,1fr))', sm: 'repeat(4,minmax(0,1fr))', md: 'repeat(auto-fill,minmax(min(100%,150px),1fr))' }, gap: { xs: 0.75, md: 1.25 } }}>
          {filteredActors.map((actor) => {
            const selected = batchActorIds.includes(actor.id)
            return (
              <Card
                key={actor.id}
                sx={{
                  position: 'relative',
                  aspectRatio: '156 / 196',
                  overflow: 'hidden',
                  borderColor: selected ? 'primary.main' : undefined,
                  boxShadow: selected ? (theme) => `0 0 0 2px ${theme.palette.primary.main}` : undefined,
                  '&:hover .custom-actor-actions, &:focus-within .custom-actor-actions, &:hover .card-fav-btn, &:focus-within .card-fav-btn': { opacity: 1, pointerEvents: 'auto' },
                }}
              >
                {mergeMode && (
                  <Checkbox
                    size="small"
                    checked={selected}
                    onClick={(e) => e.stopPropagation()}
                    onChange={() => setBatchActorIds(curr => curr.includes(actor.id) ? curr.filter(id => id !== actor.id) : [...curr, actor.id])}
                    sx={{
                      position: 'absolute',
                      top: 6,
                      left: 6,
                      zIndex: 2,
                      p: 0.25,
                      bgcolor: 'rgba(15,23,42,0.52)',
                      backdropFilter: 'blur(4px)',
                      borderRadius: 1,
                      color: 'rgba(255,255,255,0.9)',
                      '&.Mui-checked': { color: 'primary.light' },
                      '&:hover': { bgcolor: 'rgba(15,23,42,0.78)' },
                    }}
                  />
                )}
                <Stack
                  className="custom-actor-actions"
                  direction="row"
                  spacing={0.5}
                  sx={theme => ({
                    position: 'absolute',
                    bottom: 6,
                    right: 6,
                    zIndex: 2,
                    opacity: { xs: 0.9, md: 0 },
                    pointerEvents: { xs: 'auto', md: 'none' },
                    transition: theme.transitions.create(['opacity'], { duration: theme.transitions.duration.shortest }),
                  })}
                >
                  <Tooltip title="转回普通演员">
                    <IconButton
                      size="small"
                      disabled={demoteBusy}
                      aria-label={`将${readable(actor.name)}转回普通演员`}
                      onClick={(e) => { e.stopPropagation(); void demoteActors([actor]) }}
                      sx={{ width: 26, height: 26, p: 0, bgcolor: 'rgba(15,23,42,0.56)', backdropFilter: 'blur(4px)', color: '#fcd34d', '&:hover': { bgcolor: 'rgba(15,23,42,0.82)' } }}
                    >
                      <UndoRoundedIcon sx={{ fontSize: 15 }} />
                    </IconButton>
                  </Tooltip>
                  <Tooltip title="编辑">
                    <IconButton
                      size="small"
                      onClick={(e) => { e.stopPropagation(); openEdit(actor) }}
                      sx={{ width: 26, height: 26, p: 0, bgcolor: 'rgba(15,23,42,0.56)', backdropFilter: 'blur(4px)', color: '#fff', '&:hover': { bgcolor: 'rgba(15,23,42,0.82)' } }}
                    >
                      <EditRoundedIcon sx={{ fontSize: 15 }} />
                    </IconButton>
                  </Tooltip>
                  <Tooltip title="删除">
                    <IconButton
                      size="small"
                      onClick={(e) => { e.stopPropagation(); requestDeleteActor(actor) }}
                      sx={{ width: 26, height: 26, p: 0, bgcolor: 'rgba(15,23,42,0.56)', backdropFilter: 'blur(4px)', color: '#fda4af', '&:hover': { bgcolor: 'rgba(15,23,42,0.82)' } }}
                    >
                      <DeleteOutlineRoundedIcon sx={{ fontSize: 15 }} />
                    </IconButton>
                  </Tooltip>
                </Stack>
                <Tooltip title={actor.isFavorite ? '取消收藏' : '加入收藏'}>
                  <IconButton
                    className="card-fav-btn"
                    size="small"
                    aria-label={actor.isFavorite ? `取消收藏${actor.name}` : `收藏${actor.name}`}
                    onClick={(e) => { e.stopPropagation(); toggleFavorite(actor) }}
                    sx={theme => ({
                      position: 'absolute',
                      top: 6,
                      right: 6,
                      zIndex: 2,
                      width: 26,
                      height: 26,
                      p: 0,
                      bgcolor: 'rgba(15,23,42,0.56)',
                      backdropFilter: 'blur(4px)',
                      color: actor.isFavorite ? 'warning.main' : '#fff',
                      opacity: actor.isFavorite ? 1 : { xs: 0.72, md: 0 },
                      pointerEvents: actor.isFavorite ? 'auto' : { xs: 'auto', md: 'none' },
                      transition: theme.transitions.create(['opacity', 'background-color'], { duration: theme.transitions.duration.shortest }),
                      '&:hover': { opacity: 1, pointerEvents: 'auto', color: 'warning.main', bgcolor: 'rgba(15,23,42,0.82)' },
                    })}
                  >
                    {actor.isFavorite ? <StarRoundedIcon sx={{ fontSize: 16 }} /> : <StarBorderRoundedIcon sx={{ fontSize: 16 }} />}
                  </IconButton>
                </Tooltip>
                <CardActionArea
                  onClick={() => {
                    if (mergeMode) {
                      setBatchActorIds(curr => curr.includes(actor.id) ? curr.filter(id => id !== actor.id) : [...curr, actor.id])
                    } else {
                      openActorDetail(actor.id)
                    }
                  }}
                  sx={{ position: 'relative', width: '100%', height: '100%', display: 'block' }}
                >
                  <>
                    <ResourceAvatar
                      variant="square"
                      src={actorAvatarUrl(actor.id)}
                      alt={readable(actor.name)}
                      sx={{
                        width: '100%',
                        height: '100%',
                        bgcolor: 'action.selected',
                        color: 'text.secondary',
                        fontSize: { xs: 24, md: 36 },
                        fontWeight: 800,
                        '& .MuiAvatar-img': { objectFit: 'cover', objectPosition: 'center 20%' },
                      }}
                    >
                      {readable(actor.name).slice(0, 1)}
                    </ResourceAvatar>
                    <Box
                      sx={{
                        position: 'absolute',
                        left: 0,
                        right: 0,
                        bottom: 0,
                        px: { xs: 0.65, md: 0.85 },
                        py: { xs: 0.25, md: 0.35 },
                        pr: { xs: 0.65, md: 11.5 },
                        background: 'linear-gradient(to right, rgba(15,23,42,0.62) 0%, rgba(15,23,42,0.34) 55%, rgba(15,23,42,0) 92%)',
                        textAlign: 'left',
                        pointerEvents: 'none',
                      }}
                    >
                      <Typography
                        noWrap
                        title={readable(actor.name)}
                        sx={{
                          fontWeight: 800,
                          fontSize: { xs: '0.74rem', md: '0.84rem' },
                          lineHeight: 1.15,
                          color: '#fff',
                          textShadow: '0 1px 2px rgba(0,0,0,0.65)',
                        }}
                      >
                        {readable(actor.name)}
                      </Typography>
                      <Typography
                        variant="caption"
                        noWrap
                        sx={{
                          display: 'block',
                          fontSize: { xs: '0.62rem', md: '0.68rem' },
                          lineHeight: 1.1,
                          mt: 0,
                          color: 'rgba(255,255,255,0.88)',
                          textShadow: '0 1px 2px rgba(0,0,0,0.6)',
                        }}
                      >
                        {actor.movieCount} 部影片
                      </Typography>
                    </Box>
                  </>
                </CardActionArea>
              </Card>
            )
          })}
        </Box>
      ) : (
        <EmptyState
          title="暂无自定义演员"
          description={query ? '尝试清除搜索条件，或新建演员。' : '点击上方“新建演员”开始建档。'}
        />
      )}

      {/* Create / Edit Custom Actor Dialog */}
      <Dialog open={Boolean(editActor)} onClose={closeEditor} fullWidth maxWidth="sm">
        <DialogTitle>{creating ? '新建自定义演员' : '编辑自定义演员'}</DialogTitle>
        <DialogContent dividers>
          <Stack spacing={1.5} sx={{ pt: 0.5 }}>
            <TextField
              autoFocus
              fullWidth
              label="主名称"
              value={actorName}
              onChange={(e) => setActorName(e.target.value)}
              slotProps={{ htmlInput: { maxLength: 100 } }}
              helperText="重命名无番号影片时将以此主名称前置，例如「玩偶姐姐」「热带鱼」。"
            />
            <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.5}>
              <TextField
                fullWidth
                label="别名 / 原站名（多个用逗号或斜杠分隔）"
                value={actorAlias}
                onChange={(e) => setActorAlias(e.target.value)}
                placeholder="例如：HongKongDoll, 玩偶姐姐系列"
                helperText="重命名、搜索与去重匹配会自动归并这些别名（不会重复保存主名）。"
              />
              <TextField
                select
                label="性别"
                value={actorGender}
                onChange={(e) => setActorGender(e.target.value)}
                sx={{ width: { xs: '100%', sm: 150 }, flexShrink: 0 }}
              >
                <MenuItem value="">未设置</MenuItem>
                <MenuItem value="0">未知</MenuItem>
                <MenuItem value="1">男</MenuItem>
                <MenuItem value="2">女</MenuItem>
              </TextField>
            </Stack>
            <TextField
              fullWidth
              label="备注 / 简介"
              multiline
              minRows={2}
              value={actorDescription}
              onChange={(e) => setActorDescription(e.target.value)}
            />
            <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
              <Stack spacing={1}>
                <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
                  <FolderOutlinedIcon fontSize="small" color="primary" />
                  <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
                    指定媒体库内文件夹（可选）
                  </Typography>
                </Stack>
                <Alert severity="info" sx={{ py: 0.25 }}>
                  仅支持选择<strong>已添加媒体库内</strong>的文件夹；保存后将自动把所选文件夹及其子目录下的影片关联为该演员（不会解除已关联的影片）。
                </Alert>
                <Autocomplete<LibraryFolderOption, true, false, false>
                  multiple
                  size="small"
                  loading={foldersLoading}
                  options={libraryFolders}
                  value={selectedFolders}
                  onChange={(_, value) => setSelectedFolders(value)}
                  isOptionEqualToValue={(a, b) => a.folderPath === b.folderPath && a.libraryId === b.libraryId}
                  getOptionLabel={(option) => `${option.displayPath}（${option.movieCount} 部）`}
                  noOptionsText={foldersLoading ? '正在读取媒体库文件夹…' : '未找到已扫描的媒体库文件夹'}
                  renderInput={(params) => (
                    <TextField
                      {...params}
                      label="选择媒体库内文件夹"
                      placeholder="搜索媒体库名或文件夹名…"
                    />
                  )}
                  renderOption={(props, option) => (
                    <li {...props} key={`${option.libraryId}:${option.folderPath}`}>
                      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', width: '100%', gap: 1, minWidth: 0 }}>
                        <Typography variant="body2" noWrap title={option.folderPath}>{option.displayPath}</Typography>
                        <Chip size="small" label={`${option.movieCount} 部`} sx={{ flexShrink: 0 }} />
                      </Box>
                    </li>
                  )}
                />
              </Stack>
            </Paper>
            <FormControlLabel
              control={<Checkbox size="small" checked={autoLinkOnSave} onChange={(e) => setAutoLinkOnSave(e.target.checked)} />}
              label={<Typography variant="body2">{creating ? '创建后自动扫描并关联库内匹配影片' : '保存后自动扫描并关联库内匹配影片'}</Typography>}
            />
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button disabled={savingEditor} onClick={closeEditor}>取消</Button>
          <Button variant="contained" disabled={!actorName.trim() || savingEditor} onClick={() => void saveEditor()}>
            {savingEditor ? '保存中…' : '保存'}
          </Button>
        </DialogActions>
      </Dialog>

      {/* Manual Merge Actors Dialog */}
      <Dialog open={mergeOpen} onClose={() => !mergeBusy && setMergeOpen(false)} fullWidth maxWidth="xs">
        <DialogTitle>合并自定义演员</DialogTitle>
        <DialogContent dividers>
          <Typography variant="body2" color="text.secondary" sx={{ mb: 0.75 }}>已选择 {batchActorIds.length} 位演员</Typography>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.75, mb: 1.5 }}>
            {batchActorIds.map((id) => {
              const actor = actors.find(a => a.id === id)
              return actor ? <Box key={actor.id} sx={{ px: 1, py: 0.4, border: 1, borderColor: 'divider', borderRadius: 1.5, bgcolor: 'action.hover' }}>{actor.name}</Box> : null
            })}
          </Box>
          <TextField autoFocus fullWidth size="small" label="合并后的主名称" value={mergeTargetName} onChange={(e) => setMergeTargetName(e.target.value)} />
          <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 1 }}>
            原演员名称会自动保留为别名，全部关联影片关系合并并去重。
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button disabled={mergeBusy} onClick={() => setMergeOpen(false)}>取消</Button>
          <Button variant="contained" disabled={batchActorIds.length < 2 || !mergeTargetName.trim() || mergeBusy} onClick={() => void confirmMerge()}>
            {mergeBusy ? '合并中…' : '确认合并'}
          </Button>
        </DialogActions>
      </Dialog>

      {/* Safe Delete Dialog */}
      <Dialog open={Boolean(deletePreview || deleteFeedback)} onClose={() => { if (deletePending) return; setDeletePreview(null); setDeleteFeedback(null) }} fullWidth maxWidth="xs">
        <DialogTitle>{deleteFeedback?.title ?? (deletePreview && deletePreview.count > 0 ? '删除自定义演员' : '确认删除自定义演员')}</DialogTitle>
        <DialogContent dividers>
          <DialogContentText>
            {deletePending
              ? '正在处理，请稍候…'
              : deleteFeedback?.message ?? (deletePreview && deletePreview.count > 0
                ? `演员“${deletePreview.actor.name}”当前关联 ${deletePreview.count} 部影片。如需直接删除，可勾选下方选项同时解除关联（仅移除演员标签关系，不会删除影片或磁盘文件）。`
                : `确定删除自定义演员“${deletePreview?.actor.name ?? ''}”吗？当前没有关联影片。`)}
          </DialogContentText>
          {!deletePending && !deleteFeedback && deletePreview && deletePreview.count > 0 && (
            <FormControlLabel
              sx={{ mt: 1.5, alignItems: 'flex-start' }}
              control={<Checkbox size="small" checked={deleteUnlinkChecked} onChange={(e) => setDeleteUnlinkChecked(e.target.checked)} sx={{ pt: 0.25 }} />}
              label={<Typography variant="body2">同时解除这 {deletePreview.count} 部影片的演员关联并删除</Typography>}
            />
          )}
        </DialogContent>
        <DialogActions>
          {deleteFeedback ? (
            <Button onClick={() => { setDeletePreview(null); setDeleteFeedback(null) }}>关闭</Button>
          ) : (
            <>
              <Button disabled={deletePending} onClick={() => setDeletePreview(null)}>取消</Button>
              {deletePreview && deletePreview.count > 0 && (
                <Button variant="outlined" disabled={deletePending} onClick={() => { const id = deletePreview.actor.id; setDeletePreview(null); openActorDetail(id) }}>查看关联影片</Button>
              )}
              <Button
                color="error"
                variant="contained"
                disabled={deletePending || Boolean(deletePreview && deletePreview.count > 0 && !deleteUnlinkChecked)}
                onClick={confirmDeleteActor}
              >
                {deletePending ? '删除中…' : (deletePreview && deletePreview.count > 0 ? '解除关联并删除' : '确认删除')}
              </Button>
            </>
          )}
        </DialogActions>
      </Dialog>
    </>
  )
})

export default function CustomActorsPage() {
  const navigate = useNavigate()
  const savedBrowse = useMemo(() => readCustomActorsBrowseState(), [])
  const shouldRestoreScroll = useRef(Boolean(savedBrowse.restoreScroll && (savedBrowse.scrollY ?? 0) > 0))
  const savedScrollY = useRef(savedBrowse.scrollY ?? 0)
  const [input, setInput] = useState(savedBrowse.input ?? '')
  const [query, setQuery] = useState(savedBrowse.query ?? '')
  const [sort, setSort] = useState<'count' | 'name'>(savedBrowse.sort === 'name' ? 'name' : 'count')
  const [total, setTotal] = useState(0)
  const [boardState, setBoardState] = useState<CustomActorsBoardState>({
    linkingAll: false,
    actorsCount: 0,
    mergeMode: false,
    selectedCount: 0,
    loading: true,
    error: '',
  })
  const boardRef = useRef<CustomActorsBoardHandle>(null)

  useEffect(() => {
    window.sessionStorage.setItem(CUSTOM_ACTORS_BROWSE_KEY, JSON.stringify({
      input,
      query,
      sort,
      ...(shouldRestoreScroll.current ? { scrollY: savedScrollY.current, restoreScroll: true } : {}),
    }))
  }, [input, query, sort])

  useLayoutEffect(() => {
    if (boardState.loading || !total || !shouldRestoreScroll.current) return
    shouldRestoreScroll.current = false
    const target = savedScrollY.current
    savedScrollY.current = 0
    scrollMainTo(target, 'auto')
    window.sessionStorage.setItem(CUSTOM_ACTORS_BROWSE_KEY, JSON.stringify({ input, query, sort }))
  }, [boardState.loading, input, query, sort, total])

  const handleBeforeOpenActor = useCallback(() => {
    window.sessionStorage.setItem(CUSTOM_ACTORS_BROWSE_KEY, JSON.stringify({
      input,
      query,
      sort,
      scrollY: getMainScrollTop(),
      restoreScroll: true,
    }))
  }, [input, query, sort])

  return (
    <WorkspacePage
      listToolbar
      title="自定义演员"
      description={`共 ${total} 位自定义演员 · 支持别名识别、去重合并与无番号影片自动前置`}
      headerSearch={
        <UnifiedSearchField
          value={input}
          onChange={setInput}
          onSubmit={() => setQuery(input.trim())}
          onClear={() => { setInput(''); setQuery('') }}
          placeholder="搜索自定义演员名称或别名"
          sx={{ width: 'min(600px, 100%)', maxWidth: '100%' }}
        />
      }
      filters={
        <TextField
          select
          size="small"
          label="排序"
          value={sort}
          onChange={(e) => setSort(e.target.value as 'count' | 'name')}
          sx={{ width: 132, flex: '0 0 auto', '& .MuiInputBase-root': { height: 40 } }}
        >
          <MenuItem value="count">作品数量</MenuItem>
          <MenuItem value="name">名称排序</MenuItem>
        </TextField>
      }
      activeFilterCount={(query ? 1 : 0) + (sort !== 'count' ? 1 : 0)}
      onClearFilters={() => { setInput(''); setQuery(''); setSort('count') }}
      loading={false}
      error={boardState.error}
      primaryActions={[
        { key: 'create', label: '新建演员', icon: <AddRoundedIcon />, variant: 'outlined', onClick: () => boardRef.current?.openCreate() },
        { key: 'link-all', label: boardState.linkingAll ? '批量关联中…' : '补全关联', icon: <LinkRoundedIcon />, variant: 'outlined', disabled: boardState.linkingAll || boardState.actorsCount === 0, onClick: () => boardRef.current?.linkAll() },
        { key: 'merge', label: boardState.mergeMode ? (boardState.selectedCount >= 2 ? `合并已选 (${boardState.selectedCount})` : '退出合并') : '合并演员', icon: <GroupsRoundedIcon />, variant: boardState.mergeMode && boardState.selectedCount >= 2 ? 'contained' : 'outlined', disabled: !boardState.mergeMode && boardState.actorsCount < 1, onClick: () => boardRef.current?.toggleMergeMode() },
      ]}
      secondaryActions={[
        { key: 'all-actors', label: '返回全部演员', variant: 'outlined', onClick: () => navigate('/actors') },
        refreshAction(() => boardRef.current?.refresh()),
      ]}
    >
      <CustomActorsBoard
        ref={boardRef}
        query={query}
        sort={sort}
        onTotalChange={setTotal}
        onStateChange={setBoardState}
        onBeforeOpenActor={handleBeforeOpenActor}
      />
    </WorkspacePage>
  )
}
