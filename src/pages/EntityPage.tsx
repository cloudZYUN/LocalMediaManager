import AddRoundedIcon from '@mui/icons-material/AddRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import DragIndicatorRoundedIcon from '@mui/icons-material/DragIndicatorRounded'
import EditRoundedIcon from '@mui/icons-material/EditRounded'
import GroupsRoundedIcon from '@mui/icons-material/GroupsRounded'
import HandymanRoundedIcon from '@mui/icons-material/HandymanRounded'
import LinkRoundedIcon from '@mui/icons-material/LinkRounded'
import LocalOfferRoundedIcon from '@mui/icons-material/LocalOfferRounded'
import MergeTypeRoundedIcon from '@mui/icons-material/MergeTypeRounded'
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded'
import PlaylistAddRoundedIcon from '@mui/icons-material/PlaylistAddRounded'
import SearchRoundedIcon from '@mui/icons-material/SearchRounded'
import SettingsSuggestRoundedIcon from '@mui/icons-material/SettingsSuggestRounded'
import StarBorderRoundedIcon from '@mui/icons-material/StarBorderRounded'
import StarRoundedIcon from '@mui/icons-material/StarRounded'
import { Alert, Box, Button, Card, CardActionArea, CardContent, CircularProgress, Dialog, DialogActions, DialogContent, DialogContentText, DialogTitle, Divider, IconButton, ListItemIcon, ListItemText, Menu, MenuItem, Paper, Stack, TextField, ToggleButton, ToggleButtonGroup, Tooltip, Typography } from '@mui/material'
import { alpha, useTheme } from '@mui/material/styles'
import { forwardRef, useCallback, useEffect, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useNavigate, useSearchParams } from 'react-router'
import { EmptyState } from '@/components/ProductComponents'
import { AutoTagBackfillDialog } from '@/components/AutoTagBackfillDialog'
import { CustomTagBatchAssignDialog, type CustomTagBatchAssignTarget } from '@/components/CustomTagBatchAssignDialog'
import { ActorMaintenanceDialog, type ActorMaintenanceTab } from '@/components/workspace/ActorMaintenanceDialog'
import { CustomActorsBoard, type CustomActorsBoardHandle, type CustomActorsBoardState } from '@/pages/CustomActorsPage'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { UnifiedSearchField } from '@/components/UnifiedSearchField'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { FloatingPagination } from '@/components/workspace/FloatingPagination'
import { WorkspacePage, refreshAction, type WorkspaceAction } from '@/components/workspace/Workspace'
import { MOVIE_WALL_DISPLAY_UPDATED_EVENT, movieWallBrowseMode, readCachedMovieWallDisplay, type MovieWallDisplaySettings } from '@/components/workspace/movieWallDisplay'
import { useAdaptiveGridPageSize } from '@/components/workspace/useAdaptiveGridPageSize'
import { bridge, invalidateBridgeCache, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { prefetchActorImageTickets, actorAvatarUrl } from '@/services/imageResources'
import { showToast } from '@/services/toast'
import { ResourceAvatar } from '@/components/ResourceAvatar'
import { ScrollTopFab } from '@/components/BackToTopFab'
import { getMainScrollContainer, getMainScrollTop, scrollMainTo } from '@/utils/mainScroll'
import type { EntityCard, FavoriteEntityType, MediaLibrary, TagCategory } from '@/types/media'

const defaultPageSize = 48
const readable = (value: string) => value && !value.includes('\uFFFD') ? value : '名称待修复'
type EntityPageType = 'actors' | 'directors' | 'series' | 'studios' | 'genres' | 'tags' | 'movie-tags'
type EntityBrowseState = { input?: string; query?: string; sort?: string; page?: number; loadedCount?: number; libraryId?: number; actorCategoryId?: number; favoriteOnly?: boolean; scrollY?: number; restoreScroll?: boolean }
const entityBrowseStateKey = (type: EntityPageType) => type === 'movie-tags' ? 'lmm:movie-tag-browse-state' : `lmm:entity-browse-state:${type}`
const readEntityBrowseState = (type: EntityPageType): EntityBrowseState => {
  try { return JSON.parse(sessionStorage.getItem(entityBrowseStateKey(type)) ?? '{}') as EntityBrowseState }
  catch { return {} }
}
const pageMeta: Record<EntityPageType, { title: string; description: string; searchPlaceholder: string; mediaParam: string; mediaNameParam: string; noun: string }> = {
  tags: { title: '自定义标签', description: '浏览用户手动创建和维护的自定义标签。', searchPlaceholder: '搜索自定义标签', mediaParam: 'customTagId', mediaNameParam: 'customTagName', noun: '自定义标签' },
  'movie-tags': { title: '标签', description: '浏览影片已有标签。', searchPlaceholder: '搜索标签', mediaParam: 'movieTagId', mediaNameParam: 'movieTagName', noun: '标签' },
  genres: { title: '标签', description: '按同步标签浏览影片。', searchPlaceholder: '搜索标签', mediaParam: 'genreId', mediaNameParam: 'genreName', noun: '标签' },
  actors: { title: '演员', description: '按作品数量或名称浏览演员及其关联影片。', searchPlaceholder: '搜索演员', mediaParam: 'actorId', mediaNameParam: 'actorName', noun: '演员' },
  directors: { title: '导演', description: '按作品数量或名称浏览导演及其关联影片。', searchPlaceholder: '搜索导演', mediaParam: 'directorId', mediaNameParam: 'directorName', noun: '导演' },
  series: { title: '系列', description: '按作品数量或名称浏览系列及其关联影片。', searchPlaceholder: '搜索系列', mediaParam: 'seriesId', mediaNameParam: 'seriesName', noun: '系列' },
  studios: { title: '厂商', description: '按作品数量或名称浏览厂商及其关联影片。', searchPlaceholder: '搜索厂商', mediaParam: 'studioId', mediaNameParam: 'studioName', noun: '厂商' },
}

export interface CustomTagsBoardHandle {
  openCreate: () => void
  openCreateForCategory: (categoryId: number) => void
  openSuffixBackfill: () => void
  toggleMergeMode: () => void
  refresh: () => void
}

export interface CustomTagsBoardProps {
  query?: string
  sort?: string
  libraryId?: number
  libraryName?: string
  onSortCustom?: () => void
  onTotalChange?: (total: number) => void
  onBusyChange?: (state: { suffixBackfilling: boolean; mergeMode: boolean; selectedCount: number }) => void
}

export const CustomTagsBoard = forwardRef<CustomTagsBoardHandle, CustomTagsBoardProps>(function CustomTagsBoard(
  { query = '', sort = 'count', libraryId = 0, libraryName = '', onSortCustom, onTotalChange, onBusyChange },
  ref,
) {
  const theme = useTheme()
  const navigate = useNavigate()
  const [tagCategories, setTagCategories] = useState<TagCategory[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [mergeMode, setMergeMode] = useState(false)
  const [batchTagIds, setBatchTagIds] = useState<number[]>([])
  const [editItem, setEditItem] = useState<EntityCard | null>(null)
  const [editName, setEditName] = useState('')
  const [creating, setCreating] = useState(false)
  const [tagCategoryId, setTagCategoryId] = useState<number | '' | 'new'>('')
  const [categoryName, setCategoryName] = useState('')
  const [categoryEditId, setCategoryEditId] = useState<number>()
  const [mergeTagIds, setMergeTagIds] = useState<number[]>([])
  const [mergeName, setMergeName] = useState('')
  const [mergeCategoryId, setMergeCategoryId] = useState<number | ''>('')
  const [mergeDialogOpen, setMergeDialogOpen] = useState(false)
  const [dragCategoryId, setDragCategoryId] = useState<number>()
  const [dragTagId, setDragTagId] = useState<number>()
  const [dragTagCategoryId, setDragTagCategoryId] = useState<number>()
  const [dragOverCategoryId, setDragOverCategoryId] = useState<number>()
  const [dragOverTagId, setDragOverTagId] = useState<number>()
  const [deletePreview, setDeletePreview] = useState<{ item: EntityCard; token: string; count: number } | null>(null)
  const [deleteFeedback, setDeleteFeedback] = useState<{ title: string; message: string; canRefreshPreview?: boolean } | null>(null)
  const [deletePending, setDeletePending] = useState(false)
  const deletePendingRef = useRef(false)
  const [suffixBackfilling, setSuffixBackfilling] = useState(false)
  const [autoTagPromptOpen, setAutoTagPromptOpen] = useState(false)
  const [assignMoviesTarget, setAssignMoviesTarget] = useState<CustomTagBatchAssignTarget | null>(null)
  const loadSeqRef = useRef(0)

  const load = useCallback((bypassCache = false, showLoading = true) => {
    const seq = ++loadSeqRef.current
    if (bypassCache) invalidateBridgeCache('/api/tags/groups')
    if (showLoading) setLoading(true)
    setError('')
    bridge.tagGroups()
      .then((groups) => {
        if (seq === loadSeqRef.current) setTagCategories(groups)
      })
      .catch((reason: Error) => {
        if (seq === loadSeqRef.current) setError(reason.message)
      })
      .finally(() => {
        if (seq === loadSeqRef.current) setLoading(false)
      })
  }, [])

  useEffect(() => { load(false) }, [load])

  const visibleCategories = useMemo(
    () => tagCategories.filter(category => !category.isSystem),
    [tagCategories],
  )

  const normalizedQuery = query.trim().toLocaleLowerCase()
  const filteredTotal = useMemo(
    () => visibleCategories
      .flatMap(category => category.tags)
      .filter(tag => !normalizedQuery || tag.name.toLocaleLowerCase().includes(normalizedQuery))
      .length,
    [normalizedQuery, visibleCategories],
  )

  useEffect(() => {
    onTotalChange?.(filteredTotal)
  }, [filteredTotal, onTotalChange])

  useEffect(() => {
    onBusyChange?.({ suffixBackfilling, mergeMode, selectedCount: batchTagIds.length })
  }, [batchTagIds.length, mergeMode, onBusyChange, suffixBackfilling])

  const sortTags = useCallback((tags: TagCategory['tags']) => {
    const copied = [...tags]
    if (sort === 'custom') return copied
    copied.sort((a, b) => {
      if (sort === 'count-asc') return a.movieCount - b.movieCount || a.name.localeCompare(b.name, 'zh-Hans-CN')
      if (sort === 'name') return a.name.localeCompare(b.name, 'zh-Hans-CN')
      if (sort === 'name-desc') return b.name.localeCompare(a.name, 'zh-Hans-CN')
      return b.movieCount - a.movieCount || a.name.localeCompare(b.name, 'zh-Hans-CN')
    })
    return copied
  }, [sort])

  const openTagMovies = (tag: { id: number; name: string }) => {
    const target = new URLSearchParams({
      customTagId: String(tag.id),
      customTagName: readable(tag.name),
    })
    if (libraryId > 0) {
      target.set('libraryId', String(libraryId))
      if (libraryName) target.set('libraryName', libraryName)
    }
    navigate(`/media?${target.toString()}`)
  }

  const startCreate = useCallback((defaultCategoryId?: number) => {
    setCreating(true)
    setEditItem({ id: 0, name: '', movieCount: 0 })
    setEditName('')
    setTagCategoryId(defaultCategoryId ?? visibleCategories[0]?.id ?? '')
  }, [visibleCategories])

  const openMergeDialogForSelection = useCallback(() => {
    if (batchTagIds.length < 2) return
    setMergeTagIds(batchTagIds)
    const firstTagName = visibleCategories.flatMap(c => c.tags).find(t => t.id === batchTagIds[0])?.name ?? ''
    setMergeName(firstTagName)
    setMergeCategoryId(visibleCategories[0]?.id ?? '')
    setMergeDialogOpen(true)
  }, [batchTagIds, visibleCategories])

  const toggleMergeMode = useCallback(() => {
    if (mergeMode) {
      if (batchTagIds.length >= 2) {
        openMergeDialogForSelection()
        return
      }
      setMergeMode(false)
      setBatchTagIds([])
      return
    }
    setMergeMode(true)
    setBatchTagIds([])
  }, [batchTagIds.length, mergeMode, openMergeDialogForSelection])

  useImperativeHandle(ref, () => ({
    openCreate: () => startCreate(),
    openCreateForCategory: (categoryId: number) => startCreate(categoryId),
    openSuffixBackfill: () => setAutoTagPromptOpen(true),
    toggleMergeMode,
    refresh: () => load(true),
  }), [load, startCreate, toggleMergeMode])

  const startEditTag = (item: EntityCard) => {
    setCreating(false)
    setEditItem(item)
    setEditName(readable(item.name))
  }

  const saveEdit = () => {
    const value = editName.trim()
    if (!value) return
    if (creating && tagCategoryId === 'new') {
      bridge.createTagCategory(value).then((result) => {
        invalidateBridgeCache('/api/tags/groups')
        showToast({ message: result.message, severity: 'success' })
        setTagCategories(categories => [...categories, { id: Number(result.id), name: value, sortOrder: Math.max(-1, ...categories.map(category => category.sortOrder)) + 1, isSystem: false, tags: [] }])
        setEditItem(null); setCreating(false); setTagCategoryId('')
      }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
      return
    }
    const action = creating
      ? bridge.createTag({ name: value, categoryId: tagCategoryId === '' || tagCategoryId === 'new' ? undefined : tagCategoryId })
      : bridge.updateTag(editItem!.id, { name: value })
    action.then((result) => {
      invalidateBridgeCache('/api/tags/groups')
      showToast({ message: result.message, severity: 'success' })
      setEditItem(null); setCreating(false)
      if (creating && tagCategoryId !== 'new' && tagCategoryId !== '' && 'id' in result) {
        setTagCategories(categories => categories.map(category => category.id === tagCategoryId
          ? { ...category, tags: [...category.tags, { id: Number(result.id), name: value, movieCount: 0, isRating: false, categoryId: tagCategoryId }] }
          : category))
      } else if (!creating) {
        setTagCategories(categories => categories.map(category => ({
          ...category,
          tags: category.tags.map(tag => tag.id === editItem?.id ? { ...tag, name: value } : tag),
        })))
      } else {
        load(true, false)
      }
    }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
  }

  const saveCategory = () => {
    const value = categoryName.trim()
    if (!value) return
    const action = categoryEditId ? bridge.updateTagCategory(categoryEditId, value) : bridge.createTagCategory(value)
    action.then((result) => {
      invalidateBridgeCache('/api/tags/groups')
      showToast({ message: result.message, severity: 'success' })
      if (categoryEditId) {
        setTagCategories(categories => categories.map(category => category.id === categoryEditId ? { ...category, name: value } : category))
      } else if ('id' in result) {
        setTagCategories(categories => [...categories, { id: Number(result.id), name: value, sortOrder: Math.max(-1, ...categories.map(category => category.sortOrder)) + 1, isSystem: false, tags: [] }])
      }
      setCategoryName(''); setCategoryEditId(undefined)
    }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
  }

  const mergeTags = () => {
    if (mergeTagIds.length < 2 || !mergeName.trim() || mergeCategoryId === '') return
    bridge.mergeTags(mergeTagIds, mergeName.trim(), mergeCategoryId).then((result) => {
      invalidateBridgeCache('/api/tags/groups')
      showToast({ message: result.message, severity: 'success' })
      setMergeTagIds([])
      setBatchTagIds([])
      setMergeMode(false)
      setMergeName('')
      setMergeDialogOpen(false)
      setTagCategories(categories => {
        const targetCategory = categories.find(category => category.id === mergeCategoryId)
        if (!targetCategory) return categories
        const targetTag = targetCategory.tags.find(tag => tag.id === result.targetId)
        const replacement = { id: result.targetId, name: mergeName.trim(), movieCount: result.movieCount, isRating: false, categoryId: mergeCategoryId }
        return categories.map(category => ({
          ...category,
          tags: category.tags
            .filter(tag => !mergeTagIds.includes(tag.id) && tag.id !== result.targetId)
            .concat(category.id === mergeCategoryId ? [targetTag ? { ...targetTag, name: mergeName.trim(), movieCount: result.movieCount } : replacement] : []),
        }))
      })
    }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
  }

  const reorderCategory = (categoryId: number) => {
    const currentIndex = visibleCategories.findIndex(category => category.id === categoryId)
    const targetIndex = visibleCategories.findIndex(category => category.id === dragOverCategoryId)
    if (currentIndex < 0 || targetIndex < 0 || currentIndex === targetIndex) return
    bridge.reorderTagCategory(categoryId, targetIndex)
      .then((result) => {
        invalidateBridgeCache('/api/tags/groups')
        showToast({ message: result.message, severity: 'success' })
        const next = [...visibleCategories]
        const [moved] = next.splice(currentIndex, 1)
        next.splice(targetIndex, 0, moved)
        setTagCategories(categories => {
          const system = categories.filter(category => category.isSystem)
          return [...system, ...next.map((category, index) => ({ ...category, sortOrder: index + 1 }))]
        })
      })
      .catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
  }

  const moveTagToCategory = (tagId: number, categoryId: number) => {
    const sourceCategory = tagCategories.find(category => category.tags.some(tag => tag.id === tagId))
    if (!sourceCategory || sourceCategory.id === categoryId) return
    bridge.moveTag(tagId, categoryId)
      .then((result) => {
        invalidateBridgeCache('/api/tags/groups')
        showToast({ message: result.message, severity: 'success' })
        setDragTagId(undefined); setDragOverCategoryId(undefined)
        setTagCategories(categories => categories.map(category => category.id === categoryId
          ? {
              ...category,
              tags: [
                ...category.tags,
                ...categories.flatMap(item => item.tags).filter(tag => tag.id === tagId).map(tag => ({ ...tag, categoryId })),
              ],
            }
          : { ...category, tags: category.tags.filter(tag => tag.id !== tagId) }))
      })
      .catch((reason: Error) => {
        showToast({ message: reason.message, severity: 'error' })
        setDragTagId(undefined); setDragOverCategoryId(undefined)
      })
  }

  const requestDelete = (item: EntityCard) => {
    setDeleteFeedback(null)
    bridge.previewDeleteTag(item.id)
      .then((preview) => setDeletePreview({ item, token: preview.confirmationToken, count: preview.affectedMovies }))
      .catch((reason: Error) => setDeleteFeedback({ title: '无法删除标签', message: reason.message }))
  }

  const confirmDelete = () => {
    if (!deletePreview || deletePendingRef.current) return
    const target = deletePreview
    deletePendingRef.current = true
    setDeletePending(true)
    bridge.deleteTag(target.item.id, target.token)
      .then((result) => {
        invalidateBridgeCache('/api/tags/groups')
        showToast({
          message: result.message,
          severity: 'success',
          actionLabel: result.auditId ? '撤销' : undefined,
          onAction: result.auditId ? () => {
            void bridge.rollbackOperation(result.auditId!).then((r) => {
              showToast({ message: r.message, severity: 'info' })
              load(true, false)
            }).catch((e: Error) => showToast({ message: e.message, severity: 'error' }))
          } : undefined,
        })
        setBatchTagIds(ids => ids.filter(id => id !== target.item.id))
        setTagCategories(categories => categories.map(category => ({
          ...category,
          tags: category.tags.filter(tag => tag.id !== target.item.id),
        })))
        setDeletePreview(null); setDeleteFeedback(null)
      })
      .catch((reason: Error) => {
        const tokenExpired = reason.message.includes('确认令牌无效或已过期')
        setDeleteFeedback({
          title: '无法删除标签',
          message: tokenExpired ? '删除确认已失效或过期。标签尚未删除，请重新获取删除预览后再确认。' : reason.message,
          canRefreshPreview: tokenExpired,
        })
      })
      .finally(() => { deletePendingRef.current = false; setDeletePending(false) })
  }

  const refreshDeletePreview = () => {
    if (!deletePreview || deletePendingRef.current) return
    const item = deletePreview.item
    deletePendingRef.current = true
    setDeletePending(true)
    setDeleteFeedback(null)
    bridge.previewDeleteTag(item.id)
      .then((preview) => setDeletePreview({ item, token: preview.confirmationToken, count: preview.affectedMovies }))
      .catch((reason: Error) => setDeleteFeedback({ title: '无法重新获取删除预览', message: reason.message, canRefreshPreview: true }))
      .finally(() => { deletePendingRef.current = false; setDeletePending(false) })
  }

  const viewRelatedMovies = () => {
    if (!deletePreview) return
    const target = new URLSearchParams({ customTagId: String(deletePreview.item.id), customTagName: readable(deletePreview.item.name) })
    setDeletePreview(null)
    navigate(`/media?${target.toString()}`)
  }

  const backfillSuffixTags = () => {
    if (suffixBackfilling) return
    setSuffixBackfilling(true)
    bridge.backfillFilenameSuffixTags()
      .then((result) => {
        invalidateBridgeCache('/api/tags/groups')
        setAutoTagPromptOpen(false)
        showToast({ message: result.message, severity: 'success' })
        load(true, false)
      })
      .catch((reason: Error) => {
        setAutoTagPromptOpen(false)
        showToast({ message: reason.message, severity: 'error' })
      })
      .finally(() => setSuffixBackfilling(false))
  }

  if (loading && tagCategories.length === 0) {
    return <Box sx={{ minHeight: 240, display: 'grid', placeItems: 'center' }}><CircularProgress/></Box>
  }

  if (error && tagCategories.length === 0) {
    return <Alert severity="error">{error}</Alert>
  }

  return (
    <>
      {mergeMode && (
        <Paper variant="outlined" sx={{ px: 1.5, py: 0.9, mb: 1.5, borderRadius: 2, borderColor: 'primary.main', bgcolor: alpha(theme.palette.primary.main, 0.05) }}>
          <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
            <Typography variant="body2" sx={{ fontWeight: 700 }}>
              合并模式：点选 2 个及以上标签卡片后合并（已选 {batchTagIds.length} 个）
            </Typography>
            <Stack direction="row" spacing={0.75}>
              <Button size="small" variant="contained" disabled={batchTagIds.length < 2} onClick={openMergeDialogForSelection}>
                合并所选 ({batchTagIds.length})
              </Button>
              <Button size="small" variant="outlined" onClick={() => { setMergeMode(false); setBatchTagIds([]) }}>
                退出合并
              </Button>
            </Stack>
          </Stack>
        </Paper>
      )}

      {visibleCategories.length === 0 ? (
        <EmptyState title="暂无自定义标签分类" description="点击「新建标签」创建第一个分类与标签。"/>
      ) : (
        <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', lg: 'repeat(2, minmax(0, 1fr))' }, gap: 1.5, alignItems: 'stretch' }}>
          {visibleCategories.map((category) => {
            const matchedTags = category.tags.filter(tag => !normalizedQuery || tag.name.toLocaleLowerCase().includes(normalizedQuery))
            const tags = sortTags(matchedTags)
            const totalLinks = category.tags.reduce((sum, tag) => sum + tag.movieCount, 0)
            const maxCount = Math.max(1, ...category.tags.map(tag => tag.movieCount))
            const isDragTarget = dragOverCategoryId === category.id

            return (
              <Card
                key={category.id}
                variant="outlined"
                onDragOver={(event) => {
                  event.preventDefault()
                  setDragOverCategoryId(current => current === category.id ? current : category.id)
                }}
                onDragLeave={(event) => {
                  if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setDragOverCategoryId(undefined)
                }}
                onDrop={(event) => {
                  event.preventDefault()
                  if (dragTagId && dragTagCategoryId !== category.id) moveTagToCategory(dragTagId, category.id)
                  else if (dragCategoryId) reorderCategory(dragCategoryId)
                  setDragCategoryId(undefined)
                  setDragTagId(undefined)
                  setDragTagCategoryId(undefined)
                  setDragOverTagId(undefined)
                  setDragOverCategoryId(undefined)
                }}
                sx={{
                  height: '100%',
                  minWidth: 0,
                  display: 'flex',
                  flexDirection: 'column',
                  borderRadius: 2.5,
                  borderColor: isDragTarget ? 'primary.main' : 'divider',
                  boxShadow: isDragTarget ? 2 : 0,
                  transition: 'border-color .15s, box-shadow .15s',
                  '& .cat-actions': { opacity: { xs: 1, md: 0 }, transition: 'opacity .15s' },
                  '&:hover .cat-actions, &:focus-within .cat-actions': { opacity: 1 },
                }}
              >
                <Box
                  draggable={categoryEditId !== category.id}
                  onDragStart={() => setDragCategoryId(category.id)}
                  onDragEnd={() => { setDragCategoryId(undefined); setDragOverCategoryId(undefined) }}
                  sx={{
                    px: 1.75,
                    py: 1.25,
                    cursor: categoryEditId === category.id ? 'default' : 'grab',
                    '&:active': { cursor: 'grabbing' },
                  }}
                >
                  {categoryEditId === category.id ? (
                    <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
                      <TextField autoFocus size="small" value={categoryName} onChange={(event) => setCategoryName(event.target.value)} error={!categoryName.trim()} sx={{ flex: 1 }}/>
                      <Button size="small" variant="contained" disabled={!categoryName.trim()} onMouseDown={(event) => event.stopPropagation()} onClick={(event) => { event.stopPropagation(); saveCategory() }}>保存</Button>
                      <Button size="small" onMouseDown={(event) => event.stopPropagation()} onClick={(event) => { event.stopPropagation(); setCategoryEditId(undefined); setCategoryName('') }}>取消</Button>
                    </Stack>
                  ) : (
                    <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
                      <DragIndicatorRoundedIcon sx={{ fontSize: 16, color: 'text.disabled', flexShrink: 0 }}/>
                      <Typography noWrap sx={{ fontWeight: 800, fontSize: '0.96rem', minWidth: 0 }} title={category.name}>
                        {category.name}
                      </Typography>
                      <Typography variant="caption" color="text.secondary" noWrap sx={{ ml: 0.25 }}>
                        {category.tags.length} 个标签 · {totalLinks} 次关联
                      </Typography>
                      <Box sx={{ flex: 1 }}/>
                      <Stack className="cat-actions" direction="row" spacing={0.25} sx={{ flexShrink: 0 }}>
                        <Tooltip title="在此分类下新建标签">
                          <IconButton size="small" onMouseDown={(event) => event.stopPropagation()} onClick={(event) => { event.stopPropagation(); startCreate(category.id) }}>
                            <AddRoundedIcon sx={{ fontSize: 17 }}/>
                          </IconButton>
                        </Tooltip>
                        <Tooltip title="重命名分类">
                          <IconButton size="small" onMouseDown={(event) => event.stopPropagation()} onClick={(event) => { event.stopPropagation(); setCategoryEditId(category.id); setCategoryName(category.name) }}>
                            <EditRoundedIcon sx={{ fontSize: 15 }}/>
                          </IconButton>
                        </Tooltip>
                        {category.tags.length === 0 && (
                          <Tooltip title="删除空分类">
                            <IconButton
                              size="small"
                              color="error"
                              onMouseDown={(event) => event.stopPropagation()}
                              onClick={(event) => {
                                event.stopPropagation()
                                bridge.deleteTagCategory(category.id)
                                  .then((result) => {
                                    invalidateBridgeCache('/api/tags/groups')
                                    showToast({ message: result.message, severity: 'success' })
                                    setTagCategories(categories => categories.filter(item => item.id !== category.id))
                                  })
                                  .catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
                              }}
                            >
                              <DeleteOutlineRoundedIcon sx={{ fontSize: 16 }}/>
                            </IconButton>
                          </Tooltip>
                        )}
                      </Stack>
                    </Stack>
                  )}
                </Box>

                <Divider/>

                <Box sx={{ p: 1.35, flex: 1 }}>
                  {tags.length === 0 ? (
                    <Typography variant="body2" color="text.secondary" sx={{ py: 1.5, textAlign: 'center' }}>
                      {normalizedQuery ? '此分类下没有匹配标签' : '暂无标签'}
                    </Typography>
                  ) : (
                    <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(154px, 1fr))', gap: 1 }}>
                      {tags.map((tag) => {
                        const isSelected = mergeMode && batchTagIds.includes(tag.id)
                        const isZero = tag.movieCount === 0
                        const barRatio = tag.movieCount > 0 ? Math.max(4, Math.round((tag.movieCount / maxCount) * 100)) : 0
                        return (
                          <Box
                            key={tag.id}
                            draggable={!mergeMode}
                            onDragStart={(event) => {
                              event.stopPropagation()
                              setDragTagId(tag.id)
                              setDragTagCategoryId(category.id)
                            }}
                            onDragOver={(event) => {
                              if (!mergeMode && !category.isSystem && dragTagId && dragTagCategoryId === category.id && dragTagId !== tag.id) {
                                event.preventDefault()
                                event.stopPropagation()
                                setDragOverTagId(current => current === tag.id ? current : tag.id)
                                setDragOverCategoryId(undefined)
                              }
                            }}
                            onDragLeave={() => {
                              setDragOverTagId(current => current === tag.id ? undefined : current)
                            }}
                            onDrop={(event) => {
                              if (!mergeMode && !category.isSystem && dragTagId && dragTagCategoryId === category.id) {
                                event.preventDefault()
                                event.stopPropagation()
                                if (dragTagId !== tag.id) {
                                  const baseTags = sortTags(category.tags)
                                  const fromIdx = baseTags.findIndex(item => item.id === dragTagId)
                                  const toIdx = baseTags.findIndex(item => item.id === tag.id)
                                  if (fromIdx >= 0 && toIdx >= 0 && fromIdx !== toIdx) {
                                    const nextTags = [...baseTags]
                                    const [moved] = nextTags.splice(fromIdx, 1)
                                    nextTags.splice(toIdx, 0, moved)
                                    const nextIds = nextTags.map(item => item.id)
                                    const prevCategories = tagCategories
                                    setTagCategories(current => current.map(cat => cat.id === category.id ? { ...cat, tags: nextTags } : cat))
                                    onSortCustom?.()
                                    bridge.reorderCategoryTags(category.id, nextIds)
                                      .then((result) => {
                                        invalidateBridgeCache('/api/tags/groups')
                                        showToast({ message: result.message, severity: 'success' })
                                      })
                                      .catch((reason: Error) => {
                                        setTagCategories(prevCategories)
                                        showToast({ message: reason.message, severity: 'error' })
                                      })
                                  }
                                }
                                setDragTagId(undefined)
                                setDragTagCategoryId(undefined)
                                setDragOverTagId(undefined)
                                setDragOverCategoryId(undefined)
                              }
                            }}
                            onDragEnd={() => {
                              setDragTagId(undefined)
                              setDragTagCategoryId(undefined)
                              setDragOverTagId(undefined)
                              setDragOverCategoryId(undefined)
                            }}
                            onClick={() => {
                              if (mergeMode) {
                                setBatchTagIds(current => current.includes(tag.id) ? current.filter(id => id !== tag.id) : [...current, tag.id])
                                return
                              }
                              openTagMovies(tag)
                            }}
                            sx={{
                              position: 'relative',
                              borderRadius: 1.75,
                              border: 1,
                              borderColor: isSelected || dragOverTagId === tag.id ? 'primary.main' : 'divider',
                              outline: dragOverTagId === tag.id ? '2px dashed' : 'none',
                              outlineColor: 'primary.main',
                              outlineOffset: '-2px',
                              bgcolor: isSelected ? alpha(theme.palette.primary.main, 0.08) : 'background.paper',
                              px: 1.35,
                              py: 1.15,
                              cursor: 'pointer',
                              userSelect: 'none',
                              display: 'flex',
                              flexDirection: 'column',
                              gap: 0.75,
                              minWidth: 0,
                              transition: 'border-color .15s, background-color .15s, transform .12s',
                              '& .tag-card-actions': { opacity: { xs: 1, md: 0 }, transition: 'opacity .14s' },
                              '&:hover': {
                                borderColor: isSelected ? 'primary.main' : alpha(theme.palette.primary.main, 0.45),
                                bgcolor: isSelected ? alpha(theme.palette.primary.main, 0.1) : 'action.hover',
                              },
                              '&:hover .tag-card-actions, &:focus-within .tag-card-actions': { opacity: 1 },
                            }}
                          >
                            <Box sx={{ display: 'flex', alignItems: 'flex-start', gap: 0.5, minWidth: 0 }}>
                              <Typography
                                noWrap
                                title={readable(tag.name)}
                                sx={{
                                  flex: 1,
                                  minWidth: 0,
                                  fontWeight: 700,
                                  fontSize: '0.88rem',
                                  lineHeight: 1.3,
                                  color: isZero ? 'text.secondary' : 'text.primary',
                                }}
                              >
                                {readable(tag.name)}
                              </Typography>
                              {!mergeMode && (
                                <Stack className="tag-card-actions" direction="row" spacing={0.15} sx={{ flexShrink: 0, mt: -0.35, mr: -0.5 }}>
                                  {!category.isSystem && (
                                    <Tooltip title="批量添加影片到此标签">
                                      <IconButton
                                        size="small"
                                        aria-label={`为标签 ${readable(tag.name)} 批量添加影片`}
                                        sx={{ p: 0.25 }}
                                        onMouseDown={(event) => event.stopPropagation()}
                                        onClick={(event) => {
                                          event.stopPropagation()
                                          setAssignMoviesTarget({ id: tag.id, name: readable(tag.name), movieCount: tag.movieCount })
                                        }}
                                      >
                                        <PlaylistAddRoundedIcon sx={{ fontSize: 15 }}/>
                                      </IconButton>
                                    </Tooltip>
                                  )}
                                  <Tooltip title="编辑标签">
                                    <IconButton
                                      size="small"
                                      sx={{ p: 0.25 }}
                                      onMouseDown={(event) => event.stopPropagation()}
                                      onClick={(event) => {
                                        event.stopPropagation()
                                        startEditTag({ id: tag.id, name: tag.name, movieCount: tag.movieCount })
                                      }}
                                    >
                                      <EditRoundedIcon sx={{ fontSize: 14 }}/>
                                    </IconButton>
                                  </Tooltip>
                                  <Tooltip title="删除标签">
                                    <IconButton
                                      size="small"
                                      color="error"
                                      sx={{ p: 0.25 }}
                                      onMouseDown={(event) => event.stopPropagation()}
                                      onClick={(event) => {
                                        event.stopPropagation()
                                        requestDelete({ id: tag.id, name: tag.name, movieCount: tag.movieCount })
                                      }}
                                    >
                                      <DeleteOutlineRoundedIcon sx={{ fontSize: 14 }}/>
                                    </IconButton>
                                  </Tooltip>
                                </Stack>
                              )}
                            </Box>
                            <Typography variant="caption" color="text.secondary" sx={{ fontSize: '0.76rem', lineHeight: 1.2 }}>
                              {tag.movieCount} 部影片
                            </Typography>
                            <Box sx={{ height: 3.5, width: '100%', borderRadius: 999, bgcolor: 'action.hover', overflow: 'hidden' }}>
                              <Box
                                sx={{
                                  height: '100%',
                                  width: `${barRatio}%`,
                                  minWidth: tag.movieCount > 0 ? 4 : 0,
                                  borderRadius: 999,
                                  bgcolor: 'primary.main',
                                  transition: 'width .2s ease',
                                }}
                              />
                            </Box>
                          </Box>
                        )
                      })}
                    </Box>
                  )}
                </Box>
              </Card>
            )
          })}
        </Box>
      )}

      <Dialog open={mergeDialogOpen} onClose={() => setMergeDialogOpen(false)} fullWidth maxWidth="xs">
        <DialogTitle>合并标签</DialogTitle>
        <DialogContent dividers>
          <Typography variant="body2" color="text.secondary" sx={{ mb: 0.75 }}>已选择 {mergeTagIds.length} 个标签</Typography>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.75, mb: 1.5 }}>
            {mergeTagIds.map(id => {
              const tag = tagCategories.flatMap(category => category.tags).find(item => item.id === id)
              return tag ? <Box key={tag.id} sx={{ px: 1, py: 0.4, border: 1, borderColor: 'divider', borderRadius: 1.5, bgcolor: 'action.hover' }}>{tag.name}</Box> : null
            })}
          </Box>
          <TextField autoFocus fullWidth size="small" label="合并后的新名称" value={mergeName} onChange={(event) => setMergeName(event.target.value)} sx={{ mb: 1.5 }}/>
          <TextField select fullWidth size="small" label="合并后所属分类" value={mergeCategoryId} onChange={(event) => setMergeCategoryId(Number(event.target.value))}>
            {visibleCategories.map(category => <MenuItem key={category.id} value={category.id}>{category.name}</MenuItem>)}
          </TextField>
          <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 1 }}>将保留来源标签的全部影片关联，并自动去重。</Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setMergeDialogOpen(false)}>取消</Button>
          <Button variant="contained" disabled={mergeTagIds.length < 2 || !mergeName.trim() || mergeCategoryId === ''} onClick={mergeTags}>保存</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={Boolean(editItem)} onClose={() => { setEditItem(null); setCreating(false); setTagCategoryId('') }} fullWidth maxWidth="xs">
        <DialogTitle>{creating ? (tagCategoryId === 'new' ? '新建主分类' : '新建标签') : '编辑标签'}</DialogTitle>
        <DialogContent dividers>
          <TextField autoFocus fullWidth margin="normal" label={creating && tagCategoryId === 'new' ? '主分类名称' : '名称'} placeholder={creating && tagCategoryId === 'new' ? '输入新的主分类名称' : undefined} value={editName} onChange={(event) => setEditName(event.target.value)} slotProps={{ htmlInput: { maxLength: 100 } }}/>
          {creating && (
            <TextField select fullWidth margin="normal" label="所属分类" value={tagCategoryId} onChange={(event) => setTagCategoryId(event.target.value === 'new' ? 'new' : Number(event.target.value))}>
              {visibleCategories.map(category => <MenuItem key={category.id} value={category.id}>{category.name}</MenuItem>)}
              <MenuItem value="new">＋ 新建主分类</MenuItem>
            </TextField>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => { setEditItem(null); setCreating(false); setTagCategoryId('') }}>取消</Button>
          <Button variant="contained" disabled={!editName.trim() || (creating && tagCategoryId === '')} onClick={saveEdit}>保存</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={Boolean(deletePreview || deleteFeedback)} onClose={() => { if (deletePending) return; setDeletePreview(null); setDeleteFeedback(null) }} fullWidth maxWidth="xs">
        <DialogTitle>{deleteFeedback?.title ?? (deletePreview && deletePreview.count > 0 ? '无法删除标签' : '确认删除标签')}</DialogTitle>
        <DialogContent dividers>
          <DialogContentText>{deletePending ? '正在处理，请稍候…' : deleteFeedback?.message ?? (deletePreview && deletePreview.count > 0 ? `标签“${deletePreview.item.name}”当前关联 ${deletePreview.count} 部影片，不能直接删除。请先处理这些影片的标签关联。` : `确定删除标签“${deletePreview?.item.name ?? ''}”吗？该标签目前没有关联影片。`)}</DialogContentText>
        </DialogContent>
        <DialogActions>
          {deleteFeedback ? (
            <>
              <Button disabled={deletePending} onClick={() => { setDeletePreview(null); setDeleteFeedback(null) }}>关闭</Button>
              {deleteFeedback.canRefreshPreview && <Button variant="contained" disabled={deletePending || !deletePreview} onClick={refreshDeletePreview}>{deletePending ? '正在获取…' : '重新获取删除预览'}</Button>}
            </>
          ) : (
            <>
              <Button disabled={deletePending} onClick={() => setDeletePreview(null)}>取消</Button>
              {deletePreview && deletePreview.count > 0
                ? <Button variant="contained" disabled={deletePending} onClick={viewRelatedMovies}>查看关联影片</Button>
                : <Button color="error" variant="contained" disabled={deletePending} onClick={confirmDelete}>{deletePending ? '删除中…' : '确认删除'}</Button>}
            </>
          )}
        </DialogActions>
      </Dialog>

      <AutoTagBackfillDialog open={autoTagPromptOpen} running={suffixBackfilling} onClose={() => setAutoTagPromptOpen(false)} onConfirm={backfillSuffixTags}/>
      <CustomTagBatchAssignDialog
        open={Boolean(assignMoviesTarget)}
        tag={assignMoviesTarget}
        initialLibraryId={libraryId}
        onClose={() => setAssignMoviesTarget(null)}
        onAssigned={() => load(true, false)}
      />
    </>
  )
})

export default function EntityPage({ type }: { type: EntityPageType }) {
  const actorMode = type === 'actors'
  const customTagMode = type === 'tags'
  const movieTagMode = type === 'movie-tags'
  const favoriteEntityType: FavoriteEntityType | null =
    type === 'actors' ? 'actor'
      : type === 'genres' ? 'genre'
        : type === 'studios' ? 'studio'
          : type === 'directors' ? 'director'
            : type === 'series' ? 'series'
              : null
  const browseStateKey = entityBrowseStateKey(type)
  const savedBrowseState = useMemo(() => customTagMode ? {} : readEntityBrowseState(type), [customTagMode, type])
  const shouldRestoreScroll = useRef(Boolean(savedBrowseState.restoreScroll && (savedBrowseState.scrollY ?? 0) > 0))
  const savedScrollY = useRef(savedBrowseState.scrollY ?? 0)
  const meta = pageMeta[type]
  const navigate = useNavigate()
  const [searchParams, setSearchParams] = useSearchParams()
  const [items, setItems] = useState<EntityCard[]>([])
  const [libraries, setLibraries] = useState<MediaLibrary[]>([])
  const [total, setTotal] = useState(0)
  const [page, setPage] = useState(savedBrowseState.page ?? 1)
  const { pageSize, gridRef } = useAdaptiveGridPageSize({ defaultPageSize, minCardWidth: actorMode ? 150 : 190, estimatedCardHeight: actorMode ? 192 : 76 })
  const [input, setInput] = useState(savedBrowseState.input ?? '')
  const [query, setQuery] = useState(savedBrowseState.query ?? '')
  const [sort, setSort] = useState(savedBrowseState.sort ?? 'count')
  const [libraryId, setLibraryId] = useState(actorMode ? (savedBrowseState.libraryId ?? 0) : 0)
  const [actorCategoryId, setActorCategoryId] = useState(
    actorMode && (savedBrowseState.actorCategoryId === -1 || savedBrowseState.actorCategoryId === -2)
      ? savedBrowseState.actorCategoryId
      : 0,
  )
  const [favoriteOnly, setFavoriteOnly] = useState(Boolean(favoriteEntityType && savedBrowseState.favoriteOnly))
  const [entityCtxMenu, setEntityCtxMenu] = useState<{ mouseX: number; mouseY: number; item: EntityCard } | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [profileCompleting, setProfileCompleting] = useState(false)
  const [maintenanceOpen, setMaintenanceOpen] = useState(false)
  const [maintenanceInitialTab, setMaintenanceInitialTab] = useState<ActorMaintenanceTab>('overview')
  const [duplicateGroupCount, setDuplicateGroupCount] = useState(0)
  const [healthAuditCount, setHealthAuditCount] = useState(0)
  const { isMobile } = useMobileLayout()
  const [mobileMoreAnchor, setMobileMoreAnchor] = useState<HTMLElement | null>(null)
  const [mobileSearchOpen, setMobileSearchOpen] = useState(false)
  const customTagsRef = useRef<CustomTagsBoardHandle>(null)
  const [customTagState, setCustomTagState] = useState({ suffixBackfilling: false, mergeMode: false, selectedCount: 0 })
  const customActorMode = actorMode && actorCategoryId === -1 && !favoriteOnly
  const customActorsRef = useRef<CustomActorsBoardHandle>(null)
  const [customActorState, setCustomActorState] = useState<CustomActorsBoardState>({ linkingAll: false, actorsCount: 0, mergeMode: false, selectedCount: 0, loading: false, error: '' })
  const [waterfall, setWaterfall] = useState<boolean>(() => movieWallBrowseMode(readCachedMovieWallDisplay()) === 'waterfall')
  const [loadingMore, setLoadingMore] = useState(false)
  const [showBackToTop, setShowBackToTop] = useState(false)
  const loadingMoreRef = useRef(false)
  const waterfallSentinelRef = useRef<HTMLDivElement | null>(null)
  const restoreLoadedCountRef = useRef<number>(
    savedBrowseState.restoreScroll && (savedBrowseState.loadedCount ?? 0) > 0 ? (savedBrowseState.loadedCount ?? 0) : 0,
  )

  useEffect(() => {
    const syncFromSettings = () => {
      const cached = readCachedMovieWallDisplay()
      if (cached) {
        setWaterfall(movieWallBrowseMode(cached) === 'waterfall')
        return
      }
      bridge.allSettings()
        .then((s) => setWaterfall(movieWallBrowseMode(s.movieWallDisplay) === 'waterfall'))
        .catch(() => undefined)
    }
    syncFromSettings()
    const onDisplayUpdated = (event: Event) => {
      const detail = (event as CustomEvent<MovieWallDisplaySettings>).detail
      setWaterfall(movieWallBrowseMode(detail ?? readCachedMovieWallDisplay()) === 'waterfall')
    }
    window.addEventListener(MOVIE_WALL_DISPLAY_UPDATED_EVENT, onDisplayUpdated)
    return () => window.removeEventListener(MOVIE_WALL_DISPLAY_UPDATED_EVENT, onDisplayUpdated)
  }, [])

  useEffect(() => {
    if (!waterfall || customTagMode || customActorMode) {
      setShowBackToTop(false)
      return
    }
    const update = () => setShowBackToTop(getMainScrollTop() > 600)
    update()
    const main = getMainScrollContainer()
    main?.addEventListener('scroll', update, { passive: true })
    window.addEventListener('scroll', update, { passive: true })
    return () => {
      main?.removeEventListener('scroll', update)
      window.removeEventListener('scroll', update)
    }
  }, [customActorMode, customTagMode, waterfall])

  const loadSeqRef = useRef(0)
  const load = useCallback((showLoading = true) => {
    if (customTagMode) {
      customTagsRef.current?.refresh()
      return
    }
    if (customActorMode) {
      customActorsRef.current?.refresh()
      return
    }
    const seq = ++loadSeqRef.current
    loadingMoreRef.current = false
    setLoadingMore(false)
    if (showLoading) setLoading(true)
    setError('')
    const requestLimit = waterfall
      ? Math.min(480, Math.max(pageSize, restoreLoadedCountRef.current || 0))
      : pageSize
    const requestOffset = waterfall ? 0 : (page - 1) * pageSize
    restoreLoadedCountRef.current = 0
    bridge.entities(type, query, sort, requestLimit, requestOffset, actorMode && libraryId ? libraryId : undefined, actorMode && actorCategoryId ? actorCategoryId : undefined, Boolean(favoriteEntityType && favoriteOnly))
      .then((result) => { if (seq !== loadSeqRef.current) return; if (actorMode) void prefetchActorImageTickets(result.items.map(item => item.id)); setItems(result.items); setTotal(result.total) })
      .catch((reason: Error) => { if (seq === loadSeqRef.current) setError(reason.message) })
      .finally(() => { if (seq === loadSeqRef.current) setLoading(false) })
  }, [actorCategoryId, actorMode, customActorMode, customTagMode, favoriteEntityType, favoriteOnly, libraryId, page, pageSize, query, sort, type, waterfall])
  useEffect(() => { if (!customTagMode && !customActorMode) load() }, [customActorMode, customTagMode, load])

  const hasMoreWaterfall = waterfall && !customTagMode && !customActorMode && items.length < total
  const loadMoreWaterfall = useCallback(() => {
    if (!hasMoreWaterfall || loading || loadingMoreRef.current) return
    const seq = loadSeqRef.current
    loadingMoreRef.current = true
    setLoadingMore(true)
    bridge.entities(type, query, sort, pageSize, items.length, actorMode && libraryId ? libraryId : undefined, actorMode && actorCategoryId ? actorCategoryId : undefined, Boolean(favoriteEntityType && favoriteOnly))
      .then((result) => {
        if (seq !== loadSeqRef.current) return
        if (actorMode) void prefetchActorImageTickets(result.items.map(item => item.id))
        setItems((prev) => {
          const seen = new Set(prev.map(x => x.id))
          const next = [...prev]
          for (const entry of result.items) {
            if (!seen.has(entry.id)) {
              seen.add(entry.id)
              next.push(entry)
            }
          }
          return next
        })
        setTotal(result.total)
      })
      .catch((reason: Error) => { if (seq === loadSeqRef.current) setError(reason.message) })
      .finally(() => {
        if (seq === loadSeqRef.current) {
          loadingMoreRef.current = false
          setLoadingMore(false)
        }
      })
  }, [actorCategoryId, actorMode, favoriteEntityType, favoriteOnly, hasMoreWaterfall, items.length, libraryId, loading, pageSize, query, sort, type])

  useEffect(() => {
    if (!hasMoreWaterfall || loading) return
    const node = waterfallSentinelRef.current
    if (!node || typeof IntersectionObserver === 'undefined') return
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some(e => e.isIntersecting)) loadMoreWaterfall()
      },
      { rootMargin: '420px 0px' },
    )
    observer.observe(node)
    return () => observer.disconnect()
  }, [hasMoreWaterfall, loadMoreWaterfall, loading])

  useEffect(() => {
    if (customTagMode) return
    sessionStorage.setItem(browseStateKey, JSON.stringify({
      input,
      query,
      sort,
      page,
      loadedCount: waterfall ? items.length : undefined,
      libraryId,
      actorCategoryId,
      favoriteOnly: favoriteEntityType ? favoriteOnly : undefined,
      scrollY: shouldRestoreScroll.current ? savedScrollY.current : undefined,
      restoreScroll: shouldRestoreScroll.current || undefined,
    }))
  }, [actorCategoryId, browseStateKey, customTagMode, favoriteEntityType, favoriteOnly, input, items.length, libraryId, page, query, sort, waterfall])
  useLayoutEffect(() => {
    if (customTagMode || loading || !items.length || !shouldRestoreScroll.current) return
    shouldRestoreScroll.current = false
    const target = savedScrollY.current
    savedScrollY.current = 0
    scrollMainTo(target)
    sessionStorage.setItem(browseStateKey, JSON.stringify({ input, query, sort, page, loadedCount: waterfall ? items.length : undefined, libraryId, actorCategoryId, favoriteOnly: favoriteEntityType ? favoriteOnly : undefined }))
  }, [actorCategoryId, browseStateKey, customTagMode, favoriteEntityType, favoriteOnly, input, items.length, libraryId, loading, page, query, sort, waterfall])
  useEffect(() => {
    if (!actorMode) return
    bridge.libraries().then(setLibraries).catch(() => undefined)
    bridge.actorDuplicates().then(groups => setDuplicateGroupCount(groups.length)).catch(() => undefined)
    bridge.actorHealthAuditLatest().then(res => setHealthAuditCount(res?.totalActionableCount ?? 0)).catch(() => undefined)
  }, [actorMode])
  useEffect(() => {
    if (!actorMode) return
    const onDataChanged = () => {
      if (!customActorMode) load(false)
      bridge.actorDuplicates().then(groups => setDuplicateGroupCount(groups.length)).catch(() => undefined)
      bridge.actorHealthAuditLatest().then(res => setHealthAuditCount(res?.totalActionableCount ?? 0)).catch(() => undefined)
    }
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    return () => window.removeEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
  }, [actorMode, customActorMode, load])
  useEffect(() => {
    if (!actorMode || searchParams.get('action') !== 'duplicates') return
    setMaintenanceInitialTab('duplicates')
    setMaintenanceOpen(true)
    const next = new URLSearchParams(searchParams)
    next.delete('action')
    setSearchParams(next, { replace: true })
  }, [actorMode, searchParams, setSearchParams])
  const totalPages = Math.max(1, Math.ceil(total / pageSize))
  useEffect(() => { if (!loading && total > 0 && page > totalPages) setPage(totalPages) }, [loading, page, total, totalPages])

  const open = (item: EntityCard) => {
    if (!customTagMode) {
      sessionStorage.setItem(browseStateKey, JSON.stringify({ input, query, sort, page, loadedCount: waterfall ? items.length : undefined, libraryId, actorCategoryId, favoriteOnly: favoriteEntityType ? favoriteOnly : undefined, scrollY: getMainScrollTop(), restoreScroll: true }))
    }
    if (actorMode) {
      navigate(`/actors/${item.id}`)
      return
    }
    const target = new URLSearchParams({ [meta.mediaParam]: String(item.id), [meta.mediaNameParam]: readable(item.name) })
    navigate(`/media?${target.toString()}`)
  }
  const clearSearch = () => { setInput(''); setQuery(''); setPage(1) }
  const clearFilters = () => { clearSearch(); setSort('count'); setLibraryId(0); setActorCategoryId(0); setFavoriteOnly(false) }
  const toggleEntityFavorite = (item: EntityCard) => {
    if (!favoriteEntityType) return
    const nextFavorite = !item.isFavorite
    const prevItems = items
    const prevTotal = total
    setItems((current) => {
      if (!nextFavorite && favoriteOnly) return current.filter(entry => entry.id !== item.id)
      return current.map(entry => entry.id === item.id ? { ...entry, isFavorite: nextFavorite } : entry)
    })
    if (!nextFavorite && favoriteOnly) setTotal(value => Math.max(0, value - 1))
    bridge.setEntityFavorite(favoriteEntityType, item.id, nextFavorite)
      .then((res) => showToast({ message: res.message, severity: 'success' }))
      .catch((reason: Error) => {
        setItems(prevItems)
        setTotal(prevTotal)
        showToast({ message: reason.message, severity: 'error' })
      })
  }
  const startEdit = (item: EntityCard) => {
    if (!customTagMode) {
      sessionStorage.setItem(browseStateKey, JSON.stringify({ input, query, sort, page, libraryId, actorCategoryId, scrollY: getMainScrollTop(), restoreScroll: true }))
    }
    if (actorMode) {
      navigate(`/actors/${item.id}?edit=1`)
    }
  }
  const openMaintenance = (initialTab: ActorMaintenanceTab = 'overview') => {
    setMaintenanceInitialTab(initialTab)
    setMaintenanceOpen(true)
  }
  const completeActorProfiles = () => {
    if (!actorMode || profileCompleting) return
    setProfileCompleting(true)
    showToast({ message: '正在创建全部演员资料补全任务…', severity: 'info' })
    bridge.completeActorProfiles(true)
      .then((result) => {
        showToast({ message: `${result.message} 可在任务中心查看。`, severity: 'success' })
      })
      .catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
      .finally(() => setProfileCompleting(false))
  }

  const headerSearch = <UnifiedSearchField value={input} onChange={setInput} onSubmit={() => { setPage(1); setQuery(input.trim()) }} onClear={clearSearch} placeholder={meta.searchPlaceholder} sx={customTagMode ? { width: 'min(600px, 100%)', maxWidth: '100%' } : { width: '100%', minWidth: 0, maxWidth: '100%' }}/>
  const filters = <Box sx={{ display: 'flex', alignItems: 'center', gap: customTagMode ? 1.25 : 0.65, flexWrap: customTagMode ? 'wrap' : { xs: 'wrap', md: 'nowrap' }, minWidth: 0, width: '100%', overflowX: 'visible' }}>
    {actorMode && <TextField select size="small" label="媒体库" value={libraryId} onChange={(event) => { setPage(1); setLibraryId(Number(event.target.value)) }} sx={{ width: { xs: 'auto', md: 156 }, flex: { xs: '1 1 calc(50% - 4px)', md: '0 0 auto' }, minWidth: 0, '& .MuiInputBase-root': { height: { xs: 32, md: 40 } } }}><MenuItem value={0}>全部媒体库</MenuItem>{libraries.map((library) => <MenuItem key={library.id} value={library.id}>{library.name}</MenuItem>)}</TextField>}
    <TextField select size="small" label="排序" value={sort} onChange={(event) => { setPage(1); setSort(event.target.value) }} sx={customTagMode ? { width: 150 } : { width: { xs: 'auto', md: 132 }, flex: { xs: '1 1 calc(50% - 4px)', md: '0 0 auto' }, minWidth: 0, '& .MuiInputBase-root': { height: { xs: 32, md: 40 } } }}>
      {favoriteEntityType && <MenuItem value="favorite">收藏优先</MenuItem>}
      <MenuItem value="count">{customTagMode ? '影片数倒序' : '作品数量'}</MenuItem>
      {customTagMode && <MenuItem value="count-asc">影片数正序</MenuItem>}
      <MenuItem value="name">{customTagMode ? '名称升序' : '名称排序'}</MenuItem>
      {customTagMode && <MenuItem value="name-desc">名称降序</MenuItem>}
    </TextField>
    {favoriteEntityType && !actorMode && (
      <ToggleButton
        value="favorite-only"
        selected={favoriteOnly}
        size="small"
        onChange={() => { setPage(1); setFavoriteOnly(value => !value) }}
        sx={{
          height: { xs: 32, md: 40 },
          px: 1.25,
          borderRadius: 1.5,
          whiteSpace: 'nowrap',
          gap: 0.5,
          flex: '0 0 auto',
          borderColor: favoriteOnly ? 'warning.main' : 'divider',
          color: favoriteOnly ? 'warning.main' : 'text.primary',
        }}
      >
        {favoriteOnly ? <StarRoundedIcon sx={{ fontSize: 17 }}/> : <StarBorderRoundedIcon sx={{ fontSize: 17 }}/>}
        <span>仅看收藏</span>
      </ToggleButton>
    )}
    {actorMode && (
      <ToggleButtonGroup
        exclusive
        size="small"
        value={favoriteOnly ? 'favorites' : actorCategoryId === -1 ? 'custom' : actorCategoryId === -2 ? 'synced' : 'all'}
        onChange={(_, next: 'all' | 'synced' | 'favorites' | 'custom' | null) => {
          if (!next) return
          setPage(1)
          if (next === 'favorites') {
            setFavoriteOnly(true)
            setActorCategoryId(0)
          } else if (next === 'custom') {
            setFavoriteOnly(false)
            setActorCategoryId(-1)
          } else if (next === 'synced') {
            setFavoriteOnly(false)
            setActorCategoryId(-2)
          } else {
            setFavoriteOnly(false)
            setActorCategoryId(0)
          }
        }}
        sx={{
          flexWrap: 'nowrap',
          flex: '0 0 auto',
          gap: 0.6,
          '& .MuiToggleButtonGroup-grouped': {
            mx: 0,
            border: 1,
            borderColor: 'divider',
            borderRadius: 1.5,
            whiteSpace: 'nowrap',
            px: 1.15,
            height: { xs: 30, md: 36 },
          },
          '& .MuiToggleButton-root.Mui-selected': {
            bgcolor: 'primary.main',
            color: 'primary.contrastText',
            borderColor: 'primary.main',
            '&:hover': { bgcolor: 'primary.dark' },
          },
        }}
      >
        <ToggleButton value="all">全部</ToggleButton>
        <ToggleButton value="synced">同步</ToggleButton>
        <ToggleButton value="favorites">收藏</ToggleButton>
        <ToggleButton value="custom">自定义</ToggleButton>
      </ToggleButtonGroup>
    )}
  </Box>

  const stats = customTagMode ? <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
    <StatusBadge tone="info" label={`${total} 个${meta.noun}`}/>
    {query && <StatusBadge tone="warning" label={`搜索：${query}`}/>}
  </Stack> : undefined
  const description = customTagMode ? meta.description : actorMode ? `共 ${total} 位演员` : `共 ${total} 个${meta.noun}`
  const icon = actorMode ? <GroupsRoundedIcon/> : <LocalOfferRoundedIcon/>
  const primaryActions: WorkspaceAction[] | undefined = actorMode
    ? customActorMode
      ? [
        { key: 'create-custom-actor', label: '新建演员', icon: <AddRoundedIcon/>, variant: 'outlined', onClick: () => customActorsRef.current?.openCreate() },
        { key: 'link-all-custom', label: customActorState.linkingAll ? '批量关联中…' : '补全关联', icon: <LinkRoundedIcon/>, variant: 'outlined', disabled: customActorState.linkingAll || customActorState.actorsCount === 0, onClick: () => customActorsRef.current?.linkAll() },
        { key: 'merge-custom', label: customActorState.mergeMode ? (customActorState.selectedCount >= 2 ? `合并已选 (${customActorState.selectedCount})` : '退出合并') : '合并演员', icon: <GroupsRoundedIcon/>, variant: customActorState.mergeMode && customActorState.selectedCount >= 2 ? 'contained' : 'outlined', disabled: !customActorState.mergeMode && customActorState.actorsCount < 1, onClick: () => customActorsRef.current?.toggleMergeMode() },
      ]
      : [
        { key: 'actor-maintenance', label: Math.max(duplicateGroupCount, healthAuditCount) > 0 ? `演员整理与修复 (${Math.max(duplicateGroupCount, healthAuditCount)})` : '演员整理与修复', icon: <HandymanRoundedIcon/>, variant: 'outlined', onClick: () => openMaintenance('overview') },
        { key: 'complete-profiles', label: profileCompleting ? '创建中' : '补全全部演员', icon: <GroupsRoundedIcon/>, variant: 'outlined', disabled: profileCompleting, onClick: completeActorProfiles },
      ]
    : customTagMode
      ? [
        { key: 'create', label: '新建标签', icon: <AddRoundedIcon/>, variant: 'contained', onClick: () => customTagsRef.current?.openCreate() },
        { key: 'suffix-backfill', label: customTagState.suffixBackfilling ? '识别补全中…' : '按文件名后缀补全标签', icon: <LocalOfferRoundedIcon/>, variant: 'outlined', disabled: customTagState.suffixBackfilling, onClick: () => customTagsRef.current?.openSuffixBackfill() },
        { key: 'merge', label: customTagState.mergeMode ? (customTagState.selectedCount >= 2 ? `合并所选 (${customTagState.selectedCount})` : '退出合并') : '合并标签', icon: <MergeTypeRoundedIcon/>, variant: customTagState.mergeMode && customTagState.selectedCount >= 2 ? 'contained' : 'outlined', onClick: () => customTagsRef.current?.toggleMergeMode() },
      ]
      : movieTagMode
        ? [{ key: 'custom-tags', label: '前往自定义标签', icon: <SettingsSuggestRoundedIcon/>, variant: 'outlined', onClick: () => navigate('/tags?category=tags') }]
        : undefined

  const moreActions: WorkspaceAction[] | undefined = customActorMode
    ? [
      { key: 'actor-maintenance-custom', label: '演员整理与修复', icon: <HandymanRoundedIcon fontSize="small"/>, onClick: () => openMaintenance('misclassified') },
    ]
    : undefined

  const allActions: WorkspaceAction[] = [...(primaryActions ?? []), ...(moreActions ?? []), refreshAction(load)]
  const activeFilterCount = (query ? 1 : 0) + (sort !== 'count' ? 1 : 0) + (libraryId ? 1 : 0) + (actorCategoryId ? 1 : 0) + (favoriteOnly ? 1 : 0)
  const entityGridAndDialogs = <>
    {customTagMode && (
      <CustomTagsBoard
        ref={customTagsRef}
        query={query}
        sort={sort}
        onTotalChange={setTotal}
        onBusyChange={setCustomTagState}
      />
    )}
    {customActorMode && (
      <CustomActorsBoard
        ref={customActorsRef}
        query={query}
        sort={sort === 'name' ? 'name' : 'count'}
        onTotalChange={setTotal}
        onStateChange={setCustomActorState}
      />
    )}
    {!customTagMode && !customActorMode && (items.length ? <Box ref={gridRef} sx={{ display: 'grid', gridTemplateColumns: actorMode ? { xs: 'repeat(4,minmax(0,1fr))', sm: 'repeat(5,minmax(0,1fr))', md: 'repeat(auto-fill,minmax(min(100%,150px),1fr))' } : { xs: 'repeat(2,minmax(0,1fr))', md: 'repeat(auto-fill,minmax(min(100%,155px),1fr))' }, gap: { xs: 0.65, md: 1.25 }, pb: total > pageSize ? { xs: 9, md: 10 } : 0 }}>
      {items.map((item) => <Card key={item.id} sx={{
        position: 'relative',
        display: 'flex',
        flexDirection: 'column',
        minWidth: 0,
        ...(actorMode ? {
          aspectRatio: '156 / 196',
          overflow: 'hidden',
          '&:hover .card-edit-btn, &:focus-within .card-edit-btn': { opacity: 1, pointerEvents: 'auto' },
        } : {}),
        border: favoriteEntityType && item.isFavorite ? 1 : undefined,
        borderColor: favoriteEntityType && item.isFavorite ? 'warning.main' : undefined,
        '&:hover .card-fav-btn, &:focus-within .card-fav-btn': { opacity: 1, pointerEvents: 'auto' },
      }}>
        <CardActionArea
          onClick={() => open(item)}
          onContextMenu={favoriteEntityType ? (event) => { event.preventDefault(); event.stopPropagation(); setEntityCtxMenu({ mouseX: event.clientX, mouseY: event.clientY, item }) } : undefined}
          sx={{ flex: 1, ...(actorMode ? { position: 'relative', width: '100%', height: '100%', display: 'block' } : {}) }}
        >
          {actorMode ? (
              <>
                <ResourceAvatar
                  variant="square"
                  src={actorAvatarUrl(item.id)}
                  alt={readable(item.name)}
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
                  {readable(item.name).slice(0, 1)}
                </ResourceAvatar>
                <Box
                  sx={{
                    position: 'absolute',
                    left: 0,
                    right: 0,
                    bottom: 0,
                    px: { xs: 0.65, md: 0.85 },
                    py: { xs: 0.25, md: 0.35 },
                    pr: { xs: 0.65, md: 4.5 },
                    background: 'linear-gradient(to right, rgba(15,23,42,0.62) 0%, rgba(15,23,42,0.34) 55%, rgba(15,23,42,0) 92%)',
                    textAlign: 'left',
                    pointerEvents: 'none',
                  }}
                >
                  <Typography
                    noWrap
                    title={readable(item.name)}
                    sx={{
                      fontWeight: 800,
                      fontSize: { xs: '0.74rem', md: '0.84rem' },
                      lineHeight: 1.15,
                      color: '#fff',
                      textShadow: '0 1px 2px rgba(0,0,0,0.65)',
                    }}
                  >
                    {readable(item.name)}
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
                    {item.movieCount} 部影片
                  </Typography>
                </Box>
              </>
          ) : (
            <CardContent sx={{ p: { xs: 0.65, md: 2 }, '&:last-child': { pb: { xs: 0.7, md: 2 } }, display: 'flex', flexDirection: 'row', alignItems: 'center', gap: { xs: 0.45, md: 1.25 }, textAlign: 'left' }}>
              <Box sx={{ width: { xs: 28, md: 38 }, height: { xs: 28, md: 38 }, borderRadius: 1.5, bgcolor: 'action.hover', color: 'primary.main', display: 'grid', placeItems: 'center', flexShrink: 0 }}>{icon}</Box>
              <Box sx={{ minWidth: 0, flex: 1 }}><Typography noWrap sx={{ fontWeight: { xs: 700, md: 800 }, fontSize: { xs: '0.75rem', md: '1rem' } }}>{readable(item.name)}</Typography><Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block', fontSize: { xs: '0.65rem', md: '0.75rem' } }}>{item.movieCount} 部影片</Typography></Box>
            </CardContent>
          )}
        </CardActionArea>
        {actorMode && (
          <Tooltip title="编辑">
            <IconButton
              className="card-edit-btn"
              size="small"
              aria-label={`编辑${readable(item.name)}`}
              onClick={(event) => { event.stopPropagation(); startEdit(item) }}
              sx={theme => ({
                display: { xs: 'none', md: 'inline-flex' },
                position: 'absolute',
                bottom: 6,
                right: 6,
                zIndex: 2,
                width: 26,
                height: 26,
                p: 0,
                bgcolor: 'rgba(15,23,42,0.56)',
                backdropFilter: 'blur(4px)',
                color: '#fff',
                opacity: 0,
                pointerEvents: 'none',
                transition: theme.transitions.create(['opacity', 'background-color'], { duration: theme.transitions.duration.shortest }),
                '&:hover': { opacity: 1, pointerEvents: 'auto', bgcolor: 'rgba(15,23,42,0.82)' },
              })}
            >
              <EditRoundedIcon sx={{ fontSize: 15 }}/>
            </IconButton>
          </Tooltip>
        )}
        {favoriteEntityType && (
          <Tooltip title={item.isFavorite ? '取消收藏' : '加入收藏'}>
            <IconButton
              className="card-fav-btn"
              size="small"
              aria-label={item.isFavorite ? `取消收藏${readable(item.name)}` : `收藏${readable(item.name)}`}
              onClick={(event) => { event.stopPropagation(); toggleEntityFavorite(item) }}
              sx={theme => ({
                position: 'absolute',
                top: actorMode ? 6 : 4,
                right: actorMode ? 6 : 4,
                zIndex: 2,
                width: actorMode ? 26 : 24,
                height: actorMode ? 26 : 24,
                p: 0,
                bgcolor: actorMode ? 'rgba(15,23,42,0.56)' : 'background.paper',
                ...(actorMode ? { backdropFilter: 'blur(4px)' } : {}),
                border: actorMode ? 0 : 1,
                borderColor: item.isFavorite ? 'warning.main' : 'divider',
                color: item.isFavorite ? 'warning.main' : actorMode ? '#fff' : 'text.secondary',
                opacity: item.isFavorite ? 1 : { xs: 0.72, md: 0 },
                pointerEvents: item.isFavorite ? 'auto' : { xs: 'auto', md: 'none' },
                transition: theme.transitions.create(['opacity', 'border-color', 'color', 'background-color'], { duration: theme.transitions.duration.shortest }),
                '&:hover': { opacity: 1, pointerEvents: 'auto', color: 'warning.main', borderColor: 'warning.main', bgcolor: actorMode ? 'rgba(15,23,42,0.82)' : 'background.paper' },
              })}
            >
              {item.isFavorite ? <StarRoundedIcon sx={{ fontSize: 16 }}/> : <StarBorderRoundedIcon sx={{ fontSize: 16 }}/>}
            </IconButton>
          </Tooltip>
        )}
      </Card>)}
    </Box> : <EmptyState title={favoriteOnly ? '暂无收藏内容' : '没有匹配内容'} description={favoriteOnly ? `在详情页或本页点亮星标即可收藏${meta.noun}。` : '尝试清除搜索条件。'}/>)}
    {!customTagMode && !customActorMode && !waterfall && total > pageSize && <FloatingPagination page={page} totalPages={totalPages} loading={loading} onPageChange={(value) => { setPage(value); scrollMainTo(0, 'smooth') }}/>}
    {!customTagMode && !customActorMode && waterfall && items.length > 0 && (
      <Box ref={waterfallSentinelRef} sx={{ py: 2.5, display: 'flex', alignItems: 'center', justifyContent: 'center', gap: 1 }}>
        {loadingMore ? (
          <>
            <CircularProgress size={18}/>
            <Typography variant="caption" color="text.secondary">正在加载更多{meta.noun}…</Typography>
          </>
        ) : hasMoreWaterfall ? (
          <Button size="small" variant="text" onClick={loadMoreWaterfall}>加载更多（已显示 {items.length} / {total}）</Button>
        ) : (
          <Typography variant="caption" color="text.disabled">已加载全部 {total} {actorMode ? '位' : '个'}{meta.noun}</Typography>
        )}
      </Box>
    )}
    <ScrollTopFab visible={waterfall && !customTagMode && !customActorMode && showBackToTop} isMobile={isMobile}/>
    {actorMode && (
      <ActorMaintenanceDialog
        open={maintenanceOpen}
        initialTab={maintenanceInitialTab}
        initialTotalActors={total}
        onClose={() => {
          setMaintenanceOpen(false)
          bridge.actorHealthAuditLatest().then(res => setHealthAuditCount(res?.totalActionableCount ?? 0)).catch(() => undefined)
        }}
        onChanged={(remaining) => {
          if (typeof remaining === 'number') {
            setDuplicateGroupCount(remaining)
          } else {
            bridge.actorDuplicates().then(groups => setDuplicateGroupCount(groups.length)).catch(() => undefined)
          }
          bridge.actorHealthAuditLatest().then(res => setHealthAuditCount(res?.totalActionableCount ?? 0)).catch(() => undefined)
          invalidateBridgeCache('/api/entities/actors')
          invalidateBridgeCache('/api/actors/groups')
          load(false)
        }}
        onNotice={(msg, severity = 'success') => showToast({ message: msg, severity })}
      />
    )}
    <Menu
      open={Boolean(entityCtxMenu)}
      onClose={() => setEntityCtxMenu(null)}
      anchorReference="anchorPosition"
      anchorPosition={entityCtxMenu ? { top: entityCtxMenu.mouseY, left: entityCtxMenu.mouseX } : undefined}
    >
      {entityCtxMenu && (
        <MenuItem onClick={() => { const target = entityCtxMenu.item; setEntityCtxMenu(null); toggleEntityFavorite(target) }}>
          <ListItemIcon sx={{ minWidth: 32, color: entityCtxMenu.item.isFavorite ? 'warning.main' : 'inherit' }}>
            {entityCtxMenu.item.isFavorite ? <StarRoundedIcon fontSize="small"/> : <StarBorderRoundedIcon fontSize="small"/>}
          </ListItemIcon>
          <ListItemText primary={entityCtxMenu.item.isFavorite ? `取消收藏「${readable(entityCtxMenu.item.name)}」` : `收藏${meta.noun}「${readable(entityCtxMenu.item.name)}」`}/>
        </MenuItem>
      )}
    </Menu>
  </>

  if (isMobile && !customTagMode) {
    return <Box sx={{ minWidth: 0 }}>
      <Paper variant="outlined" data-list-toolbar sx={{ px: 1.25, py: 0.75, borderRadius: 2, mb: 1, width: '100%', boxSizing: 'border-box' }}>
        <Stack spacing={0.75}>
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.75, minHeight: 36 }}>
            <Typography variant="subtitle1" noWrap sx={{ fontWeight: 900, minWidth: 0 }}>{meta.title}</Typography>
            <Typography variant="caption" color="text.secondary" sx={{ flexShrink: 0 }}>{description}</Typography>
            <Stack direction="row" spacing={0.5} sx={{ ml: 'auto', alignItems: 'center', flexShrink: 0 }}>
              <IconButton size="small" aria-label="页内搜索" color={mobileSearchOpen || query ? 'primary' : 'default'} onClick={() => setMobileSearchOpen(value => !value)}>
                <SearchRoundedIcon fontSize="small"/>
              </IconButton>
              {activeFilterCount > 0 && <Button size="small" onClick={clearFilters} sx={{ minWidth: 0, px: 0.75 }}>清空</Button>}
              <IconButton size="small" aria-label="更多页面操作" onClick={(event) => setMobileMoreAnchor(event.currentTarget)}>
                <MoreVertRoundedIcon fontSize="small"/>
              </IconButton>
            </Stack>
          </Box>
          {(mobileSearchOpen || Boolean(query)) && (
            <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
              <Box sx={{ flex: 1, minWidth: 0 }}>{headerSearch}</Box>
              {!query && <IconButton size="small" aria-label="收起搜索" onClick={() => setMobileSearchOpen(false)}><CloseRoundedIcon fontSize="small"/></IconButton>}
            </Box>
          )}
          {filters}
        </Stack>
      </Paper>
      <Menu anchorEl={mobileMoreAnchor} open={Boolean(mobileMoreAnchor)} onClose={() => setMobileMoreAnchor(null)}>
        {allActions.map((action) => (
          <MenuItem key={action.key} disabled={action.disabled} onClick={() => { setMobileMoreAnchor(null); action.onClick() }}>
            {action.icon && <ListItemIcon sx={{ minWidth: 32 }}>{action.icon}</ListItemIcon>}
            <ListItemText primary={action.label}/>
          </MenuItem>
        ))}
      </Menu>
      {(customActorMode ? customActorState.error : error) && <Alert severity="error" sx={{ mb: 1.5 }}>{customActorMode ? customActorState.error : error}</Alert>}
      {!customActorMode && loading && items.length === 0 ? <Box sx={{ minHeight: 280, display: 'grid', placeItems: 'center' }}><CircularProgress/></Box> : entityGridAndDialogs}
    </Box>
  }

  return <WorkspacePage listToolbar={!customTagMode} title={meta.title} description={description} stats={stats} headerSearch={headerSearch}
    filters={filters} activeFilterCount={activeFilterCount} onClearFilters={clearFilters} loading={!customTagMode && !customActorMode && loading && items.length === 0} error={customActorMode ? customActorState.error : error}
    primaryActions={primaryActions}
    moreActions={moreActions}
    secondaryActions={[refreshAction(load)]}>
    {entityGridAndDialogs}
  </WorkspacePage>
}
