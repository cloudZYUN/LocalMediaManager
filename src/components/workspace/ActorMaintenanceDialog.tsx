import AutoFixHighRoundedIcon from '@mui/icons-material/AutoFixHighRounded'
import CheckCircleRoundedIcon from '@mui/icons-material/CheckCircleRounded'
import ExpandLessRoundedIcon from '@mui/icons-material/ExpandLessRounded'
import ExpandMoreRoundedIcon from '@mui/icons-material/ExpandMoreRounded'
import HandymanRoundedIcon from '@mui/icons-material/HandymanRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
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
  Paper,
  Stack,
  Tab,
  Tabs,
  TextField,
  ToggleButton,
  ToggleButtonGroup,
  Typography,
} from '@mui/material'
import { useCallback, useEffect, useRef, useState } from 'react'
import { useNavigate } from 'react-router'
import { ActorDuplicatesPanel } from '@/components/workspace/ActorDuplicatesDialog'
import { bridge } from '@/services/bridge'
import type {
  ActorDuplicateGroup,
  ActorMovieRecalibrationLatestState,
  ActorMovieRecalibrationPreview,
  ActorProfilePollutionPreview,
  ActorRepairPreview,
  EmptyActorCleanPreview,
  MisclassifiedCustomActorPreview,
  MislinkedActorMoviesPreview,
} from '@/types/media'

export type ActorMaintenanceTab = 'overview' | 'duplicates' | 'empty' | 'pollution' | 'mislinked' | 'misclassified'

const readable = (value: string) => value && !value.includes('\uFFFD') ? value : '名称待修复'
const mislinkPairKey = (actorId: number, movieId: number) => `${actorId}:${movieId}`

export interface ActorMaintenanceDialogProps {
  open: boolean
  initialTab?: ActorMaintenanceTab
  initialTotalActors?: number
  onClose: () => void
  onChanged: (remainingRuleDuplicates?: number) => void
  onNotice: (message: string, severity?: 'success' | 'info' | 'warning' | 'error') => void
}

export function ActorMaintenanceDialog({
  open,
  initialTab = 'overview',
  initialTotalActors = 0,
  onClose,
  onChanged,
  onNotice,
}: ActorMaintenanceDialogProps) {
  const navigate = useNavigate()
  const [tab, setTab] = useState<ActorMaintenanceTab>(initialTab)
  const [mutationEpoch, setMutationEpoch] = useState(0)
  const [dupBusy, setDupBusy] = useState(false)

  // Tab 0: One-click health overview (zero-ambiguity deterministic auto-repair)
  const [overviewLoading, setOverviewLoading] = useState(false)
  const [overviewBusy, setOverviewBusy] = useState(false)
  const [overviewStep, setOverviewStep] = useState('')
  const [overviewError, setOverviewError] = useState('')
  const [overviewDoneMessage, setOverviewDoneMessage] = useState('')
  const [overviewHighDupGroups, setOverviewHighDupGroups] = useState<ActorDuplicateGroup[]>([])
  const [overviewSafeEmpty, setOverviewSafeEmpty] = useState<EmptyActorCleanPreview | null>(null)
  const overviewSeqRef = useRef(0)
  const overviewLoadedEpochRef = useRef(-1)
  const [emptyShowAdvancedProtections, setEmptyShowAdvancedProtections] = useState(false)

  // Tab 2: Empty / abnormal actors
  const [emptyPreview, setEmptyPreview] = useState<EmptyActorCleanPreview | null>(null)
  const [emptyLoading, setEmptyLoading] = useState(false)
  const [emptyBusy, setEmptyBusy] = useState(false)
  const [emptyIncludeCustom, setEmptyIncludeCustom] = useState(false)
  const [emptyIncludeUserEdited, setEmptyIncludeUserEdited] = useState(false)
  const [emptyIncludeFavorites, setEmptyIncludeFavorites] = useState(false)
  const [emptyIncludeMaleActors, setEmptyIncludeMaleActors] = useState(false)
  const [emptyIncludeDirtyNames, setEmptyIncludeDirtyNames] = useState(false)
  const [emptyIncludeAmateurNames, setEmptyIncludeAmateurNames] = useState(false)
  const [emptyIncludeShortKanaBuckets, setEmptyIncludeShortKanaBuckets] = useState(false)
  const [emptyExcludedIds, setEmptyExcludedIds] = useState<number[]>([])
  const [emptyFilter, setEmptyFilter] = useState('')
  const [emptyError, setEmptyError] = useState('')
  const emptySeqRef = useRef(0)
  const emptyLoadedEpochRef = useRef(-1)

  // ActorID=0 relation repair inline check
  const [relationRepair, setRelationRepair] = useState<ActorRepairPreview | null>(null)
  const [relationRepairBusy, setRelationRepairBusy] = useState(false)

  // Tab 3: Profile pollution repair
  const [pollutionPreview, setPollutionPreview] = useState<ActorProfilePollutionPreview | null>(null)
  const [pollutionLoading, setPollutionLoading] = useState(false)
  const [pollutionBusy, setPollutionBusy] = useState(false)
  const [pollutionClearAutoAvatars, setPollutionClearAutoAvatars] = useState(true)
  const [pollutionExcludedIds, setPollutionExcludedIds] = useState<number[]>([])
  const [pollutionFilter, setPollutionFilter] = useState('')
  const [pollutionError, setPollutionError] = useState('')
  const pollutionSeqRef = useRef(0)
  const pollutionLoadedEpochRef = useRef(-1)

  // Tab 4: Mislinked movies — sub-mode A (recalibrate Standard coded movies) & sub-mode B (unlink uncoded/Western)
  const [tab4Mode, setTab4Mode] = useState<'recalibrate' | 'uncoded'>('recalibrate')
  const [recalPreview, setRecalPreview] = useState<ActorMovieRecalibrationPreview | null>(null)
  const [recalLatest, setRecalLatest] = useState<ActorMovieRecalibrationLatestState | null>(null)
  const [recalLoading, setRecalLoading] = useState(false)
  const [recalStarting, setRecalStarting] = useState(false)
  const [recalCancelling, setRecalCancelling] = useState(false)
  const [recalExcludedActorIds, setRecalExcludedActorIds] = useState<number[]>([])
  const [recalFilter, setRecalFilter] = useState('')
  const [recalError, setRecalError] = useState('')
  const recalSeqRef = useRef(0)
  const recalLoadedEpochRef = useRef(-1)
  const recalWasRunningRef = useRef(false)

  const [mislinkedPreview, setMislinkedPreview] = useState<MislinkedActorMoviesPreview | null>(null)
  const [mislinkedLoading, setMislinkedLoading] = useState(false)
  const [mislinkedBusy, setMislinkedBusy] = useState(false)
  const [mislinkedExcludedKeys, setMislinkedExcludedKeys] = useState<string[]>([])
  const [mislinkedFilter, setMislinkedFilter] = useState('')
  const [mislinkedError, setMislinkedError] = useState('')
  const mislinkedSeqRef = useRef(0)
  const mislinkedLoadedEpochRef = useRef(-1)

  // Tab 5: Misclassified custom actors (Standard-library actresses marked Source='User')
  const [misclassifiedPreview, setMisclassifiedPreview] = useState<MisclassifiedCustomActorPreview | null>(null)
  const [misclassifiedLoading, setMisclassifiedLoading] = useState(false)
  const [misclassifiedBusy, setMisclassifiedBusy] = useState(false)
  const [misclassifiedExcludedIds, setMisclassifiedExcludedIds] = useState<number[]>([])
  const [misclassifiedFilter, setMisclassifiedFilter] = useState('')
  const [misclassifiedError, setMisclassifiedError] = useState('')
  const misclassifiedSeqRef = useRef(0)
  const misclassifiedLoadedEpochRef = useRef(-1)

  const anyBusy = overviewBusy || dupBusy || emptyBusy || pollutionBusy || mislinkedBusy || misclassifiedBusy || relationRepairBusy || recalStarting

  const bumpMutation = useCallback((remainingRuleDuplicates?: number) => {
    setMutationEpoch(e => e + 1)
    onChanged(remainingRuleDuplicates)
  }, [onChanged])

  const loadOverview = useCallback(() => {
    const seq = ++overviewSeqRef.current
    setOverviewLoading(true)
    setOverviewError('')
    Promise.all([
      bridge.actorDuplicates(),
      bridge.previewActorProfilePollution(),
      bridge.previewMislinkedActorMovies(),
      bridge.previewMisclassifiedCustomActors(),
      bridge.previewEmptyActorsClean(false, false, false, false, true, true, false),
      bridge.previewActorMovieRecalibration(),
      bridge.getLatestActorMovieRecalibration(),
    ])
      .then(([dups, pollution, mislinked, misclassified, safeEmpty, recal, recalState]) => {
        if (seq !== overviewSeqRef.current) return
        setOverviewHighDupGroups(dups.filter(g => g.highConfidence))
        setPollutionPreview(pollution)
        setPollutionExcludedIds([])
        pollutionLoadedEpochRef.current = mutationEpoch
        setMislinkedPreview(mislinked)
        setMislinkedExcludedKeys([])
        mislinkedLoadedEpochRef.current = mutationEpoch
        setMisclassifiedPreview(misclassified)
        setMisclassifiedExcludedIds([])
        misclassifiedLoadedEpochRef.current = mutationEpoch
        setOverviewSafeEmpty(safeEmpty)
        setRecalPreview(recal)
        setRecalLatest(recalState)
        setRecalExcludedActorIds([])
        recalLoadedEpochRef.current = mutationEpoch
        recalWasRunningRef.current = Boolean(recalState.activeTask)
      })
      .catch((reason: Error) => {
        if (seq === overviewSeqRef.current) setOverviewError(reason.message)
      })
      .finally(() => {
        if (seq === overviewSeqRef.current) setOverviewLoading(false)
      })
  }, [mutationEpoch])

  const loadEmptyPreview = useCallback((
    includeCustom: boolean,
    includeUserEdited: boolean,
    includeFavorites: boolean,
    includeMaleActors: boolean,
    includeDirtyNames: boolean,
    includeAmateurNames: boolean,
    includeShortKanaBuckets: boolean,
  ) => {
    const seq = ++emptySeqRef.current
    setEmptyLoading(true)
    setEmptyError('')
    bridge.previewEmptyActorsClean(includeCustom, includeUserEdited, includeFavorites, includeMaleActors, includeDirtyNames, includeAmateurNames, includeShortKanaBuckets)
      .then((preview) => {
        if (seq !== emptySeqRef.current) return
        setEmptyPreview(preview)
        setEmptyExcludedIds([])
      })
      .catch((reason: Error) => {
        if (seq === emptySeqRef.current) setEmptyError(reason.message)
      })
      .finally(() => {
        if (seq === emptySeqRef.current) setEmptyLoading(false)
      })
  }, [])

  const loadPollutionPreview = useCallback(() => {
    const seq = ++pollutionSeqRef.current
    setPollutionLoading(true)
    setPollutionError('')
    bridge.previewActorProfilePollution()
      .then((preview) => {
        if (seq !== pollutionSeqRef.current) return
        setPollutionPreview(preview)
        setPollutionExcludedIds([])
      })
      .catch((reason: Error) => {
        if (seq === pollutionSeqRef.current) setPollutionError(reason.message)
      })
      .finally(() => {
        if (seq === pollutionSeqRef.current) setPollutionLoading(false)
      })
  }, [])

  const loadRecalibrationState = useCallback(() => {
    const seq = ++recalSeqRef.current
    setRecalLoading(true)
    setRecalError('')
    Promise.all([
      bridge.previewActorMovieRecalibration(),
      bridge.getLatestActorMovieRecalibration(),
    ])
      .then(([preview, latest]) => {
        if (seq !== recalSeqRef.current) return
        setRecalPreview(preview)
        setRecalLatest(latest)
        setRecalExcludedActorIds([])
        recalWasRunningRef.current = Boolean(latest.activeTask)
      })
      .catch((reason: Error) => {
        if (seq === recalSeqRef.current) setRecalError(reason.message)
      })
      .finally(() => {
        if (seq === recalSeqRef.current) setRecalLoading(false)
      })
  }, [])

  const loadMislinkedPreview = useCallback(() => {
    const seq = ++mislinkedSeqRef.current
    setMislinkedLoading(true)
    setMislinkedError('')
    bridge.previewMislinkedActorMovies()
      .then((preview) => {
        if (seq !== mislinkedSeqRef.current) return
        setMislinkedPreview(preview)
        setMislinkedExcludedKeys([])
      })
      .catch((reason: Error) => {
        if (seq === mislinkedSeqRef.current) setMislinkedError(reason.message)
      })
      .finally(() => {
        if (seq === mislinkedSeqRef.current) setMislinkedLoading(false)
      })
  }, [])

  const loadMisclassifiedPreview = useCallback(() => {
    const seq = ++misclassifiedSeqRef.current
    setMisclassifiedLoading(true)
    setMisclassifiedError('')
    bridge.previewMisclassifiedCustomActors()
      .then((preview) => {
        if (seq !== misclassifiedSeqRef.current) return
        setMisclassifiedPreview(preview)
        setMisclassifiedExcludedIds([])
      })
      .catch((reason: Error) => {
        if (seq === misclassifiedSeqRef.current) setMisclassifiedError(reason.message)
      })
      .finally(() => {
        if (seq === misclassifiedSeqRef.current) setMisclassifiedLoading(false)
      })
  }, [])

  // Reset per-open transient state
  useEffect(() => {
    if (!open) {
      overviewLoadedEpochRef.current = -1
      emptyLoadedEpochRef.current = -1
      pollutionLoadedEpochRef.current = -1
      mislinkedLoadedEpochRef.current = -1
      recalLoadedEpochRef.current = -1
      misclassifiedLoadedEpochRef.current = -1
      recalWasRunningRef.current = false
      return
    }
    setTab(initialTab)
    setTab4Mode('recalibrate')
    setOverviewError('')
    setOverviewDoneMessage('')
    setOverviewStep('')
    setEmptyShowAdvancedProtections(false)
    setEmptyIncludeCustom(false)
    setEmptyIncludeUserEdited(false)
    setEmptyIncludeFavorites(false)
    setEmptyIncludeMaleActors(false)
    setEmptyIncludeDirtyNames(false)
    setEmptyIncludeAmateurNames(false)
    setEmptyIncludeShortKanaBuckets(false)
    setEmptyFilter('')
    setEmptyError('')
    setRelationRepair(null)
    setPollutionClearAutoAvatars(true)
    setPollutionFilter('')
    setPollutionError('')
    setRecalFilter('')
    setRecalError('')
    setMislinkedFilter('')
    setMislinkedError('')
    setMisclassifiedFilter('')
    setMisclassifiedError('')
  }, [initialTab, open])

  // Lazy-load / refresh active tab whenever opened or invalidated by another tab's mutation
  useEffect(() => {
    if (!open) return
    if (tab === 'overview' && overviewLoadedEpochRef.current !== mutationEpoch) {
      overviewLoadedEpochRef.current = mutationEpoch
      loadOverview()
    } else if (tab === 'empty' && emptyLoadedEpochRef.current !== mutationEpoch) {
      emptyLoadedEpochRef.current = mutationEpoch
      loadEmptyPreview(emptyIncludeCustom, emptyIncludeUserEdited, emptyIncludeFavorites, emptyIncludeMaleActors, emptyIncludeDirtyNames, emptyIncludeAmateurNames, emptyIncludeShortKanaBuckets)
    } else if (tab === 'pollution' && pollutionLoadedEpochRef.current !== mutationEpoch) {
      pollutionLoadedEpochRef.current = mutationEpoch
      loadPollutionPreview()
    } else if (tab === 'mislinked') {
      if (recalLoadedEpochRef.current !== mutationEpoch) {
        recalLoadedEpochRef.current = mutationEpoch
        loadRecalibrationState()
      }
      if (mislinkedLoadedEpochRef.current !== mutationEpoch) {
        mislinkedLoadedEpochRef.current = mutationEpoch
        loadMislinkedPreview()
      }
    } else if (tab === 'misclassified' && misclassifiedLoadedEpochRef.current !== mutationEpoch) {
      misclassifiedLoadedEpochRef.current = mutationEpoch
      loadMisclassifiedPreview()
    }
  }, [
    emptyIncludeAmateurNames,
    emptyIncludeCustom,
    emptyIncludeDirtyNames,
    emptyIncludeFavorites,
    emptyIncludeMaleActors,
    emptyIncludeShortKanaBuckets,
    emptyIncludeUserEdited,
    loadEmptyPreview,
    loadMisclassifiedPreview,
    loadMislinkedPreview,
    loadOverview,
    loadPollutionPreview,
    loadRecalibrationState,
    mutationEpoch,
    open,
    tab,
  ])

  // Poll active recalibration task while dialog overview or Tab 4 is open
  const recalActiveTaskId = recalLatest?.activeTask?.id ?? null
  useEffect(() => {
    if (!open || (tab !== 'mislinked' && tab !== 'overview') || !recalActiveTaskId) return
    let stopped = false
    let timer: number | undefined
    const controller = new AbortController()
    const poll = async () => {
      try {
        const latest = await bridge.getLatestActorMovieRecalibration(controller.signal)
        if (stopped) return
        setRecalLatest(latest)
        if (!latest.activeTask) {
          if (recalWasRunningRef.current) {
            recalWasRunningRef.current = false
            const doneMsg = latest.latestFinishedTask?.summary || '按番号校正关联影片已完成。'
            onNotice(doneMsg, latest.latestFinishedTask?.status === 'Failed' ? 'error' : 'success')
            bumpMutation()
          }
          return
        }
      } catch {
        // Keep polling while running.
      }
      if (!stopped) timer = window.setTimeout(() => { void poll() }, 1500)
    }
    timer = window.setTimeout(() => { void poll() }, 1200)
    return () => {
      stopped = true
      controller.abort()
      if (timer !== undefined) window.clearTimeout(timer)
    }
  }, [bumpMutation, onNotice, open, recalActiveTaskId, tab])

  const confirmEmptyClean = () => {
    if (!emptyPreview || emptyBusy) return
    const excludedSet = new Set(emptyExcludedIds)
    const remainingCount = Math.max(0, emptyPreview.eligibleCount - emptyExcludedIds.length)
    if (remainingCount === 0) return
    setEmptyBusy(true)
    setEmptyError('')
    const useAllMatching = emptyPreview.truncated
    bridge.cleanEmptyActors(
      useAllMatching
        ? {
            confirmationToken: emptyPreview.confirmationToken,
            includeCustom: emptyIncludeCustom,
            includeUserEdited: emptyIncludeUserEdited,
            includeFavorites: emptyIncludeFavorites,
            includeMaleActors: emptyIncludeMaleActors,
            includeDirtyNames: emptyIncludeDirtyNames,
            includeAmateurNames: emptyIncludeAmateurNames,
            includeShortKanaBuckets: emptyIncludeShortKanaBuckets,
            allMatching: true,
            excludedIds: emptyExcludedIds,
          }
        : {
            confirmationToken: emptyPreview.confirmationToken,
            includeCustom: emptyIncludeCustom,
            includeUserEdited: emptyIncludeUserEdited,
            includeFavorites: emptyIncludeFavorites,
            includeMaleActors: emptyIncludeMaleActors,
            includeDirtyNames: emptyIncludeDirtyNames,
            includeAmateurNames: emptyIncludeAmateurNames,
            includeShortKanaBuckets: emptyIncludeShortKanaBuckets,
            actorIds: emptyPreview.items.filter(item => !excludedSet.has(item.id)).map(item => item.id),
          },
    )
      .then((res) => {
        onNotice(res.message, 'success')
        bumpMutation()
      })
      .catch((reason: Error) => setEmptyError(reason.message))
      .finally(() => setEmptyBusy(false))
  }

  const checkActorIdZeroRelation = () => {
    if (relationRepairBusy) return
    setRelationRepairBusy(true)
    setEmptyError('')
    bridge.previewActorRepair()
      .then((preview) => {
        if (preview.affectedRelations === 0) {
          setRelationRepair(null)
          onNotice('没有发现 ActorID=0 异常影片关系。', 'info')
        } else {
          setRelationRepair(preview)
        }
      })
      .catch((reason: Error) => setEmptyError(reason.message))
      .finally(() => setRelationRepairBusy(false))
  }

  const confirmRelationRepair = () => {
    if (!relationRepair || relationRepairBusy) return
    setRelationRepairBusy(true)
    setEmptyError('')
    bridge.applyActorRepair(relationRepair.confirmationToken)
      .then((res) => {
        setRelationRepair(null)
        onNotice(res.message, 'success')
        bumpMutation()
      })
      .catch((reason: Error) => setEmptyError(reason.message))
      .finally(() => setRelationRepairBusy(false))
  }

  const confirmPollutionRepair = () => {
    if (!pollutionPreview || pollutionBusy) return
    const excludedSet = new Set(pollutionExcludedIds)
    const remainingCount = Math.max(0, pollutionPreview.totalAffected - pollutionExcludedIds.length)
    if (remainingCount === 0) return
    setPollutionBusy(true)
    setPollutionError('')
    const useAllMatching = pollutionPreview.truncated
    bridge.repairActorProfilePollution(
      useAllMatching
        ? {
            confirmationToken: pollutionPreview.confirmationToken,
            allMatching: true,
            excludedIds: pollutionExcludedIds,
            clearAutoAvatars: pollutionClearAutoAvatars,
          }
        : {
            confirmationToken: pollutionPreview.confirmationToken,
            actorIds: pollutionPreview.items.filter(item => !excludedSet.has(item.id)).map(item => item.id),
            clearAutoAvatars: pollutionClearAutoAvatars,
          },
    )
      .then((res) => {
        onNotice(res.message, res.repairedCount > 0 ? 'success' : 'info')
        bumpMutation()
      })
      .catch((reason: Error) => setPollutionError(reason.message))
      .finally(() => setPollutionBusy(false))
  }

  const confirmMislinkedUnlink = () => {
    if (!mislinkedPreview || mislinkedBusy) return
    const excludedSet = new Set(mislinkedExcludedKeys)
    const remainingCount = Math.max(0, mislinkedPreview.totalAffected - mislinkedExcludedKeys.length)
    if (remainingCount === 0) return
    setMislinkedBusy(true)
    setMislinkedError('')
    const useAllMatching = mislinkedPreview.truncated
    bridge.unlinkMislinkedActorMovies(
      useAllMatching
        ? {
            confirmationToken: mislinkedPreview.confirmationToken,
            allMatching: true,
            excludedPairs: mislinkedPreview.items
              .filter(item => excludedSet.has(mislinkPairKey(item.actorId, item.movieId)))
              .map(item => ({ actorId: item.actorId, movieId: item.movieId })),
          }
        : {
            confirmationToken: mislinkedPreview.confirmationToken,
            pairs: mislinkedPreview.items
              .filter(item => !excludedSet.has(mislinkPairKey(item.actorId, item.movieId)))
              .map(item => ({ actorId: item.actorId, movieId: item.movieId })),
          },
    )
      .then((res) => {
        onNotice(res.message, res.unlinkedCount > 0 ? 'success' : 'info')
        bumpMutation()
      })
      .catch((reason: Error) => setMislinkedError(reason.message))
      .finally(() => setMislinkedBusy(false))
  }

  const confirmDemoteMisclassified = () => {
    if (!misclassifiedPreview || misclassifiedBusy) return
    const excludedSet = new Set(misclassifiedExcludedIds)
    const targetIds = misclassifiedPreview.items.filter(item => !excludedSet.has(item.id)).map(item => item.id)
    if (targetIds.length === 0) return
    setMisclassifiedBusy(true)
    setMisclassifiedError('')
    bridge.demoteActorsToStandard(targetIds)
      .then((res) => {
        onNotice(res.message, res.demotedCount > 0 ? 'success' : 'info')
        bumpMutation()
      })
      .catch((reason: Error) => setMisclassifiedError(reason.message))
      .finally(() => setMisclassifiedBusy(false))
  }

  const runOneClickSafeFixes = async () => {
    if (overviewBusy || overviewLoading) return
    setOverviewBusy(true)
    setOverviewError('')
    setOverviewDoneMessage('')
    const summaryParts: string[] = []
    let totalProcessed = 0
    try {
      // 1. Merge ONLY 100% deterministic high-confidence duplicate groups (never touch low-confidence guesses)
      if (overviewHighDupGroups.length > 0) {
        let mergedGroups = 0
        for (let i = 0; i < overviewHighDupGroups.length; i++) {
          const group = overviewHighDupGroups[i]
          setOverviewStep(`合并高置信重复演员 (${i + 1}/${overviewHighDupGroups.length})：${group.suggestedTargetName}…`)
          const ids = group.actors.map(a => a.id)
          if (ids.length >= 2) {
            await bridge.mergeActors(ids, group.suggestedTargetName)
            mergedGroups++
          }
        }
        if (mergedGroups > 0) {
          totalProcessed += mergedGroups
          summaryParts.push(`合并 ${mergedGroups} 组高置信重复`)
        }
      }

      // 2. Repair deterministic polluted profiles (ultra-short foreign bios, >=35 alias explosions, wiki CSS, 0001 dates)
      setOverviewStep('修复确定性异常资料与维基乱码…')
      const freshPollution = await bridge.previewActorProfilePollution()
      if (freshPollution.totalAffected > 0) {
        const res = await bridge.repairActorProfilePollution({
          confirmationToken: freshPollution.confirmationToken,
          allMatching: true,
          excludedIds: [],
          clearAutoAvatars: true,
        })
        if (res.repairedCount > 0) {
          totalProcessed += res.repairedCount
          summaryParts.push(`修复 ${res.repairedCount} 位异常资料`)
        }
      }

      // 3. Unlink ironclad cross-library Western uncoded mislinks
      setOverviewStep('解除高确定性欧美跨库误关联…')
      const freshMislinked = await bridge.previewMislinkedActorMovies()
      if (freshMislinked.totalAffected > 0) {
        const res = await bridge.unlinkMislinkedActorMovies({
          confirmationToken: freshMislinked.confirmationToken,
          allMatching: true,
          excludedPairs: [],
        })
        if (res.unlinkedCount > 0) {
          totalProcessed += res.unlinkedCount
          summaryParts.push(`解除 ${res.unlinkedCount} 条跨库误关联`)
        }
      }

      // 4. Demote standard-library actresses misclassified as custom (User)
      setOverviewStep('还原误入自定义的标准库演员…')
      const freshMisclassified = await bridge.previewMisclassifiedCustomActors()
      if (freshMisclassified.totalAffected > 0) {
        const res = await bridge.demoteActorsToStandard(freshMisclassified.items.map(i => i.id))
        if (res.demotedCount > 0) {
          totalProcessed += res.demotedCount
          summaryParts.push(`还原 ${res.demotedCount} 位误入自定义`)
        }
      }

      // 5. Clean strictly safe junk actors (0-movie system actors + dirty UI strings + avatarless amateur personas;
      //    strictly preserves custom, user-edited, favorites, male actors, and short-kana buckets unless manually opted in)
      setOverviewStep('清理空演员、网页脏词与素人假演员…')
      const freshEmpty = await bridge.previewEmptyActorsClean(false, false, false, false, true, true, false)
      if (freshEmpty.eligibleCount > 0) {
        const res = await bridge.cleanEmptyActors({
          confirmationToken: freshEmpty.confirmationToken,
          includeCustom: false,
          includeUserEdited: false,
          includeFavorites: false,
          includeMaleActors: false,
          includeDirtyNames: true,
          includeAmateurNames: true,
          includeShortKanaBuckets: false,
          allMatching: true,
          excludedIds: [],
        })
        if (res.deletedCount > 0) {
          totalProcessed += res.deletedCount
          summaryParts.push(`清理 ${res.deletedCount} 位废卡演员`)
        }
      }

      const doneMsg = summaryParts.length > 0
        ? `一键安全修复完成：${summaryParts.join('、')}（未触碰任何磁盘影片与受保护演员）。`
        : '当前演员库未发现需要立即修复的确定性异常。'
      setOverviewDoneMessage(doneMsg)
      onNotice(doneMsg, summaryParts.length > 0 ? 'success' : 'info')
      void bridge.recordActorMaintenanceTask({
        summary: doneMsg,
        processedCount: totalProcessed,
        highConfidenceDuplicateGroups: 0,
        pollutedProfileCount: 0,
        mislinkedMovieCount: 0,
        misclassifiedCustomCount: 0,
        safeEmptyWasteCount: 0,
      }).catch(() => undefined)
      bumpMutation()
    } catch (reason) {
      setOverviewError((reason as Error).message || '一键安全修复中断，请重试。')
      bumpMutation()
    } finally {
      setOverviewStep('')
      setOverviewBusy(false)
    }
  }

  const startAllSuspectRecalibration = () => {
    if (!recalPreview || recalStarting || recalPreview.suspectActorCount === 0) return
    setRecalStarting(true)
    setOverviewError('')
    setRecalError('')
    bridge.startActorMovieRecalibration(undefined, true)
      .then((res) => {
        recalWasRunningRef.current = true
        setRecalLatest(prev => ({
          activeTask: {
            id: res.id,
            status: res.status,
            progressCurrent: res.progressCurrent,
            progressTotal: res.progressTotal,
            summary: res.summary,
            errorMessage: res.errorMessage,
          },
          latestCompletedAt: prev?.latestCompletedAt,
          result: prev?.result,
          latestFinishedTask: prev?.latestFinishedTask,
        }))
        onNotice(res.summary || '已启动按番号后台校正任务。', 'info')
      })
      .catch((reason: Error) => {
        setOverviewError(reason.message)
        setRecalError(reason.message)
      })
      .finally(() => setRecalStarting(false))
  }

  const startRecalibration = () => {
    if (!recalPreview || recalStarting) return
    const excludedSet = new Set(recalExcludedActorIds)
    const selectedActorIds = recalPreview.candidates
      .filter(item => !excludedSet.has(item.actorId))
      .map(item => item.actorId)
    if (selectedActorIds.length === 0) return
    setRecalStarting(true)
    setRecalError('')
    bridge.startActorMovieRecalibration(selectedActorIds, false)
      .then((res) => {
        recalWasRunningRef.current = true
        setRecalLatest(prev => ({
          activeTask: {
            id: res.id,
            status: res.status,
            progressCurrent: res.progressCurrent,
            progressTotal: res.progressTotal,
            summary: res.summary,
            errorMessage: res.errorMessage,
          },
          latestCompletedAt: prev?.latestCompletedAt,
          result: prev?.result,
          latestFinishedTask: prev?.latestFinishedTask,
        }))
        onNotice(res.summary || '已提交按番号校正演员关联任务，正在后台核对。', 'info')
      })
      .catch((reason: Error) => setRecalError(reason.message))
      .finally(() => setRecalStarting(false))
  }

  const cancelRecalibration = () => {
    const taskId = recalLatest?.activeTask?.id
    if (!taskId || recalCancelling) return
    setRecalCancelling(true)
    bridge.cancelTask(taskId)
      .then(() => {
        onNotice('已请求取消按番号校正任务。', 'warning')
        loadRecalibrationState()
      })
      .catch((reason: Error) => setRecalError(reason.message))
      .finally(() => setRecalCancelling(false))
  }

  const openActorDetail = (actorId: number) => {
    if (anyBusy) return
    onClose()
    navigate(`/actors/${actorId}`)
  }

  const overviewDeterministicTotal = overviewHighDupGroups.length
    + (pollutionPreview?.totalAffected ?? 0)
    + (mislinkedPreview?.totalAffected ?? 0)
    + (misclassifiedPreview?.totalAffected ?? 0)
    + (overviewSafeEmpty?.eligibleCount ?? 0)

  const emptySelectedCount = emptyPreview ? Math.max(0, emptyPreview.eligibleCount - emptyExcludedIds.length) : 0
  const pollutionSelectedCount = pollutionPreview ? Math.max(0, pollutionPreview.totalAffected - pollutionExcludedIds.length) : 0
  const recalSelectedCount = recalPreview ? recalPreview.candidates.filter(c => !recalExcludedActorIds.includes(c.actorId)).length : 0
  const mislinkedSelectedCount = mislinkedPreview ? Math.max(0, mislinkedPreview.totalAffected - mislinkedExcludedKeys.length) : 0
  const misclassifiedSelectedCount = misclassifiedPreview
    ? misclassifiedPreview.items.filter(item => !misclassifiedExcludedIds.includes(item.id)).length
    : 0

  return (
    <Dialog
      open={open}
      onClose={() => {
        if (!anyBusy) onClose()
      }}
      fullWidth
      maxWidth="md"
    >
      <DialogTitle sx={{ pb: 0 }}>
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', mb: 1 }}>
          <HandymanRoundedIcon color="primary"/>
          <Typography variant="h6" sx={{ fontWeight: 800 }}>演员整理与修复</Typography>
          <Typography variant="caption" color="text.secondary">
            所有操作均先预览后确认，绝不删除任何磁盘影片文件
          </Typography>
        </Stack>
        <Tabs
          value={tab}
          onChange={(_, next) => { if (!anyBusy) setTab(next as ActorMaintenanceTab) }}
          variant="scrollable"
          scrollButtons="auto"
          sx={{ minHeight: 40, borderBottom: 1, borderColor: 'divider', mx: -3, px: 2 }}
        >
          <Tab value="overview" label="一键体检" sx={{ minHeight: 40, py: 0.75, fontWeight: 700 }}/>
          <Tab value="duplicates" label="整理重复演员" sx={{ minHeight: 40, py: 0.75 }}/>
          <Tab value="empty" label="清理空/异常演员" sx={{ minHeight: 40, py: 0.75 }}/>
          <Tab value="pollution" label="修复串并资料" sx={{ minHeight: 40, py: 0.75 }}/>
          <Tab value="mislinked" label="解除误关联影片" sx={{ minHeight: 40, py: 0.75 }}/>
          <Tab value="misclassified" label="还原误入自定义" sx={{ minHeight: 40, py: 0.75 }}/>
        </Tabs>
      </DialogTitle>

      <DialogContent sx={{ pt: 2 }}>
        {/* Tab 0: One-click deterministic health overview */}
        {tab === 'overview' && (
          <Stack spacing={1.5}>
            <Alert severity="info">
              <strong>省心原则：</strong>只处理 <strong>100% 确定</strong> 的问题，不确定的绝不猜、绝不误报；所有修复均<strong>自动跳过自定义、已收藏、手工编辑</strong>的演员，<strong>绝不删除任何磁盘影片文件</strong>。
            </Alert>
            {overviewError && <Alert severity="error" onClose={() => setOverviewError('')}>{overviewError}</Alert>}
            {overviewDoneMessage && !overviewBusy && (
              <Alert severity="success" onClose={() => setOverviewDoneMessage('')}>{overviewDoneMessage}</Alert>
            )}
            {overviewBusy && (
              <Alert severity="info">
                <Stack spacing={0.5}>
                  <Typography variant="body2" sx={{ fontWeight: 700 }}>{overviewStep || '正在执行安全修复…'}</Typography>
                  <LinearProgress sx={{ borderRadius: 1 }}/>
                </Stack>
              </Alert>
            )}
            {recalLatest?.activeTask && (
              <Alert
                severity="info"
                action={(
                  <Stack direction="row" spacing={0.75}>
                    <Button size="small" color="inherit" onClick={() => { onClose(); navigate('/tasks') }}>任务中心</Button>
                    <Button size="small" color="warning" disabled={recalCancelling} onClick={cancelRecalibration}>
                      {recalCancelling ? '取消中…' : '取消'}
                    </Button>
                  </Stack>
                )}
              >
                <Stack spacing={0.5}>
                  <Typography variant="body2" sx={{ fontWeight: 700 }}>
                    后台按番号校正执行中：{recalLatest.activeTask.progressCurrent}/{recalLatest.activeTask.progressTotal}
                  </Typography>
                  <LinearProgress
                    variant={recalLatest.activeTask.progressTotal > 0 ? 'determinate' : 'indeterminate'}
                    value={recalLatest.activeTask.progressTotal > 0
                      ? Math.min(100, Math.round((recalLatest.activeTask.progressCurrent * 100) / recalLatest.activeTask.progressTotal))
                      : 0}
                    sx={{ borderRadius: 1 }}
                  />
                  {recalLatest.activeTask.summary && (
                    <Typography variant="caption" color="text.secondary">{recalLatest.activeTask.summary}</Typography>
                  )}
                </Stack>
              </Alert>
            )}

            {overviewLoading && !pollutionPreview ? (
              <Box sx={{ py: 4, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
            ) : (
              <Stack spacing={1}>
                {[
                  {
                    key: 'duplicates' as ActorMaintenanceTab,
                    title: '高置信重复演员合并',
                    desc: '仅完全同名或双向别名互指且无生日冲突的确定性重复，不确定项留给人工核对',
                    count: overviewHighDupGroups.length,
                    unit: '组',
                    tone: overviewHighDupGroups.length > 0 ? 'warning' : 'success',
                  },
                  {
                    key: 'pollution' as ActorMaintenanceTab,
                    title: '异常串并资料 / 维基乱码 / 零值日期',
                    desc: '仅拦截超短名写入他人简介（如 爱）、极端别名爆炸、维基 CSS 乱码与 0001 日期',
                    count: pollutionPreview?.totalAffected ?? 0,
                    unit: '位',
                    tone: (pollutionPreview?.totalAffected ?? 0) > 0 ? 'warning' : 'success',
                  },
                  {
                    key: 'mislinked' as ActorMaintenanceTab,
                    title: '欧美无番号跨库误关联',
                    desc: '仅解绑日系标准库演员误挂上的纯英文未刮削无番号影片',
                    count: mislinkedPreview?.totalAffected ?? 0,
                    unit: '条',
                    tone: (mislinkedPreview?.totalAffected ?? 0) > 0 ? 'warning' : 'success',
                  },
                  {
                    key: 'misclassified' as ActorMaintenanceTab,
                    title: '误入自定义的标准库演员',
                    desc: '转回普通演员并 100% 保留资料、头像与影片关联',
                    count: misclassifiedPreview?.totalAffected ?? 0,
                    unit: '位',
                    tone: (misclassifiedPreview?.totalAffected ?? 0) > 0 ? 'warning' : 'success',
                  },
                  {
                    key: 'empty' as ActorMaintenanceTab,
                    title: '安全清理废卡（空演员 / 网页脏词 / 素人假名）',
                    desc: '自动跳过自定义、已收藏、手工编辑演员；男优与纯假名桶需在明细页手动勾选',
                    count: overviewSafeEmpty?.eligibleCount ?? 0,
                    unit: '位',
                    tone: (overviewSafeEmpty?.eligibleCount ?? 0) > 0 ? 'warning' : 'success',
                  },
                ].map(row => (
                  <Paper key={row.key} variant="outlined" sx={{ px: 1.5, py: 1, display: 'flex', alignItems: 'center', gap: 1.25 }}>
                    <CheckCircleRoundedIcon fontSize="small" color={row.count === 0 ? 'success' : 'warning'}/>
                    <Box sx={{ minWidth: 0, flex: '1 1 auto' }}>
                      <Typography variant="body2" sx={{ fontWeight: 700 }}>{row.title}</Typography>
                      <Typography variant="caption" color="text.secondary">{row.desc}</Typography>
                    </Box>
                    <Chip
                      size="small"
                      color={row.count > 0 ? 'warning' : 'success'}
                      variant={row.count > 0 ? 'filled' : 'outlined'}
                      label={row.count > 0 ? `待处理 ${row.count} ${row.unit}` : '正常'}
                    />
                    <Button size="small" variant="text" disabled={anyBusy} onClick={() => setTab(row.key)}>
                      明细
                    </Button>
                  </Paper>
                ))}

                <Paper variant="outlined" sx={{ px: 1.5, py: 1.1, display: 'flex', alignItems: 'center', gap: 1.25, bgcolor: 'action.hover' }}>
                  <AutoFixHighRoundedIcon fontSize="small" color={(recalPreview?.suspectActorCount ?? 0) > 0 ? 'primary' : 'success'}/>
                  <Box sx={{ minWidth: 0, flex: '1 1 auto' }}>
                    <Typography variant="body2" sx={{ fontWeight: 700 }}>按番号后台校正历史错绑（联网核对权威演员表）</Typography>
                    <Typography variant="caption" color="text.secondary">
                      仅核验疑似串并/超短名演员名下的未锁定标准库有番号片，不误伤普通未补全女优，失败保持原状
                    </Typography>
                  </Box>
                  <Chip
                    size="small"
                    color={(recalPreview?.suspectActorCount ?? 0) > 0 ? 'primary' : 'success'}
                    variant="outlined"
                    label={(recalPreview?.suspectActorCount ?? 0) > 0
                      ? `${recalPreview!.suspectActorCount} 位 / ${recalPreview!.totalUniqueCodedMovies} 部`
                      : '无需校正'}
                  />
                  <Button size="small" variant="text" disabled={anyBusy} onClick={() => { setTab4Mode('recalibrate'); setTab('mislinked') }}>
                    明细
                  </Button>
                </Paper>
              </Stack>
            )}

            <Divider/>
            <Stack direction="row" spacing={1} sx={{ justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap' }}>
              <Button
                size="small"
                variant="outlined"
                startIcon={<RefreshRoundedIcon/>}
                disabled={overviewLoading || anyBusy}
                onClick={() => {
                  loadOverview()
                  void bridge.runActorHealthAudit().catch(() => undefined)
                }}
              >
                重新体检
              </Button>
              <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
                {(recalPreview?.suspectActorCount ?? 0) > 0 && (
                  <Button
                    variant="outlined"
                    color="primary"
                    disabled={overviewLoading || anyBusy || Boolean(recalLatest?.activeTask)}
                    onClick={startAllSuspectRecalibration}
                  >
                    {recalStarting ? '提交中…' : `后台按番号校正 (${recalPreview!.totalUniqueCodedMovies} 部)`}
                  </Button>
                )}
                <Button
                  variant="contained"
                  color="primary"
                  startIcon={<AutoFixHighRoundedIcon/>}
                  disabled={overviewLoading || anyBusy || overviewDeterministicTotal === 0}
                  onClick={() => { void runOneClickSafeFixes() }}
                >
                  {overviewBusy ? '安全修复中…' : overviewDeterministicTotal > 0 ? `一键执行全部确定性安全修复 (${overviewDeterministicTotal})` : '当前全部健康'}
                </Button>
              </Stack>
            </Stack>
          </Stack>
        )}

        {/* Tab 1: Duplicate actors — kept mounted while dialog is open so AI duplicate polling & edits persist across tab switches */}
        <Box sx={{ display: tab === 'duplicates' ? 'block' : 'none' }}>
          <ActorDuplicatesPanel
            open={open}
            active={tab === 'duplicates'}
            embedded
            mutationEpoch={mutationEpoch}
            onMerged={(remaining) => bumpMutation(remaining)}
            onNotice={(msg) => onNotice(msg, 'success')}
            onError={(msg) => onNotice(msg, 'error')}
            onBusyChange={setDupBusy}
            initialTotalActors={initialTotalActors}
          />
        </Box>

        {/* Tab 2: Clean empty / abnormal actors */}
        {tab === 'empty' && (
          <Stack spacing={1.25}>
            {emptyError && <Alert severity="error" onClose={() => setEmptyError('')}>{emptyError}</Alert>}
            {relationRepair && (
              <Alert
                severity="warning"
                action={(
                  <Button color="warning" size="small" variant="contained" disabled={relationRepairBusy} onClick={confirmRelationRepair}>
                    确认修复 ({relationRepair.affectedRelations})
                  </Button>
                )}
              >
                检测到 {relationRepair.affectedRelations} 条异常 ActorID=0 影片关系。{relationRepair.warnings.join(' ')}
              </Alert>
            )}
            {emptyLoading && !emptyPreview ? (
              <Box sx={{ py: 4, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
            ) : emptyPreview && (
              <>
                <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                  <Chip size="small" color={emptySelectedCount > 0 ? 'warning' : 'success'} label={`本次可清理 ${emptySelectedCount} 位`}/>
                  <Chip size="small" variant="outlined" label={`系统/同步 ${emptyPreview.systemCount} 位`}/>
                  <Chip size="small" variant="outlined" label={`已保护自定义 ${emptyPreview.customCount} 位`}/>
                  <Chip size="small" variant="outlined" label={`已保护手工编辑资料 ${emptyPreview.userEditedCount} 位`}/>
                  <Chip size="small" variant="outlined" color="warning" label={`已保护收藏 ${emptyPreview.favoriteCount ?? 0} 位`}/>
                  {(emptyPreview.maleActorCount ?? 0) > 0 && <Chip size="small" variant="outlined" color="secondary" label={`已识别男优 ${emptyPreview.maleActorCount} 位`}/>}
                  {(emptyPreview.dirtyNameCount ?? 0) > 0 && <Chip size="small" variant="outlined" color="error" label={`网页脏词 ${emptyPreview.dirtyNameCount} 条`}/>}
                  {(emptyPreview.amateurNameCount ?? 0) > 0 && <Chip size="small" variant="outlined" color="warning" label={`素人描述 ${emptyPreview.amateurNameCount} 条`}/>}
                  {(emptyPreview.shortKanaBucketCount ?? 0) > 0 && <Chip size="small" variant="outlined" color="warning" label={`无资料纯假名桶 ${emptyPreview.shortKanaBucketCount} 位`}/>}
                  {emptyPreview.avatarFileCount > 0 && <Chip size="small" variant="outlined" color="info" label={`同步清理头像 ${emptyPreview.avatarFileCount} 个`}/>}
                </Stack>
                <Stack direction="column" spacing={0.25}>
                  <FormControlLabel
                    control={<Checkbox size="small" checked={emptyIncludeMaleActors} disabled={emptyLoading || emptyBusy} onChange={(e) => { const next = e.target.checked; setEmptyIncludeMaleActors(next); loadEmptyPreview(emptyIncludeCustom, emptyIncludeUserEdited, emptyIncludeFavorites, next, emptyIncludeDirtyNames, emptyIncludeAmateurNames, emptyIncludeShortKanaBuckets) }}/>}
                    label={`同时清理已识别男优（仅移除男优记录与关联，不动影片文件）(${emptyPreview.maleActorCount ?? 0})`}
                  />
                  <FormControlLabel
                    control={<Checkbox size="small" checked={emptyIncludeDirtyNames} disabled={emptyLoading || emptyBusy} onChange={(e) => { const next = e.target.checked; setEmptyIncludeDirtyNames(next); loadEmptyPreview(emptyIncludeCustom, emptyIncludeUserEdited, emptyIncludeFavorites, emptyIncludeMaleActors, next, emptyIncludeAmateurNames, emptyIncludeShortKanaBuckets) }}/>}
                    label={`同时清理网页脏词演员（如 ▼すべて表示する / HTML 片段，不动影片文件）(${emptyPreview.dirtyNameCount ?? 0})`}
                  />
                  <FormControlLabel
                    control={<Checkbox size="small" checked={emptyIncludeAmateurNames} disabled={emptyLoading || emptyBusy} onChange={(e) => { const next = e.target.checked; setEmptyIncludeAmateurNames(next); loadEmptyPreview(emptyIncludeCustom, emptyIncludeUserEdited, emptyIncludeFavorites, emptyIncludeMaleActors, emptyIncludeDirtyNames, next, emptyIncludeShortKanaBuckets) }}/>}
                    label={`同时清理素人描述型假演员（如 xx歳 / 専業主婦 / OL，自动跳过含头像演员）(${emptyPreview.amateurNameCount ?? 0})`}
                  />
                  <FormControlLabel
                    control={<Checkbox size="small" checked={emptyIncludeShortKanaBuckets} disabled={emptyLoading || emptyBusy} onChange={(e) => { const next = e.target.checked; setEmptyIncludeShortKanaBuckets(next); loadEmptyPreview(emptyIncludeCustom, emptyIncludeUserEdited, emptyIncludeFavorites, emptyIncludeMaleActors, emptyIncludeDirtyNames, emptyIncludeAmateurNames, next) }}/>}
                    label={`同时清理无资料纯假名素人化名桶（仅限单字汉字或 1–3 字纯假名、无头像无档案，不伤正规女优）(${emptyPreview.shortKanaBucketCount ?? 0})`}
                  />
                  <Box sx={{ pt: 0.25 }}>
                    <Button
                      size="small"
                      variant="outlined"
                      color={(emptyPreview.protectedSkippedCount ?? 0) > 0 ? 'warning' : 'inherit'}
                      endIcon={emptyShowAdvancedProtections ? <ExpandLessRoundedIcon/> : <ExpandMoreRoundedIcon/>}
                      onClick={() => setEmptyShowAdvancedProtections(v => !v)}
                      sx={{ px: 1.25, py: 0.25, textTransform: 'none', borderRadius: 1.5 }}
                    >
                      高级：放行受保护项（自定义 / 手工编辑 / 已收藏{(emptyPreview.protectedSkippedCount ?? 0) > 0 ? ` · 已保护跳过 ${emptyPreview.protectedSkippedCount} 位` : ''}）
                    </Button>
                    {(emptyShowAdvancedProtections || emptyIncludeCustom || emptyIncludeUserEdited || emptyIncludeFavorites) && (
                      <Stack
                        direction="column"
                        spacing={0.1}
                        sx={{
                          mt: 0.75,
                          pl: 1.5,
                          pr: 1,
                          py: 0.5,
                          borderLeft: 3,
                          borderColor: 'warning.main',
                          borderRadius: 1,
                          bgcolor: 'action.hover',
                        }}
                      >
                        <FormControlLabel
                          control={<Checkbox size="small" checked={emptyIncludeCustom} disabled={emptyLoading || emptyBusy} onChange={(e) => { const next = e.target.checked; setEmptyIncludeCustom(next); loadEmptyPreview(next, emptyIncludeUserEdited, emptyIncludeFavorites, emptyIncludeMaleActors, emptyIncludeDirtyNames, emptyIncludeAmateurNames, emptyIncludeShortKanaBuckets) }}/>}
                          label={`同时包含自定义演员 (${emptyPreview.customCount})`}
                        />
                        <FormControlLabel
                          control={<Checkbox size="small" checked={emptyIncludeUserEdited} disabled={emptyLoading || emptyBusy} onChange={(e) => { const next = e.target.checked; setEmptyIncludeUserEdited(next); loadEmptyPreview(emptyIncludeCustom, next, emptyIncludeFavorites, emptyIncludeMaleActors, emptyIncludeDirtyNames, emptyIncludeAmateurNames, emptyIncludeShortKanaBuckets) }}/>}
                          label={`同时包含已手工编辑资料的演员 (${emptyPreview.userEditedCount})`}
                        />
                        <FormControlLabel
                          control={<Checkbox size="small" checked={emptyIncludeFavorites} disabled={emptyLoading || emptyBusy} onChange={(e) => { const next = e.target.checked; setEmptyIncludeFavorites(next); loadEmptyPreview(emptyIncludeCustom, emptyIncludeUserEdited, next, emptyIncludeMaleActors, emptyIncludeDirtyNames, emptyIncludeAmateurNames, emptyIncludeShortKanaBuckets) }}/>}
                          label={`同时包含已收藏的演员 (${emptyPreview.favoriteCount ?? 0})`}
                        />
                      </Stack>
                    )}
                  </Box>
                </Stack>
                {emptyPreview.eligibleCount === 0 ? (
                  (emptyPreview.protectedSkippedCount ?? 0) > 0 ? (
                    <Alert severity="warning">
                      发现 {emptyPreview.protectedSkippedCount} 位符合勾选条件的演员，但均受「已收藏 / 已手工编辑资料 / 自定义演员」保护未纳入本次清理；如需一起清理，请同时勾选上方对应的保护项。
                    </Alert>
                  ) : (
                    <Alert severity="success">当前没有符合勾选条件的待清理演员。</Alert>
                  )
                ) : (
                  <>
                    <TextField
                      size="small"
                      placeholder="按演员姓名或别名筛选预览列表"
                      value={emptyFilter}
                      onChange={(e) => setEmptyFilter(e.target.value)}
                    />
                    {emptyPreview.truncated && (
                      <Typography variant="caption" color="text.secondary">共 {emptyPreview.eligibleCount} 位，下方展示前 500 位（确认后将清理全部未取消勾选的匹配项）。</Typography>
                    )}
                    <Box sx={{ maxHeight: 280, overflowY: 'auto', border: 1, borderColor: 'divider', borderRadius: 1, p: 0.75 }}>
                      <Stack spacing={0.25}>
                        {emptyPreview.items
                          .filter(item => {
                            const q = emptyFilter.trim().toLocaleLowerCase()
                            if (!q) return true
                            return item.name.toLocaleLowerCase().includes(q) || (item.alias ?? '').toLocaleLowerCase().includes(q)
                          })
                          .map(item => {
                            const checked = !emptyExcludedIds.includes(item.id)
                            return (
                              <Box key={item.id} sx={{ display: 'flex', alignItems: 'center', gap: 0.75, px: 0.5, py: 0.25, borderRadius: 1, '&:hover': { bgcolor: 'action.hover' } }}>
                                <Checkbox
                                  size="small"
                                  checked={checked}
                                  disabled={emptyBusy}
                                  onChange={(_, nextChecked) => {
                                    setEmptyExcludedIds(prev => nextChecked ? prev.filter(id => id !== item.id) : prev.includes(item.id) ? prev : [...prev, item.id])
                                  }}
                                />
                                <Typography
                                  variant="body2"
                                  onClick={() => openActorDetail(item.id)}
                                  sx={{ fontWeight: 700, minWidth: 0, flex: '1 1 auto', cursor: 'pointer', '&:hover': { textDecoration: 'underline', color: 'primary.main' } }}
                                  noWrap
                                >
                                  {readable(item.name)}
                                </Typography>
                                {item.alias && <Typography variant="caption" color="text.secondary" noWrap sx={{ maxWidth: 160 }}>{item.alias}</Typography>}
                                {item.reason === 'Male' && <Chip size="small" variant="outlined" color="secondary" label={`男优${(item.movieCount ?? 0) > 0 ? ` · ${item.movieCount}部` : ''}`}/>}
                                {item.reason === 'DirtyName' && <Chip size="small" variant="outlined" color="error" label={`脏词${(item.movieCount ?? 0) > 0 ? ` · ${item.movieCount}部` : ''}`}/>}
                                {item.reason === 'AmateurName' && <Chip size="small" variant="outlined" color="warning" label={`素人${(item.movieCount ?? 0) > 0 ? ` · ${item.movieCount}部` : ''}`}/>}
                                {item.reason === 'ShortKanaBucket' && <Chip size="small" variant="outlined" color="warning" label={`纯假名桶${(item.movieCount ?? 0) > 0 ? ` · ${item.movieCount}部` : ''}`}/>}
                                {item.isCustom && <Chip size="small" variant="outlined" label="自定义"/>}
                                {item.hasUserEditedProfile && <Chip size="small" variant="outlined" color="info" label="已编辑"/>}
                                {item.isFavorite && <Chip size="small" variant="outlined" color="warning" label="已收藏"/>}
                                {item.hasAvatar && <Chip size="small" variant="outlined" label="含头像"/>}
                              </Box>
                            )
                          })}
                      </Stack>
                    </Box>
                  </>
                )}
              </>
            )}
            <Divider/>
            <Stack direction="row" spacing={1} sx={{ justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap' }}>
              <Button size="small" variant="text" disabled={relationRepairBusy || emptyBusy} onClick={checkActorIdZeroRelation}>
                {relationRepairBusy ? '检查中…' : '检查 ActorID=0 异常关系'}
              </Button>
              <Stack direction="row" spacing={1}>
                <Button
                  size="small"
                  variant="outlined"
                  startIcon={<RefreshRoundedIcon/>}
                  disabled={emptyLoading || emptyBusy}
                  onClick={() => loadEmptyPreview(emptyIncludeCustom, emptyIncludeUserEdited, emptyIncludeFavorites, emptyIncludeMaleActors, emptyIncludeDirtyNames, emptyIncludeAmateurNames, emptyIncludeShortKanaBuckets)}
                >
                  重新扫描
                </Button>
                <Button
                  color="error"
                  variant="contained"
                  disabled={emptyLoading || emptyBusy || !emptyPreview || emptySelectedCount === 0}
                  onClick={confirmEmptyClean}
                >
                  {emptyBusy ? '清理中…' : `确认清理 (${emptySelectedCount})`}
                </Button>
              </Stack>
            </Stack>
          </Stack>
        )}

        {/* Tab 3: Profile pollution repair */}
        {tab === 'pollution' && (
          <Stack spacing={1.25}>
            <Alert severity="info">
              仅拦截确定性异常：① <strong>超短泛用名</strong>（如 <code>あい</code>/<code>爱</code>）被写入他人全名或他人简介（如 <code>七濑爱丽丝</code>）；② <strong>极端跨人别名爆炸</strong>（短假名桶 ≥30 别名或 ≥10 汉字全名、完整艺名 ≥60 别名或 ≥22 汉字全名，正常多艺名女优如 <code>藤森里穂</code>/<code>黒川すみれ</code>/<code>つぼみ</code>/<code>なごみ</code> 及 <code>Nia</code>/<code>RUU</code> 零误报）；③ 维基样式乱码与 <code>0001-01-01</code> 零值日期。修复<strong>不删演员、不动影片、保护手工编辑</strong>。
            </Alert>
            {pollutionError && <Alert severity="error" onClose={() => setPollutionError('')}>{pollutionError}</Alert>}
            {pollutionLoading && !pollutionPreview ? (
              <Box sx={{ py: 4, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
            ) : pollutionPreview && (
              <>
                <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
                  <Chip size="small" variant="outlined" label={`已扫描 ${pollutionPreview.totalScanned} 位演员`}/>
                  <Chip size="small" color={pollutionPreview.totalAffected > 0 ? 'warning' : 'success'} label={`发现异常 ${pollutionPreview.totalAffected} 位`}/>
                  {pollutionPreview.aliasExplosionCount > 0 && <Chip size="small" color="error" variant="outlined" label={`别名爆炸 ${pollutionPreview.aliasExplosionCount} 位`}/>}
                  {pollutionPreview.shortNamePollutedCount > 0 && <Chip size="small" color="warning" variant="outlined" label={`超短名误串并 ${pollutionPreview.shortNamePollutedCount} 位`}/>}
                  {pollutionPreview.zeroDateOnlyCount > 0 && <Chip size="small" color="info" variant="outlined" label={`日期/乱码修复 ${pollutionPreview.zeroDateOnlyCount} 位`}/>}
                </Stack>
                {(pollutionPreview.aliasExplosionCount > 0 || pollutionPreview.shortNamePollutedCount > 0) && (
                  <FormControlLabel
                    control={<Checkbox size="small" checked={pollutionClearAutoAvatars} disabled={pollutionLoading || pollutionBusy} onChange={(e) => setPollutionClearAutoAvatars(e.target.checked)}/>}
                    label={`同时清除串并演员的自动抓取头像（${pollutionPreview.autoAvatarCount} 位含自动头像，不动手工上传/锁定头像）`}
                  />
                )}
                {pollutionPreview.totalAffected === 0 ? (
                  <Alert severity="success">当前全库未发现别名串并污染、维基乱码简介或异常零值日期演员。</Alert>
                ) : (
                  <>
                    <TextField
                      size="small"
                      placeholder="按演员姓名、别名片段或异常类型筛选"
                      value={pollutionFilter}
                      onChange={(e) => setPollutionFilter(e.target.value)}
                    />
                    {pollutionPreview.truncated && (
                      <Typography variant="caption" color="text.secondary">共 {pollutionPreview.totalAffected} 位，下方展示前 500 位（确认后将修复全部未取消勾选的异常演员）。</Typography>
                    )}
                    <Box sx={{ maxHeight: 320, overflowY: 'auto', border: 1, borderColor: 'divider', borderRadius: 1, p: 0.75 }}>
                      <Stack spacing={0.5}>
                        {pollutionPreview.items
                          .filter(item => {
                            const q = pollutionFilter.trim().toLocaleLowerCase()
                            if (!q) return true
                            return item.name.toLocaleLowerCase().includes(q)
                              || (item.aliasSample ?? '').toLocaleLowerCase().includes(q)
                              || item.reasonLabel.toLocaleLowerCase().includes(q)
                          })
                          .map(item => {
                            const checked = !pollutionExcludedIds.includes(item.id)
                            const chipColor = item.reason === 'AliasExplosion' ? 'error' : item.reason === 'ShortNamePolluted' ? 'warning' : 'info'
                            return (
                              <Box key={item.id} sx={{ display: 'flex', alignItems: 'flex-start', gap: 0.75, px: 0.5, py: 0.5, borderRadius: 1, '&:hover': { bgcolor: 'action.hover' } }}>
                                <Checkbox
                                  size="small"
                                  sx={{ mt: -0.25 }}
                                  checked={checked}
                                  disabled={pollutionBusy}
                                  onChange={(_, nextChecked) => {
                                    setPollutionExcludedIds(prev => nextChecked ? prev.filter(id => id !== item.id) : prev.includes(item.id) ? prev : [...prev, item.id])
                                  }}
                                />
                                <Box sx={{ minWidth: 0, flex: '1 1 auto' }}>
                                  <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                                    <Typography
                                      variant="body2"
                                      onClick={() => openActorDetail(item.id)}
                                      sx={{ fontWeight: 700, cursor: 'pointer', '&:hover': { textDecoration: 'underline', color: 'primary.main' } }}
                                    >
                                      {readable(item.name)}
                                    </Typography>
                                    <Chip size="small" variant="outlined" color={chipColor} label={item.reasonLabel}/>
                                    <Chip size="small" variant="outlined" label={`${item.movieCount} 部影片`}/>
                                    {item.hasAutoAvatar && <Chip size="small" variant="outlined" label="含自动头像"/>}
                                    {item.hasUserEditedProfile && <Chip size="small" variant="outlined" color="info" label="含手工字段(保护)"/>}
                                  </Stack>
                                  {item.aliasSample && item.repairAction !== 'ClearZeroDatesOnly' && (
                                    <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.25 }} noWrap title={item.aliasSample}>
                                      异常样本：{item.aliasSample}
                                    </Typography>
                                  )}
                                  {item.repairAction === 'ClearZeroDatesOnly' && (
                                    <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.25 }}>
                                      仅置空无效日期：{[item.invalidBirthDate ? `生日 ${item.invalidBirthDate}` : '', item.invalidDebutDate ? `出道 ${item.invalidDebutDate}` : ''].filter(Boolean).join('、')}
                                    </Typography>
                                  )}
                                </Box>
                              </Box>
                            )
                          })}
                      </Stack>
                    </Box>
                  </>
                )}
              </>
            )}
            <Divider/>
            <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end', alignItems: 'center' }}>
              <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={pollutionLoading || pollutionBusy} onClick={loadPollutionPreview}>
                重新扫描
              </Button>
              <Button
                color="warning"
                variant="contained"
                disabled={pollutionLoading || pollutionBusy || !pollutionPreview || pollutionSelectedCount === 0}
                onClick={confirmPollutionRepair}
              >
                {pollutionBusy ? '修复中…' : `确认安全修复 (${pollutionSelectedCount})`}
              </Button>
            </Stack>
          </Stack>
        )}

        {/* Tab 4: Mislinked movies — Section A (recalibrate Standard coded movies) & Section B (uncoded/Western unlink) */}
        {tab === 'mislinked' && (
          <Stack spacing={1.25}>
            <ToggleButtonGroup
              size="small"
              exclusive
              value={tab4Mode}
              onChange={(_, next) => { if (next) setTab4Mode(next) }}
              sx={{ alignSelf: 'flex-start' }}
            >
              <ToggleButton value="recalibrate">
                按番号校正历史错绑（标准库{recalPreview ? ` · ${recalPreview.suspectActorCount}` : ''}）
              </ToggleButton>
              <ToggleButton value="uncoded">
                解除跨库误关联（欧美/无番号{mislinkedPreview ? ` · ${mislinkedPreview.totalAffected}` : ''}）
              </ToggleButton>
            </ToggleButtonGroup>

            {tab4Mode === 'recalibrate' && (
              <Stack spacing={1.25}>
                <Alert severity="info">
                  针对早期版本串并导致<strong>标准库有番号影片被错绑到他人名下</strong>（如 <code>ほのか</code> 挂着 <code>IPZZ-071 桜わかな</code>、<code>みさき</code> 挂着 SOD 影片）：按番号向已配置的 Amane / MetaTube / JavBus 重新核对权威演员名单，<strong>仅替换未锁定的演员关联</strong>；多人合集仅局部移出错绑演员绝不误删其他女优，绝不把正规艺名降级为素人代号，已核验影片自动记住不再重复提示，来源失败保持原状且绝不动磁盘文件。
                </Alert>
                {recalError && <Alert severity="error" onClose={() => setRecalError('')}>{recalError}</Alert>}

                {recalLatest?.activeTask && (
                  <Alert
                    severity="info"
                    action={(
                      <Stack direction="row" spacing={0.75}>
                        <Button size="small" color="inherit" onClick={() => { onClose(); navigate('/tasks') }}>任务中心</Button>
                        <Button size="small" color="warning" disabled={recalCancelling} onClick={cancelRecalibration}>
                          {recalCancelling ? '取消中…' : '取消'}
                        </Button>
                      </Stack>
                    )}
                  >
                    <Stack spacing={0.5}>
                      <Typography variant="body2" sx={{ fontWeight: 700 }}>
                        后台按番号校正执行中：{recalLatest.activeTask.progressCurrent}/{recalLatest.activeTask.progressTotal}
                      </Typography>
                      <LinearProgress
                        variant={recalLatest.activeTask.progressTotal > 0 ? 'determinate' : 'indeterminate'}
                        value={recalLatest.activeTask.progressTotal > 0
                          ? Math.min(100, Math.round((recalLatest.activeTask.progressCurrent * 100) / recalLatest.activeTask.progressTotal))
                          : 0}
                        sx={{ borderRadius: 1 }}
                      />
                      {recalLatest.activeTask.summary && (
                        <Typography variant="caption" color="text.secondary">{recalLatest.activeTask.summary}</Typography>
                      )}
                    </Stack>
                  </Alert>
                )}

                {!recalLatest?.activeTask && recalLatest?.latestFinishedTask?.summary && (
                  <Alert severity={recalLatest.latestFinishedTask.status === 'Failed' ? 'warning' : 'success'}>
                    <Typography variant="body2">{recalLatest.latestFinishedTask.summary}</Typography>
                    {recalLatest.result && recalLatest.result.recentChanges.length > 0 && (
                      <Box sx={{ mt: 0.75, maxHeight: 110, overflowY: 'auto' }}>
                        {recalLatest.result.recentChanges.slice(0, 12).map(ch => (
                          <Typography key={`${ch.movieId}-${ch.code}`} variant="caption" color="text.secondary" sx={{ display: 'block' }} noWrap>
                            {ch.code}: {ch.previousActors.join('、') || '（无）'} → {ch.updatedActors.join('、')}（{ch.provider}）
                          </Typography>
                        ))}
                      </Box>
                    )}
                  </Alert>
                )}

                {recalLoading && !recalPreview ? (
                  <Box sx={{ py: 4, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
                ) : recalPreview && (
                  <>
                    <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                      <Chip size="small" variant="outlined" label={`已扫描 ${recalPreview.totalScannedActors} 位演员`}/>
                      <Chip size="small" color={recalPreview.suspectActorCount > 0 ? 'warning' : 'success'} label={`疑似串并/待核验 ${recalPreview.suspectActorCount} 位`}/>
                      <Chip size="small" variant="outlined" color="primary" label={`涉及 ${recalPreview.totalUniqueCodedMovies} 部标准库有番号片`}/>
                      {recalPreview.candidates.length > 0 && (
                        <Button
                          size="small"
                          variant="text"
                          disabled={recalStarting || Boolean(recalLatest?.activeTask)}
                          onClick={() => {
                            if (recalExcludedActorIds.length > 0) setRecalExcludedActorIds([])
                            else setRecalExcludedActorIds(recalPreview.candidates.map(c => c.actorId))
                          }}
                        >
                          {recalExcludedActorIds.length > 0 ? '全选' : '全不选'}
                        </Button>
                      )}
                    </Stack>
                    {recalPreview.candidates.length === 0 ? (
                      <Alert severity="success">当前未发现需要按番号校正错绑的疑似串并演员（也可在任意演员详情页右上角「…」中单独发起按番号校正）。</Alert>
                    ) : (
                      <>
                        <TextField
                          size="small"
                          placeholder="按演员姓名或关联番号筛选"
                          value={recalFilter}
                          onChange={(e) => setRecalFilter(e.target.value)}
                        />
                        <Box sx={{ maxHeight: 270, overflowY: 'auto', border: 1, borderColor: 'divider', borderRadius: 1, p: 0.75 }}>
                          <Stack spacing={0.5}>
                            {recalPreview.candidates
                              .filter(item => {
                                const q = recalFilter.trim().toLocaleLowerCase()
                                if (!q) return true
                                return item.actorName.toLocaleLowerCase().includes(q)
                                  || item.sampleCodes.some(c => c.toLocaleLowerCase().includes(q))
                                  || item.suspectReasonLabel.toLocaleLowerCase().includes(q)
                              })
                              .map(item => {
                                const checked = !recalExcludedActorIds.includes(item.actorId)
                                const chipColor = item.suspectReason === 'CurrentPollution' ? 'error' : item.suspectReason === 'ShortKanaOrUltraShort' ? 'warning' : 'info'
                                return (
                                  <Box key={item.actorId} sx={{ display: 'flex', alignItems: 'flex-start', gap: 0.75, px: 0.5, py: 0.4, borderRadius: 1, '&:hover': { bgcolor: 'action.hover' } }}>
                                    <Checkbox
                                      size="small"
                                      sx={{ mt: -0.25 }}
                                      checked={checked}
                                      disabled={recalStarting || Boolean(recalLatest?.activeTask)}
                                      onChange={(_, nextChecked) => {
                                        setRecalExcludedActorIds(prev => nextChecked ? prev.filter(id => id !== item.actorId) : prev.includes(item.actorId) ? prev : [...prev, item.actorId])
                                      }}
                                    />
                                    <Box sx={{ minWidth: 0, flex: '1 1 auto' }}>
                                      <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                                        <Typography
                                          variant="body2"
                                          onClick={() => openActorDetail(item.actorId)}
                                          sx={{ fontWeight: 700, cursor: 'pointer', '&:hover': { textDecoration: 'underline', color: 'primary.main' } }}
                                        >
                                          {readable(item.actorName)}
                                        </Typography>
                                        <Chip size="small" variant="outlined" color={chipColor} label={item.suspectReasonLabel}/>
                                        <Chip size="small" variant="outlined" label={`${item.codedMovieCount} 部有番号片`}/>
                                      </Stack>
                                      {item.sampleCodes.length > 0 && (
                                        <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.15 }} noWrap>
                                          样本番号：{item.sampleCodes.join('、')}
                                        </Typography>
                                      )}
                                    </Box>
                                  </Box>
                                )
                              })}
                          </Stack>
                        </Box>
                      </>
                    )}
                  </>
                )}

                <Divider/>
                <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end', alignItems: 'center' }}>
                  <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={recalLoading || recalStarting} onClick={loadRecalibrationState}>
                    重新扫描
                  </Button>
                  <Button
                    color="primary"
                    variant="contained"
                    disabled={recalLoading || recalStarting || Boolean(recalLatest?.activeTask) || !recalPreview || recalSelectedCount === 0}
                    onClick={startRecalibration}
                  >
                    {recalStarting ? '提交中…' : `按番号后台校正已选 (${recalSelectedCount})`}
                  </Button>
                </Stack>
              </Stack>
            )}

            {tab4Mode === 'uncoded' && (
              <Stack spacing={1.25}>
            <Alert severity="info">
              仅扫描<strong>高确定性跨库误关联</strong>：标准库日系女优被旧版自动匹配误挂上的<strong>未刮削、无 NFO、未手工锁定</strong>的非标准库纯英文欧美片，或精确命中短英文常用词别名（如 <code>You</code>/<code>Ai</code>）的影片。<strong>不猜测中日文标题片，解除关联绝不动任何磁盘文件</strong>。
            </Alert>
            {mislinkedError && <Alert severity="error" onClose={() => setMislinkedError('')}>{mislinkedError}</Alert>}
            {mislinkedLoading && !mislinkedPreview ? (
              <Box sx={{ py: 4, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
            ) : mislinkedPreview && (
              <>
                <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
                  <Chip size="small" variant="outlined" label={`已扫描 ${mislinkedPreview.totalScannedRelations} 条非标准库关联`}/>
                  <Chip size="small" color={mislinkedPreview.totalAffected > 0 ? 'warning' : 'success'} label={`发现铁证误关联 ${mislinkedPreview.totalAffected} 条`}/>
                  {mislinkedPreview.affectedActorCount > 0 && <Chip size="small" variant="outlined" color="warning" label={`涉及 ${mislinkedPreview.affectedActorCount} 位演员`}/>}
                </Stack>
                {mislinkedPreview.totalAffected === 0 ? (
                  <Alert severity="success">当前未发现日系标准库演员误挂欧美/短别名无番号影片的记录。</Alert>
                ) : (
                  <>
                    <TextField
                      size="small"
                      placeholder="按演员名、影片标题或媒体库筛选"
                      value={mislinkedFilter}
                      onChange={(e) => setMislinkedFilter(e.target.value)}
                    />
                    {mislinkedPreview.truncated && (
                      <Typography variant="caption" color="text.secondary">共 {mislinkedPreview.totalAffected} 条，下方展示前 500 条。</Typography>
                    )}
                    <Box sx={{ maxHeight: 330, overflowY: 'auto', border: 1, borderColor: 'divider', borderRadius: 1, p: 0.75 }}>
                      <Stack spacing={0.5}>
                        {mislinkedPreview.items
                          .filter(item => {
                            const q = mislinkedFilter.trim().toLocaleLowerCase()
                            if (!q) return true
                            return item.actorName.toLocaleLowerCase().includes(q)
                              || item.movieTitle.toLocaleLowerCase().includes(q)
                              || item.libraryName.toLocaleLowerCase().includes(q)
                          })
                          .map(item => {
                            const key = mislinkPairKey(item.actorId, item.movieId)
                            const checked = !mislinkedExcludedKeys.includes(key)
                            return (
                              <Box key={key} sx={{ display: 'flex', alignItems: 'flex-start', gap: 0.75, px: 0.5, py: 0.5, borderRadius: 1, '&:hover': { bgcolor: 'action.hover' } }}>
                                <Checkbox
                                  size="small"
                                  sx={{ mt: -0.25 }}
                                  checked={checked}
                                  disabled={mislinkedBusy}
                                  onChange={(_, nextChecked) => {
                                    setMislinkedExcludedKeys(prev => nextChecked ? prev.filter(k => k !== key) : prev.includes(key) ? prev : [...prev, key])
                                  }}
                                />
                                <Box sx={{ minWidth: 0, flex: '1 1 auto' }}>
                                  <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                                    <Typography
                                      variant="body2"
                                      onClick={() => openActorDetail(item.actorId)}
                                      sx={{ fontWeight: 700, cursor: 'pointer', '&:hover': { textDecoration: 'underline', color: 'primary.main' } }}
                                    >
                                      {readable(item.actorName)}
                                    </Typography>
                                    <Chip size="small" variant="outlined" color="warning" label={item.reasonLabel}/>
                                    {item.libraryName && <Chip size="small" variant="outlined" label={item.libraryName}/>}
                                  </Stack>
                                  <Typography variant="body2" noWrap title={item.movieTitle} sx={{ mt: 0.2 }}>
                                    {item.movieTitle}
                                  </Typography>
                                  {item.filePath && (
                                    <Typography variant="caption" color="text.secondary" noWrap title={item.filePath} sx={{ display: 'block' }}>
                                      {item.filePath}
                                    </Typography>
                                  )}
                                </Box>
                              </Box>
                            )
                          })}
                      </Stack>
                    </Box>
                  </>
                )}
              </>
            )}
            <Divider/>
            <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end', alignItems: 'center' }}>
              <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={mislinkedLoading || mislinkedBusy} onClick={loadMislinkedPreview}>
                重新扫描
              </Button>
              <Button
                color="warning"
                variant="contained"
                disabled={mislinkedLoading || mislinkedBusy || !mislinkedPreview || mislinkedSelectedCount === 0}
                onClick={confirmMislinkedUnlink}
              >
                {mislinkedBusy ? '解绑中…' : `确认解除关联 (${mislinkedSelectedCount})`}
              </Button>
            </Stack>
              </Stack>
            )}
          </Stack>
        )}

        {/* Tab 5: Demote misclassified custom actors back to Standard/Scraper */}
        {tab === 'misclassified' && (
          <Stack spacing={1.25}>
            <Alert severity="info">
              筛出「自定义演员」列表中实际关联了<strong>标准媒体库有番号影片</strong>的历史误标演员（常见于早期版本合并或编辑影片时被错标为自定义）。点击转回普通演员后，<strong>100% 完整保留姓名、别名、资料、头像和全部影片关联</strong>，仅移除自定义标记，不再参与无番号影片自动匹配。
            </Alert>
            {misclassifiedError && <Alert severity="error" onClose={() => setMisclassifiedError('')}>{misclassifiedError}</Alert>}
            {misclassifiedLoading && !misclassifiedPreview ? (
              <Box sx={{ py: 4, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
            ) : misclassifiedPreview && (
              <>
                <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                  <Chip size="small" variant="outlined" label={`当前自定义演员 ${misclassifiedPreview.totalCustomActors} 位`}/>
                  <Chip size="small" color={misclassifiedPreview.totalAffected > 0 ? 'warning' : 'success'} label={`含标准库有番号影片 ${misclassifiedPreview.totalAffected} 位`}/>
                  {misclassifiedPreview.items.length > 0 && (
                    <Button
                      size="small"
                      variant="text"
                      disabled={misclassifiedBusy}
                      onClick={() => {
                        if (misclassifiedExcludedIds.length > 0) setMisclassifiedExcludedIds([])
                        else setMisclassifiedExcludedIds(misclassifiedPreview.items.map(i => i.id))
                      }}
                    >
                      {misclassifiedExcludedIds.length > 0 ? '全选' : '全不选'}
                    </Button>
                  )}
                </Stack>
                {misclassifiedPreview.totalAffected === 0 ? (
                  <Alert severity="success">当前自定义演员中没有发现关联标准库有番号影片的历史误标记录。</Alert>
                ) : (
                  <>
                    <TextField
                      size="small"
                      placeholder="按演员姓名、别名或分类筛选"
                      value={misclassifiedFilter}
                      onChange={(e) => setMisclassifiedFilter(e.target.value)}
                    />
                    <Box sx={{ maxHeight: 330, overflowY: 'auto', border: 1, borderColor: 'divider', borderRadius: 1, p: 0.75 }}>
                      <Stack spacing={0.4}>
                        {misclassifiedPreview.items
                          .filter(item => {
                            const q = misclassifiedFilter.trim().toLocaleLowerCase()
                            if (!q) return true
                            return item.name.toLocaleLowerCase().includes(q)
                              || (item.alias ?? '').toLocaleLowerCase().includes(q)
                              || item.categoryName.toLocaleLowerCase().includes(q)
                          })
                          .map(item => {
                            const checked = !misclassifiedExcludedIds.includes(item.id)
                            return (
                              <Box key={item.id} sx={{ display: 'flex', alignItems: 'center', gap: 0.75, px: 0.5, py: 0.35, borderRadius: 1, '&:hover': { bgcolor: 'action.hover' } }}>
                                <Checkbox
                                  size="small"
                                  checked={checked}
                                  disabled={misclassifiedBusy}
                                  onChange={(_, nextChecked) => {
                                    setMisclassifiedExcludedIds(prev => nextChecked ? prev.filter(id => id !== item.id) : prev.includes(item.id) ? prev : [...prev, item.id])
                                  }}
                                />
                                <Typography
                                  variant="body2"
                                  onClick={() => openActorDetail(item.id)}
                                  sx={{ fontWeight: 700, cursor: 'pointer', '&:hover': { textDecoration: 'underline', color: 'primary.main' } }}
                                >
                                  {readable(item.name)}
                                </Typography>
                                {item.alias && (
                                  <Typography variant="caption" color="text.secondary" noWrap sx={{ maxWidth: 180 }} title={item.alias}>
                                    {item.alias}
                                  </Typography>
                                )}
                                <Box sx={{ flex: 1 }}/>
                                <Chip size="small" variant="outlined" color="primary" label={`标准库 ${item.standardMovieCount} 部`}/>
                                {item.nonStandardMovieCount > 0 && <Chip size="small" variant="outlined" label={`非标准库 ${item.nonStandardMovieCount} 部`}/>}
                                <Chip size="small" variant="outlined" label={item.categoryName}/>
                              </Box>
                            )
                          })}
                      </Stack>
                    </Box>
                  </>
                )}
              </>
            )}
            <Divider/>
            <Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end', alignItems: 'center' }}>
              <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={misclassifiedLoading || misclassifiedBusy} onClick={loadMisclassifiedPreview}>
                重新扫描
              </Button>
              <Button
                variant="contained"
                disabled={misclassifiedLoading || misclassifiedBusy || !misclassifiedPreview || misclassifiedSelectedCount === 0}
                onClick={confirmDemoteMisclassified}
              >
                {misclassifiedBusy ? '转换中…' : `转回普通演员 (${misclassifiedSelectedCount})`}
              </Button>
            </Stack>
          </Stack>
        )}
      </DialogContent>

      <DialogActions sx={{ px: 2.5, py: 1.25 }}>
        <Button disabled={anyBusy} onClick={onClose}>关闭</Button>
      </DialogActions>
    </Dialog>
  )
}
