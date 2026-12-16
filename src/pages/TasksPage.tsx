import CancelRoundedIcon from '@mui/icons-material/CancelRounded'
import CheckCircleRoundedIcon from '@mui/icons-material/CheckCircleRounded'
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import DeleteSweepRoundedIcon from '@mui/icons-material/DeleteSweepRounded'
import ErrorRoundedIcon from '@mui/icons-material/ErrorRounded'
import HourglassTopRoundedIcon from '@mui/icons-material/HourglassTopRounded'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import ListAltRoundedIcon from '@mui/icons-material/ListAltRounded'
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded'
import PauseRoundedIcon from '@mui/icons-material/PauseRounded'
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded'
import ReplayRoundedIcon from '@mui/icons-material/ReplayRounded'
import ScheduleRoundedIcon from '@mui/icons-material/ScheduleRounded'
import WarningAmberRoundedIcon from '@mui/icons-material/WarningAmberRounded'
import { Alert, Box, Button, Card, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle, Divider, IconButton, LinearProgress, ListItemIcon, ListItemText, Menu, MenuItem, Stack, TextField, Tooltip, Typography } from '@mui/material'
import { alpha } from '@mui/material/styles'
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate, useSearchParams } from 'react-router'
import { EmptyState, StatCard } from '@/components/ProductComponents'
import { TaskStatusBadge } from '@/components/workspace/StatusBadges'
import { WorkspacePage, refreshAction } from '@/components/workspace/Workspace'
import { localizeMetadataText } from '@/utils/metadataTermLabels'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import type { TaskItem, TaskLogItem } from '@/types/media'
import { serialPoll } from '@/services/serialPoll'
import { bridge, invalidateBridgeCache, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { copyTextToClipboard } from '@/utils/clipboard'
import { showToast } from '@/services/toast'
import { scrollMainTo } from '@/utils/mainScroll'

const taskNames: Record<string, string> = {
  Download: '下载任务',
  Poster: '封面任务',
  Preview: '预览图任务',
  Screenshot: '生成截图',
  GIF: '生成 GIF',
  Scan: '扫描影片',
  Sync: '同步信息',
  Crop: '裁切任务',
  AI: 'AI 任务',
  ActorRepair: '演员修复',
  ActorHealthAudit: '演员健康体检',
  ActorMaintenanceFix: '演员整理修复',
  ActorProfileComplete: '演员资料补全',
  ActorMovieRecalibration: '按番号校正演员关联',
  AiActorDuplicateScan: 'AI 演员查重',
  AiActorRecommendFilter: '推荐演员 AI 去噪',
  AiBatchTranslate: 'AI 一键翻译',
  MetadataCompletion: '元数据补全',
  MetadataRepair: '元数据修复预演',
  SidecarImport: '导入 MDCX/Emby 资料',
  WebEnrich: 'AI 补全',
  ImageCacheRebuild: '图片缓存重建',
  GeneratedCover: '备用封面生成',
  Organizer: '批量整理',
  StorageLayoutMigration: '目录结构归档',
  Rename: '重命名',
  DeleteMetadata: '删除影片',
  DeleteMedia: '删除影片',
  OrphanResourceScan: '扫描孤立资源',
  DeleteResources: '清理孤立资源',
  VisualDuplicateScan: '视觉查重扫描',
  VisualDuplicateVerify: '多文件视觉验证',
  HealthCheck: '健康检查',
}

const sourceNames: Record<string, string> = {
  Sync: 'MetaTube',
  Scan: '本地扫描',
  Screenshot: 'FFmpeg',
  GIF: 'FFmpeg',
  Preview: 'FFmpeg',
  Poster: 'FFmpeg',
  Crop: '本地裁切',
  Organizer: '整理工具',
  StorageLayoutMigration: '目录归档',
  Rename: '文件操作',
  DeleteMetadata: '安全删除',
  DeleteMedia: '安全删除',
  OrphanResourceScan: '资源检查',
  DeleteResources: '安全删除',
  ImageCacheRebuild: '图片缓存',
  GeneratedCover: 'FFmpeg / 本地 AI',
  ActorProfileComplete: '演员资料',
  ActorHealthAudit: '演员体检',
  ActorMaintenanceFix: '演员维护',
  ActorMovieRecalibration: '权威番号校验',
  AiActorDuplicateScan: 'AI 查重',
  AiActorRecommendFilter: 'AI 去噪',
  AiBatchTranslate: 'AI 翻译',
  MetadataCompletion: '多源元数据引擎',
  SidecarImport: '本地 NFO/图片',
  WebEnrich: 'AI 补全',
  VisualDuplicateScan: '视觉指纹扫描',
  VisualDuplicateVerify: '多文件验证',
  HealthCheck: '系统诊断',
}

const statusOptions = [
  { value: 'all', label: '全部任务' },
  { value: 'active', label: '执行中' },
  { value: 'preview', label: '待确认预演' },
  { value: 'completed', label: '已完成' },
  { value: 'warning', label: '部分完成' },
  { value: 'attention', label: '需要处理（失败/未命中）' },
  { value: 'failed', label: '已失败' },
  { value: 'cancelled', label: '已取消' },
] as const

type StatusFilter = typeof statusOptions[number]['value']
type CleanupStatus = StatusFilter | 'terminal' | 'pending' | 'all-tasks'
interface TaskTypeOption { value: string; label: string; types: string[] }

const activeStates = ['Pending', 'Preparing', 'FetchingMetadata', 'DownloadingImages', 'WritingMetadata', 'WritingNfo', 'Retrying', 'Running', 'Paused']
const terminalStates = ['Completed', 'CompletedWithErrors', 'CompletedWithWarnings', 'NoResult', 'Blocked', 'Failed', 'Cancelled']
const disposablePreviewTypes = ['MetadataCompletion', 'MetadataRepair', 'Organizer']
const isDisposablePreview = (task: TaskItem | undefined) => task?.status === 'PreviewReady' && disposablePreviewTypes.includes(task.type)

const numberLogEmptyLabels: Record<string, string> = {
  None: '无',
  NoCandidate: '未找到可识别番号',
  Unavailable: '不可用',
  True: '是',
  False: '否',
}

const movieNumberLogRegex = /^\[Movie Number\] Original=(.*?); Matched=(.*?); Detected=(.*?); Normalized=(.*?); Confidence=(.*?); PartIndex=(.*?)(?:; Warnings=(.*))?$/
const providerSearchRegex = /^Provider Search Results: (\d+) candidate\(s\)\.$/
const providerDetailRegex = /^Provider Detail Request: (.+?) externalId=(.*)$/
const taskLogTokenRegex = /\b(?:None|Unavailable|True|False)\b/g
const taskLogReplacements: ReadonlyArray<readonly [RegExp, string]> = [
  [/^\[Screenshot Interval\]\s*/, '截图取样范围：'],
  [/^\[Screenshot Candidate Failed\]\s*/, '截图候选生成失败：'],
  [/^\[Screenshot Candidate\]\s*/, '截图候选：'],
  [/^\[Screenshot Result\]\s*/, '截图结果：'],
  [/^\[Repair Target\]\s*/, '定向修复字段：'],
  [/^Parse Success:\s*/, '元数据解析完成：'],
  [/^\[Image Write\] Partial failure; continuing with valid images:\s*/, '部分图片写入失败，已保留有效图片并继续同步：'],
  [/^\[Image Write\] Failed; metadata merge will continue:\s*/, '图片写入失败，元数据合并将继续执行：'],
  [/^\[NFO Write\] Success:\s*/, 'NFO 写入完成：'],
  [/^\[NFO Write\] Failed; metadata merge will continue:\s*/, 'NFO 写入失败，元数据合并将继续执行：'],
  [/^\[Database Merge\] Success$/, '数据库合并成功。'],
  [/^\[Database Merge\]\s*/, '数据库合并：'],
  [/Duration=/g, '影片时长='],
  [/Start=/g, '开始位置='],
  [/End=/g, '结束位置='],
  [/Reason=/g, '计算依据='],
  [/CandidateIndex=/g, '序号='],
  [/Timestamp=/g, '时间点='],
  [/IsRetry=/g, '是否重试='],
  [/Error=/g, '原因='],
  [/HasPerson=/g, '检测到人物='],
  [/PersonCount=/g, '人物数量='],
  [/LargestPersonAreaRatio=/g, '最大人物面积占比='],
  [/Confidence=/g, '置信度='],
  [/BrightnessScore=/g, '亮度评分='],
  [/BlurScore=/g, '清晰度评分='],
  [/DuplicateScore=/g, '重复度评分='],
  [/FinalScore=/g, '最终评分='],
  [/Filtered=/g, '已过滤='],
  [/FilterReason=/g, '过滤原因='],
  [/Retained=/g, '已保留='],
  [/Recommended=/g, '推荐='],
  [/Time=/g, '时间点='],
  [/Score=/g, '评分='],
  [/Path=/g, '文件路径='],
]

function formatTaskResultSummary(summary?: string | null): string {
  const raw = (summary ?? '').trim()
  if (!raw || !raw.startsWith('{') || !raw.endsWith('}')) return localizeMetadataText(raw)
  try {
    const parsed = JSON.parse(raw) as {
      Provider?: string
      AddedFields?: unknown[]
      Actors?: number
      Genres?: number
      ImagesDownloaded?: number
    }
    if (!parsed || typeof parsed !== 'object' || typeof parsed.Provider !== 'string') return raw
    const parts: string[] = []
    if (Array.isArray(parsed.AddedFields) && parsed.AddedFields.length > 0) {
      parts.push(parsed.AddedFields.map(item => localizeMetadataText(String(item))).filter(Boolean).join('、'))
    } else {
      if (typeof parsed.Actors === 'number' && parsed.Actors > 0) parts.push(`演员 ${parsed.Actors} 位`)
      if (typeof parsed.Genres === 'number' && parsed.Genres > 0) parts.push(`标签 ${parsed.Genres} 项`)
      if (typeof parsed.ImagesDownloaded === 'number' && parsed.ImagesDownloaded > 0) parts.push(`图片 ${parsed.ImagesDownloaded} 张`)
    }
    return localizeMetadataText(parts.length > 0 ? `已补充：${parts.join('、')}` : 'AI 补全已完成')
  } catch {
    return localizeMetadataText(raw)
  }
}

function formatTaskLogMessage(message: string) {
  const numberMatch = movieNumberLogRegex.exec(message)
  if (numberMatch) {
    const [, original, matched, detected, normalized, confidence, partIndex, warnings] = numberMatch
    const readable = (value: string | undefined) => numberLogEmptyLabels[value ?? ''] ?? value ?? '无'
    return `影片番号识别：原始文件名：${original}；匹配规则：${readable(matched)}；识别结果：${readable(detected)}；标准番号：${readable(normalized)}；置信度：${confidence}；分集：${readable(partIndex)}；提示：${readable(warnings)}`
  }
  const providerSearch = providerSearchRegex.exec(message)
  if (providerSearch) return `数据源搜索完成：找到 ${providerSearch[1]} 个候选结果。`
  const providerDetail = providerDetailRegex.exec(message)
  if (providerDetail) return `请求数据源详情：数据源=${providerDetail[1]}；外部编号=${providerDetail[2]}`

  const dbMergeMatch = /^数据库合并：(\{.*\})$/.exec(message.trim())
  if (dbMergeMatch) {
    return `数据库合并：${formatTaskResultSummary(dbMergeMatch[1])}`
  }

  const normalized = taskLogReplacements.reduce((value, [pattern, replacement]) => value.replace(pattern, replacement), message)
    .replace(/^\[Final\]\s*/, '')
    .replace(taskLogTokenRegex, value => numberLogEmptyLabels[value] ?? value)
    .replace(/SQLite Error 19:\s*'UNIQUE constraint failed: MediaFiles\.MovieId, MediaFiles\.NormalizedPath'\.?/gi,
      '同目录存在仅大小写不同的同名文件，请删除多余副本或将其中一个改名后重新扫描')
  return localizeMetadataText(normalized)
}

function labelForLogLevel(level: string): string {
  switch (level) {
    case 'Info': return '信息'
    case 'Warning': return '警告'
    case 'Error': return '错误'
    case 'Debug': return '调试'
    default: return level
  }
}

const preferredTypeOptions: TaskTypeOption[] = [
  { value: 'all', label: '全部类型', types: [] },
  { value: 'Sync', label: '同步信息', types: ['Sync'] },
  { value: 'WebEnrich', label: 'AI 补全', types: ['WebEnrich'] },
  { value: 'ActorProfileComplete', label: '演员资料补全', types: ['ActorProfileComplete'] },
  { value: 'ActorMovieRecalibration', label: '按番号校正演员关联', types: ['ActorMovieRecalibration'] },
  { value: 'AiActorDuplicateScan', label: 'AI 演员查重', types: ['AiActorDuplicateScan'] },
  { value: 'AiActorRecommendFilter', label: '推荐演员 AI 去噪', types: ['AiActorRecommendFilter'] },
  { value: 'AiBatchTranslate', label: 'AI 一键翻译', types: ['AiBatchTranslate'] },
  { value: 'Scan', label: '扫描影片', types: ['Scan'] },
  { value: 'Screenshot', label: '生成截图', types: ['Screenshot'] },
  { value: 'GeneratedCover', label: '备用封面生成', types: ['GeneratedCover'] },
  { value: 'GIF', label: '生成 GIF', types: ['GIF'] },
  { value: 'Rename', label: '重命名', types: ['Rename'] },
  { value: 'VisualDuplicateScan', label: '视觉查重', types: ['VisualDuplicateScan', 'VisualDuplicateVerify'] },
  { value: 'HealthCheck', label: '健康检查', types: ['HealthCheck'] },
  { value: 'OrphanResourceScan', label: '扫描孤立资源', types: ['OrphanResourceScan'] },
  { value: 'Delete', label: '删除影片', types: ['DeleteMetadata', 'DeleteMedia', 'DeleteResources'] },
]

export default function TasksPage() {
  const navigate = useNavigate()
  const [params] = useSearchParams()
  const [tasks, setTasks] = useState<TaskItem[]>()
  const [error, setError] = useState('')
  const [statusFilter, setStatusFilter] = useState<StatusFilter>(() => params.get('status') === 'attention' ? 'attention' : 'all')
  const [typeFilter, setTypeFilter] = useState('all')
  const [busy, setBusy] = useState<number>()
  const [cancelTarget, setCancelTarget] = useState<TaskItem>()
  const [cleanupTarget, setCleanupTarget] = useState<CleanupStatus>()
  const [bulkAction, setBulkAction] = useState<'cancel' | 'cleanup'>()
  const [deleteTarget, setDeleteTarget] = useState<TaskItem>()
  const [logs, setLogs] = useState<{ task: TaskItem; items?: TaskLogItem[]; hasMore?: boolean; error?: string }>()
  const [page, setPage] = useState(0)
  const [total, setTotal] = useState(0)
  const [counts, setCounts] = useState<{ type: string; status: string; count: number }[]>([])
  const { isMobile } = useMobileLayout()
  const [mobileBulkAnchor, setMobileBulkAnchor] = useState<HTMLElement | null>(null)
  const logsAbortRef = useRef<AbortController | undefined>(undefined)
  const pollAbortRef = useRef<AbortController | undefined>(undefined)
  const previousActiveTaskIdsRef = useRef<Set<number>>(new Set())

  const selectedTypes = preferredTypeOptions.find(item => item.value === typeFilter)?.types.join(',') ?? (typeFilter === 'all' ? '' : typeFilter)
  const load = useCallback(async (showLoading = false, polling = false) => {
    if (polling && pollAbortRef.current) return
    pollAbortRef.current?.abort()
    const controller = new AbortController()
    pollAbortRef.current = controller
    setError('')
    try {
      const next = await bridge.tasksPage(50, page * 50, statusFilter, selectedTypes, controller.signal)
      if (controller.signal.aborted || pollAbortRef.current !== controller) return
      const nextActiveIds = new Set(next.items.filter(item => activeStates.includes(item.status)).map(item => item.id))
      const finishedIds = Array.from(previousActiveTaskIdsRef.current).filter(id => !nextActiveIds.has(id))
      previousActiveTaskIdsRef.current = nextActiveIds
      if (polling && finishedIds.length > 0) {
        invalidateBridgeCache('/api/videos/')
        window.dispatchEvent(new CustomEvent(LMM_DATA_CHANGED_EVENT))
      }
      setTasks(next.items); setTotal(next.total); setCounts(next.counts)
      if (page > 0 && next.items.length === 0) setPage(Math.max(0, Math.ceil(next.total / 50) - 1))
      setLogs(current => current ? { ...current, task: next.items.find(item => item.id === current.task.id) ?? current.task } : current)
    } catch (reason) { if (!controller.signal.aborted) setError((reason as Error).message) }
    finally { if (pollAbortRef.current === controller) pollAbortRef.current = undefined }
  }, [page, statusFilter, selectedTypes])
  useEffect(() => {
    void load(true)
    return () => { pollAbortRef.current?.abort() }
  }, [load])
  useEffect(() => { setPage(0); setStatusFilter(params.get('status') === 'attention' ? 'attention' : 'all') }, [params])

  const typeOptions = useMemo(() => {
    const knownTypes = new Set(preferredTypeOptions.flatMap(item => item.types))
    const dynamic = Array.from(new Set(counts.map(item => item.type)))
      .filter(type => !knownTypes.has(type))
      .sort((a, b) => labelForType(a).localeCompare(labelForType(b), 'zh-Hans-CN'))
      .map(type => ({ value: type, label: labelForType(type), types: [type] }))
    return [...preferredTypeOptions, ...dynamic]
  }, [counts])

  const visible = useMemo(() => (tasks ?? []).filter(item =>
    matchesStatus(item, statusFilter) && matchesType(item, typeFilter, typeOptions)
  ), [tasks, statusFilter, typeFilter, typeOptions])
  const countStatus = (states: string[]) => counts.filter(item => states.includes(item.status)).reduce((sum, item) => sum + item.count, 0)
  const matchingCount = (states: string[]) => counts.filter(item => states.includes(item.status) && (!selectedTypes || selectedTypes.split(',').includes(item.type))).filter(item => matchesStatus({ status: item.status } as TaskItem, statusFilter)).reduce((sum, item) => sum + item.count, 0)
  const active = countStatus(activeStates)
  const completed = countStatus(['Completed'])
  const warning = countStatus(['CompletedWithErrors', 'CompletedWithWarnings'])
  const failed = countStatus(['Failed'])
  const activeCount = matchingCount(activeStates), terminalCount = countStatus(terminalStates)
  const pendingCount = countStatus(['Pending', 'Retrying', 'Paused', 'PreviewReady'])
  const queuedCount = countStatus(['Pending', 'Retrying'])
  const pausedCount = countStatus(['Paused'])
  const previewCount = counts.filter(item => item.status === 'PreviewReady' && disposablePreviewTypes.includes(item.type)
    && (!selectedTypes || selectedTypes.split(',').includes(item.type))).reduce((sum, item) => sum + item.count, 0)
  const hasActiveTasks = active > 0
  useEffect(() => {
    if (!hasActiveTasks) return
    return serialPoll(() => load(false, true), 3000)
  }, [hasActiveTasks, load])
  useEffect(() => {
    const refresh = () => { void load() }
    window.addEventListener('lmm:task-history-changed', refresh)
    return () => window.removeEventListener('lmm:task-history-changed', refresh)
  }, [load])
  const logTaskId = logs?.task.id, logStatus = logs?.task.status
  const prevLogActiveRef = useRef(false)
  useEffect(() => {
    if (!logTaskId || !logStatus) {
      prevLogActiveRef.current = false
      return
    }
    const isActive = activeStates.includes(logStatus)
    if (!isActive) {
      if (prevLogActiveRef.current) {
        prevLogActiveRef.current = false
        const controller = new AbortController()
        logsAbortRef.current = controller
        void bridge.taskLogs(logTaskId, 200, controller.signal).then(items => {
          if (!controller.signal.aborted) setLogs(current => current?.task.id === logTaskId ? { ...current, items: [...(current.items ?? []).filter(item => item.id < (items[0]?.id ?? Infinity)), ...items] } : current)
        }).catch(() => undefined)
      }
      return
    }
    prevLogActiveRef.current = true
    const controller = new AbortController()
    logsAbortRef.current = controller
    const stop = serialPoll(async () => {
      const items = await bridge.taskLogs(logTaskId, 200, controller.signal)
      if (!controller.signal.aborted) setLogs(current => current?.task.id === logTaskId ? { ...current, items: [...(current.items ?? []).filter(item => item.id < (items[0]?.id ?? Infinity)), ...items] } : current)
    }, 3000)
    return () => { stop(); controller.abort() }
  }, [logTaskId, logStatus])
  useEffect(() => () => { logsAbortRef.current?.abort() }, [])

  // Bulk actions still apply to every matching task, not only this page.
  const allMatching = async () => {
    const items: TaskItem[] = []
    for (let offset = 0; ; offset += 200) {
      const next = await bridge.tasksPage(200, offset, statusFilter, selectedTypes)
      items.push(...next.items)
      if (offset + next.items.length >= next.total || next.items.length === 0) return items
    }
  }
  useEffect(() => {
    if (!typeOptions.some(item => item.value === typeFilter)) setTypeFilter('all')
  }, [typeFilter, typeOptions])

  const mutate = async (task: TaskItem, action: 'pause' | 'resume' | 'retry') => {
    setBusy(task.id)
    try {
      const localUpdate = ['DeleteMedia', 'DeleteMetadata', 'DeleteResources', 'OrphanResourceScan'].includes(task.type)
      const result = action === 'pause' ? await bridge.pauseTask(task.id, localUpdate) : action === 'resume' ? await bridge.resumeTask(task.id, localUpdate) : await bridge.retryTask(task.id, localUpdate)
      showToast({ message: result.message, severity: 'success' })
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const cancel = async () => {
    if (!cancelTarget) return
    setBusy(cancelTarget.id)
    try {
      const result = await bridge.cancelTask(cancelTarget.id, ['DeleteMedia', 'DeleteMetadata', 'DeleteResources', 'OrphanResourceScan'].includes(cancelTarget.type))
      showToast({ message: result.message, severity: 'info' })
      setCancelTarget(undefined)
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const cancelVisible = async () => {
    if (activeCount === 0) return
    setBusy(-1)
    try {
      const ids = (await allMatching()).filter(item => activeStates.includes(item.status)).map(item => item.id)
      let count = 0
      for (let offset = 0; offset < ids.length; offset += 500) count += (await bridge.cancelTasks(ids.slice(offset, offset + 500))).count
      showToast({ message: `已受理 ${count} 个任务的取消请求，执行中的任务正在安全停止。`, severity: 'info' })
      setBulkAction(undefined)
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const cleanup = async () => {
    if (!cleanupTarget) return
    setBusy(-2)
    try {
      const result = await bridge.cleanupTasks(cleanupTarget, cleanupTarget === 'preview' ? selectedTypes : undefined)
      showToast({ message: result.message, severity: 'success' })
      setCleanupTarget(undefined)
      setBulkAction(undefined)
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const pauseQueued = async () => {
    setBusy(-3)
    try {
      const result = await bridge.pauseQueuedTasks()
      showToast({ message: result.message, severity: 'info' })
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const resumeQueued = async () => {
    if (pausedCount === 0) return
    setBusy(-4)
    try {
      const result = await bridge.resumePausedTasks()
      showToast({ message: result.message || `已恢复 ${result.count} 个已暂停任务，重新进入队列。`, severity: 'success' })
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const retryableCount = counts
    .filter(item => ['Failed', 'Blocked', 'NoResult'].includes(item.status) && (!selectedTypes || selectedTypes.split(',').includes(item.type)))
    .reduce((sum, item) => sum + item.count, 0)
  const retryFailed = async () => {
    if (retryableCount === 0) return
    setBusy(-5)
    try {
      const retryableIds: number[] = []
      for (let offset = 0; ; offset += 200) {
        const next = await bridge.tasksPage(200, offset, 'attention', selectedTypes)
        retryableIds.push(...next.items.map(item => item.id))
        if (offset + next.items.length >= next.total || next.items.length === 0) break
      }
      if (retryableIds.length === 0) {
        showToast({ message: '当前筛选条件下没有可重试的失败任务。', severity: 'info' })
        return
      }
      let count = 0
      for (let offset = 0; offset < retryableIds.length; offset += 500) {
        count += (await bridge.retryTasks(retryableIds.slice(offset, offset + 500))).count
      }
      showToast({ message: `已重新入队 ${count} 个失败/异常任务。`, severity: 'success' })
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const deleteTask = async () => {
    if (!deleteTarget) return
    setBusy(deleteTarget.id)
    try {
      const result = await bridge.deleteTask(deleteTarget.id)
      showToast({ message: result.message, severity: 'success' })
      setDeleteTarget(undefined)
      await load()
    } catch (reason) { showToast({ message: (reason as Error).message, severity: 'error' }) }
    finally { setBusy(undefined) }
  }
  const openLogs = async (task: TaskItem) => {
    setLogs({ task }); setError('')
    try {
      logsAbortRef.current?.abort()
      const controller = new AbortController(); logsAbortRef.current = controller
      const items = await bridge.taskLogs(task.id, 200, controller.signal)
      if (!controller.signal.aborted) setLogs(current => current?.task.id === task.id ? { task, items, hasMore: items.length >= 200 } : current)
    }
    catch (reason) { setLogs(current => current?.task.id === task.id ? { ...current, items: current.items ?? [], error: (reason as Error).message } : current) }
  }

  const mainButtonIsCancel = statusFilter === 'active'
  const mainButtonDisabled = busy !== undefined || (mainButtonIsCancel ? activeCount === 0 : statusFilter === 'preview' ? previewCount === 0 : terminalCount === 0)
  const mainButton = mainButtonIsCancel
    ? <Tooltip title="清除执行中的任务"><span><Button size="small" variant="outlined" color="error" startIcon={<CancelRoundedIcon/>} disabled={mainButtonDisabled} onClick={() => setBulkAction('cancel')} sx={{ minHeight: 36, px: 1.25, whiteSpace: 'nowrap' }}>清除执行中</Button></span></Tooltip>
    : <Tooltip title={statusFilter === 'preview' ? '丢弃预演' : '清除终态任务'}><span><Button size="small" variant="outlined" color="error" startIcon={<DeleteSweepRoundedIcon/>} disabled={mainButtonDisabled} onClick={() => { setCleanupTarget(statusFilter === 'preview' ? 'preview' : 'terminal'); setBulkAction('cleanup') }} sx={{ minHeight: 36, px: 1.25, whiteSpace: 'nowrap' }}>{statusFilter === 'preview' ? '丢弃预演' : '清除终态'}</Button></span></Tooltip>

  const stats = tasks && <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'repeat(5, minmax(0, 1fr))', sm: 'repeat(5, minmax(0, 1fr))', md: 'repeat(auto-fit,minmax(180px,1fr))' }, gap: { xs: 0.5, sm: 1.5 } }}>
    <StatCard dense label="任务总数" value={counts.reduce((sum, item) => sum + item.count, 0)} icon={<HourglassTopRoundedIcon/>}/>
    <StatCard dense label="活动任务" value={active} icon={<HourglassTopRoundedIcon/>} tone="primary.main"/>
    <StatCard dense label="已完成" value={completed} icon={<CheckCircleRoundedIcon/>} tone="success.main"/>
    <StatCard dense label="部分完成" value={warning} icon={<ErrorRoundedIcon/>} tone="warning.main"/>
    <StatCard dense label="失败" value={failed} icon={<ErrorRoundedIcon/>} tone="error.main"/>
  </Box>
  const activeFilterCount = (statusFilter !== 'all' ? 1 : 0) + (typeFilter !== 'all' ? 1 : 0)
  const resetFilters = () => { setPage(0); setStatusFilter('all'); setTypeFilter('all') }
  const filters = isMobile ? (
    <Box sx={{ display: 'grid', gridTemplateColumns: 'minmax(0, 1fr) minmax(0, 1fr) auto', gap: 0.75, alignItems: 'center', width: '100%' }}>
      <TextField select size="small" label="状态" value={statusFilter} onChange={event => { setPage(0); setStatusFilter(event.target.value as StatusFilter) }} sx={{ minWidth: 0, '& .MuiInputBase-root': { height: 34 } }}>
        {statusOptions.map(option => <MenuItem key={option.value} value={option.value}>{option.label}</MenuItem>)}
      </TextField>
      <TextField select size="small" label="类型" value={typeFilter} onChange={event => { setPage(0); setTypeFilter(event.target.value) }} sx={{ minWidth: 0, '& .MuiInputBase-root': { height: 34 } }}>
        {typeOptions.map(option => <MenuItem key={option.value} value={option.value}>{option.label}</MenuItem>)}
      </TextField>
      <Button
        size="small"
        variant="outlined"
        endIcon={<MoreVertRoundedIcon fontSize="small"/>}
        disabled={busy !== undefined}
        onClick={(event) => setMobileBulkAnchor(event.currentTarget)}
        sx={{ height: 34, px: 1, whiteSpace: 'nowrap' }}
      >
        批量操作
      </Button>
      {activeFilterCount > 0 && (
        <Button size="small" variant="text" color="inherit" onClick={resetFilters} sx={{ gridColumn: '1 / -1', justifySelf: 'start', color: 'text.secondary', minHeight: 28, px: 0.5 }}>
          清除筛选
        </Button>
      )}
      <Menu anchorEl={mobileBulkAnchor} open={Boolean(mobileBulkAnchor)} onClose={() => setMobileBulkAnchor(null)}>
        {queuedCount === 0 && pausedCount > 0 ? (
          <MenuItem disabled={busy !== undefined} onClick={() => { setMobileBulkAnchor(null); void resumeQueued() }}>
            <ListItemIcon sx={{ minWidth: 32 }}><PlayArrowRoundedIcon fontSize="small"/></ListItemIcon>
            <ListItemText primary={`继续已暂停任务 (${pausedCount})`}/>
          </MenuItem>
        ) : (
          <MenuItem disabled={busy !== undefined || queuedCount === 0} onClick={() => { setMobileBulkAnchor(null); void pauseQueued() }}>
            <ListItemIcon sx={{ minWidth: 32 }}><PauseRoundedIcon fontSize="small" color="warning"/></ListItemIcon>
            <ListItemText primary={queuedCount > 0 ? `暂停排队任务 (${queuedCount})` : '暂停排队任务'}/>
          </MenuItem>
        )}
        <MenuItem disabled={busy !== undefined || retryableCount === 0} onClick={() => { setMobileBulkAnchor(null); void retryFailed() }}>
          <ListItemIcon sx={{ minWidth: 32 }}><ReplayRoundedIcon fontSize="small" color="info"/></ListItemIcon>
          <ListItemText primary="重试失败任务"/>
        </MenuItem>
        <Divider/>
        <MenuItem disabled={busy !== undefined || pendingCount === 0} onClick={() => { setMobileBulkAnchor(null); setCleanupTarget('pending'); setBulkAction('cleanup') }}>
          <ListItemIcon sx={{ minWidth: 32 }}><DeleteSweepRoundedIcon fontSize="small" color="error"/></ListItemIcon>
          <ListItemText primary="清除未开始任务"/>
        </MenuItem>
        <MenuItem disabled={mainButtonDisabled} onClick={() => { setMobileBulkAnchor(null); if (mainButtonIsCancel) { setBulkAction('cancel') } else { setCleanupTarget(statusFilter === 'preview' ? 'preview' : 'terminal'); setBulkAction('cleanup') } }}>
          <ListItemIcon sx={{ minWidth: 32 }}><DeleteSweepRoundedIcon fontSize="small" color="error"/></ListItemIcon>
          <ListItemText primary={mainButtonIsCancel ? '清除执行中的任务' : (statusFilter === 'preview' ? '丢弃预演' : '清除终态任务')}/>
        </MenuItem>
        <MenuItem disabled={busy !== undefined || !counts.length} onClick={() => { setMobileBulkAnchor(null); setCleanupTarget('all-tasks'); setBulkAction('cleanup') }}>
          <ListItemIcon sx={{ minWidth: 32 }}><DeleteSweepRoundedIcon fontSize="small" color="error"/></ListItemIcon>
          <ListItemText primary="清除所有任务" sx={{ color: 'error.main' }}/>
        </MenuItem>
        <Divider/>
        <MenuItem onClick={() => { setMobileBulkAnchor(null); navigate('/settings?section=automation') }}>
          <ListItemIcon sx={{ minWidth: 32 }}><ScheduleRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary="定时计划"/>
        </MenuItem>
      </Menu>
    </Box>
  ) : (
    <Stack direction="row" spacing={0.85} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', width: '100%' }}>
      <TextField select size="small" label="状态" value={statusFilter} onChange={event => { setPage(0); setStatusFilter(event.target.value as StatusFilter) }} sx={{ width: 160 }}>
        {statusOptions.map(option => <MenuItem key={option.value} value={option.value}>{option.label}</MenuItem>)}
      </TextField>
      <TextField select size="small" label="类型" value={typeFilter} onChange={event => { setPage(0); setTypeFilter(event.target.value) }} sx={{ width: 140 }}>
        {typeOptions.map(option => <MenuItem key={option.value} value={option.value}>{option.label}</MenuItem>)}
      </TextField>
      {activeFilterCount > 0 && (
        <Button size="small" variant="text" color="inherit" onClick={resetFilters} sx={{ minHeight: 36, whiteSpace: 'nowrap', color: 'text.secondary' }}>
          清除筛选
        </Button>
      )}
      <Box sx={{ flex: 1, minWidth: 8 }}/>
      {queuedCount === 0 && pausedCount > 0 ? (
        <Tooltip title={`继续已暂停任务 (${pausedCount})`}><span><Button size="small" variant="outlined" color="primary" startIcon={<PlayArrowRoundedIcon/>} disabled={busy !== undefined} onClick={() => void resumeQueued()} sx={{ minHeight: 36, px: 1.25, whiteSpace: 'nowrap' }}>继续暂停 ({pausedCount})</Button></span></Tooltip>
      ) : (
        <Tooltip title={queuedCount > 0 ? `暂停排队任务 (${queuedCount})` : '暂停排队任务'}><span><Button size="small" variant="outlined" color="warning" startIcon={<PauseRoundedIcon/>} disabled={busy !== undefined || queuedCount === 0} onClick={() => void pauseQueued()} sx={{ minHeight: 36, px: 1.25, whiteSpace: 'nowrap' }}>{queuedCount > 0 ? `暂停排队 (${queuedCount})` : '暂停排队'}</Button></span></Tooltip>
      )}
      <Tooltip title="重试失败任务"><span><Button size="small" variant="outlined" color="info" startIcon={<ReplayRoundedIcon/>} disabled={busy !== undefined || retryableCount === 0} onClick={() => void retryFailed()} sx={{ minHeight: 36, px: 1.25, whiteSpace: 'nowrap' }}>重试失败</Button></span></Tooltip>
      <Tooltip title="清除未开始任务"><span><Button size="small" variant="outlined" color="error" startIcon={<DeleteSweepRoundedIcon/>} disabled={busy !== undefined || pendingCount === 0} onClick={() => { setCleanupTarget('pending'); setBulkAction('cleanup') }} sx={{ minHeight: 36, px: 1.25, whiteSpace: 'nowrap' }}>清除未开始</Button></span></Tooltip>
      {mainButton}
      <Tooltip title="清除所有任务"><span><Button size="small" variant="contained" color="error" aria-label="清除所有任务" startIcon={<DeleteSweepRoundedIcon/>} disabled={busy !== undefined || !counts.length} onClick={() => { setCleanupTarget('all-tasks'); setBulkAction('cleanup') }} sx={{ minHeight: 36, px: 1.25, whiteSpace: 'nowrap' }}>清除全部</Button></span></Tooltip>
    </Stack>
  )

  return <WorkspacePage title="任务中心" description="统一查看扫描、同步、截图和文件操作等长任务。" stats={stats} filters={filters} loading={!tasks && !error} error={error} primaryActions={[{ key: 'automation-schedules', label: '定时计划', icon: <ScheduleRoundedIcon/>, variant: 'outlined', onClick: () => navigate('/settings?section=automation') }, refreshAction(() => void load(false))]}>
    {tasks && (visible.length === 0 ? <EmptyState title="暂无任务" description="当前筛选条件下没有任务。"/> : <Stack spacing={1}>{visible.map(task => <TaskCard key={task.id} task={task} busy={busy} onMutate={mutate} onCancel={() => setCancelTarget(task)} onDelete={() => setDeleteTarget(task)} onLogs={() => void openLogs(task)} onOpenMovie={(movieId) => { invalidateBridgeCache(`/api/videos/${movieId}`); window.dispatchEvent(new CustomEvent('lmm:invalidate-movie-cache', { detail: { movieId } })); navigate(`/movies/${movieId}`) }}/>)}</Stack>)}
    {tasks && <Stack direction="row" spacing={2} sx={{ mt: 2, alignItems: 'center' }}><Button disabled={page === 0} onClick={() => { setPage(page - 1); scrollMainTo(0, 'smooth') }}>上一页</Button><Typography variant="body2">第 {page + 1} 页 · 共 {total} 项</Typography><Button disabled={(page + 1) * 50 >= total} onClick={() => { setPage(page + 1); scrollMainTo(0, 'smooth') }}>下一页</Button></Stack>}
    <Dialog open={Boolean(cancelTarget)} onClose={busy ? undefined : () => setCancelTarget(undefined)} fullWidth maxWidth="sm"><DialogTitle>清除执行中的任务</DialogTitle><DialogContent dividers><Alert severity="warning">将快速停止“{cancelTarget?.name}”。已经完成并提交的单项不会回滚，未处理项目将停止；历史记录会保留。</Alert></DialogContent><DialogActions><Button onClick={() => setCancelTarget(undefined)} disabled={busy !== undefined}>返回</Button><Button color="error" variant="contained" onClick={() => void cancel()} disabled={busy !== undefined}>清除任务</Button></DialogActions></Dialog>
    <Dialog open={bulkAction === 'cancel'} onClose={busy ? undefined : () => setBulkAction(undefined)} fullWidth maxWidth="sm"><DialogTitle>清除执行中的任务</DialogTitle><DialogContent dividers><Alert severity="warning">将快速停止当前筛选结果中的 {activeCount} 个执行中任务，包括等待中和排队中的任务。历史记录会保留，首页孤立资源请单独处理。</Alert></DialogContent><DialogActions><Button onClick={() => setBulkAction(undefined)} disabled={busy !== undefined}>返回</Button><Button color="error" variant="contained" onClick={() => void cancelVisible()} disabled={busy !== undefined || activeCount === 0}>确认清除</Button></DialogActions></Dialog>
    <Dialog open={bulkAction === 'cleanup'} onClose={busy ? undefined : () => { setBulkAction(undefined); setCleanupTarget(undefined) }} fullWidth maxWidth="sm"><DialogTitle>{cleanupTarget === 'preview' ? '丢弃预演计划' : cleanupTarget === 'pending' ? '清除未开始任务' : cleanupTarget === 'all-tasks' ? '清除所有任务' : '清除终态任务'}</DialogTitle><DialogContent dividers><Alert severity="warning">{cleanupTarget === 'preview' ? `将丢弃 ${previewCount} 个尚未执行的预演计划，每次最多处理 250 个；有资源保护或恢复记录的计划保留。不会修改影片和元数据。` : cleanupTarget === 'pending' ? `将清除 ${pendingCount} 个等待中、排队中或尚未开始的任务。正在执行的任务不会被直接删除。` : cleanupTarget === 'all-tasks' ? '将清除所有已结束任务和未开始任务，包括已完成、错误、已取消、排队和等待中的记录；正在执行或仍有恢复依赖的任务会保留。' : `将清除所有终态任务记录和对应日志；执行中和仍有恢复或快照依赖的任务会保留。`}</Alert></DialogContent><DialogActions><Button onClick={() => { setBulkAction(undefined); setCleanupTarget(undefined) }} disabled={busy !== undefined}>返回</Button><Button color="error" variant="contained" onClick={() => void cleanup()} disabled={busy !== undefined || (cleanupTarget === 'preview' ? previewCount === 0 : cleanupTarget === 'pending' ? pendingCount === 0 : cleanupTarget === 'all-tasks' ? !counts.length : terminalCount === 0)}>{cleanupTarget === 'preview' ? '确认丢弃' : '确认清除'}</Button></DialogActions></Dialog>
  <Dialog open={Boolean(deleteTarget)} onClose={busy ? undefined : () => setDeleteTarget(undefined)} fullWidth maxWidth="sm"><DialogTitle>{isDisposablePreview(deleteTarget) ? '丢弃预检计划？' : '删除任务记录'}</DialogTitle><DialogContent dividers><Alert severity="warning">{isDisposablePreview(deleteTarget) ? '将丢弃这次未执行的预检计划，不会修改影片、图片、NFO、媒体文件或用户数据。' : '将“'+deleteTarget?.name+'”从任务中心移除。若记录仍被资源保护、孤立资源快照或文件恢复流程引用，系统会保留底层恢复数据和日志，仅隐藏任务历史。活动任务不会被删除，媒体文件和数据库业务数据不受影响。'}</Alert></DialogContent><DialogActions><Button onClick={() => setDeleteTarget(undefined)} disabled={busy !== undefined}>返回</Button><Button color="error" variant="contained" onClick={() => void deleteTask()} disabled={busy !== undefined}>{isDisposablePreview(deleteTarget) ? '丢弃预检' : '删除记录'}</Button></DialogActions></Dialog>
    <Dialog open={Boolean(logs)} onClose={() => { logsAbortRef.current?.abort(); setLogs(undefined) }} fullWidth maxWidth="md"><DialogTitle>任务日志 · {logs ? labelForTaskName(logs.task) : ''}</DialogTitle><DialogContent dividers>{logs?.error && <Alert severity="error" sx={{ mb: 1.5 }}>{logs.error}</Alert>}{!logs?.items ? <Box sx={{ minHeight: 180, display: 'grid', placeItems: 'center' }}><CircularProgress/></Box> : logs.items.length === 0 ? <EmptyState title="暂无日志" description="该任务没有持久日志记录。"/> : <Stack spacing={1}>{logs.items.map(log => <Box key={log.id} sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: '160px 80px minmax(0,1fr)' }, gap: 1.5, py: 1, borderBottom: 1, borderColor: 'divider' }}><Typography variant="caption" color="text.secondary">{formatDate(log.createdAt)}</Typography><TaskStatusBadge status={log.level}/><Typography variant="body2" sx={{ overflowWrap: 'anywhere', wordBreak: 'break-word', whiteSpace: 'pre-wrap', minWidth: 0 }}>{formatTaskLogMessage(log.message)}</Typography></Box>)}</Stack>}</DialogContent><DialogActions><Button startIcon={<ContentCopyRoundedIcon/>} disabled={!logs?.items?.length} onClick={() => { if (!logs?.items?.length) return; const text = logs.items.map(log => `[${formatDate(log.createdAt)}] [${labelForLogLevel(log.level)}] ${formatTaskLogMessage(log.message)}`).join('\n'); void copyTextToClipboard(text).then((copied) => { if (copied) showToast({ message: '已复制任务日志', severity: 'success' }); else showToast({ message: '复制日志失败', severity: 'error' }) }) }}>复制全部日志</Button><Button disabled={!logs?.items?.length || logs.hasMore === false} onClick={async () => { if (!logs?.items?.length) return; const id = logs.task.id; try { const older = await bridge.taskLogs(id, 200, undefined, logs.items[0].id); setLogs(current => current?.task.id === id ? { ...current, items: [...older, ...(current.items ?? [])], hasMore: older.length >= 200 } : current) } catch (reason) { setLogs(current => current?.task.id === id ? { ...current, error: (reason as Error).message } : current) } }}>加载更早日志</Button><Button onClick={() => { logsAbortRef.current?.abort(); setLogs(undefined) }}>关闭</Button></DialogActions></Dialog>
  </WorkspacePage>
}

function TaskCard({ task, busy, onMutate, onCancel, onDelete, onLogs, onOpenMovie }: { task: TaskItem; busy?: number; onMutate: (task: TaskItem, action: 'pause' | 'resume' | 'retry') => void; onCancel: () => void; onDelete: () => void; onLogs: () => void; onOpenMovie: (movieId: number) => void }) {
  const { isMobile } = useMobileLayout()
  const complete = task.status === 'Completed'
  const completedWithErrors = ['CompletedWithErrors', 'CompletedWithWarnings', 'NoResult', 'Blocked'].includes(task.status)
  const failedTask = task.status === 'Failed'
  const isSoftNoData = task.failureCategory === 'SourceNoData' || task.failureCategory === 'NotFound'
  const isHealthSkipped = task.failureCategory === 'HealthSkipped'
  const diagnosticSeverity: 'info' | 'warning' | 'error' = isSoftNoData
    ? 'info'
    : (isHealthSkipped || !failedTask)
      ? 'warning'
      : 'error'
  const terminalCompletion = complete || completedWithErrors
  const isActive = activeStates.includes(task.status)
  const rawProgress = terminalCompletion || task.status === 'PreviewReady' ? 100 : Math.max(0, Math.min(100, task.progress))
  const progress = isActive ? Math.min(99, Math.floor(rawProgress)) : rawProgress
  const completedItems = terminalCompletion ? Math.max(task.completedItems, task.totalItems) : task.completedItems
  const Icon = complete ? CheckCircleRoundedIcon : completedWithErrors || failedTask ? ErrorRoundedIcon : HourglassTopRoundedIcon
  const controllableTypes = ['Scan', 'Sync', 'Screenshot', 'GIF', 'Organizer', 'DeleteMetadata', 'DeleteMedia', 'OrphanResourceScan', 'DeleteResources', 'ActorProfileComplete', 'ImageCacheRebuild']
  const canPause = controllableTypes.includes(task.type) && activeStates.includes(task.status) && task.status !== 'Paused'
  const canResume = controllableTypes.includes(task.type) && ['Paused', 'Retrying'].includes(task.status)
  const canCancel = activeStates.includes(task.status)
  const canRetry = controllableTypes.includes(task.type) && ['Failed', 'Cancelled', 'CompletedWithErrors', 'NoResult', 'Blocked'].includes(task.status)
  const canDelete = terminalStates.includes(task.status)
  const preview = isDisposablePreview(task)
  const noActionableItems = task.status === 'PreviewReady' && task.totalItems === 0
  const progressLabel = noActionableItems ? '无可处理项目 · 预检完成'
    : task.status === 'PreviewReady' ? `预检完成 · ${task.totalItems} 项待确认`
      : `${completedItems}/${task.totalItems} · ${progress.toFixed(0)}%`
  const actionButtons = (compact = false) => (
    <Stack direction="row" spacing={compact ? 0 : 0.25} sx={{ flexShrink: 0, ...(!compact ? { justifyContent: 'flex-end' } : { '& .MuiIconButton-root': { p: 0.4 }, '& .MuiSvgIcon-root': { fontSize: 18 } }) }}>
      {canPause && <Tooltip title="暂停"><span><IconButton size="small" aria-label="暂停任务" disabled={busy === task.id} onClick={() => onMutate(task, 'pause')}><PauseRoundedIcon/></IconButton></span></Tooltip>}
      {canResume && <Tooltip title="继续"><span><IconButton size="small" aria-label="继续任务" disabled={busy === task.id} onClick={() => onMutate(task, 'resume')}><PlayArrowRoundedIcon/></IconButton></span></Tooltip>}
      {canRetry && <Tooltip title="重试"><span><IconButton size="small" aria-label="重试任务" disabled={busy === task.id} onClick={() => onMutate(task, 'retry')}><ReplayRoundedIcon/></IconButton></span></Tooltip>}
      {canCancel && <Tooltip title="取消"><span><IconButton size="small" aria-label="取消任务" color="error" disabled={busy === task.id} onClick={onCancel}><CancelRoundedIcon/></IconButton></span></Tooltip>}
      {(canDelete || preview) && <Tooltip title={preview ? '丢弃预检计划' : '删除记录'}><span><IconButton size="small" aria-label={preview ? '丢弃预检计划' : '删除任务记录'} color="error" disabled={busy === task.id} onClick={onDelete}><DeleteOutlineRoundedIcon/></IconButton></span></Tooltip>}
      <Tooltip title="查看日志"><IconButton size="small" aria-label="查看任务日志" onClick={onLogs}><ListAltRoundedIcon/></IconButton></Tooltip>
    </Stack>
  )
  if (isMobile) {
    return <Card sx={{ p: 1.1 }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.65, minWidth: 0 }}>
        <Icon color={complete ? 'success' : completedWithErrors ? 'warning' : failedTask ? 'error' : 'primary'} sx={{ fontSize: 18, flexShrink: 0 }}/>
        <Typography noWrap sx={{ fontWeight: 700, fontSize: '0.84rem' }}>{labelForType(task.type)}</Typography>
        <Box sx={{ flexShrink: 0 }}><TaskStatusBadge status={task.status}/></Box>
        <Box sx={{ flex: 1 }}/>
        {actionButtons(true)}
      </Box>
      <Box sx={{ mt: 0.45, minWidth: 0 }}>
        {task.currentMovieId
          ? <Typography component="button" type="button" onClick={() => onOpenMovie(task.currentMovieId!)} noWrap title={labelForTaskSubject(task)} sx={{ appearance: 'none', border: 0, bgcolor: 'transparent', p: 0, m: 0, font: 'inherit', fontSize: '0.78rem', color: 'primary.main', cursor: 'pointer', maxWidth: '100%', textAlign: 'left', display: 'block' }}>{labelForTaskSubject(task)}</Typography>
          : <Typography noWrap title={labelForTaskSubject(task)} sx={{ fontSize: '0.78rem' }}>{labelForTaskSubject(task)}</Typography>}
        <Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block', fontSize: '0.68rem' }}>
          {labelForProvider(task)}{task.retryCount ? ` · 重试 ${task.retryCount}` : ''} · {formatDate(task.createdAt)}
        </Typography>
      </Box>
      <Box sx={{ mt: 0.5, display: 'flex', alignItems: 'center', gap: 1 }}>
        <LinearProgress variant="determinate" value={progress} color={progressBarColor(task.status)} sx={{ flex: 1, height: 4, borderRadius: 99 }}/>
        <Typography variant="caption" color="text.secondary" sx={{ flexShrink: 0, fontSize: '0.68rem' }}>{progressLabel}</Typography>
      </Box>
      {task.resultSummary && !task.errorMessage && <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.6 }}>{formatTaskResultSummary(task.resultSummary)}</Typography>}
      {(task.errorMessage || task.failureLabel) && <Alert severity={diagnosticSeverity} action={(failedTask || completedWithErrors) ? <Button color="inherit" size="small" onClick={onLogs} sx={{ whiteSpace: 'nowrap' }}>查看日志</Button> : undefined} sx={{ mt: 0.75 }}>{task.failureLabel ? <><Typography variant="body2" sx={{ fontWeight: 700, fontSize: '0.76rem' }}>{task.provider ? `${task.provider} · ` : ''}{task.failureLabel}</Typography>{(task.proxyMode || task.httpStatus) && <Typography variant="caption" component="div" color="text.secondary">{[task.proxyMode ? `代理模式：${task.proxyMode}` : '', task.httpStatus ? `HTTP ${task.httpStatus}` : ''].filter(Boolean).join(' · ')}</Typography>}{task.failureAdvice && <Typography variant="caption" component="div" color="text.secondary">{task.failureAdvice}</Typography>}{task.errorMessage && <Typography variant="caption" component="div" color="text.secondary" sx={{ mt: 0.25, overflowWrap: 'anywhere' }}>{task.errorMessage}</Typography>}</> : task.errorMessage}</Alert>}
    </Card>
  }
  const inlineResultSummary = task.resultSummary && !task.errorMessage ? formatTaskResultSummary(task.resultSummary) : ''
  const hasDiagnosticBanner = Boolean(task.errorMessage || task.failureLabel)
  const diagnosticSummaryText = task.failureLabel
    ? (task.errorMessage ? `${task.failureLabel}：${task.errorMessage}` : task.failureLabel)
    : (task.errorMessage ?? '')
  const diagnosticTooltipContent = hasDiagnosticBanner ? (
    <Stack spacing={0.5} sx={{ p: 0.25 }}>
      {task.failureLabel && <Typography variant="caption" sx={{ fontWeight: 800, display: 'block', color: 'common.white' }}>{task.failureLabel}</Typography>}
      {task.failureAdvice && <Typography variant="caption" sx={{ display: 'block', color: 'rgba(255,255,255,0.88)' }}>{task.failureAdvice}</Typography>}
      {task.errorMessage && <Typography variant="caption" sx={{ display: 'block', color: 'rgba(255,255,255,0.78)', overflowWrap: 'anywhere' }}>{task.errorMessage}</Typography>}
    </Stack>
  ) : ''
  return <Card sx={{ px: 1.75, py: 1.1 }}><Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: '168px 92px minmax(140px,0.72fr) minmax(180px,1.25fr) minmax(220px,1.25fr) 140px 104px' }, gap: 1.5, alignItems: 'center' }}>
    <Box sx={{ display: 'flex', gap: 1, alignItems: 'center', minWidth: 0 }}><Icon color={complete ? 'success' : completedWithErrors ? 'warning' : failedTask ? 'error' : 'primary'}/><Typography noWrap title={labelForType(task.type)} sx={{ fontWeight: 750 }}>{labelForType(task.type)}</Typography></Box>
    <Box sx={{ display: 'flex', alignItems: 'center', minWidth: 0 }}><TaskStatusBadge status={task.status}/></Box>
    <Box sx={{ minWidth: 0 }}>
      {task.currentMovieId ? <Typography component="button" type="button" onClick={() => onOpenMovie(task.currentMovieId!)} noWrap title={labelForTaskSubject(task)} sx={{ appearance: 'none', border: 0, bgcolor: 'transparent', p: 0, m: 0, font: 'inherit', color: 'primary.main', cursor: 'pointer', maxWidth: '100%', textAlign: 'left', display: 'block', '&:hover': { textDecoration: 'underline' } }}>{labelForTaskSubject(task)}</Typography> : <Typography noWrap title={labelForTaskSubject(task)}>{labelForTaskSubject(task)}</Typography>}
      <Typography variant="caption" color="text.secondary" noWrap sx={{ display: 'block' }}>{labelForProvider(task)}{task.retryCount ? ` · 重试 ${task.retryCount}` : ''}</Typography>
    </Box>
    <Box sx={{ minWidth: 0, pl: 1.5, borderLeft: 1, borderColor: 'divider', display: 'flex', alignItems: 'center' }}>
      {hasDiagnosticBanner ? (
        <Tooltip title={diagnosticTooltipContent} arrow placement="top-start" slotProps={{ tooltip: { sx: { maxWidth: 460 } } }}>
          <Box
            sx={(theme) => {
              const palette = diagnosticSeverity === 'error'
                ? theme.palette.error
                : diagnosticSeverity === 'info'
                  ? theme.palette.info
                  : theme.palette.warning
              return {
                display: 'inline-flex',
                alignItems: 'center',
                gap: 0.6,
                maxWidth: '100%',
                minWidth: 0,
                px: 1,
                py: 0.35,
                borderRadius: 1.25,
                border: 1,
                borderColor: alpha(palette.main, theme.palette.mode === 'dark' ? 0.42 : 0.32),
                bgcolor: alpha(palette.main, theme.palette.mode === 'dark' ? 0.16 : 0.08),
                color: theme.palette.mode === 'dark' ? palette.light : palette.dark,
                cursor: 'default',
              }
            }}
          >
            {diagnosticSeverity === 'info'
              ? <InfoOutlinedIcon sx={{ fontSize: 15, flexShrink: 0 }}/>
              : diagnosticSeverity === 'warning'
                ? <WarningAmberRoundedIcon sx={{ fontSize: 15, flexShrink: 0 }}/>
                : <ErrorRoundedIcon sx={{ fontSize: 15, flexShrink: 0 }}/>}
            <Typography variant="caption" noWrap sx={{ fontWeight: 650, minWidth: 0, overflow: 'hidden', textOverflow: 'ellipsis' }}>
              {diagnosticSummaryText}
            </Typography>
          </Box>
        </Tooltip>
      ) : inlineResultSummary ? (
        <Tooltip title={inlineResultSummary}>
          <Typography variant="caption" color="text.secondary" noWrap sx={{ minWidth: 0, display: 'block' }}>
            {inlineResultSummary}
          </Typography>
        </Tooltip>
      ) : (
        <Typography variant="caption" color="text.disabled">—</Typography>
      )}
    </Box>
    <Box><LinearProgress variant="determinate" value={progress} color={progressBarColor(task.status)}/><Typography variant="caption" color="text.secondary">{progressLabel}</Typography></Box>
    <Typography variant="body2" color="text.secondary" noWrap sx={{ fontVariantNumeric: 'tabular-nums' }}>{formatDate(task.createdAt)}</Typography>
    {actionButtons(false)}
  </Box></Card>
}

function progressBarColor(status: string): 'primary' | 'success' | 'warning' | 'error' {
  if (status === 'Failed' || status === 'Blocked') return 'error'
  if (['CompletedWithErrors', 'CompletedWithWarnings', 'NoResult', 'Paused', 'Cancelled'].includes(status)) return 'warning'
  if (status === 'Completed') return 'success'
  return 'primary'
}

function matchesStatus(task: TaskItem, filter: StatusFilter) {
  if (filter === 'all') return true
  if (filter === 'active') return activeStates.includes(task.status)
  if (filter === 'preview') return task.status === 'PreviewReady'
  if (filter === 'completed') return task.status === 'Completed'
  if (filter === 'warning') return ['CompletedWithErrors', 'CompletedWithWarnings'].includes(task.status)
  if (filter === 'attention') return ['Failed', 'Blocked', 'NoResult'].includes(task.status)
  if (filter === 'failed') return task.status === 'Failed'
  return task.status === 'Cancelled'
}

function matchesType(task: TaskItem, filter: string, options: TaskTypeOption[]) {
  if (filter === 'all') return true
  const option = options.find(item => item.value === filter)
  return option ? option.types.includes(task.type) : task.type === filter
}

function labelForType(type: string) {
  return taskNames[type] || type
}

function labelForTaskName(task: TaskItem) {
  const raw = task.name?.trim() ?? ''
  if (!raw || raw === task.type || taskNames[raw]) return labelForType(task.type)
  return raw
}

function labelForTaskSubject(task: TaskItem) {
  const name = labelForTaskName(task)
  if (task.currentMovieId || name !== labelForType(task.type)) return name
  if (task.type === 'VisualDuplicateScan') {
    if (task.stage === 'extracting') return '视频指纹提取'
    if (task.stage === 'clustering') return '相似度聚类比对'
    if (task.status === 'Completed' || task.stage === 'completed') return '全库视觉指纹扫描'
    return '后台视觉查重'
  }
  if (task.type === 'VisualDuplicateVerify') return '多文件画面复核'
  return name
}

const scanProviderNames: Record<string, string> = {
  RemoteCloud: '远程网盘扫描',
  CloudMount: '网盘挂载扫描',
  Local: '本地扫描',
  Mixed: '多库扫描',
}

function labelForProvider(task: TaskItem) {
  const raw = task.provider?.trim() ?? ''
  if (!raw) return sourceNames[task.type] || '本地任务'
  if (task.type === 'Scan' && scanProviderNames[raw]) return scanProviderNames[raw]
  if (raw === 'Auto') return '自动选择'
  if (raw === 'Direct') return '直连'
  if (raw === 'Composite') return '多源聚合'
  if (raw === 'LocalSidecar') return '本地 NFO/图片'
  if (task.type === 'SidecarImport' && /^[A-Za-z0-9._-]+$/.test(raw)) return '本地 NFO/图片'
  return raw
}

function formatDate(value: string) {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  const twoDigits = (part: number) => part.toString().padStart(2, '0')
  return `${date.getFullYear()}-${twoDigits(date.getMonth() + 1)}-${twoDigits(date.getDate())} ${twoDigits(date.getHours())}:${twoDigits(date.getMinutes())}:${twoDigits(date.getSeconds())}`
}
