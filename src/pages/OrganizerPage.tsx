import CheckCircleRoundedIcon from '@mui/icons-material/CheckCircleRounded'
import CompareRoundedIcon from '@mui/icons-material/CompareRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import EditRoundedIcon from '@mui/icons-material/EditRounded'
import ExpandLessRoundedIcon from '@mui/icons-material/ExpandLessRounded'
import ExpandMoreRoundedIcon from '@mui/icons-material/ExpandMoreRounded'
import MoreHorizRoundedIcon from '@mui/icons-material/MoreHorizRounded'
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded'
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import StopRoundedIcon from '@mui/icons-material/StopRounded'
import VisibilityRoundedIcon from '@mui/icons-material/VisibilityRounded'
import { Alert, Box, Button, Card, CardContent, Checkbox, Chip, Collapse, Dialog, DialogActions, DialogContent, DialogTitle, IconButton, InputAdornment, Menu, MenuItem, Paper, Stack, Tab, Table, TableBody, TableCell, TableContainer, TableHead, TableRow, Tabs, TextField, Tooltip, Typography } from '@mui/material'
import { alpha, useTheme } from '@mui/material/styles'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Navigate, useLocation, useNavigate } from 'react-router'
import { HelpTip } from '@/components/HelpTip'
import { EmptyState } from '@/components/ProductComponents'
import { SafeDeleteDialog } from '@/components/SafeDeleteDialog'
import { SmartImage } from '@/components/SmartImage'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { WorkspacePage } from '@/components/workspace/Workspace'
import { bridge, isUserStateOrPlaybackPath, LMM_DATA_CHANGED_EVENT, LMM_DELETION_CHANGED_EVENT } from '@/services/bridge'
import { clientCapabilities } from '@/services/clientPlatform'
import { playMovie } from '@/services/desktopPlayback'
import { mediaFileFrameUrl, prefetchMovieImageTickets } from '@/services/imageResources'
import { showToast } from '@/services/toast'
import { formatVisiblePath, useVisiblePathMappings } from '@/services/visiblePath'
import { computeAlignedCompareTimestamps } from '@/utils/compareSampleTimestamps'
import { formatBytes, pathBaseName } from '@/utils/format'
import { formatTaskStatusLabel } from '@/utils/taskStatusLabel'
import type { DuplicateDeleteGroupCommand, DuplicateDeletePreview, DuplicateGroup, DuplicateMovie, DuplicateResults, MediaLibrary, MultiFileDuplicateFile, MultiFileDuplicateGroup, MultiFileDuplicateResults, MultiFileVisualVerifyMovie, SafeDeletePreviewCommand, SmartDuplicateBreakdown, VisualDuplicateGroup, VisualDuplicateItem, VisualDuplicateStatus } from '@/types/media'

type DuplicateTabMode = 'rules' | 'multiFile' | 'visual'
type MultiFileBucketFilter = 'all' | 'same_edition_dup' | 'cross_edition' | 'suspect_part'
type MultiFileEditionFilter = 'all' | 'censored' | 'uncensored' | 'cracked' | 'other'

interface CompareTarget {
  tab: DuplicateTabMode
  key: string
}

interface CompareEntry {
  id: number
  movieId: number
  mediaFileId?: number | null
  code: string
  title: string
  fileName: string
  filePath: string
  fileSize: number
  resolutionWidth: number
  resolutionHeight: number
  durationSeconds: number
  libraryName: string
  edition?: string | null
  isReadOnly?: boolean
  recommendedKeep: boolean
  checkedDelete: boolean
  matchedSecond?: number | null
  visualTag?: 'same' | 'distinct' | null
}

interface RenameKeptTarget {
  tab: DuplicateTabMode
  groupKey: string
  movieId: number
  mediaFileId?: number | null
  code: string
  title: string
  fileName: string
  isReadOnly: boolean
}

export default function OrganizerPage({ search = '', embedded = false }: { search?: string; embedded?: boolean }) {
  const location = useLocation()
  if (location.pathname === '/organizer') return <Navigate to="/smart-organization?category=duplicates" replace/>
  return <DuplicateOrganizerView search={search} embedded={embedded}/>
}

export function DuplicateOrganizerView({
  search = '',
  embedded = false,
  initialMultiFileCount,
  onCountsChange,
}: {
  search?: string
  embedded?: boolean
  initialMultiFileCount?: number
  onCountsChange?: (counts: Partial<SmartDuplicateBreakdown>) => void
}) {
  const theme = useTheme()
  const navigate = useNavigate()
  useVisiblePathMappings()

  const [mode, setMode] = useState<DuplicateTabMode>('rules')
  const [data, setData] = useState<DuplicateResults>()
  const [error, setError] = useState('')
  const [busy, setBusy] = useState('')
  const [expanded, setExpanded] = useState<Record<string, boolean>>({})
  const [rulesDeleteIdsByGroup, setRulesDeleteIdsByGroup] = useState<Record<string, number[]>>({})
  const [deletePreview, setDeletePreview] = useState<DuplicateDeletePreview>()
  const [deletePlan, setDeletePlan] = useState<DuplicateDeleteGroupCommand[]>([])
  const [deleteSourceMode, setDeleteSourceMode] = useState<DuplicateTabMode>('rules')

  const [visualStatus, setVisualStatus] = useState<VisualDuplicateStatus>()
  const [visualError, setVisualError] = useState('')
  const [visualExpanded, setVisualExpanded] = useState<Record<string, boolean>>({})
  const [visualDeleteIdsByGroup, setVisualDeleteIdsByGroup] = useState<Record<string, number[]>>({})
  const [visualTrackedTaskId, setVisualTrackedTaskId] = useState<number>()

  const [multiVerifyByMovie, setMultiVerifyByMovie] = useState<Record<number, MultiFileVisualVerifyMovie>>({})
  const [multiVerifyBusyIds, setMultiVerifyBusyIds] = useState<Record<number, boolean>>({})
  const [multiVerifyBatchBusy, setMultiVerifyBatchBusy] = useState(false)

  const [multiBucket, setMultiBucket] = useState<MultiFileBucketFilter>('all')
  const [multiEdition, setMultiEdition] = useState<MultiFileEditionFilter>('all')
  const [multiLibraryId, setMultiLibraryId] = useState<number | 'all'>('all')
  const [multiData, setMultiData] = useState<MultiFileDuplicateResults>()
  const [multiError, setMultiError] = useState('')
  const [multiLibraries, setMultiLibraries] = useState<MediaLibrary[]>([])
  const [multiExpanded, setMultiExpanded] = useState<Record<number, boolean>>({})
  const [multiDeleteIdsByMovie, setMultiDeleteIdsByMovie] = useState<Record<number, number[]>>({})
  const [multiDeleteCommand, setMultiDeleteCommand] = useState<SafeDeletePreviewCommand>()
  const [multiClearPartsOpen, setMultiClearPartsOpen] = useState(false)
  const [multiTrackedTaskId, setMultiTrackedTaskId] = useState<number>()
  const [moreMenuAnchor, setMoreMenuAnchor] = useState<HTMLElement | null>(null)
  const [compareTarget, setCompareTarget] = useState<CompareTarget | null>(null)
  const [playingCompareEntryId, setPlayingCompareEntryId] = useState<number | null>(null)
  const [renameTarget, setRenameTarget] = useState<RenameKeptTarget | null>(null)
  const [renameFileStemDraft, setRenameFileStemDraft] = useState('')
  const [renameError, setRenameError] = useState('')
  const [renameSaving, setRenameSaving] = useState(false)
  const multiVerifySigRef = useRef<Record<number, string>>({})
  const multiVerifyByMovieRef = useRef<Record<number, MultiFileVisualVerifyMovie>>({})
  multiVerifyByMovieRef.current = multiVerifyByMovie

  const [serverDeleteCaps, setServerDeleteCaps] = useState<{ permanentDelete: boolean; recycleBin: boolean }>(() => {
    const caps = clientCapabilities()
    return { permanentDelete: !caps.canRevealLocalFile, recycleBin: caps.canRevealLocalFile }
  })

  const syncVisualGroupDefaults = useCallback((status: VisualDuplicateStatus) => {
    void prefetchMovieImageTickets(status.groups.flatMap((group) => group.items.map((item) => item.movieId)))
    setVisualExpanded((current) => {
      const next = { ...current }
      for (const group of status.groups) next[group.groupKey] ??= true
      return next
    })
    setVisualDeleteIdsByGroup((current) => {
      const next = { ...current }
      for (const group of status.groups) {
        if (!(group.groupKey in next)) {
          const keepId = group.items.find((item) => item.recommendation === '建议保留')?.movieId ?? group.items[0]?.movieId ?? 0
          next[group.groupKey] = group.items.filter((item) => item.movieId !== keepId).map((item) => item.movieId)
        }
      }
      return next
    })
  }, [])

  const loadVisualStatus = useCallback((signal?: AbortSignal) => {
    setVisualError('')
    return bridge.visualDuplicateStatus(signal).then((status) => {
      if (signal?.aborted) return status
      setVisualStatus(status)
      syncVisualGroupDefaults(status)
      return status
    }).catch((reason: Error) => {
      if (!signal?.aborted) setVisualError(reason.message)
      return undefined
    })
  }, [syncVisualGroupDefaults])

  const loadSeqRef = useRef(0)
  const load = useCallback(() => {
    const seq = ++loadSeqRef.current
    setData(undefined)
    setError('')
    bridge.duplicates('all').then((result) => {
      if (seq !== loadSeqRef.current) return
      void prefetchMovieImageTickets(result.groups.flatMap((group) => group.items.map((item) => item.movieId)))
      setData(result)
      setExpanded((current) => {
        const next = { ...current }
        for (const group of result.groups) next[groupKey(group)] ??= true
        return next
      })
      const initialDeleteMap: Record<string, number[]> = {}
      for (const group of result.groups) {
        const key = groupKey(group)
        const keepId = group.items.find((item) => item.recommendation === '建议保留')?.movieId ?? group.items[0]?.movieId ?? 0
        initialDeleteMap[key] = group.items.filter((item) => item.movieId !== keepId).map((item) => item.movieId)
      }
      setRulesDeleteIdsByGroup(initialDeleteMap)
    }).catch((reason: Error) => { if (seq === loadSeqRef.current) setError(reason.message) })
  }, [])

  useEffect(() => {
    load()
    return () => { loadSeqRef.current += 1 }
  }, [load])

  const multiLoadSeqRef = useRef(0)
  const loadMultiFileDuplicates = useCallback((signal?: AbortSignal, silent = false) => {
    const seq = ++multiLoadSeqRef.current
    if (!silent) setMultiData(undefined)
    setMultiError('')
    return bridge.multiFileDuplicates({
      bucket: multiBucket,
      edition: multiEdition,
      libraryId: multiLibraryId === 'all' ? undefined : multiLibraryId,
      keepStrategy: 'quality',
      limit: 200,
    }, signal).then((result) => {
      if (signal?.aborted || seq !== multiLoadSeqRef.current) return result
      void prefetchMovieImageTickets(result.groups.map((group) => group.movieId))
      setMultiData(result)
      setMultiExpanded((current) => {
        const next = { ...current }
        for (const group of result.groups) next[group.movieId] ??= true
        return next
      })
      const nextVerify: Record<number, MultiFileVisualVerifyMovie> = {}
      const nextSigs: Record<number, string> = {}
      const initialDeletes: Record<number, number[]> = {}
      for (const group of result.groups) {
        const sig = multiGroupFileSignature(group)
        nextSigs[group.movieId] = sig
        const existingVerify = multiVerifyByMovieRef.current[group.movieId]
        const prevSig = multiVerifySigRef.current[group.movieId]
        if (existingVerify && (!prevSig || prevSig === sig)) {
          nextVerify[group.movieId] = existingVerify
          const verifiedDeletes = computeClusterDeleteIdsFromVerify(group, existingVerify)
          if (verifiedDeletes.length > 0 && verifiedDeletes.length < group.files.length) {
            initialDeletes[group.movieId] = verifiedDeletes
          }
          continue
        }
        const autoIds = group.files.filter((file) => file.autoSelectForDelete && !file.isReadOnlyLibrary).map((file) => file.mediaFileId)
        if (autoIds.length > 0 && autoIds.length < group.files.length) {
          initialDeletes[group.movieId] = autoIds
        }
      }
      multiVerifySigRef.current = nextSigs
      multiVerifyByMovieRef.current = nextVerify
      setMultiVerifyByMovie(nextVerify)
      setMultiDeleteIdsByMovie(initialDeletes)
      return result
    }).catch((reason: Error) => {
      if (!signal?.aborted && seq === multiLoadSeqRef.current) setMultiError(reason.message)
      return undefined
    })
  }, [multiBucket, multiEdition, multiLibraryId])

  useEffect(() => {
    bridge.serverInfo().then((info) => {
      setServerDeleteCaps({
        permanentDelete: Boolean(info.capabilities?.permanentDelete),
        recycleBin: Boolean(info.capabilities?.recycleBin),
      })
    }).catch(() => undefined)
  }, [])

  useEffect(() => {
    if (mode !== 'multiFile') return
    const controller = new AbortController()
    void loadMultiFileDuplicates(controller.signal)
    if (multiLibraries.length === 0) {
      bridge.libraries().then((items) => {
        if (!controller.signal.aborted) setMultiLibraries(items.filter((lib) => lib.enabled))
      }).catch(() => undefined)
    }
    return () => controller.abort()
  }, [loadMultiFileDuplicates, mode, multiLibraries.length])

  useEffect(() => {
    if (!multiTrackedTaskId) return
    let stopped = false
    const timer = window.setInterval(() => {
      void bridge.deleteTaskState(multiTrackedTaskId).then((state) => {
        if (stopped) return
        if (state && ['Completed', 'Failed', 'Cancelled', 'CompletedWithErrors'].includes(state.status)) {
          stopped = true
          window.clearInterval(timer)
          setMultiTrackedTaskId(undefined)
          showToast({
            message: state.status === 'Completed' ? '多文件清理完成，已刷新列表' : `多文件清理结束（${formatTaskStatusLabel(state.status)}）`,
            severity: state.status === 'Completed' ? 'success' : 'warning',
          })
          void loadMultiFileDuplicates()
          window.dispatchEvent(new CustomEvent(LMM_DELETION_CHANGED_EVENT, { detail: { taskId: multiTrackedTaskId } }))
        }
      }).catch(() => undefined)
    }, 1200)
    return () => {
      stopped = true
      window.clearInterval(timer)
    }
  }, [loadMultiFileDuplicates, multiTrackedTaskId])

  useEffect(() => {
    if (!visualTrackedTaskId) return
    let stopped = false
    const timer = window.setInterval(() => {
      void bridge.deleteTaskState(visualTrackedTaskId).then((state) => {
        if (stopped) return
        if (state && ['Completed', 'Failed', 'Cancelled', 'CompletedWithErrors'].includes(state.status)) {
          stopped = true
          window.clearInterval(timer)
          setVisualTrackedTaskId(undefined)
          setVisualDeleteIdsByGroup({})
          showToast({
            message: state.status === 'Completed' ? '视觉重复影片清理完成，列表已同步更新' : `视觉重复清理结束（${formatTaskStatusLabel(state.status)}）`,
            severity: state.status === 'Completed' ? 'success' : 'warning',
          })
          void loadVisualStatus()
          load()
          window.dispatchEvent(new CustomEvent(LMM_DELETION_CHANGED_EVENT, { detail: { taskId: visualTrackedTaskId } }))
        }
      }).catch(() => undefined)
    }, 1000)
    return () => {
      stopped = true
      window.clearInterval(timer)
    }
  }, [load, loadVisualStatus, visualTrackedTaskId])

  useEffect(() => {
    const controller = new AbortController()
    void loadVisualStatus(controller.signal)
    return () => controller.abort()
  }, [loadVisualStatus])

  const prevVisualStateRef = useRef<VisualDuplicateStatus['state'] | undefined>(undefined)
  useEffect(() => {
    const state = visualStatus?.state
    const prev = prevVisualStateRef.current
    prevVisualStateRef.current = state
    if (prev === 'Running' && state && state !== 'Running') {
      if (state === 'Completed') {
        showToast({ message: `视觉查重扫描完成：发现 ${visualStatus.groups.length} 组视觉相似影片`, severity: 'success' })
      } else if (state === 'Cancelled') {
        showToast({ message: '视觉查重扫描已取消', severity: 'warning' })
      } else if (state === 'Failed') {
        showToast({ message: visualStatus.error || '视觉查重扫描失败', severity: 'error' })
      }
    }
  }, [visualStatus?.error, visualStatus?.groups.length, visualStatus?.state])

  useEffect(() => {
    if (!onCountsChange) return
    const next: Partial<SmartDuplicateBreakdown> = {}
    if (data) next.ruleGroups = data.totalGroups
    if (multiData) next.multiFileGroups = multiData.actionableGroups ?? multiData.groups.length
    if (visualStatus) next.visualGroups = visualStatus.groups.length
    if (Object.keys(next).length > 0) onCountsChange(next)
  }, [data, multiData, onCountsChange, visualStatus])

  useEffect(() => {
    if (mode !== 'visual') return
    const controller = new AbortController()
    void loadVisualStatus(controller.signal)
    if (multiLibraries.length === 0) {
      bridge.libraries().then((items) => {
        if (!controller.signal.aborted) setMultiLibraries(items.filter((lib) => lib.enabled))
      }).catch(() => undefined)
    }
    return () => controller.abort()
  }, [loadVisualStatus, mode, multiLibraries.length])

  useEffect(() => {
    if (mode !== 'visual' || visualStatus?.state !== 'Running') return
    const controller = new AbortController()
    const timer = window.setTimeout(() => {
      void loadVisualStatus(controller.signal)
    }, 1200)
    return () => {
      window.clearTimeout(timer)
      controller.abort()
    }
  }, [loadVisualStatus, mode, visualStatus?.processed, visualStatus?.state])

  useEffect(() => {
    const refresh = () => {
      load()
      if (mode === 'visual') void loadVisualStatus()
      if (mode === 'multiFile') void loadMultiFileDuplicates()
    }
    const onDataChanged = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      if (isUserStateOrPlaybackPath(path)) return
      refresh()
    }
    window.addEventListener(LMM_DELETION_CHANGED_EVENT, refresh)
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    return () => {
      window.removeEventListener(LMM_DELETION_CHANGED_EVENT, refresh)
      window.removeEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    }
  }, [load, loadMultiFileDuplicates, loadVisualStatus, mode])

  const visibleGroups = useMemo(() => filterDuplicateGroups(data?.groups ?? [], search), [data, search])
  const visibleVisualGroups = useMemo(() => filterVisualDuplicateGroups(visualStatus?.groups ?? [], search), [visualStatus, search])
  const visibleMultiGroups = useMemo(() => filterMultiFileGroups(multiData?.groups ?? [], search), [multiData, search])

  const rulesCheckedStats = useMemo(() => {
    let deleteCount = 0
    let deleteBytes = 0
    const groupsWithDeletes: DuplicateDeleteGroupCommand[] = []
    for (const group of visibleGroups) {
      const key = groupKey(group)
      const checked = new Set(rulesDeleteIdsByGroup[key] ?? [])
      const unchecked = group.items.filter((it) => !checked.has(it.movieId))
      if (unchecked.length === 0) continue
      const deleteItems = group.items.filter((it) => checked.has(it.movieId))
      if (deleteItems.length === 0) continue
      const keepItem = unchecked.find((it) => it.recommendation === '建议保留') ?? unchecked[0]
      deleteCount += deleteItems.length
      for (const item of deleteItems) deleteBytes += item.fileSize
      groupsWithDeletes.push({
        groupKey: key,
        keepMovieId: keepItem.movieId,
        candidateMovieIds: [keepItem.movieId, ...deleteItems.map((it) => it.movieId)],
      })
    }
    return { deleteCount, deleteBytes, groupsWithDeletes }
  }, [rulesDeleteIdsByGroup, visibleGroups])

  const visualCheckedStats = useMemo(() => {
    let deleteCount = 0
    let deleteBytes = 0
    const groupsWithDeletes: DuplicateDeleteGroupCommand[] = []
    for (const group of visibleVisualGroups) {
      const checked = new Set(visualDeleteIdsByGroup[group.groupKey] ?? [])
      const unchecked = group.items.filter((it) => !checked.has(it.movieId))
      if (unchecked.length === 0) continue
      const deleteItems = group.items.filter((it) => checked.has(it.movieId))
      if (deleteItems.length === 0) continue
      const keepItem = unchecked.find((it) => it.recommendation === '建议保留') ?? unchecked[0]
      deleteCount += deleteItems.length
      for (const item of deleteItems) deleteBytes += item.fileSize
      groupsWithDeletes.push({
        groupKey: group.groupKey,
        keepMovieId: keepItem.movieId,
        candidateMovieIds: [keepItem.movieId, ...deleteItems.map((it) => it.movieId)],
      })
    }
    return { deleteCount, deleteBytes, groupsWithDeletes }
  }, [visibleVisualGroups, visualDeleteIdsByGroup])

  const multiCheckedPairs = useMemo(() => {
    const movieIds: number[] = []
    const mediaFileIds: number[] = []
    let bytes = 0
    for (const group of visibleMultiGroups) {
      const ids = multiDeleteIdsByMovie[group.movieId] ?? []
      const writableSet = new Set(group.files.filter((file) => !file.isReadOnlyLibrary).map((file) => file.mediaFileId))
      const validIds = ids.filter((id) => writableSet.has(id))
      if (validIds.length > 0 && validIds.length < group.files.length) {
        movieIds.push(group.movieId)
        for (const id of validIds) {
          mediaFileIds.push(id)
          const match = group.files.find((f) => f.mediaFileId === id)
          if (match) bytes += match.fileSize
        }
      }
    }
    return { movieIds, mediaFileIds, bytes }
  }, [multiDeleteIdsByMovie, visibleMultiGroups])

  const visibleSuspectPartMovieIds = useMemo(
    () => visibleMultiGroups.filter((g) => g.hasSuspectPart && g.files.some((f) => (f.partIndex ?? 0) > 0)).map((g) => g.movieId),
    [visibleMultiGroups],
  )

  const toggleRuleDeleteMovie = (key: string, items: DuplicateMovie[], movieId: number, checked: boolean) => {
    setRulesDeleteIdsByGroup((current) => {
      const existing = current[key] ?? []
      if (!checked) {
        return { ...current, [key]: existing.filter((id) => id !== movieId) }
      }
      const nextIds = [...new Set([...existing, movieId])]
      if (nextIds.length >= items.length && items.length >= 2) {
        const swapOutId =
          items.find((it) => it.recommendation === '建议保留' && existing.includes(it.movieId))?.movieId
          ?? existing.find((id) => id !== movieId)
        if (swapOutId !== undefined) {
          return { ...current, [key]: [...existing.filter((id) => id !== swapOutId), movieId] }
        }
        return current
      }
      return { ...current, [key]: nextIds }
    })
  }

  const toggleVisualDeleteMovie = (key: string, items: VisualDuplicateItem[], movieId: number, checked: boolean) => {
    setVisualDeleteIdsByGroup((current) => {
      const existing = current[key] ?? []
      if (!checked) {
        return { ...current, [key]: existing.filter((id) => id !== movieId) }
      }
      const nextIds = [...new Set([...existing, movieId])]
      if (nextIds.length >= items.length && items.length >= 2) {
        const swapOutId =
          items.find((it) => it.recommendation === '建议保留' && existing.includes(it.movieId))?.movieId
          ?? existing.find((id) => id !== movieId)
        if (swapOutId !== undefined) {
          return { ...current, [key]: [...existing.filter((id) => id !== swapOutId), movieId] }
        }
        return current
      }
      return { ...current, [key]: nextIds }
    })
  }

  const toggleMultiDeleteFile = (group: MultiFileDuplicateGroup, file: MultiFileDuplicateFile, checked: boolean) => {
    if (file.isReadOnlyLibrary) return
    setMultiDeleteIdsByMovie((current) => {
      const existing = current[group.movieId] ?? []
      if (!checked) {
        const nextIds = existing.filter((id) => id !== file.mediaFileId)
        if (nextIds.length === 0) {
          const copy = { ...current }
          delete copy[group.movieId]
          return copy
        }
        return { ...current, [group.movieId]: nextIds }
      }
      const nextIds = [...new Set([...existing, file.mediaFileId])]
      if (nextIds.length >= group.files.length && group.files.length >= 2) {
        const swapOutId =
          group.files.find((f) => f.recommendedKeep && existing.includes(f.mediaFileId))?.mediaFileId
          ?? existing.find((id) => id !== file.mediaFileId)
        if (swapOutId !== undefined) {
          return { ...current, [group.movieId]: [...existing.filter((id) => id !== swapOutId), file.mediaFileId] }
        }
        return current
      }
      return { ...current, [group.movieId]: nextIds }
    })
  }

  const previewRulesDelete = () => {
    const plan = rulesCheckedStats.groupsWithDeletes
    if (!plan.length) { showToast({ message: '请先勾选至少 1 部需要清理的重复影片', severity: 'warning' }); return }
    setBusy('duplicate-preview')
    bridge.previewDuplicateDelete(plan, 'permanent', true).then((preview) => {
      setDeleteSourceMode('rules')
      setDeletePlan(plan)
      setDeletePreview(preview)
    }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' })).finally(() => setBusy(''))
  }

  const previewVisualDelete = () => {
    const plan = visualCheckedStats.groupsWithDeletes
    if (!plan.length) { showToast({ message: '请先勾选至少 1 部需要清理的视觉重复影片', severity: 'warning' }); return }
    setBusy('visual-preview')
    bridge.previewDuplicateDelete(plan, 'permanent', true).then((preview) => {
      setDeleteSourceMode('visual')
      setDeletePlan(plan)
      setDeletePreview(preview)
    }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' })).finally(() => setBusy(''))
  }

  const previewMultiDelete = (movieIds = multiCheckedPairs.movieIds, mediaFileIds = multiCheckedPairs.mediaFileIds) => {
    if (movieIds.length === 0 || mediaFileIds.length === 0) {
      showToast({ message: '请先勾选需要清理的多余视频文件（每部影片至少保留 1 个）', severity: 'warning' })
      return
    }
    const deleteMode = serverDeleteCaps.permanentDelete || !serverDeleteCaps.recycleBin ? 'permanent' : 'media'
    setMultiDeleteCommand({
      movieIds,
      mode: deleteMode,
      deleteDatabaseInfo: true,
      preserveMovies: true,
      mediaFileIds,
    })
  }

  const selectAndPreviewOldCensoredInCrossEdition = () => {
    const nextMap = { ...multiDeleteIdsByMovie }
    const targetMovieIds: number[] = []
    const targetFileIds: number[] = []
    for (const group of visibleMultiGroups) {
      if (group.bucket !== 'cross_edition') continue
      const hasUncensoredOrCracked = group.files.some((f) => f.editionKey === 'uncensored' || f.editionKey === 'cracked')
      if (!hasUncensoredOrCracked) continue
      const censoredWritable = group.files.filter((f) => f.editionKey === 'censored' && !f.isReadOnlyLibrary).map((f) => f.mediaFileId)
      if (censoredWritable.length === 0 || censoredWritable.length >= group.files.length) continue
      nextMap[group.movieId] = [...new Set([...(nextMap[group.movieId] ?? []), ...censoredWritable])].slice(0, group.files.length - 1)
      targetMovieIds.push(group.movieId)
      for (const id of censoredWritable) targetFileIds.push(id)
    }
    if (targetFileIds.length === 0) {
      showToast({ message: '当前筛选下没有可自动选中的「跨版本共存 · 旧有码」可删文件', severity: 'info' })
      return
    }
    setMultiDeleteIdsByMovie(nextMap)
    previewMultiDelete(targetMovieIds, targetFileIds)
  }

  const verifyMultiMovies = (movieIds: number[], isBatch = false) => {
    const ids = Array.from(new Set(movieIds.filter((id) => id > 0))).slice(0, 30)
    if (ids.length === 0 || busy || multiVerifyBatchBusy) return
    if (isBatch) setMultiVerifyBatchBusy(true)
    setMultiVerifyBusyIds((current) => {
      const next = { ...current }
      for (const id of ids) next[id] = true
      return next
    })
    bridge.verifyMultiFileDuplicates(ids, 10)
      .then((res) => {
        if (!res.ffmpegAvailable) {
          showToast({ message: '未检测到 FFmpeg，无法执行视觉画面复核。', severity: 'warning' })
          return
        }
        setMultiVerifyByMovie((current) => {
          const next = { ...current }
          for (const item of res.items) {
            next[item.movieId] = item
            const group = multiData?.groups.find((g) => g.movieId === item.movieId)
            if (group) multiVerifySigRef.current[item.movieId] = multiGroupFileSignature(group)
          }
          return next
        })
        setMultiDeleteIdsByMovie((current) => {
          const next = { ...current }
          for (const verified of res.items) {
            const group = multiData?.groups.find((g) => g.movieId === verified.movieId)
            if (!group || group.files.length < 2) continue
            next[verified.movieId] = computeClusterDeleteIdsFromVerify(group, verified)
          }
          return next
        })
        if (res.newlyExtracted > 0) {
          void loadMultiFileDuplicates(undefined, true)
        }
        const dupCount = res.items.filter((i) => i.verdict === 'duplicate').length
        const partialCount = res.items.filter((i) => i.verdict === 'partial_overlap').length
        const distinctCount = res.items.filter((i) => i.verdict === 'distinct').length
        if (ids.length === 1 && res.items[0]) {
          showToast({ message: `视觉复核完成：${res.items[0].label}（已按簇自动调整待删勾选）`, severity: 'success' })
        } else {
          showToast({ message: `批量视觉复核完成（共 ${res.verifiedMovies} 部）：确认重复 ${dupCount} 部、疑似片段 ${partialCount} 部、画面独立 ${distinctCount} 部`, severity: 'success' })
        }
      })
      .catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
      .finally(() => {
        if (isBatch) setMultiVerifyBatchBusy(false)
        setMultiVerifyBusyIds((current) => {
          const next = { ...current }
          for (const id of ids) delete next[id]
          return next
        })
      })
  }

  const confirmClearSuspectPartIndex = () => {
    if (visibleSuspectPartMovieIds.length === 0 || busy) return
    setBusy('multi-clear-parts')
    bridge.clearSuspectPartIndex(visibleSuspectPartMovieIds).then((res) => {
      setMultiClearPartsOpen(false)
      showToast({ message: res.message, severity: 'success' })
      void loadMultiFileDuplicates()
    }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' })).finally(() => setBusy(''))
  }

  const startVisualScan = () => {
    if (busy) return
    setBusy('visual-start')
    setVisualError('')
    bridge.startVisualDuplicateScan({
      scope: 'all',
      libraryId: undefined,
      maxDistance: 10,
      mode: 'deep',
      concurrency: undefined,
    }).then((status) => {
      setVisualStatus(status)
      syncVisualGroupDefaults(status)
      showToast({ message: '已启动视觉查重扫描', severity: 'info' })
    }).catch((reason: Error) => {
      setVisualError(reason.message)
      showToast({ message: reason.message, severity: 'error' })
    }).finally(() => setBusy(''))
  }

  const cancelVisualScan = () => {
    if (busy) return
    setBusy('visual-cancel')
    bridge.cancelVisualDuplicateScan().then((status) => {
      setVisualStatus(status)
      showToast({ message: '已发送取消视觉扫描请求', severity: 'warning' })
    }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' })).finally(() => setBusy(''))
  }

  const executeDuplicateDelete = () => {
    if (!deletePreview || busy) return
    setBusy('duplicate-execute')
    bridge.executeDuplicateDelete(deletePlan, 'permanent', true, deletePreview.confirmationToken, true, deletePreview.safeDelete.movieCount)
      .then((result) => {
        const deletedMovieIds = new Set(deletePlan.flatMap((plan) => plan.candidateMovieIds.filter((id) => id !== plan.keepMovieId)))
        const deletedGroupKeys = new Set(deletePlan.map((plan) => plan.groupKey))
        showToast({ message: result.message || '已提交清理任务', severity: 'success' })
        setDeletePreview(undefined)
        if (deleteSourceMode === 'visual') {
          if (result.taskId > 0) setVisualTrackedTaskId(result.taskId)
          setVisualDeleteIdsByGroup((current) => {
            const next = { ...current }
            for (const k of deletedGroupKeys) delete next[k]
            return next
          })
          setVisualStatus((current) => current ? {
            ...current,
            groups: current.groups
              .map((group) => {
                const items = group.items.filter((item) => !deletedMovieIds.has(item.movieId))
                return { ...group, items, count: items.length }
              })
              .filter((group) => group.items.length >= 2),
          } : current)
        } else {
          load()
        }
      }).catch((reason: Error) => showToast({ message: reason.message, severity: 'error' })).finally(() => setBusy(''))
  }

  const openRenameDialog = (target: RenameKeptTarget) => {
    const ext = splitFileExtension(target.fileName).ext
    const stem = splitFileExtension(target.fileName).stem
    setRenameTarget(target)
    setRenameFileStemDraft(stem || (ext ? '' : target.fileName))
    setRenameError('')
  }

  const submitKeptRename = async () => {
    if (!renameTarget || renameSaving) return
    if (renameTarget.isReadOnly || !renameTarget.mediaFileId) {
      setRenameError('当前媒体为只读库或缺少视频文件记录，无法重命名磁盘视频文件')
      return
    }
    const { ext } = splitFileExtension(renameTarget.fileName)
    const trimmedStem = renameFileStemDraft.trim()
    if (!trimmedStem) {
      setRenameError('请输入新的磁盘视频文件名')
      return
    }
    const nextFileName = `${trimmedStem}${ext}`
    if (nextFileName === renameTarget.fileName) {
      setRenameTarget(null)
      return
    }
    setRenameSaving(true)
    setRenameError('')
    try {
      const res = await bridge.renameKeptDuplicate({
        movieId: renameTarget.movieId,
        mediaFileId: renameTarget.mediaFileId ?? undefined,
        newFileName: nextFileName,
      })
      showToast({ message: res.message, severity: 'success' })
      const targetTab = renameTarget.tab
      const targetMovieId = renameTarget.movieId
      setRenameTarget(null)
      if (targetTab === 'rules') load()
      else if (targetTab === 'multiFile') void loadMultiFileDuplicates()
      else if (targetTab === 'visual') {
        setVisualStatus((current) => current ? {
          ...current,
          groups: current.groups.map((g) => ({
            ...g,
            items: g.items.map((it) => it.movieId === targetMovieId ? {
              ...it,
              title: res.title || it.title,
              fileName: res.fileName || it.fileName,
              filePath: res.filePath || it.filePath,
            } : it),
          })),
        } : current)
      }
    } catch (reason) {
      setRenameError(reason instanceof Error ? reason.message : '修改保留影片名称失败。')
    } finally {
      setRenameSaving(false)
    }
  }

  const visualRunning = visualStatus?.state === 'Running'
  const visualTotal = visualStatus?.totalCandidates ?? 0
  const visualProcessed = visualStatus?.processed ?? 0
  const visualProgress = visualTotal > 0 ? Math.min(100, Math.round((visualProcessed / visualTotal) * 100)) : 0

  const compareEntries: CompareEntry[] = useMemo(() => {
    if (!compareTarget) return []
    if (compareTarget.tab === 'rules') {
      const group = data?.groups.find((g) => groupKey(g) === compareTarget.key)
      if (!group) return []
      const delSet = new Set(rulesDeleteIdsByGroup[compareTarget.key] ?? [])
      const sharedRuleSec = computeSharedRuleFrameSecond(group.items.map((it) => it.durationSeconds))
      return group.items.map((item) => ({
        id: item.movieId,
        movieId: item.movieId,
        mediaFileId: item.mediaFileId,
        code: item.code,
        title: item.title,
        fileName: item.fileName || pathBaseName(item.filePath),
        filePath: item.filePath,
        fileSize: item.fileSize,
        resolutionWidth: item.resolutionWidth,
        resolutionHeight: item.resolutionHeight,
        durationSeconds: item.durationSeconds ?? 0,
        libraryName: item.libraryName || item.sourceType || '未归属',
        edition: item.edition,
        isReadOnly: false,
        recommendedKeep: item.recommendation === '建议保留',
        checkedDelete: delSet.has(item.movieId),
        matchedSecond: sharedRuleSec,
        visualTag: null,
      }))
    }
    if (compareTarget.tab === 'visual') {
      const group = visualStatus?.groups.find((g) => g.groupKey === compareTarget.key)
      if (!group) return []
      const delSet = new Set(visualDeleteIdsByGroup[compareTarget.key] ?? [])
      return group.items.map((item) => ({
        id: item.movieId,
        movieId: item.movieId,
        mediaFileId: item.mediaFileId,
        code: item.code,
        title: item.title,
        fileName: item.fileName || pathBaseName(item.filePath),
        filePath: item.filePath,
        fileSize: item.fileSize,
        resolutionWidth: item.resolutionWidth,
        resolutionHeight: item.resolutionHeight,
        durationSeconds: item.durationSeconds,
        libraryName: item.libraryName || item.sourceType || '未归属',
        edition: item.edition,
        isReadOnly: false,
        recommendedKeep: item.recommendation === '建议保留',
        checkedDelete: delSet.has(item.movieId),
        matchedSecond: item.matchedSecond ?? null,
        visualTag: 'same',
      }))
    }
    const groupId = Number(compareTarget.key)
    const group = multiData?.groups.find((g) => g.movieId === groupId)
    if (!group) return []
    const delSet = new Set(multiDeleteIdsByMovie[group.movieId] ?? [])
    const verify = multiVerifyByMovie[group.movieId]
    const verifyMap = resolveMultiFileVerifyMap(group, verify)
    const unverifiedClusterSec = computeSharedRuleFrameSecond(group.files.filter((f) => !f.isDistinctClip).map((f) => f.durationSeconds))
    return group.files.map((file) => {
      const meta = verifyMap.get(file.mediaFileId) ?? { matchedSecond: null, tag: null }
      const effectiveSecond = verify
        ? meta.matchedSecond
        : (file.isDistinctClip ? null : unverifiedClusterSec)
      return {
        id: file.mediaFileId,
        movieId: group.movieId,
        mediaFileId: file.mediaFileId,
        code: group.code,
        title: group.title,
        fileName: file.fileName || pathBaseName(file.filePath),
        filePath: file.filePath,
        fileSize: file.fileSize,
        resolutionWidth: file.resolutionWidth,
        resolutionHeight: file.resolutionHeight,
        durationSeconds: file.durationSeconds,
        libraryName: file.libraryName || '未归属',
        edition: file.edition,
        isReadOnly: file.isReadOnlyLibrary,
        recommendedKeep: file.recommendedKeep,
        checkedDelete: delSet.has(file.mediaFileId),
        matchedSecond: effectiveSecond,
        visualTag: meta.tag,
      }
    })
  }, [compareTarget, data?.groups, multiData?.groups, multiDeleteIdsByMovie, multiVerifyByMovie, rulesDeleteIdsByGroup, visualDeleteIdsByGroup, visualStatus?.groups])

  const compareTimestampsByEntryId = useMemo(
    () => computeAlignedCompareTimestamps(compareEntries),
    [compareEntries],
  )

  const handlePlayCompareEntry = (entry: CompareEntry) => {
    if (playingCompareEntryId !== null) return
    setPlayingCompareEntryId(entry.id)
    void playMovie(
      entry.movieId,
      { query: '', sort: 'newest' },
      entry.mediaFileId ?? undefined,
      { code: entry.code, title: entry.title || entry.fileName },
    )
      .catch((reason: Error) => showToast({ message: reason.message, severity: 'error' }))
      .finally(() => setPlayingCompareEntryId((current) => (current === entry.id ? null : current)))
  }

  const rulesToolbar = (
    <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
        <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
          <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>规则查重</Typography>
          <HelpTip title="按番号、文件路径与文件 Hash 自动识别重复条目；勾选要删除的冗余副本，系统每组至少保留 1 部并将评分、收藏、标签与播放次数合并至保留项。"/>
          <Chip size="small" variant="outlined" label={`${visibleGroups.length} 组 · 涉及 ${data?.totalMovies ?? 0} 部`}/>
          {rulesCheckedStats.deleteCount > 0 && (
            <StatusBadge tone="warning" label={`待删 ${rulesCheckedStats.deleteCount} 部（${formatBytes(rulesCheckedStats.deleteBytes, { decimals: 1 })}）`}/>
          )}
        </Stack>
        <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
          <Button size="small" variant="contained" color="error" startIcon={<DeleteOutlineRoundedIcon/>} disabled={rulesCheckedStats.deleteCount === 0 || Boolean(busy)} onClick={previewRulesDelete}>
            清理已勾选 ({rulesCheckedStats.deleteCount})
          </Button>
          <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={Boolean(busy)} onClick={load}>
            重新扫描
          </Button>
          <Button size="small" variant="outlined" endIcon={<MoreHorizRoundedIcon/>} onClick={(e) => setMoreMenuAnchor(e.currentTarget)}>
            更多
          </Button>
        </Stack>
      </Stack>
    </Paper>
  )

  const multiToolbar = (
    <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
      <Stack spacing={1}>
        <Stack direction={{ xs: 'column', md: 'row' }} spacing={1} sx={{ alignItems: { md: 'center' }, justifyContent: 'space-between' }}>
          <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', flex: 1 }}>
            <TextField select size="small" label="排查分组" value={multiBucket} onChange={e => setMultiBucket(e.target.value as MultiFileBucketFilter)} sx={{ minWidth: 185 }}>
              <MenuItem value="all">全部异常与共存</MenuItem>
              <MenuItem value="same_edition_dup">同版本疑似重复</MenuItem>
              <MenuItem value="cross_edition">跨版本共存（无码/破解/有码）</MenuItem>
              <MenuItem value="suspect_part">疑似误判分段</MenuItem>
            </TextField>
            <TextField select size="small" label="版本" value={multiEdition} onChange={e => setMultiEdition(e.target.value as MultiFileEditionFilter)} sx={{ minWidth: 130 }}>
              <MenuItem value="all">全部版本</MenuItem>
              <MenuItem value="censored">含 有码</MenuItem>
              <MenuItem value="uncensored">含 无码</MenuItem>
              <MenuItem value="cracked">含 AI-破解</MenuItem>
              <MenuItem value="other">未标注</MenuItem>
            </TextField>
            <TextField select size="small" label="媒体库" value={multiLibraryId === 'all' ? 'all' : String(multiLibraryId)} onChange={e => setMultiLibraryId(e.target.value === 'all' ? 'all' : Number(e.target.value))} sx={{ minWidth: 145 }}>
              <MenuItem value="all">全部在线库</MenuItem>
              {multiLibraries.map((lib) => <MenuItem key={lib.id} value={String(lib.id)}>{lib.name}</MenuItem>)}
            </TextField>
            <HelpTip title="同片多文件指同一影片下关联的多个视频文件。清理仅删除勾选的多余视频记录与文件（只读库受保护），保留影片评分、收藏、标签、封面与 NFO；点击「视觉复核」将逐簇对比画面并自动取消独立短片段勾选。"/>
          </Stack>
          <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            <Button size="small" variant="contained" color="error" startIcon={<DeleteOutlineRoundedIcon/>} disabled={multiCheckedPairs.mediaFileIds.length === 0 || Boolean(busy)} onClick={() => previewMultiDelete()}>
              清理所选 ({multiCheckedPairs.mediaFileIds.length})
            </Button>
            <Button size="small" variant="outlined" color="info" startIcon={<VisibilityRoundedIcon/>} disabled={visibleMultiGroups.length === 0 || Boolean(busy) || multiVerifyBatchBusy} onClick={() => verifyMultiMovies(visibleMultiGroups.map((g) => g.movieId), true)}>
              {multiVerifyBatchBusy ? '复核中…' : `视觉复核 (${Math.min(visibleMultiGroups.length, 30)})`}
            </Button>
            <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={Boolean(busy)} onClick={() => void loadMultiFileDuplicates()}>
              刷新
            </Button>
            <Button size="small" variant="outlined" endIcon={<MoreHorizRoundedIcon/>} onClick={(e) => setMoreMenuAnchor(e.currentTarget)}>
              更多
            </Button>
          </Stack>
        </Stack>
        {multiCheckedPairs.mediaFileIds.length > 0 && (
          <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
            <StatusBadge tone="warning" label={`已勾选待删 ${multiCheckedPairs.mediaFileIds.length} 个文件（${formatBytes(multiCheckedPairs.bytes, { decimals: 1 })}）`}/>
          </Stack>
        )}
      </Stack>
    </Paper>
  )

  const visualToolbar = (
    <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
      <Stack spacing={1}>
        <Stack direction={{ xs: 'column', lg: 'row' }} spacing={1} sx={{ alignItems: { lg: 'center' }, justifyContent: 'space-between' }}>
          <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', flex: 1 }}>
            <Typography variant="body2" color="text.secondary" sx={{ fontWeight: 500 }}>
              全库高精度深度扫描（64 帧 · 推荐汉明距 ≤ 10 · 并发自动 · 指纹缓存永久复用 · 自动跳过网盘与挂载库以防风控）
            </Typography>
            <HelpTip title="固定对全部本地可访问影片以高精度深度模式（64 帧）提取 DCT pHash 指纹并永久增量缓存，后续扫描自动复用已有指纹（自动跳过网盘与挂载库以防风控）；采用推荐严格度（汉明距 ≤ 10）与自动并发，勾选待删项后需预览确认。"/>
          </Stack>
          <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            {visualRunning ? (
              <>
                <Button size="small" variant="outlined" disabled>
                  {visualStatus?.phase === 'clustering' ? '聚类比对中…' : `扫描中 ${visualProgress}%`}
                </Button>
                <Button size="small" variant="outlined" color="warning" startIcon={<StopRoundedIcon/>} disabled={Boolean(busy)} onClick={cancelVisualScan}>
                  停止
                </Button>
              </>
            ) : (
              <Button size="small" variant="outlined" startIcon={<PlayArrowRoundedIcon/>} disabled={Boolean(busy)} onClick={startVisualScan}>
                开始视觉扫描
              </Button>
            )}
            <Button size="small" variant="contained" color="error" startIcon={<DeleteOutlineRoundedIcon/>} disabled={visualCheckedStats.deleteCount === 0 || Boolean(busy) || visualRunning} onClick={previewVisualDelete}>
              清理已勾选 ({visualCheckedStats.deleteCount})
            </Button>
            <Button size="small" variant="outlined" endIcon={<MoreHorizRoundedIcon/>} onClick={(e) => setMoreMenuAnchor(e.currentTarget)}>
              更多
            </Button>
          </Stack>
        </Stack>
        {visualCheckedStats.deleteCount > 0 && (
          <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
            <StatusBadge tone="warning" label={`已勾选待删 ${visualCheckedStats.deleteCount} 部（${formatBytes(visualCheckedStats.deleteBytes, { decimals: 1 })}）`}/>
          </Stack>
        )}
      </Stack>
    </Paper>
  )

  const duplicateBody = !data && !error ? (
    <Typography color="text.secondary">正在读取重复影片…</Typography>
  ) : error ? (
    <Alert severity="error">{error}</Alert>
  ) : data && (data.groups.length === 0 ? (
    <EmptyState title="未发现重复影片" description="当前规则下没有重复编号、重复文件路径或重复 Hash。"/>
  ) : visibleGroups.length === 0 ? (
    <EmptyState title="没有匹配的重复影片" description="当前搜索条件下没有匹配的番号、标题或路径。"/>
  ) : (
    <Stack spacing={1.25}>
      {visibleGroups.map((group) => {
        const key = groupKey(group)
        const delIds = rulesDeleteIdsByGroup[key] ?? []
        const delSet = new Set(delIds)
        const recommended = group.items.find((item) => item.recommendation === '建议保留')
        const isOpen = expanded[key] ?? true
        return (
          <Card key={key} variant="outlined" sx={{ borderRadius: 2 }}>
            <CardContent sx={{ p: 1.25, '&:last-child': { pb: 1.25 } }}>
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} useFlexGap sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between', mb: isOpen ? 1 : 0 }}>
                <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                  <StatusBadge label={duplicateReasonLabel(group.rule)} tone={group.rule === 'hash' ? 'warning' : 'info'}/>
                  <Typography sx={{ fontWeight: 900, overflowWrap: 'anywhere' }}>{group.key}</Typography>
                  <StatusBadge label={`${group.count} 部`} tone="neutral"/>
                  {delIds.length > 0 && <StatusBadge label={`待删 ${delIds.length}`} tone="error"/>}
                  {recommended && <Chip size="small" icon={<CheckCircleRoundedIcon/>} variant="outlined" color="info" label={`建议保留：${recommended.code || recommended.title || `ID ${recommended.movieId}`}`}/>}
                </Stack>
                <Stack direction="row" spacing={0.75} sx={{ flexShrink: 0 }}>
                  <Button size="small" variant="outlined" startIcon={<CompareRoundedIcon/>} onClick={() => setCompareTarget({ tab: 'rules', key })}>
                    对比画面
                  </Button>
                  <Button size="small" variant="outlined" onClick={() => setExpanded((c) => ({ ...c, [key]: !isOpen }))} startIcon={isOpen ? <ExpandLessRoundedIcon/> : <ExpandMoreRoundedIcon/>}>
                    {isOpen ? '收起' : '展开'}
                  </Button>
                </Stack>
              </Stack>

              <Collapse in={isOpen} unmountOnExit>
                <TableContainer sx={{ border: 1, borderColor: 'divider', borderRadius: 1.5 }}>
                  <Table size="small">
                    <DuplicateColumnHeader/>
                    <TableBody>
                      {(() => {
                        const sharedRuleSec = computeSharedRuleFrameSecond(group.items.map((it) => it.durationSeconds))
                        return group.items.map((item) => {
                        const checkedDelete = delSet.has(item.movieId)
                        const isKeep = !checkedDelete
                        const disableCheck = group.items.length <= 1
                        const editionParts = (item.edition || '').split('·').map((p) => p.trim()).filter(Boolean)
                        const visiblePath = item.filePath ? formatVisiblePath(item.filePath) : '无文件路径'
                        return (
                          <TableRow
                            key={item.movieId}
                            hover
                            sx={{
                              bgcolor: checkedDelete
                                ? alpha(theme.palette.error.main, 0.05)
                                : item.recommendation === '建议保留'
                                  ? alpha(theme.palette.info.main, 0.04)
                                  : 'transparent',
                            }}
                          >
                            <TableCell padding="checkbox">
                              <Tooltip title={checkedDelete ? '已选为待删除（点击取消）' : !checkedDelete && delIds.length + 1 >= group.items.length ? '勾选加入删除列表（自动切换保留项）' : '勾选加入删除列表'}>
                                <span>
                                  <Checkbox
                                    size="small"
                                    color="error"
                                    checked={checkedDelete}
                                    disabled={disableCheck}
                                    onChange={(_, next) => toggleRuleDeleteMovie(key, group.items, item.movieId, next)}
                                    slotProps={{ input: { 'aria-label': `选择删除 ${item.code || item.title || item.movieId}` } }}
                                  />
                                </span>
                              </Tooltip>
                            </TableCell>
                            <TableCell>
                              <FrameThumb
                                movieId={item.movieId}
                                mediaFileId={item.mediaFileId}
                                title={item.title || item.code}
                                frameSecond={sharedRuleSec}
                                durationSeconds={item.durationSeconds}
                                onClick={() => setCompareTarget({ tab: 'rules', key })}
                              />
                            </TableCell>
                            <TableCell>
                              <RowStatusCell
                                isDelete={checkedDelete}
                                isRecommended={item.recommendation === '建议保留'}
                              />
                            </TableCell>
                            <TableCell sx={{ maxWidth: 280 }}>
                              <Stack spacing={0.25}>
                                <Stack direction="row" spacing={0.5} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                                  <Typography variant="body2" sx={{ fontWeight: 800, overflowWrap: 'anywhere' }}>
                                    {item.fileName || pathBaseName(item.filePath) || '无文件名'}
                                  </Typography>
                                  {editionParts.map((part) => <Chip key={part} size="small" variant="outlined" color={editionChipColor(part)} label={part} sx={{ height: 20, fontSize: '0.7rem' }}/>)}
                                </Stack>
                                <Typography variant="caption" color="text.secondary" noWrap title={item.title}>
                                  {item.code ? `${item.code} · ` : ''}{item.title || '未命名影片'} · {ratingText(item)}{item.favorite ? ' · 已收藏' : ''}
                                </Typography>
                              </Stack>
                            </TableCell>
                            <TableCell sx={{ display: { xs: 'none', md: 'table-cell' }, whiteSpace: 'nowrap' }}>
                              <Typography variant="body2">{formatBytes(item.fileSize, { decimals: 1 })}</Typography>
                              <Typography variant="caption" color="text.secondary">{resolutionText(item.resolutionWidth, item.resolutionHeight)}</Typography>
                            </TableCell>
                            <TableCell sx={{ display: { xs: 'none', lg: 'table-cell' }, whiteSpace: 'nowrap' }}>
                              <Typography variant="body2">{formatDurationText(item.durationSeconds ?? 0)}</Typography>
                              <Typography variant="caption" color="text.secondary">{formatDateShort(item.importedAt)}</Typography>
                            </TableCell>
                            <TableCell sx={{ display: { xs: 'none', md: 'table-cell' }, maxWidth: 220 }}>
                              <Typography variant="body2" noWrap>{item.libraryName || item.sourceType || '未归属'}</Typography>
                              <Tooltip title={visiblePath}><Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>{visiblePath}</Typography></Tooltip>
                            </TableCell>
                            <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                              <Stack direction="row" spacing={0.25} sx={{ justifyContent: 'flex-end' }}>
                                {isKeep && (
                                  <Tooltip title="修改保留影片名称 / 文件名">
                                    <IconButton
                                      size="small"
                                      aria-label={`修改保留影片名称 ${item.title || item.fileName}`}
                                      onClick={() => openRenameDialog({
                                        tab: 'rules',
                                        groupKey: key,
                                        movieId: item.movieId,
                                        mediaFileId: item.mediaFileId,
                                        code: item.code,
                                        title: item.title,
                                        fileName: item.fileName || pathBaseName(item.filePath),
                                        isReadOnly: false,
                                      })}
                                    >
                                      <EditRoundedIcon fontSize="small"/>
                                    </IconButton>
                                  </Tooltip>
                                )}
                                <Tooltip title="打开影片详情">
                                  <IconButton size="small" aria-label="打开影片详情" onClick={() => navigate(`/movies/${item.movieId}`)}>
                                    <OpenInNewRoundedIcon fontSize="small"/>
                                  </IconButton>
                                </Tooltip>
                              </Stack>
                            </TableCell>
                          </TableRow>
                        )
                      })})()}
                    </TableBody>
                  </Table>
                </TableContainer>
              </Collapse>
            </CardContent>
          </Card>
        )
      })}
    </Stack>
  ))

  const multiBody = !multiData && !multiError ? (
    <Typography color="text.secondary">正在扫描同片多文件记录…</Typography>
  ) : multiError ? (
    <Alert severity="error">{multiError}</Alert>
  ) : multiData && (multiData.groups.length === 0 ? (
    <EmptyState title="当前筛选下无异常同片多文件记录" description="每部影片仅保留 1 个有效视频文件，或无重复冗余文件。"/>
  ) : visibleMultiGroups.length === 0 ? (
    <EmptyState title="没有匹配的多文件记录" description="当前搜索条件下没有匹配的番号、标题或文件路径。"/>
  ) : (
    <Stack spacing={1.25}>
      {visibleMultiGroups.map((group) => {
        const checkedDeleteIds = multiDeleteIdsByMovie[group.movieId] ?? []
        const checkedSet = new Set(checkedDeleteIds)
        const verifyResult = multiVerifyByMovie[group.movieId]
        const verifying = Boolean(multiVerifyBusyIds[group.movieId])
        const isOpen = multiExpanded[group.movieId] ?? true
        const bucketTone = group.bucket === 'same_edition_dup' ? 'warning' : group.bucket === 'cross_edition' ? 'info' : 'success'
        const subTypeText = group.sameEditionSubType === 'censored' ? '双有码 / 同有码'
          : group.sameEditionSubType === 'uncensored' ? '双无码 / 同无码'
          : group.sameEditionSubType === 'cracked' ? '双 AI-破解'
          : undefined
        const verifyColor = verifyResult?.verdict === 'duplicate' ? 'error'
          : verifyResult?.verdict === 'partial_overlap' ? 'warning'
          : verifyResult?.verdict === 'distinct' ? 'success'
          : 'default'

        return (
          <Card key={group.movieId} variant="outlined" sx={{ borderRadius: 2 }}>
            <CardContent sx={{ p: 1.25, '&:last-child': { pb: 1.25 } }}>
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} useFlexGap sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between', mb: isOpen ? 1 : 0 }}>
                <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                  <StatusBadge label={group.bucketLabel} tone={bucketTone}/>
                  {subTypeText && <Chip size="small" variant="outlined" color="warning" label={subTypeText}/>}
                  {group.hasSuspectPart && <Chip size="small" variant="outlined" color="warning" label="疑似误判分段"/>}
                  {verifyResult && <Chip size="small" color={verifyColor} label={verifyResult.label}/>}
                  <Typography sx={{ fontWeight: 900, overflowWrap: 'anywhere' }}>{group.code || `ID ${group.movieId}`}</Typography>
                  <Typography variant="body2" color="text.secondary" noWrap sx={{ maxWidth: 260 }}>{group.title || '未命名影片'}</Typography>
                  <StatusBadge label={`${group.files.length} 个文件`} tone="neutral"/>
                  {checkedDeleteIds.length > 0 && <StatusBadge label={`待删 ${checkedDeleteIds.length}`} tone="error"/>}
                </Stack>
                <Stack direction="row" spacing={0.75} sx={{ flexShrink: 0, flexWrap: 'wrap' }}>
                  <Button size="small" variant="outlined" color="info" startIcon={<VisibilityRoundedIcon/>} disabled={verifying} onClick={() => verifyMultiMovies([group.movieId])}>
                    {verifying ? '复核中…' : '视觉复核'}
                  </Button>
                  <Button size="small" variant="outlined" startIcon={<CompareRoundedIcon/>} onClick={() => setCompareTarget({ tab: 'multiFile', key: String(group.movieId) })}>
                    对比画面
                  </Button>
                  <Button size="small" variant="outlined" onClick={() => setMultiExpanded((c) => ({ ...c, [group.movieId]: !isOpen }))} startIcon={isOpen ? <ExpandLessRoundedIcon/> : <ExpandMoreRoundedIcon/>}>
                    {isOpen ? '收起' : '展开'}
                  </Button>
                </Stack>
              </Stack>

              {verifyResult && (
                <Alert severity={verifyResult.verdict === 'duplicate' ? 'error' : verifyResult.verdict === 'partial_overlap' ? 'warning' : verifyResult.verdict === 'distinct' ? 'success' : 'info'} sx={{ mb: 1, py: 0.25 }}>
                  {verifyResult.summary}
                </Alert>
              )}
              {group.hasSuspectPart && group.suspectPartReason && !verifyResult && (
                <Alert severity="warning" sx={{ mb: 1, py: 0.25 }}>{group.suspectPartReason}</Alert>
              )}

              <Collapse in={isOpen} unmountOnExit>
                <TableContainer sx={{ border: 1, borderColor: 'divider', borderRadius: 1.5 }}>
                  <Table size="small">
                    <DuplicateColumnHeader/>
                    <TableBody>
                      {(() => {
                        const verifyMap = resolveMultiFileVerifyMap(group, verifyResult)
                        const unverifiedClusterSec = computeSharedRuleFrameSecond(group.files.filter((f) => !f.isDistinctClip).map((f) => f.durationSeconds))
                        return group.files.map((file) => {
                        const markedDelete = checkedSet.has(file.mediaFileId)
                        const isKeep = !markedDelete
                        const disableCheck = file.isReadOnlyLibrary || group.files.length <= 1
                        const editionParts = (file.edition || '').split('·').map((p) => p.trim()).filter(Boolean)
                        const visiblePath = file.filePath ? formatVisiblePath(file.filePath) : '无文件路径'
                        const verifyMeta = verifyMap.get(file.mediaFileId) ?? { matchedSecond: null, tag: null }
                        const effectiveFrameSec = verifyResult
                          ? verifyMeta.matchedSecond
                          : (file.isDistinctClip ? null : unverifiedClusterSec)
                        return (
                          <TableRow
                            key={file.mediaFileId}
                            hover
                            sx={{
                              bgcolor: markedDelete
                                ? alpha(theme.palette.error.main, 0.05)
                                : file.recommendedKeep
                                  ? alpha(theme.palette.info.main, 0.04)
                                  : 'transparent',
                            }}
                          >
                            <TableCell padding="checkbox">
                              <Tooltip title={file.isReadOnlyLibrary ? '只读资料库禁止删除原文件' : markedDelete ? '已纳入删除队列（点击取消）' : checkedDeleteIds.length + 1 >= group.files.length ? '勾选纳入删除（自动切换保留项）' : '勾选纳入删除'}>
                                <span>
                                  <Checkbox
                                    size="small"
                                    color="error"
                                    checked={markedDelete}
                                    disabled={disableCheck}
                                    onChange={(_, checked) => toggleMultiDeleteFile(group, file, checked)}
                                    slotProps={{ input: { 'aria-label': `删除多文件 ${file.fileName}` } }}
                                  />
                                </span>
                              </Tooltip>
                            </TableCell>
                            <TableCell>
                              <FrameThumb
                                movieId={group.movieId}
                                mediaFileId={file.mediaFileId}
                                title={file.fileName}
                                frameSecond={effectiveFrameSec}
                                durationSeconds={file.durationSeconds}
                                visualTag={verifyMeta.tag}
                                onClick={() => setCompareTarget({ tab: 'multiFile', key: String(group.movieId) })}
                              />
                            </TableCell>
                            <TableCell>
                              <RowStatusCell
                                isDelete={markedDelete}
                                isRecommended={file.recommendedKeep}
                                isDistinctClip={Boolean(file.isDistinctClip)}
                                isReadOnly={file.isReadOnlyLibrary}
                              />
                            </TableCell>
                            <TableCell sx={{ maxWidth: 290 }}>
                              <Stack spacing={0.25}>
                                <Stack direction="row" spacing={0.5} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                                  {file.isPrimary && <Chip size="small" color="primary" label="主文件" sx={{ height: 20, fontSize: '0.7rem' }}/>}
                                  {editionParts.map((part) => <Chip key={part} size="small" variant="outlined" color={editionChipColor(part)} label={part} sx={{ height: 20, fontSize: '0.7rem' }}/>)}
                                  {file.partIndex && file.partIndex > 0 && <Chip size="small" variant="outlined" color={file.hasSuspectPart ? 'warning' : 'default'} label={`分段 #${file.partIndex}`} sx={{ height: 20, fontSize: '0.7rem' }}/>}
                                </Stack>
                                <Typography variant="body2" sx={{ fontWeight: 800, overflowWrap: 'anywhere' }}>
                                  {file.fileName || pathBaseName(file.filePath)}
                                </Typography>
                                {file.clusterNote && (
                                  <Typography variant="caption" color={file.isDistinctClip ? 'info.main' : 'text.secondary'}>
                                    {file.clusterNote}
                                  </Typography>
                                )}
                              </Stack>
                            </TableCell>
                            <TableCell sx={{ display: { xs: 'none', md: 'table-cell' }, whiteSpace: 'nowrap' }}>
                              <Typography variant="body2">{formatBytes(file.fileSize, { decimals: 1 })}</Typography>
                              <Typography variant="caption" color="text.secondary">{resolutionText(file.resolutionWidth, file.resolutionHeight)}</Typography>
                            </TableCell>
                            <TableCell sx={{ display: { xs: 'none', lg: 'table-cell' }, whiteSpace: 'nowrap' }}>
                              <Typography variant="body2">{formatDurationText(file.durationSeconds)}</Typography>
                              <Typography variant="caption" color="text.secondary">{formatDateShort(file.createdAt)}</Typography>
                            </TableCell>
                            <TableCell sx={{ display: { xs: 'none', md: 'table-cell' }, maxWidth: 220 }}>
                              <Typography variant="body2" noWrap>{file.libraryName || '未归属'}</Typography>
                              <Tooltip title={visiblePath}><Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>{visiblePath}</Typography></Tooltip>
                            </TableCell>
                            <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                              <Stack direction="row" spacing={0.25} sx={{ justifyContent: 'flex-end' }}>
                                {isKeep && (
                                  <Tooltip title="修改保留影片名称 / 文件名">
                                    <IconButton
                                      size="small"
                                      aria-label={`修改保留影片名称 ${file.fileName}`}
                                      onClick={() => openRenameDialog({
                                        tab: 'multiFile',
                                        groupKey: String(group.movieId),
                                        movieId: group.movieId,
                                        mediaFileId: file.mediaFileId,
                                        code: group.code,
                                        title: group.title,
                                        fileName: file.fileName || pathBaseName(file.filePath),
                                        isReadOnly: file.isReadOnlyLibrary,
                                      })}
                                    >
                                      <EditRoundedIcon fontSize="small"/>
                                    </IconButton>
                                  </Tooltip>
                                )}
                                <Tooltip title="打开影片详情">
                                  <IconButton size="small" aria-label="打开影片详情" onClick={() => navigate(`/movies/${group.movieId}`)}>
                                    <OpenInNewRoundedIcon fontSize="small"/>
                                  </IconButton>
                                </Tooltip>
                              </Stack>
                            </TableCell>
                          </TableRow>
                        )
                      })})()}
                    </TableBody>
                  </Table>
                </TableContainer>
              </Collapse>
            </CardContent>
          </Card>
        )
      })}
    </Stack>
  ))

  const visualBody = (
    <Stack spacing={1.25}>
      {visualStatus && !visualStatus.ffmpegAvailable && (
        <Alert severity="warning">当前运行环境未检测到 FFmpeg，无法抽取关键帧进行视觉指纹计算；请先安装 FFmpeg 或配置其路径。</Alert>
      )}
      {visualError && <Alert severity="error">{visualError}</Alert>}
      {visualStatus?.error && <Alert severity="error">视觉查重异常：{visualStatus.error}</Alert>}

      {!visualStatus && !visualError ? (
        <Typography color="text.secondary">正在读取视觉查重状态…</Typography>
      ) : visualStatus && visualStatus.state === 'Idle' && visualStatus.groups.length === 0 ? (
        <EmptyState title="尚未执行视觉指纹扫描" description="选择扫描范围与严格度后点击「开始视觉扫描」，系统会抽取多点关键帧 pHash/dHash 并缓存结果，同时对比分辨率与估算码率。"/>
      ) : visualStatus && visualStatus.groups.length === 0 && !visualRunning ? (
        <EmptyState title="未发现视觉相似影片" description={`已检查 ${visualStatus.totalCandidates} 个候选影片（当前严格度：汉明距 ≤ ${visualStatus.maxDistance}）。`}/>
      ) : visibleVisualGroups.length === 0 && !visualRunning ? (
        <EmptyState title="没有匹配的视觉相似组" description="当前搜索条件下没有匹配的番号、标题或路径。"/>
      ) : (
        <Stack spacing={1.25}>
          {visibleVisualGroups.map((group) => {
            const delIds = visualDeleteIdsByGroup[group.groupKey] ?? []
            const delSet = new Set(delIds)
            const isOpen = visualExpanded[group.groupKey] ?? true
            const similarity = Math.max(0, Math.min(100, Math.round(group.similarityPercent)))
            return (
              <Card key={group.groupKey} variant="outlined" sx={{ borderRadius: 2 }}>
                <CardContent sx={{ p: 1.25, '&:last-child': { pb: 1.25 } }}>
                  <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} useFlexGap sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between', mb: isOpen ? 1 : 0 }}>
                    <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                      <StatusBadge label={`视觉相似 ${similarity}%`} tone={similarity >= 90 ? 'warning' : 'info'}/>
                      <Chip size="small" variant="outlined" label={`汉明距 ${group.averageHammingDistance.toFixed(1)}`}/>
                      {group.matchKind === 'partial_overlap' && <Chip size="small" color="warning" variant="outlined" label="片段包含 / 时长不同"/>}
                      {group.matchKind === 'offset_match' && <Chip size="small" color="info" variant="outlined" label={`时间轴偏移 ${Math.round(group.estimatedOffsetSeconds ?? 0) >= 0 ? '+' : ''}${Math.round(group.estimatedOffsetSeconds ?? 0)}s`}/>}
                      {Boolean(group.matchedFrames && group.matchedFrames > 0) && <Chip size="small" variant="outlined" label={`重合 ${group.matchedFrames} 帧`}/>}
                      <StatusBadge label={`${group.count} 部`} tone="neutral"/>
                      {delIds.length > 0 && <StatusBadge label={`待删 ${delIds.length}`} tone="error"/>}
                    </Stack>
                    <Stack direction="row" spacing={0.75} sx={{ flexShrink: 0 }}>
                      <Button size="small" variant="outlined" startIcon={<CompareRoundedIcon/>} onClick={() => setCompareTarget({ tab: 'visual', key: group.groupKey })}>
                        对比画面
                      </Button>
                      <Button size="small" variant="outlined" onClick={() => setVisualExpanded((c) => ({ ...c, [group.groupKey]: !isOpen }))} startIcon={isOpen ? <ExpandLessRoundedIcon/> : <ExpandMoreRoundedIcon/>}>
                        {isOpen ? '收起' : '展开'}
                      </Button>
                    </Stack>
                  </Stack>

                  <Collapse in={isOpen} unmountOnExit>
                    <TableContainer sx={{ border: 1, borderColor: 'divider', borderRadius: 1.5 }}>
                      <Table size="small">
                        <DuplicateColumnHeader/>
                        <TableBody>
                          {group.items.map((item) => {
                            const checkedDelete = delSet.has(item.movieId)
                            const isKeep = !checkedDelete
                            const disableCheck = group.items.length <= 1
                            const editionParts = (item.edition || '').split('·').map((p) => p.trim()).filter(Boolean)
                            const visiblePath = item.filePath ? formatVisiblePath(item.filePath) : '无文件路径'
                            return (
                              <TableRow
                                key={item.movieId}
                                hover
                                sx={{
                                  bgcolor: checkedDelete
                                    ? alpha(theme.palette.error.main, 0.05)
                                    : item.recommendation === '建议保留'
                                      ? alpha(theme.palette.info.main, 0.04)
                                      : 'transparent',
                                }}
                              >
                                <TableCell padding="checkbox">
                                  <Tooltip title={checkedDelete ? '已选为待删除（点击取消）' : !checkedDelete && delIds.length + 1 >= group.items.length ? '勾选加入删除列表（自动切换保留项）' : '勾选加入删除列表'}>
                                    <span>
                                      <Checkbox
                                        size="small"
                                        color="error"
                                        checked={checkedDelete}
                                        disabled={disableCheck}
                                        onChange={(_, next) => toggleVisualDeleteMovie(group.groupKey, group.items, item.movieId, next)}
                                        slotProps={{ input: { 'aria-label': `选择删除 ${item.title || item.code || item.movieId}` } }}
                                      />
                                    </span>
                                  </Tooltip>
                                </TableCell>
                                <TableCell>
                                  <FrameThumb
                                    movieId={item.movieId}
                                    mediaFileId={item.mediaFileId}
                                    title={item.title || item.code}
                                    frameSecond={item.matchedSecond}
                                    durationSeconds={item.durationSeconds}
                                    hasCover={item.hasCover}
                                    visualTag="same"
                                    onClick={() => setCompareTarget({ tab: 'visual', key: group.groupKey })}
                                  />
                                </TableCell>
                                <TableCell>
                                  <RowStatusCell
                                    isDelete={checkedDelete}
                                    isRecommended={item.recommendation === '建议保留'}
                                  />
                                </TableCell>
                                <TableCell sx={{ maxWidth: 280 }}>
                                  <Stack spacing={0.25}>
                                    <Stack direction="row" spacing={0.5} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                                      <Typography variant="body2" sx={{ fontWeight: 800, overflowWrap: 'anywhere' }}>
                                        {item.fileName || pathBaseName(item.filePath) || '无文件名'}
                                      </Typography>
                                      {editionParts.map((part) => <Chip key={part} size="small" variant="outlined" color={editionChipColor(part)} label={part} sx={{ height: 20, fontSize: '0.7rem' }}/>)}
                                    </Stack>
                                    <Typography variant="caption" color="text.secondary" noWrap title={item.title}>
                                      {item.code || `无番号 · ID ${item.movieId}`} · {item.title || '未命名影片'}
                                    </Typography>
                                  </Stack>
                                </TableCell>
                                <TableCell sx={{ display: { xs: 'none', md: 'table-cell' }, whiteSpace: 'nowrap' }}>
                                  <Typography variant="body2">{formatBytes(item.fileSize, { decimals: 1 })}</Typography>
                                  <Typography variant="caption" color="text.secondary">
                                    {resolutionText(item.resolutionWidth, item.resolutionHeight)} · {formatBitrate(item.estimatedBitrateKbps)}
                                  </Typography>
                                </TableCell>
                                <TableCell sx={{ display: { xs: 'none', lg: 'table-cell' }, whiteSpace: 'nowrap' }}>
                                  <Typography variant="body2">{formatDurationText(item.durationSeconds)}</Typography>
                                  <Typography variant="caption" color="text.secondary">
                                    {item.rating > 0 ? `${item.rating.toFixed(1)} 星` : '未评分'}{item.favorite ? ' · 收藏' : ''}
                                  </Typography>
                                </TableCell>
                                <TableCell sx={{ display: { xs: 'none', md: 'table-cell' }, maxWidth: 220 }}>
                                  <Typography variant="body2" noWrap>{item.libraryName || item.sourceType || '未归属'}</Typography>
                                  <Tooltip title={visiblePath}><Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>{visiblePath}</Typography></Tooltip>
                                </TableCell>
                                <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                                  <Stack direction="row" spacing={0.25} sx={{ justifyContent: 'flex-end' }}>
                                    {isKeep && (
                                      <Tooltip title="修改保留影片名称 / 文件名">
                                        <IconButton
                                          size="small"
                                          aria-label={`修改保留影片名称 ${item.title || item.fileName}`}
                                          onClick={() => openRenameDialog({
                                            tab: 'visual',
                                            groupKey: group.groupKey,
                                            movieId: item.movieId,
                                            mediaFileId: item.mediaFileId,
                                            code: item.code,
                                            title: item.title,
                                            fileName: item.fileName || pathBaseName(item.filePath),
                                            isReadOnly: false,
                                          })}
                                        >
                                          <EditRoundedIcon fontSize="small"/>
                                        </IconButton>
                                      </Tooltip>
                                    )}
                                    <Tooltip title="打开影片详情">
                                      <IconButton size="small" aria-label="打开影片详情" onClick={() => navigate(`/movies/${item.movieId}`)}>
                                        <OpenInNewRoundedIcon fontSize="small"/>
                                      </IconButton>
                                    </Tooltip>
                                  </Stack>
                                </TableCell>
                              </TableRow>
                            )
                          })}
                        </TableBody>
                      </Table>
                    </TableContainer>
                  </Collapse>
                </CardContent>
              </Card>
            )
          })}
        </Stack>
      )}
    </Stack>
  )

  const displayedMultiFileCount = multiData ? (multiData.actionableGroups ?? multiData.groups.length) : initialMultiFileCount

  const modeTabs = (
    <Tabs value={mode} onChange={(_, next: DuplicateTabMode) => setMode(next)} sx={{ borderBottom: 1, borderColor: 'divider', minHeight: 40 }}>
      <Tab value="rules" label={`规则查重${data ? ` (${data.totalGroups})` : ''}`} sx={{ minHeight: 40, py: 0.75 }}/>
      <Tab value="multiFile" label={`同片多文件排查${displayedMultiFileCount !== undefined ? ` (${displayedMultiFileCount})` : ''}`} sx={{ minHeight: 40, py: 0.75 }}/>
      <Tab value="visual" label={`视觉查重（无番号 / 画质对比）${visualStatus ? ` (${visualStatus.groups.length})` : ''}`} sx={{ minHeight: 40, py: 0.75 }}/>
    </Tabs>
  )

  const content = (
    <Stack spacing={1.25}>
      {modeTabs}
      {mode === 'rules' ? <>{rulesToolbar}{duplicateBody}</> : mode === 'multiFile' ? <>{multiToolbar}{multiBody}</> : <>{visualToolbar}{visualBody}</>}
    </Stack>
  )

  return (
    <>
      {embedded ? (
        content
      ) : (
        <WorkspacePage
          title="重复影片"
          description="集中排查编号/路径/Hash 重复、同片多文件与视觉相似影片；勾选要删除的多余版本，每组至少保留 1 份。"
          loading={mode === 'rules' ? (!data && !error) : mode === 'multiFile' ? (!multiData && !multiError) : (!visualStatus && !visualError)}
          error={mode === 'rules' ? error : mode === 'multiFile' ? multiError : visualError}
        >
          {content}
        </WorkspacePage>
      )}

      <Menu anchorEl={moreMenuAnchor} open={Boolean(moreMenuAnchor)} onClose={() => setMoreMenuAnchor(null)}>
        {mode === 'rules' && [
          <MenuItem key="rules-reset" onClick={() => {
            setMoreMenuAnchor(null)
            const resetMap: Record<string, number[]> = {}
            for (const g of visibleGroups) {
              const keepId = g.items.find((i) => i.recommendation === '建议保留')?.movieId ?? g.items[0]?.movieId ?? 0
              resetMap[groupKey(g)] = g.items.filter((i) => i.movieId !== keepId).map((i) => i.movieId)
            }
            setRulesDeleteIdsByGroup(resetMap)
          }}>恢复推荐待删勾选</MenuItem>,
          <MenuItem key="rules-clear" onClick={() => { setMoreMenuAnchor(null); setRulesDeleteIdsByGroup({}) }}>取消所有待删勾选</MenuItem>,
        ]}
        {mode === 'multiFile' && [
          <MenuItem key="old-censored" disabled={!visibleMultiGroups.some((g) => g.bucket === 'cross_edition') || Boolean(busy)} onClick={() => { setMoreMenuAnchor(null); selectAndPreviewOldCensoredInCrossEdition() }}>
            一键选删旧有码（跨版本共存）
          </MenuItem>,
          <MenuItem key="clear-parts" disabled={visibleSuspectPartMovieIds.length === 0 || Boolean(busy)} onClick={() => { setMoreMenuAnchor(null); setMultiClearPartsOpen(true) }}>
            清除误判分段标记 ({visibleSuspectPartMovieIds.length})
          </MenuItem>,
          <MenuItem key="multi-reset" onClick={() => {
            setMoreMenuAnchor(null)
            const nextMap: Record<number, number[]> = {}
            for (const g of visibleMultiGroups) {
              const ids = g.files.filter((f) => f.autoSelectForDelete && !f.isReadOnlyLibrary).map((f) => f.mediaFileId)
              if (ids.length > 0 && ids.length < g.files.length) nextMap[g.movieId] = ids
            }
            setMultiDeleteIdsByMovie(nextMap)
          }}>恢复系统建议待删勾选</MenuItem>,
          <MenuItem key="multi-clear" onClick={() => { setMoreMenuAnchor(null); setMultiDeleteIdsByMovie({}) }}>取消所有待删勾选</MenuItem>,
        ]}
        {mode === 'visual' && [
          <MenuItem key="visual-reset" onClick={() => {
            setMoreMenuAnchor(null)
            const resetMap: Record<string, number[]> = {}
            for (const g of visibleVisualGroups) {
              const keepId = g.items.find((i) => i.recommendation === '建议保留')?.movieId ?? g.items[0]?.movieId ?? 0
              resetMap[g.groupKey] = g.items.filter((i) => i.movieId !== keepId).map((i) => i.movieId)
            }
            setVisualDeleteIdsByGroup(resetMap)
          }}>恢复推荐待删勾选</MenuItem>,
          <MenuItem key="visual-clear" onClick={() => { setMoreMenuAnchor(null); setVisualDeleteIdsByGroup({}) }}>取消所有待删勾选</MenuItem>,
        ]}
      </Menu>

      <DuplicateDeleteDialog preview={deletePreview} busy={Boolean(busy)} onClose={() => setDeletePreview(undefined)} onExecute={executeDuplicateDelete}/>

      <SafeDeleteDialog
        command={multiDeleteCommand}
        onClose={() => setMultiDeleteCommand(undefined)}
        onLaunched={(result) => {
          setMultiDeleteCommand(undefined)
          setMultiTrackedTaskId(result.taskId)
          showToast({ message: `${result.message} 完成后将自动刷新多文件列表。`, severity: 'info' })
        }}
      />

      <Dialog open={multiClearPartsOpen} onClose={busy ? undefined : () => setMultiClearPartsOpen(false)} fullWidth maxWidth="sm">
        <DialogTitle>清除数据库中的误判分段标记？</DialogTitle>
        <DialogContent dividers>
          <Stack spacing={1}>
            <Typography>
              将为当前筛选结果中的 {visibleSuspectPartMovieIds.length} 部疑似误判分段影片清空数据库 <code>PartIndex</code> 分段标记。
            </Typography>
            <Alert severity="info">此操作仅更新数据库字段，绝不删除或重命名任何磁盘文件。随后可在详情页「重命名」自动去掉旧名上的 -part 后缀。</Alert>
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setMultiClearPartsOpen(false)} disabled={Boolean(busy)}>取消</Button>
          <Button variant="contained" onClick={confirmClearSuspectPartIndex} disabled={Boolean(busy) || visibleSuspectPartMovieIds.length === 0}>确认清除标记</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={Boolean(compareTarget && compareEntries.length > 0)} onClose={() => setCompareTarget(null)} maxWidth="lg" fullWidth>
        <DialogTitle>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
            <Typography variant="subtitle1" sx={{ fontWeight: 800 }}>同点画面并排对比</Typography>
            <Typography variant="caption" color="text.secondary">
              可直接在下方勾选要删除的冗余文件（每组至少保留 1 份）
            </Typography>
          </Stack>
        </DialogTitle>
        <DialogContent dividers>
          <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(280px, 1fr))', gap: 1.5 }}>
            {compareEntries.map((entry) => {
              const sampleTimestamps = compareTimestampsByEntryId.get(entry.id) ?? [null]
              const disableCheck = Boolean(entry.isReadOnly) || compareEntries.length <= 1
              return (
                <Paper
                  key={entry.id}
                  variant="outlined"
                  sx={{
                    p: 1.25,
                    borderRadius: 2,
                    borderColor: entry.checkedDelete ? 'error.main' : entry.recommendedKeep ? 'info.main' : 'divider',
                    bgcolor: entry.checkedDelete ? alpha(theme.palette.error.main, 0.04) : 'background.paper',
                  }}
                >
                  <Stack spacing={1}>
                    <Stack direction="row" spacing={0.75} sx={{ alignItems: 'flex-start', justifyContent: 'space-between' }}>
                      <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', minWidth: 0 }}>
                        <Checkbox
                          size="small"
                          color="error"
                          checked={entry.checkedDelete}
                          disabled={disableCheck}
                          onChange={(_, checked) => {
                            if (!compareTarget) return
                            if (compareTarget.tab === 'rules') {
                              const g = data?.groups.find((x) => groupKey(x) === compareTarget.key)
                              if (g) toggleRuleDeleteMovie(compareTarget.key, g.items, entry.movieId, checked)
                            } else if (compareTarget.tab === 'visual') {
                              const g = visualStatus?.groups.find((x) => x.groupKey === compareTarget.key)
                              if (g) toggleVisualDeleteMovie(compareTarget.key, g.items, entry.movieId, checked)
                            } else {
                              const g = multiData?.groups.find((x) => x.movieId === Number(compareTarget.key))
                              const f = g?.files.find((x) => x.mediaFileId === entry.id)
                              if (g && f) toggleMultiDeleteFile(g, f, checked)
                            }
                          }}
                        />
                        <Box sx={{ minWidth: 0 }}>
                          <Typography variant="body2" sx={{ fontWeight: 800, overflowWrap: 'anywhere' }}>{entry.fileName}</Typography>
                          <Typography variant="caption" color="text.secondary">
                            {resolutionText(entry.resolutionWidth, entry.resolutionHeight)} · {formatBytes(entry.fileSize, { decimals: 1 })} · {formatDurationText(entry.durationSeconds)}
                          </Typography>
                        </Box>
                      </Stack>
                      <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', flexShrink: 0 }}>
                        <Button
                          size="small"
                          variant="outlined"
                          startIcon={<PlayArrowRoundedIcon sx={{ fontSize: 16 }}/>}
                          disabled={playingCompareEntryId !== null}
                          onClick={() => handlePlayCompareEntry(entry)}
                          sx={{ minWidth: 0, px: 1, py: 0.2, fontSize: '0.72rem' }}
                        >
                          {playingCompareEntryId === entry.id ? '启动中…' : '播放'}
                        </Button>
                        <RowStatusCell
                          isDelete={entry.checkedDelete}
                          isRecommended={entry.recommendedKeep}
                          isReadOnly={entry.isReadOnly}
                        />
                      </Stack>
                    </Stack>

                    <Stack spacing={0.75}>
                      {sampleTimestamps.map((ts, idx) => (
                        <Box key={idx} sx={{ position: 'relative', width: '100%', aspectRatio: '16 / 9', borderRadius: 1.5, overflow: 'hidden', bgcolor: 'action.hover', border: 1, borderColor: 'divider' }}>
                          <SmartImage
                            src={mediaFileFrameUrl(entry.movieId, entry.mediaFileId, ts ?? undefined, 'lg')}
                            alt={`${entry.fileName} 帧 ${idx + 1}`}
                            fit="cover"
                            eager
                          />
                          <Box sx={{ position: 'absolute', bottom: 6, right: 6, px: 0.75, py: 0.15, borderRadius: 1, bgcolor: alpha(theme.palette.common.black, 0.72), color: theme.palette.common.white, fontSize: '0.7rem', fontWeight: 700 }}>
                            {ts !== null ? formatDurationText(ts) : `采样 ${idx + 1}`}
                          </Box>
                        </Box>
                      ))}
                    </Stack>
                  </Stack>
                </Paper>
              )
            })}
          </Box>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setCompareTarget(null)}>关闭</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={Boolean(renameTarget)} onClose={renameSaving ? undefined : () => setRenameTarget(null)} maxWidth="sm" fullWidth>
        <DialogTitle>修改保留文件名</DialogTitle>
        <DialogContent dividers>
          {renameTarget && (
            <Stack spacing={1.5} sx={{ mt: 0.25 }}>
              <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
                {renameTarget.code && <Chip size="small" color="primary" variant="outlined" label={renameTarget.code}/>}
                <Typography variant="caption" color="text.secondary">
                  未刮削或与原文件名一致的影片标题将自动同步为新文件名；已刮削的正式标题会保持不变（保留后缀）
                </Typography>
              </Stack>
              <TextField
                size="small"
                fullWidth
                autoFocus
                label="磁盘视频文件名"
                value={renameFileStemDraft}
                disabled={renameSaving || renameTarget.isReadOnly || !renameTarget.mediaFileId}
                onChange={(e) => setRenameFileStemDraft(e.target.value)}
                slotProps={{
                  input: {
                    endAdornment: splitFileExtension(renameTarget.fileName).ext ? (
                      <InputAdornment position="end">
                        <Typography variant="body2" color="text.secondary" sx={{ fontWeight: 700 }}>
                          {splitFileExtension(renameTarget.fileName).ext}
                        </Typography>
                      </InputAdornment>
                    ) : undefined,
                  },
                }}
                helperText={
                  renameTarget.isReadOnly
                    ? '当前媒体为只读资料库，禁止修改磁盘视频文件名'
                    : !renameTarget.mediaFileId
                      ? '未定位到主视频文件记录，无法修改磁盘视频文件名'
                      : '保存时会校验同目录重名冲突'
                }
              />
              {renameError && <Alert severity="error">{renameError}</Alert>}
            </Stack>
          )}
        </DialogContent>
        <DialogActions>
          <Button disabled={renameSaving} onClick={() => setRenameTarget(null)}>取消</Button>
          <Button
            variant="contained"
            disabled={renameSaving || !renameTarget || renameTarget.isReadOnly || !renameTarget.mediaFileId || !renameFileStemDraft.trim()}
            onClick={() => void submitKeptRename()}
          >
            {renameSaving ? '保存中…' : '保存'}
          </Button>
        </DialogActions>
      </Dialog>
    </>
  )
}

function DuplicateColumnHeader() {
  return (
    <TableHead>
      <TableRow sx={{ bgcolor: 'action.hover' }}>
        <TableCell padding="checkbox" sx={{ width: 42 }}>选</TableCell>
        <TableCell sx={{ width: 124, fontWeight: 700 }}>同点画面</TableCell>
        <TableCell sx={{ width: 92, fontWeight: 700 }}>状态</TableCell>
        <TableCell sx={{ fontWeight: 700 }}>文件名 / 判定</TableCell>
        <TableCell sx={{ width: 130, fontWeight: 700, display: { xs: 'none', md: 'table-cell' } }}>体积 / 画质</TableCell>
        <TableCell sx={{ width: 120, fontWeight: 700, display: { xs: 'none', lg: 'table-cell' } }}>时长 / 入库</TableCell>
        <TableCell sx={{ width: 210, fontWeight: 700, display: { xs: 'none', md: 'table-cell' } }}>媒体库 / 路径</TableCell>
        <TableCell align="right" sx={{ width: 84, fontWeight: 700 }}>操作</TableCell>
      </TableRow>
    </TableHead>
  )
}

function FrameThumb({
  movieId,
  mediaFileId,
  title,
  frameSecond,
  durationSeconds,
  hasCover: _hasCover,
  visualTag,
  onClick,
}: {
  movieId: number
  mediaFileId?: number | null
  title: string
  frameSecond?: number | null
  durationSeconds?: number
  hasCover?: boolean
  visualTag?: 'same' | 'distinct' | null
  onClick: () => void
}) {
  const theme = useTheme()
  const [failed, setFailed] = useState(false)
  const displaySecond = typeof frameSecond === 'number' && frameSecond > 0
    ? frameSecond
    : durationSeconds && durationSeconds > 2
      ? Math.round(durationSeconds * 0.25)
      : null
  const src = mediaFileFrameUrl(movieId, mediaFileId, frameSecond ?? undefined, 'sm')

  return (
    <Tooltip title="点击并排对比画面">
      <Box
        onClick={onClick}
        sx={{
          position: 'relative',
          width: 108,
          height: 60,
          borderRadius: 1.25,
          overflow: 'hidden',
          bgcolor: 'action.hover',
          border: 1,
          borderColor: visualTag === 'same' ? 'error.main' : visualTag === 'distinct' ? 'success.main' : 'divider',
          cursor: 'pointer',
          display: 'grid',
          placeItems: 'center',
          flexShrink: 0,
        }}
      >
        {failed ? (
          <Typography variant="caption" color="text.disabled" sx={{ fontSize: '0.68rem' }}>暂无画面</Typography>
        ) : (
          <SmartImage src={src} alt={title} fit="cover" onError={() => setFailed(true)}/>
        )}
        {displaySecond !== null && (
          <Box sx={{ position: 'absolute', bottom: 2, right: 3, px: 0.45, borderRadius: 0.75, bgcolor: alpha(theme.palette.common.black, 0.72), color: theme.palette.common.white, fontSize: '0.64rem', fontWeight: 700, lineHeight: 1.35 }}>
            {formatDurationText(displaySecond)}
          </Box>
        )}
        {visualTag && (
          <Box sx={{ position: 'absolute', top: 2, left: 3, px: 0.45, borderRadius: 0.75, bgcolor: visualTag === 'same' ? 'error.main' : 'success.main', color: theme.palette.common.white, fontSize: '0.62rem', fontWeight: 700, lineHeight: 1.35 }}>
            {visualTag === 'same' ? '同图' : '异图'}
          </Box>
        )}
      </Box>
    </Tooltip>
  )
}

function RowStatusCell({
  isDelete,
  isRecommended,
  isDistinctClip = false,
  isReadOnly = false,
}: {
  isDelete: boolean
  isRecommended: boolean
  isDistinctClip?: boolean
  isReadOnly?: boolean
}) {
  return (
    <Stack spacing={0.35} sx={{ alignItems: 'flex-start' }}>
      {isDelete ? (
        <Chip size="small" color="error" label="待删" sx={{ height: 22, fontWeight: 700 }}/>
      ) : isRecommended ? (
        <Chip size="small" color="info" label="推荐保留" sx={{ height: 22, fontWeight: 700 }}/>
      ) : isDistinctClip ? (
        <Chip size="small" color="success" variant="outlined" label="独立片段" sx={{ height: 22 }}/>
      ) : (
        <Chip size="small" variant="outlined" label="保留" sx={{ height: 22 }}/>
      )}
      {isReadOnly && <Chip size="small" variant="outlined" label="只读库" sx={{ height: 18, fontSize: '0.68rem' }}/>}
    </Stack>
  )
}

function editionChipColor(part: string): 'success' | 'secondary' | 'info' | 'default' {
  if (part === '无码') return 'success'
  if (part === 'AI-破解') return 'secondary'
  if (part === '字幕') return 'info'
  return 'default'
}

function DuplicateDeleteDialog({ preview, busy, onClose, onExecute }: {
  preview?: DuplicateDeletePreview
  busy: boolean
  onClose: () => void
  onExecute: () => void
}) {
  const safe = preview?.safeDelete
  const canExecute = Boolean(preview?.canExecute && safe)
  const videoFiles = safe?.items.flatMap((item) => item.files.filter((file) => file.kind === 'Video')) ?? []
  const willDeleteVideoCount = videoFiles.filter((file) => file.willDelete).length
  const sharedVideoCount = videoFiles.filter((file) => !file.willDelete && file.status === 'Shared').length
  const dbOnlySharedMode = sharedVideoCount > 0 && willDeleteVideoCount === 0
  return (
    <Dialog open={Boolean(preview)} onClose={busy ? undefined : onClose} maxWidth="md" fullWidth>
      <DialogTitle>{dbOnlySharedMode ? '确认合并并清理多余重复记录' : '确认删除重复影片'}</DialogTitle>
      <DialogContent dividers>
        {preview && safe && (
          <Stack spacing={1.5}>
            <Alert severity={!preview.canExecute ? 'error' : dbOnlySharedMode ? 'info' : 'warning'}>
              {dbOnlySharedMode
                ? `同路径重复去重（${safe.movieCount} 条多余记录，${sharedVideoCount} 个共享视频路径）：不会删除物理视频文件，仅清理多余资料库记录，并将收藏、评分、标签和播放记录合并到每组保留影片。`
                : sharedVideoCount > 0
                  ? `将永久删除 ${willDeleteVideoCount} 个独立视频文件并清理 ${safe.movieCount} 条未保留影片记录；其中 ${sharedVideoCount} 个与保留影片共享路径的视频不会删除物理视频文件，仅清理多余资料库记录。`
                  : `将一次性删除 ${safe.movieCount} 部未保留影片及其视频文件。每组保留项不会删除，收藏、评分、标签和播放记录会按现有规则合并。此操作不可恢复。`}
            </Alert>
            {preview.blockers.map((blocker) => <Alert key={blocker} severity="error">{blocker}</Alert>)}
            <Typography variant="body2" color="text.secondary">
              {dbOnlySharedMode
                ? `已检查 ${preview.merges.length} 个重复组。磁盘原视频文件会完整保留；点击确认后在同一事务中合并用户数据并清理多余记录。`
                : `已检查 ${preview.merges.length} 个重复组。点击确认后会在任务中心一次性执行，不需要分批操作。`}
            </Typography>
          </Stack>
        )}
      </DialogContent>
      <DialogActions sx={{ flexWrap: 'wrap', gap: 1 }}>
        <Button onClick={onClose} disabled={busy}>取消</Button>
        <Button color={dbOnlySharedMode ? 'primary' : 'error'} variant="contained" disabled={!canExecute || busy} onClick={onExecute}>
          {dbOnlySharedMode ? '确认合并并清理多余记录' : '确认删除全部未保留影片'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function splitFileExtension(fileName: string): { stem: string; ext: string } {
  const dot = fileName.lastIndexOf('.')
  if (dot <= 0) return { stem: fileName, ext: '' }
  return { stem: fileName.slice(0, dot), ext: fileName.slice(dot) }
}

function multiGroupFileSignature(group: MultiFileDuplicateGroup): string {
  return group.files
    .map((f) => `${f.mediaFileId}:${f.fileSize}`)
    .sort()
    .join('|')
}

function computeClusterDeleteIdsFromVerify(group: MultiFileDuplicateGroup, verified: MultiFileVisualVerifyMovie): number[] {
  const fileIds = group.files.map((f) => f.mediaFileId)
  const parent = new Map<number, number>(fileIds.map((id) => [id, id]))
  const find = (x: number): number => {
    let cur = x
    while (parent.get(cur) !== cur) cur = parent.get(cur)!
    return cur
  }
  const union = (a: number, b: number) => {
    const ra = find(a)
    const rb = find(b)
    if (ra !== rb) parent.set(rb, ra)
  }
  for (const pair of verified.pairs) {
    if (pair.verdict === 'duplicate' && parent.has(pair.fileAId) && parent.has(pair.fileBId)) {
      union(pair.fileAId, pair.fileBId)
    }
  }
  const clusters = new Map<number, MultiFileDuplicateFile[]>()
  for (const file of group.files) {
    const root = find(file.mediaFileId)
    const list = clusters.get(root) ?? []
    list.push(file)
    clusters.set(root, list)
  }
  const toDelete: number[] = []
  for (const clusterFiles of clusters.values()) {
    if (clusterFiles.length < 2) continue
    const sorted = [...clusterFiles].sort((a, b) => {
      if (a.recommendedKeep !== b.recommendedKeep) return a.recommendedKeep ? -1 : 1
      const pa = a.resolutionWidth * a.resolutionHeight
      const pb = b.resolutionWidth * b.resolutionHeight
      if (pa !== pb) return pb - pa
      if (a.fileSize !== b.fileSize) return b.fileSize - a.fileSize
      if (a.isPrimary !== b.isPrimary) return a.isPrimary ? -1 : 1
      return a.mediaFileId - b.mediaFileId
    })
    for (let i = 1; i < sorted.length; i++) {
      if (!sorted[i].isReadOnlyLibrary) toDelete.push(sorted[i].mediaFileId)
    }
  }
  if (toDelete.length >= group.files.length) return toDelete.slice(0, group.files.length - 1)
  return toDelete
}

function computeSharedRuleFrameSecond(durations: Array<number | undefined>): number | null {
  const valid = durations.filter((d): d is number => typeof d === 'number' && Number.isFinite(d) && d > 2)
  if (valid.length === 0) return null
  const minDur = Math.min(...valid)
  return Math.max(0.5, Math.round(minDur * 0.25))
}

function resolveMultiFileVerifyMap(
  group: MultiFileDuplicateGroup,
  verify?: MultiFileVisualVerifyMovie,
): Map<number, { matchedSecond: number | null; tag: 'same' | 'distinct' | null }> {
  const map = new Map<number, { matchedSecond: number | null; tag: 'same' | 'distinct' | null }>()
  if (!verify) return map

  const fileById = new Map(group.files.map((f) => [f.mediaFileId, f]))
  const dupEdges = verify.pairs.filter((p) => p.verdict === 'duplicate' || p.verdict === 'partial_overlap')
  const adj = new Map<number, Array<{ to: number; fromSec?: number; toSec?: number }>>()
  for (const p of dupEdges) {
    if (!fileById.has(p.fileAId) || !fileById.has(p.fileBId)) continue
    const listA = adj.get(p.fileAId) ?? []
    listA.push({ to: p.fileBId, fromSec: p.matchedSecondA, toSec: p.matchedSecondB })
    adj.set(p.fileAId, listA)
    const listB = adj.get(p.fileBId) ?? []
    listB.push({ to: p.fileAId, fromSec: p.matchedSecondB, toSec: p.matchedSecondA })
    adj.set(p.fileBId, listB)
  }

  const visited = new Set<number>()
  const priorityFiles = [...group.files].sort((a, b) => {
    if (a.recommendedKeep !== b.recommendedKeep) return a.recommendedKeep ? -1 : 1
    if (a.isPrimary !== b.isPrimary) return a.isPrimary ? -1 : 1
    return a.mediaFileId - b.mediaFileId
  })

  for (const seed of priorityFiles) {
    const edges = adj.get(seed.mediaFileId)
    if (!edges || edges.length === 0 || visited.has(seed.mediaFileId)) continue
    const firstValid = edges.find((e) => typeof e.fromSec === 'number' && e.fromSec > 0)
    const rootSec = firstValid?.fromSec ?? (seed.durationSeconds > 2 ? Math.round(seed.durationSeconds * 0.25) : 0.5)
    const queue: number[] = [seed.mediaFileId]
    visited.add(seed.mediaFileId)
    map.set(seed.mediaFileId, { matchedSecond: Math.round(rootSec * 10) / 10, tag: 'same' })

    while (queue.length > 0) {
      const u = queue.shift()!
      const uSecAligned = map.get(u)?.matchedSecond ?? rootSec
      for (const edge of adj.get(u) ?? []) {
        if (visited.has(edge.to)) continue
        visited.add(edge.to)
        const durV = fileById.get(edge.to)?.durationSeconds ?? 0
        let targetV = edge.toSec ?? uSecAligned
        if (typeof edge.fromSec === 'number' && edge.fromSec > 0 && typeof edge.toSec === 'number' && edge.toSec > 0) {
          const shifted = uSecAligned + (edge.toSec - edge.fromSec)
          targetV = durV > 2
            ? (shifted >= 0.2 && shifted <= durV - 0.5 ? Math.max(0.5, Math.min(durV - 1.5, shifted)) : edge.toSec)
            : Math.max(0.5, shifted)
        }
        map.set(edge.to, { matchedSecond: Math.round(targetV * 10) / 10, tag: 'same' })
        queue.push(edge.to)
      }
    }
  }

  for (const file of group.files) {
    if (map.has(file.mediaFileId)) continue
    const distinctPair = verify.pairs.find((p) => (p.fileAId === file.mediaFileId || p.fileBId === file.mediaFileId) && p.verdict === 'distinct')
    map.set(file.mediaFileId, { matchedSecond: null, tag: distinctPair ? 'distinct' : null })
  }
  return map
}

function duplicateReasonLabel(rule: DuplicateGroup['rule']) {
  if (rule === 'code') return '编号重复'
  if (rule === 'path') return '文件重复'
  if (rule === 'hash') return 'Hash 重复'
  return '数据库重复'
}
function groupKey(group: DuplicateGroup) { return `${group.rule}:${group.key}` }
function filterDuplicateGroups(groups: DuplicateGroup[], search: string) {
  const query = search.trim().toLowerCase()
  if (!query) return groups
  return groups.map((group) => ({
    ...group,
    items: group.items.filter((item) => `${group.key} ${item.code} ${item.title} ${item.fileName} ${item.filePath}`.toLowerCase().includes(query)),
  })).filter((group) => group.key.toLowerCase().includes(query) || group.items.length > 0)
}
function filterVisualDuplicateGroups(groups: VisualDuplicateGroup[], search: string) {
  const query = search.trim().toLowerCase()
  if (!query) return groups
  return groups.map((group) => ({
    ...group,
    items: group.items.filter((item) => `${group.groupKey} ${item.code} ${item.title} ${item.fileName} ${item.filePath}`.toLowerCase().includes(query)),
  })).filter((group) => group.groupKey.toLowerCase().includes(query) || group.items.length > 0)
}
function filterMultiFileGroups(groups: MultiFileDuplicateGroup[], search: string) {
  const query = search.trim().toLowerCase()
  if (!query) return groups
  return groups.filter((group) => {
    if (`${group.code} ${group.title} ${group.bucketLabel}`.toLowerCase().includes(query)) return true
    return group.files.some((file) => `${file.fileName} ${file.filePath} ${file.edition} ${file.libraryName}`.toLowerCase().includes(query))
  })
}

function resolutionText(width: number, height: number) { return width > 0 && height > 0 ? `${width}x${height}` : '未知' }
function ratingText(item: DuplicateMovie) { return item.userRatingSet ? `${item.userRating.toFixed(1)} / 5` : '未评分' }
function formatBitrate(kbps: number) {
  if (!kbps || kbps <= 0) return '未知'
  return kbps >= 1000 ? `${(kbps / 1000).toFixed(2)} Mbps` : `${Math.round(kbps)} kbps`
}
function formatDurationText(seconds: number) {
  if (!seconds || !Number.isFinite(seconds) || seconds <= 0) return '未知'
  const total = Math.round(seconds)
  const hrs = Math.floor(total / 3600)
  const mins = Math.floor((total % 3600) / 60)
  const secs = total % 60
  if (hrs > 0) return `${hrs}:${String(mins).padStart(2, '0')}:${String(secs).padStart(2, '0')}`
  return `${String(mins).padStart(2, '0')}:${String(secs).padStart(2, '0')}`
}
function formatDateShort(raw?: string) {
  if (!raw) return '未知时间'
  const parsed = Date.parse(raw)
  if (!Number.isFinite(parsed)) return raw
  return new Date(parsed).toLocaleDateString()
}
