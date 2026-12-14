import BackupRoundedIcon from '@mui/icons-material/BackupRounded'
import ChevronLeftRoundedIcon from '@mui/icons-material/ChevronLeftRounded'
import ChevronRightRoundedIcon from '@mui/icons-material/ChevronRightRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import CloudDownloadRoundedIcon from '@mui/icons-material/CloudDownloadRounded'
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded'
import DarkModeRoundedIcon from '@mui/icons-material/DarkModeRounded'
import DnsRoundedIcon from '@mui/icons-material/DnsRounded'
import DriveFileRenameOutlineRoundedIcon from '@mui/icons-material/DriveFileRenameOutlineRounded'
import ExtensionRoundedIcon from '@mui/icons-material/ExtensionRounded'
import FactCheckRoundedIcon from '@mui/icons-material/FactCheckRounded'
import FeedbackOutlinedIcon from '@mui/icons-material/FeedbackOutlined'
import FolderRoundedIcon from '@mui/icons-material/FolderRounded'
import InfoOutlinedIcon from '@mui/icons-material/InfoOutlined'
import KeyboardRoundedIcon from '@mui/icons-material/KeyboardRounded'
import LightModeRoundedIcon from '@mui/icons-material/LightModeRounded'
import MonitorHeartRoundedIcon from '@mui/icons-material/MonitorHeartRounded'
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded'
import PermMediaRoundedIcon from '@mui/icons-material/PermMediaRounded'
import PlayCircleOutlineRoundedIcon from '@mui/icons-material/PlayCircleOutlineRounded'
import PublishedWithChangesRoundedIcon from '@mui/icons-material/PublishedWithChangesRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import RestoreRoundedIcon from '@mui/icons-material/RestoreRounded'
import ScheduleRoundedIcon from '@mui/icons-material/ScheduleRounded'
import TuneRoundedIcon from '@mui/icons-material/TuneRounded'
import VisibilityOffRoundedIcon from '@mui/icons-material/VisibilityOffRounded'
import VisibilityRoundedIcon from '@mui/icons-material/VisibilityRounded'
import { Alert, Box, Button, ButtonBase, Card, CardContent, Chip, CircularProgress, Dialog, DialogActions, DialogContent, DialogContentText, DialogTitle, Divider, FormControlLabel, IconButton, InputAdornment, LinearProgress, List, ListItemButton, ListItemIcon, ListItemText, MenuItem, Paper, Stack, Switch, Table, TableBody, TableCell, TableContainer, TableHead, TableRow, TextField, Tooltip, Typography, type SwitchProps } from '@mui/material'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { showToast } from '@/services/toast'
import { copyTextToClipboard } from '@/utils/clipboard'
import { scrollMainTo } from '@/utils/mainScroll'
import { alpha } from '@mui/material/styles'
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useBlocker, useNavigate, useSearchParams } from 'react-router'
import { appConfirm } from '@/components/AppConfirmDialog'
import { AuthorizedDirectoryDialog } from '@/components/AuthorizedDirectoryDialog'
import { BrandMark } from '@/components/BrandMark'
import { DesktopOneClickUpdateButton, DesktopUpdateProgressPanel, useDesktopOneClickUpdate } from '@/components/DesktopUpdateAction'
import { HelpTip } from '@/components/HelpTip'
import { AccessLockSettingsSection } from '@/components/AccessLockSettingsSection'
import { HealthMeter, SurfaceSection } from '@/components/ProductComponents'
import { normalizeMetadataHealthFields } from '@/components/workspace/MetadataHealthRulesDialog'
import { DangerConfirmDialog } from '@/components/workspace/DangerConfirmDialog'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { WorkspacePage } from '@/components/workspace/Workspace'

const UNIFIED_CONTAINER_PROXY_RELAY_URL = 'http://host.docker.internal:47839'

const settingsSwitchSx: SwitchProps['sx'] = {
  width: 45,
  height: 27,
  p: 0.5,
  '& .MuiSwitch-switchBase': {
    p: 0.5,
    '&.Mui-checked': {
      transform: 'translateX(18px)',
      color: '#fff',
      '& + .MuiSwitch-track': { backgroundColor: 'primary.main', opacity: 1 },
    },
  },
  '& .MuiSwitch-thumb': { width: 19, height: 19, boxShadow: 1 },
  '& .MuiSwitch-track': { borderRadius: 13.5, backgroundColor: 'grey.400', opacity: 1 },
}

function SettingSwitch(props: SwitchProps) {
  return <Switch {...props} sx={props.sx || settingsSwitchSx}/>
}
import { buildInfo } from '@/buildInfo'
import { normalizeMovieWallDisplay, readCachedMovieWallDisplay, withLatestMovieWallDisplay, writeCachedMovieWallDisplay } from '@/components/workspace/movieWallDisplay'
import { bridge, currentClientRuntime, type ClientRuntimeSettings } from '@/services/bridge'
import { desktopPlatform } from '@/services/desktopPlatform'
import { buildCustomPlayerHref, loadWebDesktopPlayerConfig, saveWebDesktopPlayerConfig, type WebDesktopPlayerKind } from '@/services/externalPlayerLinks'
import { clientCapabilities, SERVER_MEDIA_STORAGE_ROOT } from '@/services/clientPlatform'
import { getFrontendErrorSnapshot } from '@/services/frontendErrorBuffer'
import { flushPerformanceEvents, savePerformanceDiagnosticsPreference, startBrowserPerformanceObservers } from '@/services/performanceDiagnostics'
import { describeFolder, FNOS_AUTH_FALLBACK_HINT, openFnosAppSettings, selectFile, selectFolder } from '@/services/pathPicker'
import { classifyNoticeSeverity, type NoticeSeverity } from '@/services/noticeSeverity'
import { formatVisiblePath, useVisiblePathMappings } from '@/services/visiblePath'
import { cancelDesktopExitWatchdog, closeDesktopApp, destroyDesktopWindow, hideDesktopWindow, onDesktopCloseRequested, pauseDesktopExitWatchdog } from '@/services/desktopWindow'
import { confirmExitIfTasksRunning, runAutoBackupIfDue } from '@/services/desktopShutdown'
import { useColorMode } from '@/themes/ThemeContext'
import { formatBytes, pathBaseName } from '@/utils/format'
import {
  CODED_RENAME_TOKENS as codedRenameTokens,
  RENAME_SEPARATOR_CHOICES as renameSeparatorChoices,
  UNCODED_RENAME_TOKENS as uncodedRenameTokens,
  extractOrderedRenameTokens,
  moveRenameToken,
  renameTemplateDisplay,
  renameTemplateValue,
  renameTemplateWithImplicitSeparators,
  reorderRenameTokens,
  toggleRenameToken,
} from '@/utils/renameTemplate'
import { shouldShowRemoteRecovery } from '@/services/remoteRecovery'
import { serialPoll } from '@/services/serialPoll'
import { getCachedUpdateCheckResult, LMM_UPDATE_CHECK_EVENT, openExternalUrl, openFeedbackPage, publishUpdateCheckResult } from '@/services/updateCheck'
import { buildScraperComposeYaml } from '@/utils/scraperComposeTemplate'
import type { BridgeHealth } from '@/types/media'
import { type AmaneCookieTestStatus, type AmaneRemoteCookieStatus, type AmaneSettings, type AmaneSiteCookies, type AmaneSiteCookieTestItem, type AmaneToolStatus, type AutomationPlanRun, type AutoProxyStatus, type BackupValidation, type DataBackupSettings, type DataSafetyOverview, type DiagnosticCheck, type FfmpegPluginSettings, type FfmpegToolStatus, type FnosScraperDeployAction, type FnosScraperDeployStatus, type JavBusMirrorBatchTestResult, type JavBusSettings, type JavinizerSettings, type LocalDockerScraperLogs, type LocalDockerScrapersStatus, type ScraperPortCheckResult, type MediaStorageSettings, type MetaTubeSettings, type PersonDetectionStatus, type PlaybackSettings, type ProviderDiagnosticResult, type ProviderNetworkSettings, type RenameSettings, type RuntimeLogStatus, type RuntimeStorageInfo, type ScanSettings, type ScraperServiceVersion, type ScraperVersionsOverview, type SystemDiagnostic, type SystemSettings, type UnifiedSettings, type UpdateCheckResult, type WebMetadataSettings } from '@/types/settings'
import type { ImageCachePreview } from '@/types/media'
import type { MediaDirectoryListing } from '@/types/settings'

const categories = [
  ['general', '常规与外观'], ['dataServer', '数据服务器'], ['playback', '播放器'],
  ['plugins', '插件中心'], ['rename', '重命名'], ['mediaStorage', '媒体资源'], ['shortcuts', '快捷键'], ['data', '数据与备份'], ['automation', '自动化任务'], ['diagnostics', '系统诊断'], ['about', '关于'],
] as const

type Category = (typeof categories)[number][0]

const getMobileCategoryMeta = (isDesktop: boolean): Record<Category, { subtitle: string; icon: ReactNode; color: string }> => ({
  general: { subtitle: isDesktop ? '浅色深色、影片墙、语言与托盘' : '浅色深色、影片墙与语言', icon: <TuneRoundedIcon fontSize="small"/>, color: '#5856D6' },
  dataServer: { subtitle: '服务器连接方式与局域网模式', icon: <DnsRoundedIcon fontSize="small"/>, color: '#0EA5E9' },
  playback: { subtitle: '播放窗口、快进快退与进度', icon: <PlayCircleOutlineRoundedIcon fontSize="small"/>, color: '#0A84FF' },
  plugins: { subtitle: 'Amane / MetaTube / Javinizer / JavBus / FFmpeg', icon: <ExtensionRoundedIcon fontSize="small"/>, color: '#8B5CF6' },
  mediaStorage: { subtitle: '存储位置、扫描同步与缓存清理', icon: <PermMediaRoundedIcon fontSize="small"/>, color: '#F59E0B' },
  rename: { subtitle: '有番号/无番号命名模板与词表', icon: <DriveFileRenameOutlineRoundedIcon fontSize="small"/>, color: '#10B981' },
  automation: { subtitle: '定时扫描、清理与运行记录', icon: <ScheduleRoundedIcon fontSize="small"/>, color: '#06B6D4' },
  data: { subtitle: '自动备份、定时备份与恢复', icon: <BackupRoundedIcon fontSize="small"/>, color: '#22C55E' },
  shortcuts: { subtitle: isDesktop ? '桌面快捷键与全局热键' : '网页播放与浏览快捷键', icon: <KeyboardRoundedIcon fontSize="small"/>, color: '#EC4899' },
  diagnostics: { subtitle: '源连通性、性能诊断与测试', icon: <MonitorHeartRoundedIcon fontSize="small"/>, color: '#EF4444' },
  about: { subtitle: '版本信息、数据库状态与更新', icon: <InfoOutlinedIcon fontSize="small"/>, color: '#6366F1' },
})

const mobileCategoryGroups: ReadonlyArray<{ title: string; keys: ReadonlyArray<Category> }> = [
  { title: '观影与显示', keys: ['general', 'playback'] },
  { title: '服务与媒体', keys: ['dataServer', 'plugins', 'mediaStorage', 'rename'] },
  { title: '维护与系统', keys: ['automation', 'data', 'shortcuts', 'diagnostics', 'about'] },
]
type LeaveAction = 'save' | 'discard'
type LeaveIntent = 'none' | 'route' | 'window'
const stable = (value: unknown) => JSON.stringify(value)
const clone = <T,>(value: T): T => JSON.parse(JSON.stringify(value)) as T
type SaveState = 'idle' | 'saving' | 'saved' | 'error'
const hasTextualChange = (before: unknown, after: unknown): boolean => {
  if (typeof before !== typeof after) return true
  if (typeof before === 'string' || typeof before === 'number') return before !== after
  if (!before || !after || typeof before !== 'object' || typeof after !== 'object') return false
  const beforeRecord = before as Record<string, unknown>
  const afterRecord = after as Record<string, unknown>
  const keys = new Set([...Object.keys(beforeRecord), ...Object.keys(afterRecord)])
  for (const key of keys) {
    const left = beforeRecord[key]
    const right = afterRecord[key]
    if (typeof left === 'string' || typeof left === 'number' || typeof right === 'string' || typeof right === 'number') {
      if (left !== right) return true
    } else if (hasTextualChange(left, right)) {
      return true
    }
  }
  return false
}
function SettingRow({ label, description, helpTip, helpHeading, control }: { label: string; description?: string; helpTip?: string; helpHeading?: string; control: ReactNode }) {
  return <Box sx={{
    display: { xs: 'flex', md: 'grid' },
    flexWrap: { xs: 'wrap', md: 'nowrap' },
    gridTemplateColumns: { md: 'minmax(0,1fr) minmax(220px, 48%)' },
    columnGap: { xs: 1.25, md: 2 },
    rowGap: { xs: 0.65, md: 0 },
    alignItems: 'center',
    justifyContent: { xs: 'space-between', md: 'stretch' },
    py: { xs: 0.65, md: 0.5 },
    minWidth: 0,
  }}>
    <Box sx={{ flex: { xs: '1 1 165px', md: 'initial' }, minWidth: 0 }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5, flexWrap: 'wrap' }}>
        <Typography variant="body2" sx={{ fontWeight: { xs: 600, md: 700 } }}>{label}</Typography>
        {helpTip && <HelpTip heading={helpHeading} title={helpTip}/>}
      </Box>
      {description && <Typography variant="caption" color="text.secondary" sx={{ display: 'block', lineHeight: 1.35 }}>{description}</Typography>}
    </Box>
    <Box sx={{
      flex: { xs: '0 0 auto', md: 'initial' },
      maxWidth: '100%',
      justifySelf: { md: 'end' },
      width: { xs: 'auto', md: '100%' },
      minWidth: 0,
      display: 'flex',
      alignItems: 'center',
      justifyContent: 'flex-end',
      '& > .MuiSwitch-root, & > .MuiFormControlLabel-root': { ml: 'auto' },
    }}>{control}</Box>
  </Box>
}
const mediaStorageFallbackNoticeKey = 'lmm.mediaStorageFallbackNotice.v1'
const emptyDataSafetyOverview: DataSafetyOverview = { databasePath: '', databaseBytes: 0, configDatabasePath: '', backupDirectory: '', cacheDirectory: '', logDirectory: '', backupCount: 0 }

type AutomationDraft = { name: string; description: string; kind: 'interval' | 'daily' | 'weekly' | 'manual'; intervalHours: string; runAt: string; day: string; enabled: boolean }
const automationDays = [{ value: 1, label: '周一' }, { value: 2, label: '周二' }, { value: 4, label: '周三' }, { value: 8, label: '周四' }, { value: 16, label: '周五' }, { value: 32, label: '周六' }, { value: 64, label: '周日' }]
const automationKindLabel = (kind: string) => ({ interval: '每隔 N 小时', daily: '每天', weekly: '每周', manual: '手动' }[kind] || '手动')
const automationScheduleLabel = (schedule: { scheduleKind: string; intervalMinutes?: number | null; runAt?: string | null; daysOfWeekMask: number }) => {
  if (schedule.scheduleKind === 'interval') {
    const minutes = schedule.intervalMinutes || 0
    return minutes >= 60 && minutes % 60 === 0 ? `每 ${minutes / 60} 小时` : `每 ${minutes} 分钟`
  }
  if (schedule.scheduleKind === 'weekly') {
    const day = automationDays.find(item => item.value === (schedule.daysOfWeekMask & 127))
    return `${day?.label || '每周'} ${schedule.runAt || '未设置'}`
  }
  return schedule.scheduleKind === 'daily' ? `${schedule.runAt || '未设置'}` : '手动'
}
function formatCompactNextRun(value?: string | null) {
  if (!value) return '未安排'
  const d = new Date(value)
  if (!Number.isFinite(d.getTime())) return '未安排'
  const pad2 = (n: number) => String(n).padStart(2, '0')
  const offsetMatch = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::\d{2}(?:\.\d+)?)?(Z|[+-]\d{2}:\d{2})$/i.exec(value.trim())
  if (offsetMatch) {
    const [, yyyy, mm, dd, hh, mi, offsetToken] = offsetMatch
    let serverOffsetMinutes = 0
    let offsetLabel = 'UTC'
    if (offsetToken.toUpperCase() !== 'Z') {
      const sign = offsetToken.startsWith('-') ? -1 : 1
      const [oh, om] = offsetToken.slice(1).split(':').map(Number)
      serverOffsetMinutes = sign * ((oh || 0) * 60 + (om || 0))
      const absH = Math.trunc(Math.abs(serverOffsetMinutes) / 60)
      const absM = Math.abs(serverOffsetMinutes) % 60
      offsetLabel = `UTC${sign >= 0 ? '+' : '-'}${absH}${absM > 0 ? `:${pad2(absM)}` : ''}`
    }
    const browserOffsetMinutes = -d.getTimezoneOffset()
    const baseText = `${yyyy}/${mm}/${dd} ${hh}:${mi}`
    return serverOffsetMinutes === browserOffsetMinutes ? baseText : `${baseText}（设备 ${offsetLabel}）`
  }
  return `${d.getFullYear()}/${pad2(d.getMonth() + 1)}/${pad2(d.getDate())} ${pad2(d.getHours())}:${pad2(d.getMinutes())}`
}
const automationStatusLabel = (status?: string | null) => ({ Completed: '本周期完成', CompletedWithWarnings: '完成（有提示）', Success: '本周期完成', Running: '正在执行', Preparing: '准备中', Failed: '执行失败', Blocked: '已阻塞', Cancelled: '已取消', Skipped: '已跳过', Pending: '等待执行', Paused: '已暂停' }[status || ''] || '尚未执行')
const automationRunStatusLabel = (status?: string | null) => ({ Completed: '完成', CompletedWithWarnings: '完成（有提示）', Success: '完成', Running: '正在执行', Preparing: '准备中', Failed: '失败', Blocked: '已阻塞', Cancelled: '已取消', Skipped: '已跳过', Pending: '等待执行', Paused: '已暂停' }[status || ''] || (status || '未知'))
const automationRunStatusTone = (status?: string | null): 'success' | 'warning' | 'error' | 'info' | 'neutral' => {
  if (status === 'Completed' || status === 'Success') return 'success'
  if (status === 'CompletedWithWarnings' || status === 'Skipped' || status === 'Paused') return 'warning'
  if (status === 'Failed' || status === 'Blocked') return 'error'
  if (status === 'Running' || status === 'Preparing' || status === 'Pending') return 'info'
  return 'neutral'
}
function formatRunDuration(startedAt?: string | null, finishedAt?: string | null) {
  if (!startedAt) return '—'
  if (!finishedAt) return '执行中'
  const ms = new Date(finishedAt).getTime() - new Date(startedAt).getTime()
  if (!Number.isFinite(ms) || ms < 0) return '—'
  if (ms < 1000) return '< 1 秒'
  const totalSec = Math.round(ms / 1000)
  if (totalSec < 60) return `${totalSec} 秒`
  const min = Math.floor(totalSec / 60)
  const sec = totalSec % 60
  return sec > 0 ? `${min} 分 ${sec} 秒` : `${min} 分钟`
}
const automationRunLabel = (run: { scheduleId: number; scheduleKey: string }, plans: Awaited<ReturnType<typeof bridge.automationPlans>>) => {
  for (const plan of plans) {
    const schedule = plan.schedules.find(item => item.id === run.scheduleId)
    if (schedule) return plan.schedules.length > 1 ? `${plan.name} · ${schedule.name}` : plan.name
  }
  return ({ incremental: '增量执行', full: '全量执行', default: '自动化计划' }[run.scheduleKey] || run.scheduleKey || '自动化计划')
}

function AutomationSection() {
  const navigate = useNavigate()
  const { isMobile } = useMobileLayout()
  const [allPlans, setAllPlans] = useState<Awaited<ReturnType<typeof bridge.automationPlans>>>([])
  const plans = useMemo(() => allPlans.filter(plan => plan.planKey !== 'database_backup'), [allPlans])
  const [tab, setTab] = useState<'builtIn' | 'runs'>('builtIn')
  const [busyKeys, setBusyKeys] = useState<string[]>([])
  const [editing, setEditing] = useState<{ planId: number; scheduleId: number } | null>(null)
  const [draft, setDraft] = useState<AutomationDraft>({ name: '', description: '', kind: 'manual', intervalHours: '1', runAt: '', day: '1', enabled: false })
  const [draftBaseline, setDraftBaseline] = useState('')
  const [runs, setRuns] = useState<AutomationPlanRun[]>([])
  const [runPlanFilter, setRunPlanFilter] = useState('all')
  const [runStatusFilter, setRunStatusFilter] = useState('all')
  const [runPage, setRunPage] = useState(0)
  const [runsLoading, setRunsLoading] = useState(false)
  const [cleanupItems, setCleanupItems] = useState<Awaited<ReturnType<typeof bridge.automationCleanupItems>>>([])
  const [cleanupLoadError, setCleanupLoadError] = useState('')
  const setMessage = useCallback((msg: string) => {
    if (!msg || msg === '保存中…' || msg === '正在触发执行…') return
    showToast({
      message: msg,
      severity: classifyNoticeSeverity(msg, 'info'),
    })
  }, [])
  const load = useCallback(async () => { const nextPlans = await bridge.automationPlans(); setAllPlans(nextPlans) }, [])
  const loadRuns = useCallback(async () => {
    setRunsLoading(true)
    try { setRuns(await bridge.automationAllRuns()) }
    catch (reason) { setMessage((reason as Error).message) }
    finally { setRunsLoading(false) }
  }, [])
  useEffect(() => { void load().catch(reason => setMessage((reason as Error).message)) }, [load])
  useEffect(() => { if (tab === 'runs') void loadRuns() }, [tab, loadRuns])
  const setBusy = (key: string, value: boolean) => setBusyKeys(current => value ? [...new Set([...current, key])] : current.filter(item => item !== key))
  const toggle = async (id: number, enabled: boolean) => {
    const key = `plan-${id}`
    if (busyKeys.includes(key)) return
    setBusy(key, true); setMessage('保存中…')
    try {
      await bridge.automationPlanEnabled(id, enabled)
      const target = plans.find(plan => plan.id === id)
      if (target) {
        for (const schedule of target.schedules) {
          if (schedule.isEnabled !== enabled) await bridge.automationSchedule(schedule.id, { isEnabled: enabled, scheduleKind: schedule.scheduleKind as 'interval' | 'daily' | 'weekly' | 'manual', intervalMinutes: schedule.intervalMinutes, runAt: schedule.runAt, daysOfWeekMask: schedule.daysOfWeekMask })
        }
      }
      await load(); setMessage('自动化设置已保存')
    }
    catch (reason) { await load().catch(() => undefined); setMessage(`保存失败：${(reason as Error).message}`) }
    finally { setBusy(key, false) }
  }
  const toggleBuiltInSchedule = async (plan: (typeof plans)[number], schedule: (typeof plans)[number]['schedules'][number], enabled: boolean) => {
    if (plan.schedules.length === 1) return toggle(plan.id, enabled)
    const key = `schedule-${schedule.id}`
    if (busyKeys.includes(key)) return
    setBusy(key, true); setMessage('保存中…')
    try {
      await bridge.automationSchedule(schedule.id, { isEnabled: enabled, scheduleKind: schedule.scheduleKind as 'interval' | 'daily' | 'weekly' | 'manual', intervalMinutes: schedule.intervalMinutes, runAt: schedule.runAt, daysOfWeekMask: schedule.daysOfWeekMask })
      if (enabled && !plan.isEnabled) await bridge.automationPlanEnabled(plan.id, true)
      if (!enabled && plan.isEnabled && plan.schedules.every(item => item.id === schedule.id ? !enabled : !item.isEnabled)) await bridge.automationPlanEnabled(plan.id, false)
      await load(); setMessage('自动化设置已保存')
    } catch (reason) { await load().catch(() => undefined); setMessage(`保存失败：${(reason as Error).message}`) }
    finally { setBusy(key, false) }
  }
  const runNow = async (plan: (typeof plans)[number], schedule: (typeof plans)[number]['schedules'][number]) => {
    const key = `run-${schedule.id}`
    if (busyKeys.includes(key)) return
    setBusy(key, true); setMessage('正在触发执行…')
    try {
      const result = await bridge.runAutomationScheduleNow(plan.id, schedule.id)
      await load()
      if (tab === 'runs') await loadRuns()
      setMessage(result.message || '已触发立即执行')
    } catch (reason) {
      setMessage(`触发失败：${(reason as Error).message}`)
    } finally {
      setBusy(key, false)
    }
  }
  const openSchedule = (plan: (typeof plans)[number], schedule: (typeof plans)[number]['schedules'][number]) => {
    const nextDraft = { name: schedule.name, description: plan.description || '', kind: schedule.scheduleKind as AutomationDraft['kind'], intervalHours: String(Math.max(1, Math.round((schedule.intervalMinutes || 60) / 60))), runAt: schedule.runAt || '', day: String(automationDays.find(item => item.value === (schedule.daysOfWeekMask & 127))?.value || 1), enabled: plan.schedules.length === 1 ? (plan.isEnabled && schedule.isEnabled) : schedule.isEnabled }
    setEditing({ planId: plan.id, scheduleId: schedule.id }); setDraft(nextDraft); setDraftBaseline(stable(nextDraft))
    if (plan.planKey === 'cleanup') {
      setCleanupLoadError(''); setCleanupItems([])
      void bridge.automationCleanupItems().then(setCleanupItems).catch(reason => setCleanupLoadError((reason as Error).message))
    }
  }
  const save = async () => {
    if (!editing) return
    const interval = Math.max(1, Number(draft.intervalHours) || 0)
    if (draft.kind === 'interval' && !interval) return setMessage('请输入大于 0 的间隔小时数。')
    if (draft.kind !== 'interval' && draft.kind !== 'manual' && !/^([01]\d|2[0-3]):[0-5]\d$/.test(draft.runAt)) return setMessage('请输入有效的时间，格式为 HH:mm。')
    const scheduleValue = { isEnabled: draft.enabled, scheduleKind: draft.kind, intervalMinutes: draft.kind === 'interval' ? interval * 60 : null, runAt: draft.kind === 'daily' || draft.kind === 'weekly' ? draft.runAt : null, daysOfWeekMask: draft.kind === 'weekly' ? Number(draft.day) : 127 } as const
    const key = `schedule-${editing.scheduleId}`
    setBusy(key, true); setMessage('保存中…')
    try {
      await bridge.automationSchedule(editing.scheduleId, scheduleValue)
      const targetPlan = plans.find(plan => plan.id === editing.planId)
      if (targetPlan) {
        if (draft.enabled && !targetPlan.isEnabled) {
          await bridge.automationPlanEnabled(targetPlan.id, true)
        } else if (!draft.enabled && targetPlan.isEnabled
          && targetPlan.schedules.every(item => item.id === editing.scheduleId ? false : !item.isEnabled)) {
          await bridge.automationPlanEnabled(targetPlan.id, false)
        }
      }
      setEditing(null); await load(); setMessage('配置已保存')
    } catch (reason) { setMessage(`保存失败：${(reason as Error).message}`) }
    finally { setBusy(key, false) }
  }
  const closeEditor = () => {
    if (stable(draft) === draftBaseline) { setEditing(null); return }
    void appConfirm({ title: '放弃未保存修改', message: '配置尚未保存，确定放弃修改吗？', confirmText: '放弃修改', tone: 'warning' })
      .then((confirmed) => { if (confirmed) setEditing(null) })
  }
  const editingPlan = editing?.planId ? plans.find(plan => plan.id === editing.planId) : undefined
  const explanation = editingPlan?.planKey === 'health_check'
    ? (draft.name.includes('增量') ? '仅执行数据库关联、路径与任务状态轻量检查，扫描只记录问题，不自动修改任何数据。' : '执行完整只读健康检查并刷新快照，按媒体库类型区分检查口径，不自动修复或删除数据。')
    : editingPlan?.planKey === 'actor_profile_complete'
      ? '按批次补全缺失头像或基础资料的演员（优先使用 Amane / MetaTube 缓存头像），不会覆盖已手动编辑的字段。'
      : editingPlan?.planKey === 'smart_auto_tag'
        ? '扫描文件名后缀与同目录外挂字幕，自动补打字幕 / AI-破解 / 无码 / 有码标签；尊重人工纠错记忆且绝不自动打评分标签。'
        : editingPlan?.planKey === 'orphan_resource_scan'
          ? '定期只读扫描磁盘孤立资源并刷新统计，不会自动删除任何文件。'
          : editingPlan?.planKey === 'missing_screenshot_backfill'
            ? '为尚无截图的本地影片按批补抽最佳截图（自动跳过网盘与挂载库以防风控）；普通/文件夹库缺少封面时自动选择最佳截图为封面，标准库绝不覆盖已有海报/背景图。'
            : draft.name.includes('增量') ? '定期检查本地媒体库中新增或发生变化的文件（网盘与挂载库由各自的「定时全量扫」独立控制）；不会删除正式影片，也不会覆盖评分、收藏和标签。'
            : draft.name.includes('全库') ? '遍历本地媒体库并核对文件与数据库状态（网盘与挂载库由各自的「定时全量扫」独立控制）；不会自动删除原始影片或个人数据。'
            : draft.name.includes('元数据') ? '检查标准媒体库中资料缺失的影片并补充已有来源支持的内容；完整资料会跳过，不强制重同步、不覆盖人工修改、评分、收藏、标签或有效图片。'
            : draft.name.includes('清理') ? '按固定规则分批清理所有到期任务历史、超过 30 天的应用与运行历史日志、超过 24 小时的日志导出临时包、到期补全报告及过期临时目录；不会清理原始影片、正式图片、NFO、数据库文件、WAL 或个人数据。'
            : '配置该自动化计划的执行周期和时间。'
  const runEntries = useMemo(() => runs.map(item => ({
    run: item,
    label: automationRunLabel(item, allPlans),
  })), [runs, allPlans])
  const runPlanOptions = useMemo(() => Array.from(new Set(runEntries.map(item => item.label))).sort((a, b) => a.localeCompare(b, 'zh-Hans-CN')), [runEntries])
  const filteredRuns = useMemo(() => runEntries.filter(({ run: r, label }) => {
    if (runPlanFilter !== 'all' && label !== runPlanFilter) return false
    if (runStatusFilter === 'success') return r.status === 'Completed' || r.status === 'CompletedWithWarnings' || r.status === 'Success'
    if (runStatusFilter === 'failed') return r.status === 'Failed' || r.status === 'Blocked'
    return true
  }), [runEntries, runPlanFilter, runStatusFilter])
  const RUNS_PAGE_SIZE = 20
  const runTotalPages = Math.max(1, Math.ceil(filteredRuns.length / RUNS_PAGE_SIZE))
  const safeRunPage = Math.min(runPage, runTotalPages - 1)
  const visibleRuns = filteredRuns.slice(safeRunPage * RUNS_PAGE_SIZE, (safeRunPage + 1) * RUNS_PAGE_SIZE)
  const row = (plan: (typeof plans)[number]) => {
    const scheduleRows = plan.schedules.map(schedule => <TableRow key={schedule.id}>
      <TableCell sx={{ pl: plan.schedules.length > 1 ? 3 : 1.5, fontWeight: 700 }}>{plan.schedules.length > 1 ? `${plan.name} · ${schedule.name || (schedule.scheduleKey === 'incremental' ? '增量' : schedule.scheduleKey === 'full' ? '全量' : schedule.scheduleKey)}` : plan.name}</TableCell>
      <TableCell>{automationKindLabel(schedule.scheduleKind)}</TableCell><TableCell>{automationScheduleLabel(schedule)}</TableCell><TableCell>{automationStatusLabel(schedule.lastStatus)}</TableCell>
      <TableCell><SettingSwitch size="small" checked={plan.isEnabled && schedule.isEnabled} disabled={busyKeys.length > 0} onChange={(_, value) => void toggleBuiltInSchedule(plan, schedule, value)}/></TableCell>
      <TableCell sx={{ fontVariantNumeric: 'tabular-nums' }}>{plan.isEnabled && schedule.isEnabled ? formatCompactNextRun(schedule.nextRunAt) : '未安排'}</TableCell>
      <TableCell>
        <Stack direction="row" spacing={0.5} sx={{ flexWrap: 'nowrap' }}>
          <Button size="small" disabled={busyKeys.length > 0} onClick={() => void runNow(plan, schedule)} sx={{ minWidth: 'auto', px: 0.75, py: 0.25 }}>
            {busyKeys.includes(`run-${schedule.id}`) ? '触发中…' : '立即执行'}
          </Button>
          <Button size="small" disabled={busyKeys.length > 0} onClick={() => openSchedule(plan, schedule)} sx={{ minWidth: 'auto', px: 0.75, py: 0.25 }}>配置</Button>
        </Stack>
      </TableCell>
    </TableRow>)
    if (plan.schedules.length <= 1) return scheduleRows
    return [<TableRow key={`${plan.id}-parent`}><TableCell sx={{ pl: 1.5, fontWeight: 700 }}>{plan.name}</TableCell><TableCell colSpan={2}>包含 {plan.schedules.length} 个子调度</TableCell><TableCell>{automationStatusLabel(plan.schedules.find(schedule => schedule.lastStatus)?.lastStatus)}</TableCell><TableCell><SettingSwitch size="small" checked={plan.isEnabled} disabled={busyKeys.length > 0} onChange={(_, value) => void toggle(plan.id, value)}/></TableCell><TableCell>{plan.isEnabled ? '按子调度执行' : '未安排'}</TableCell><TableCell /></TableRow>, ...scheduleRows]
  }
  return <Stack spacing={1.5} sx={{ minWidth: 0 }}>
    <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}><Button size={isMobile ? 'small' : 'medium'} variant={tab === 'builtIn' ? 'contained' : 'outlined'} onClick={() => setTab('builtIn')}>内置计划</Button><Button size={isMobile ? 'small' : 'medium'} variant={tab === 'runs' ? 'contained' : 'outlined'} onClick={() => setTab('runs')}>执行记录</Button></Stack>
      <HelpTip heading="自动化任务说明" title={'自动执行开关即时保存；周期与执行时间请在「配置」弹窗中修改。\n所有内置计划均不会删除原始影片，也不会覆盖个人评分、收藏与自定义标签。'}/>
    </Stack>
    {tab === 'builtIn' && (isMobile ? <Stack spacing={1}>
      {plans.map(plan => <Paper key={plan.id} variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
        <Stack spacing={1}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
            <Typography variant="subtitle2" sx={{ fontWeight: 800, minWidth: 0 }}>{plan.name}</Typography>
            <SettingSwitch size="small" checked={plan.isEnabled} disabled={busyKeys.length > 0} onChange={(_, value) => void toggle(plan.id, value)}/>
          </Stack>
          {plan.schedules.map(schedule => <Paper key={schedule.id} variant="outlined" sx={{ p: 1, borderRadius: 1.5, bgcolor: 'action.hover' }}>
            <Stack spacing={0.5}>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                <Typography variant="body2" sx={{ fontWeight: 700, minWidth: 0 }}>
                  {plan.schedules.length > 1 ? (schedule.name || (schedule.scheduleKey === 'incremental' ? '增量' : schedule.scheduleKey === 'full' ? '全量' : schedule.scheduleKey)) : automationKindLabel(schedule.scheduleKind)}
                </Typography>
                {plan.schedules.length > 1 && <SettingSwitch size="small" checked={plan.isEnabled && schedule.isEnabled} disabled={busyKeys.length > 0} onChange={(_, value) => void toggleBuiltInSchedule(plan, schedule, value)}/>}
              </Stack>
              <Typography variant="caption" color="text.secondary">{automationKindLabel(schedule.scheduleKind)} · {automationScheduleLabel(schedule)} · {automationStatusLabel(schedule.lastStatus)}</Typography>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                <Typography variant="caption" color="text.secondary">下次：{plan.isEnabled && schedule.isEnabled ? formatCompactNextRun(schedule.nextRunAt) : '未安排'}</Typography>
                <Stack direction="row" spacing={0.5}>
                  <Button size="small" disabled={busyKeys.length > 0} onClick={() => void runNow(plan, schedule)}>
                    {busyKeys.includes(`run-${schedule.id}`) ? '触发中…' : '立即执行'}
                  </Button>
                  <Button size="small" disabled={busyKeys.length > 0} onClick={() => openSchedule(plan, schedule)}>配置</Button>
                </Stack>
              </Stack>
            </Stack>
          </Paper>)}
        </Stack>
      </Paper>)}
    </Stack> : <TableContainer component={Paper} variant="outlined" sx={{ overflowX: 'auto' }}><Table size="small" sx={{ '& th, & td': { whiteSpace: 'nowrap', px: 1.25, py: 0.85 } }}><TableHead><TableRow>{['计划名称', '周期', '时间／间隔', '本周期', '自动执行', '下次执行', '操作'].map(label => <TableCell key={label} sx={{ fontWeight: 700 }}>{label}</TableCell>)}</TableRow></TableHead><TableBody>{plans.flatMap(row)}</TableBody></Table></TableContainer>)}
    {tab === 'runs' && <Stack spacing={1.25}>
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
        <TextField select size="small" label="计划" value={runPlanFilter} onChange={e => { setRunPlanFilter(e.target.value); setRunPage(0) }} sx={{ minWidth: { xs: 0, sm: 180 }, flex: { xs: '1 1 calc(50% - 4px)', sm: '0 0 auto' } }}>
          <MenuItem value="all">全部计划</MenuItem>
          {runPlanOptions.map(label => <MenuItem key={label} value={label}>{label}</MenuItem>)}
        </TextField>
        <TextField select size="small" label="状态" value={runStatusFilter} onChange={e => { setRunStatusFilter(e.target.value); setRunPage(0) }} sx={{ minWidth: { xs: 0, sm: 140 }, flex: { xs: '1 1 calc(50% - 4px)', sm: '0 0 auto' } }}>
          <MenuItem value="all">全部状态</MenuItem>
          <MenuItem value="success">成功</MenuItem>
          <MenuItem value="failed">失败</MenuItem>
        </TextField>
        <Box sx={{ flex: 1, display: { xs: 'none', sm: 'block' } }}/>
        <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={runsLoading} onClick={() => void loadRuns()}>{runsLoading ? '刷新中…' : '刷新记录'}</Button>
      </Stack>
      {isMobile ? <Stack spacing={1}>
        {visibleRuns.length === 0 ? (
          <Paper variant="outlined" sx={{ p: 2, textAlign: 'center' }}><Typography variant="body2" color="text.secondary">{runsLoading ? '正在读取执行记录…' : '暂无符合条件的执行记录'}</Typography></Paper>
        ) : visibleRuns.map(({ run, label }) => (
          <Paper key={run.id} variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
            <Stack spacing={0.5}>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                <Typography variant="subtitle2" sx={{ fontWeight: 750, minWidth: 0 }}>{label}</Typography>
                <StatusBadge tone={automationRunStatusTone(run.status)} label={automationRunStatusLabel(run.status)}/>
              </Stack>
              <Typography variant="caption" color="text.secondary">
                {run.startedAt ? new Date(run.startedAt).toLocaleString() : '等待执行'} · 耗时 {formatRunDuration(run.startedAt, run.finishedAt)}
              </Typography>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                {run.errorMessage ? <Typography variant="caption" color="error" sx={{ overflowWrap: 'anywhere' }}>{run.errorMessage}</Typography> : <Typography variant="caption" color="text.secondary">{run.status === 'Running' ? '正在执行' : '执行正常'}</Typography>}
                {run.taskId && <Button size="small" variant="text" onClick={() => navigate('/tasks')} sx={{ py: 0, minHeight: 24 }}>任务 #{run.taskId}</Button>}
              </Stack>
            </Stack>
          </Paper>
        ))}
      </Stack> : <TableContainer component={Paper} variant="outlined">
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell>计划名称</TableCell>
              <TableCell sx={{ width: 110 }}>状态</TableCell>
              <TableCell sx={{ width: 175 }}>开始时间</TableCell>
              <TableCell sx={{ width: 96 }}>耗时</TableCell>
              <TableCell>说明 / 关联任务</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {visibleRuns.length === 0 ? (
              <TableRow><TableCell colSpan={5}><Typography variant="body2" color="text.secondary" sx={{ py: 1.5, textAlign: 'center' }}>{runsLoading ? '正在读取执行记录…' : '暂无符合条件的执行记录'}</Typography></TableCell></TableRow>
            ) : visibleRuns.map(({ run, label }) => (
              <TableRow key={run.id} hover>
                <TableCell sx={{ fontWeight: 700 }}>{label}</TableCell>
                <TableCell><StatusBadge tone={automationRunStatusTone(run.status)} label={automationRunStatusLabel(run.status)}/></TableCell>
                <TableCell sx={{ whiteSpace: 'nowrap' }}>{run.startedAt ? new Date(run.startedAt).toLocaleString() : '等待执行'}</TableCell>
                <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatRunDuration(run.startedAt, run.finishedAt)}</TableCell>
                <TableCell>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                    {run.errorMessage ? <Typography variant="caption" color="error" sx={{ overflowWrap: 'anywhere' }}>{run.errorMessage}</Typography> : <Typography variant="caption" color="text.secondary">{run.status === 'Running' ? '正在执行' : '执行正常'}</Typography>}
                    {run.taskId && <Button size="small" variant="text" onClick={() => navigate('/tasks')} sx={{ py: 0, minHeight: 24 }}>任务 #{run.taskId}</Button>}
                  </Stack>
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </TableContainer>}
      {filteredRuns.length > RUNS_PAGE_SIZE && (
        <Stack direction="row" spacing={1.5} sx={{ alignItems: 'center', justifyContent: 'flex-end' }}>
          <Button size="small" disabled={safeRunPage === 0} onClick={() => setRunPage(p => Math.max(0, p - 1))}>上一页</Button>
          <Typography variant="caption" color="text.secondary">第 {safeRunPage + 1} / {runTotalPages} 页（共 {filteredRuns.length} 条）</Typography>
          <Button size="small" disabled={safeRunPage >= runTotalPages - 1} onClick={() => setRunPage(p => Math.min(runTotalPages - 1, p + 1))}>下一页</Button>
        </Stack>
      )}
    </Stack>}
    <Dialog open={editing !== null} onClose={closeEditor} fullWidth maxWidth="sm"><DialogTitle>{`配置${draft.name}`}</DialogTitle><DialogContent dividers><Stack spacing={1.5} sx={{ pt: .5 }}><Typography variant="body2" color="text.secondary">{explanation}</Typography><TextField select label="执行周期" value={draft.kind} onChange={e => setDraft({ ...draft, kind: e.target.value as AutomationDraft['kind'] })} fullWidth>{[['interval', '每隔 N 小时'], ['daily', '每天'], ['weekly', '每周']].map(([value, label]) => <MenuItem key={value} value={value}>{label}</MenuItem>)}</TextField>{draft.kind === 'interval' && <TextField label="间隔小时数" type="number" value={draft.intervalHours} onChange={e => setDraft({ ...draft, intervalHours: e.target.value })} fullWidth/>}{draft.kind === 'daily' && <TextField label="执行时间" type="time" value={draft.runAt} onChange={e => setDraft({ ...draft, runAt: e.target.value })} fullWidth/>}{draft.kind === 'weekly' && <Stack direction="row" spacing={1}><TextField select label="星期" value={draft.day} onChange={e => setDraft({ ...draft, day: e.target.value })} fullWidth>{automationDays.map(day => <MenuItem key={day.value} value={day.value}>{day.label}</MenuItem>)}</TextField><TextField label="执行时间" type="time" value={draft.runAt} onChange={e => setDraft({ ...draft, runAt: e.target.value })} fullWidth/></Stack>}{editing?.planId && plans.find(plan => plan.id === editing.planId)?.planKey === 'cleanup' && <Box sx={{ mt: 1 }}>
      <Typography variant="subtitle2" sx={{ mb: 1 }}>清理项目与保留周期（规则固定）</Typography>
      {cleanupLoadError && <Alert severity="error">清理项目读取失败：{cleanupLoadError}</Alert>}
      {!cleanupLoadError && cleanupItems.length === 0 && <Typography color="text.secondary">正在读取清理项目…</Typography>}
      {cleanupItems.map(item => <Paper key={item.key} variant="outlined" sx={{ p: 1.25, mb: 1 }}>
        <Typography variant="body2" sx={{ fontWeight: 700 }}>{item.name} · {item.retention}</Typography>
        <Typography variant="body2" color="text.secondary">{item.content}</Typography>
      </Paper>)}
    </Box>}</Stack></DialogContent><DialogActions><Button onClick={closeEditor}>取消</Button><Button variant="contained" onClick={() => void save()} disabled={busyKeys.length > 0}>保存</Button></DialogActions></Dialog>
  </Stack>
}

export default function SettingsPage() {
  const navigate = useNavigate()
  const [searchParams, setSearchParams] = useSearchParams()
  const { setMode } = useColorMode()
  const { isMobile } = useMobileLayout()
  const [category, setCategory] = useState<Category>('general')
  const [mobileSettingsLevel, setMobileSettingsLevel] = useState<'list' | 'detail'>(() => {
    const requested = searchParams.get('section') as Category | null
    return requested && categories.some(([key]) => key === requested) ? 'detail' : 'list'
  })
  const [health, setHealth] = useState<BridgeHealth>()
  const [runtimeStorage, setRuntimeStorage] = useState<RuntimeStorageInfo>()
  const [overview, setOverview] = useState<DataSafetyOverview>()
  const [original, setOriginal] = useState<UnifiedSettings>()
  const [draft, setDraft] = useState<UnifiedSettings>()
  const [defaults, setDefaults] = useState<UnifiedSettings>()
  const [diagnostics, setDiagnostics] = useState<SystemDiagnostic>()
  const [cachePreview, setCachePreview] = useState<ImageCachePreview>()
  const [updateResult, setUpdateResult] = useState<UpdateCheckResult | undefined>(() => getCachedUpdateCheckResult())
  const [backupPath, setBackupPath] = useState('')
  const [backupValidation, setBackupValidation] = useState<BackupValidation>()
  const setNotice = useCallback((msg: string, severity?: NoticeSeverity) => {
    if (!msg) return
    showToast({
      message: msg,
      severity: severity ?? classifyNoticeSeverity(msg, 'success'),
    })
  }, [])
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [saveState, setSaveState] = useState<SaveState>('idle')
  const [confirm, setConfirm] = useState<'backup' | 'cache' | 'restore' | 'thumbs'>()
  const [createMediaRootOpen, setCreateMediaRootOpen] = useState(false)
  const [restoreDefaultsOpen, setRestoreDefaultsOpen] = useState(false)
  const [leavePromptOpen, setLeavePromptOpen] = useState(false)
  const allowWindowCloseRef = useRef(false)
  const closingAppRef = useRef(false)
  const hasUnsavedChangesRef = useRef(false)
  const systemSettingsRef = useRef<SystemSettings | undefined>(undefined)
  const leaveIntentRef = useRef<LeaveIntent>('none')
  const autoSaveReadyRef = useRef(false)
  const draftRef = useRef<UnifiedSettings | undefined>(undefined)
  const autoSaveTimerRef = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const coldRetryCountRef = useRef(0)
  const coldRetryTimerRef = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)

  const originalJson = useMemo(() => original ? stable(original) : '', [original])
  const draftJson = useMemo(() => draft ? stable(draft) : '', [draft])
  const hasUnsavedChanges = Boolean(original && draft && originalJson !== draftJson)
  const blocker = useBlocker(hasUnsavedChanges)

  useEffect(() => {
    const requested = searchParams.get('section')
    if (!requested) return
    const normalized: Category | undefined = requested === 'appearance'
      ? 'general'
      : requested === 'dataServer' && !clientCapabilities().canConfigureRuntime
        ? 'general'
        : categories.some(([key]) => key === requested)
          ? (requested as Category)
          : undefined
    if (normalized) {
      setCategory(normalized)
      setMobileSettingsLevel('detail')
    }
  }, [searchParams])

  const initialPluginParam = searchParams.get('plugin')
  const initialConfigureKey = initialPluginParam?.toLowerCase() === 'ai' ? undefined : initialPluginParam ?? undefined
  useEffect(() => {
    if (initialPluginParam?.toLowerCase() === 'ai') {
      navigate('/ai-providers?configure=1', { replace: true })
    }
  }, [initialPluginParam, navigate])
  const clearInitialPluginParam = useCallback(() => {
    if (!searchParams.get('plugin')) return
    const next = new URLSearchParams(searchParams)
    next.delete('plugin')
    setSearchParams(next, { replace: true })
  }, [searchParams, setSearchParams])

  useEffect(() => {
    hasUnsavedChangesRef.current = hasUnsavedChanges
  }, [hasUnsavedChanges])
  useEffect(() => {
    systemSettingsRef.current = draft?.system
  }, [draft?.system])
  useEffect(() => { draftRef.current = draft }, [draft])
  useEffect(() => {
    const onUpdateResult = (event: Event) => {
      const detail = (event as CustomEvent<UpdateCheckResult>).detail
      if (detail) setUpdateResult(detail)
    }
    window.addEventListener(LMM_UPDATE_CHECK_EVENT, onUpdateResult)
    return () => window.removeEventListener(LMM_UPDATE_CHECK_EVENT, onUpdateResult)
  }, [])

  const load = useCallback(() => {
    if (coldRetryTimerRef.current !== undefined) {
      clearTimeout(coldRetryTimerRef.current)
      coldRetryTimerRef.current = undefined
    }
    setError('')
    const capabilities = clientCapabilities()
    return Promise.all([
      bridge.allSettings(),
      bridge.defaultSettings(),
      capabilities.isDesktop ? bridge.clientPlaybackSettings().catch(() => undefined) : Promise.resolve(undefined),
    ])
      .then(([all, defaultValues, clientPlayback]) => {
        coldRetryCountRef.current = 0
        let synced: UnifiedSettings = {
          ...all,
          metadataHealth: { enabledFields: normalizeMetadataHealthFields(all.metadataHealth?.enabledFields) },
        }
        if (clientPlayback) {
          const trimmedPlayer = clientPlayback.playerPath.trim()
          synced = {
            ...synced,
            playback: {
              ...synced.playback,
              useSystemDefault: clientPlayback.useSystemDefault || trimmedPlayer.length === 0,
              playerPath: trimmedPlayer,
            },
          }
        } else if (capabilities.isWeb) {
          const webPlayer = loadWebDesktopPlayerConfig()
          synced = {
            ...synced,
            playback: {
              ...synced.playback,
              webPlayerKind: webPlayer.kind,
              webCustomPlayerTemplate: webPlayer.customTemplate,
            },
          }
        }
        const normalizedDefaults: UnifiedSettings = capabilities.isWeb
          ? {
              ...defaultValues,
              metadataHealth: { enabledFields: normalizeMetadataHealthFields(defaultValues.metadataHealth?.enabledFields) },
              playback: {
                ...defaultValues.playback,
                webPlayerKind: 'default' as const,
                webCustomPlayerTemplate: '',
              },
            }
          : {
              ...defaultValues,
              metadataHealth: { enabledFields: normalizeMetadataHealthFields(defaultValues.metadataHealth?.enabledFields) },
            }
        setOriginal(clone(synced)); setDraft(clone(synced)); setDefaults(normalizedDefaults); autoSaveReadyRef.current = true; setSaveState('idle')
        setMode(synced.appearance.themeMode)
        if (capabilities.canOpenLocalFolder && synced.mediaStorage.usingFallbackDefault && window.localStorage.getItem(mediaStorageFallbackNoticeKey) !== 'shown') {
          setNotice('检测到软件安装在 Windows 受保护目录。媒体资源默认保存到：我的文档\\Local Media Manager\\MediaStorage。你可以随时在：设置 → 媒体存储 修改保存位置。')
          window.localStorage.setItem(mediaStorageFallbackNoticeKey, 'shown')
        }
      })
      .catch((reason: Error) => {
        if (clientCapabilities().canConfigureRuntime && coldRetryCountRef.current < 3 && /failed to fetch|networkerror|load failed|connection|econnrefused/i.test(reason.message)) {
          coldRetryCountRef.current += 1
          coldRetryTimerRef.current = setTimeout(() => { void load() }, 1200)
          return
        }
        setError(reason.message)
      })
  }, [setMode])
  useEffect(() => () => { if (coldRetryTimerRef.current !== undefined) clearTimeout(coldRetryTimerRef.current) }, [])
  useEffect(() => { void load() }, [load])
  useEffect(() => {
    const controller = new AbortController()
    if ((category === 'data' || category === 'about') && !overview) {
      void bridge.dataSafetyOverview(controller.signal).then(setOverview).catch(() => undefined)
    }
    if ((category === 'mediaStorage' || category === 'data' || category === 'about') && !runtimeStorage) {
      void bridge.runtimeStorage(controller.signal).then(setRuntimeStorage).catch(() => undefined)
    }
    if ((category === 'about' || category === 'diagnostics' || category === 'dataServer') && !health) {
      void bridge.health().then(setHealth).catch(() => undefined)
    }
    return () => controller.abort()
  }, [category, health, overview, runtimeStorage])

  useEffect(() => {
    if (blocker.state === 'blocked') {
      if (leaveIntentRef.current === 'window') return
      leaveIntentRef.current = 'route'
      setLeavePromptOpen(true)
    }
  }, [blocker.state])

  useEffect(() => {
    const handler = (event: BeforeUnloadEvent) => {
      if (closingAppRef.current) return
      if (!hasUnsavedChanges) return
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', handler)
    return () => window.removeEventListener('beforeunload', handler)
  }, [hasUnsavedChanges])

  useEffect(() => {
    if (!clientCapabilities().isDesktop) return
    let unlisten: (() => void) | undefined
    onDesktopCloseRequested(async (event) => {
      if (allowWindowCloseRef.current) {
        allowWindowCloseRef.current = false
        return
      }
      if (!hasUnsavedChangesRef.current) {
        event.preventDefault()
        const system = systemSettingsRef.current
        if (system?.closeBehavior === 'minimizeToTray') {
          await hideDesktopWindow()
          return
        }
        const canExit = await confirmExitIfTasksRunning()
        if (!canExit) {
          void cancelDesktopExitWatchdog()
          return
        }
        closingAppRef.current = true
        await runAutoBackupIfDue()
        await closeDesktopApp()
        return
      }
      event.preventDefault()
      void pauseDesktopExitWatchdog()
      leaveIntentRef.current = 'window'
      setLeavePromptOpen(true)
    }).then((dispose) => { unlisten = dispose }).catch(() => undefined)
    return () => { unlisten?.() }
  }, [])

  const canConfigureRuntime = clientCapabilities().canConfigureRuntime
  const visibleCategories = useMemo(
    () => canConfigureRuntime ? categories : categories.filter(([key]) => key !== 'dataServer'),
    [canConfigureRuntime],
  )
  const visibleMobileCategoryGroups = useMemo(
    () => canConfigureRuntime
      ? mobileCategoryGroups
      : mobileCategoryGroups.map(group => ({ ...group, keys: group.keys.filter(key => key !== 'dataServer') })).filter(group => group.keys.length > 0),
    [canConfigureRuntime],
  )

  const currentTitle = visibleCategories.find(([key]) => key === category)?.[1] ?? categories.find(([key]) => key === category)?.[1] ?? '设置'
  const updateDraft = <K extends keyof UnifiedSettings>(key: K, value: UnifiedSettings[K]) => {
    setDraft(current => current ? { ...current, [key]: value } : current)
    setSaveState('idle')
    if (key === 'appearance') setMode((value as UnifiedSettings['appearance']).themeMode)
  }

  useEffect(() => {
    const onDisplayUpdated = (event: Event) => {
      const detail = (event as CustomEvent<UnifiedSettings['movieWallDisplay']>).detail
      if (!detail) return
      const display = normalizeMovieWallDisplay(detail)
      setDraft(current => current ? { ...current, movieWallDisplay: display } : current)
    }
    window.addEventListener('lmm:movie-wall-display-updated', onDisplayUpdated)
    return () => window.removeEventListener('lmm:movie-wall-display-updated', onDisplayUpdated)
  }, [])

  const saveAll = async (createMissingMediaStorageRoot = false, patch?: Partial<UnifiedSettings>) => {
    const baseDraft = draftRef.current ?? draft
    if (!baseDraft || !original) return false
    const patchedDraft = patch ? { ...baseDraft, ...patch } : baseDraft
    // The display popover writes localStorage synchronously before its debounced
    // backend save. Prefer that snapshot so saving an unrelated setting cannot
    // resurrect an older movieWallDisplay value from the Settings draft.
    const effectiveDraft = withLatestMovieWallDisplay(patchedDraft, readCachedMovieWallDisplay())
    if (patch) {
      draftRef.current = effectiveDraft
      setDraft(effectiveDraft)
    }
    const draftAtStart = clone(effectiveDraft)
    setBusy(true); setError(''); setSaveState('saving')
    try {
      // fnOS returns a validated container path (for example
      // `/media-roots/<stable-id>/Movies`) after the shared-folder picker.
      // Preserve that path when saving from Web; replacing it with the
      // runtime default made both media and backup directory selection look
      // like no-ops and prevented the lifecycle controller from remounting
      // the selected host directory.
      const capabilities = clientCapabilities()
      const remoteServerMode = capabilities.isWeb || capabilities.isRemoteServer
      const preparedDraft = remoteServerMode
        ? { ...effectiveDraft, mediaStorage: { ...effectiveDraft.mediaStorage, usingFallbackDefault: false } }
        : effectiveDraft
      let nextPlaybackOverride: Partial<PlaybackSettings> | undefined
      if (capabilities.isDesktop) {
        const trimmedPlayerPath = preparedDraft.playback.playerPath.trim()
        const useSystemDefault = trimmedPlayerPath.length === 0
        await bridge.saveClientPlaybackSettings({
          useSystemDefault,
          playerPath: trimmedPlayerPath,
        })
        nextPlaybackOverride = { useSystemDefault, playerPath: trimmedPlayerPath }
      } else if (capabilities.isWeb) {
        const kind = preparedDraft.playback.webPlayerKind ?? 'default'
        const customTemplate = (preparedDraft.playback.webCustomPlayerTemplate ?? '').trim()
        if (kind === 'custom' && customTemplate && !buildCustomPlayerHref(customTemplate, 'https://example.invalid/v.mp4')) {
          throw new Error('自定义播放器协议格式无效，请输入如 potplayer://{url} 或 vlc:// 的协议地址。')
        }
        const savedWeb = saveWebDesktopPlayerConfig({ kind, customTemplate })
        nextPlaybackOverride = {
          webPlayerKind: savedWeb.kind,
          webCustomPlayerTemplate: savedWeb.customTemplate,
        }
      }
      const result = await bridge.saveAllSettings(preparedDraft, createMissingMediaStorageRoot)
      const nextSettings = nextPlaybackOverride
        ? { ...result.settings, playback: { ...result.settings.playback, ...nextPlaybackOverride } }
        : result.settings
      setOriginal(clone(nextSettings))
      writeCachedMovieWallDisplay(normalizeMovieWallDisplay(nextSettings.movieWallDisplay))
      window.dispatchEvent(new CustomEvent('lmm:playback-settings-updated', { detail: nextSettings.playback }))
      window.dispatchEvent(new CustomEvent('lmm:movie-wall-display-updated', { detail: nextSettings.movieWallDisplay }))
      window.dispatchEvent(new CustomEvent('lmm:settings-updated', { detail: nextSettings }))
      if (stable(draftRef.current) === stable(draftAtStart)) {
        setDraft(clone(nextSettings))
        setMode(nextSettings.appearance.themeMode)
      }
      setCreateMediaRootOpen(false)
      setNotice(result.message || '设置已保存')
      setSaveState('saved')
      return true
    } catch (reason) {
      const message = (reason as Error).message
      setError(message)
      setSaveState('error')
      if (message.includes('媒体存储根目录不存在')) {
        setCreateMediaRootOpen(true)
      }
      return false
    } finally {
      setBusy(false)
    }
  }

  useEffect(() => {
    const settingsChanged = Boolean(draft && original && originalJson !== draftJson)
    if (!autoSaveReadyRef.current || !settingsChanged || busy || saveState === 'error' || leavePromptOpen || createMediaRootOpen) return
    if (autoSaveTimerRef.current) clearTimeout(autoSaveTimerRef.current)
    const needsInputDebounce = hasTextualChange(original, draft)
    const delay = needsInputDebounce ? 500 : 0
    autoSaveTimerRef.current = setTimeout(() => { void saveAll() }, delay)
    return () => { if (autoSaveTimerRef.current) clearTimeout(autoSaveTimerRef.current) }
  }, [draft, draftJson, original, originalJson, busy, saveState, leavePromptOpen, createMediaRootOpen])

  const run = async (work: () => Promise<unknown>, message: string) => {
    setBusy(true); setError('')
    try { await work(); setNotice(message); await load() }
    catch (reason) { setError((reason as Error).message) }
    finally { setBusy(false); setConfirm(undefined) }
  }
  const checkUpdates = () => run(async () => {
    const result = publishUpdateCheckResult(await bridge.checkUpdates())
    setUpdateResult(result)
    setNotice(result.message)
    await load()
  }, '更新检查完成')
  const restoreDefaultsToDraft = () => {
    if (!defaults) return
    const next = clone(defaults)
    if (draft?.mediaStorage?.rootPath) next.mediaStorage.rootPath = draft.mediaStorage.rootPath
    if (draft?.dataBackup?.backupDirectory) next.dataBackup.backupDirectory = draft.dataBackup.backupDirectory
    setError('')
    setSaveState('idle')
    setDraft(next)
    setMode(next.appearance.themeMode)
    setRestoreDefaultsOpen(false)
    setNotice('已恢复全部默认设置（保留媒体存储与备份目录），正在自动保存')
  }

  const closeLeavePrompt = () => {
    setLeavePromptOpen(false)
    void cancelDesktopExitWatchdog()
    allowWindowCloseRef.current = false
    leaveIntentRef.current = 'none'
    if (blocker.state === 'blocked') blocker.reset()
  }
  const finishLeave = async (action: LeaveAction) => {
    const intent = leaveIntentRef.current
    if (action === 'save' && !await saveAll()) {
      if (blocker.state === 'blocked') blocker.reset()
      leaveIntentRef.current = 'none'
      setLeavePromptOpen(false)
      void cancelDesktopExitWatchdog()
      return
    }
    if (action === 'discard' && original) {
      setDraft(clone(original))
      setMode(original.appearance.themeMode)
    }
    setLeavePromptOpen(false)
    if (intent === 'window') {
      leaveIntentRef.current = 'none'
      closingAppRef.current = true
      allowWindowCloseRef.current = true
      await runAutoBackupIfDue()
      try {
        await closeDesktopApp()
      } catch {
        await destroyDesktopWindow()
      }
      return
    }
    leaveIntentRef.current = 'none'
    if (blocker.state === 'blocked') blocker.proceed()
  }

  const remoteRecovery = shouldShowRemoteRecovery(clientCapabilities().canConfigureRuntime, currentClientRuntime(), error)
  if (remoteRecovery && (!draft || !original || !defaults)) {
    return <WorkspacePage pageBackground="paper" headerMaxWidth={1146} headerAlign="left" title="设置" description="设置与数据安全中心">
      <Stack spacing={2} sx={{ minWidth: 0, width: '100%', maxWidth: 900, ml: 0 }}>
        <Alert severity="warning" action={<Button color="inherit" size="small" onClick={() => { coldRetryCountRef.current = 0; void load() }}>立即重试</Button>}>
          远程连接当前不可达。请确认 Windows 与 NAS 在同一局域网，并检查服务器地址。
        </Alert>
        <DataServerSection onRuntimeReady={() => { coldRetryCountRef.current = 0; void load() }}/>
      </Stack>
    </WorkspacePage>
  }
  if (!draft || !original || !defaults) {
    return <WorkspacePage pageBackground="paper" headerMaxWidth={1146} headerAlign="left" title="设置" description="设置与数据安全中心" error={error} loading={!error}>
      {error && (
        <Stack spacing={2} sx={{ minWidth: 0, width: '100%', maxWidth: 900, ml: 0 }}>
          <Stack direction="row" spacing={1}>
            <Button variant="contained" size="small" onClick={() => { coldRetryCountRef.current = 0; void load() }}>立即重试</Button>
          </Stack>
          {clientCapabilities().canConfigureRuntime && <DataServerSection onRuntimeReady={() => { coldRetryCountRef.current = 0; void load() }}/>}
        </Stack>
      )}
    </WorkspacePage>
  }

  const saveStatusBadge = saveState === 'saving'
    ? <StatusBadge tone="warning" label="保存中…"/>
    : saveState === 'error'
      ? <StatusBadge tone="error" label="保存失败"/>
      : saveState === 'idle' && hasUnsavedChanges
        ? <StatusBadge tone="warning" label="待自动保存…"/>
        : <StatusBadge tone="success" label="已保存"/>

  const activeCategorySection = <>
    {category === 'general' && <Stack spacing={2}><GeneralSection system={draft.system} setSystem={(value) => updateDraft('system', value)} mode={draft.appearance.themeMode} setMode={(value) => updateDraft('appearance', { themeMode: value })}/><AccessLockSettingsSection/></Stack>}
    {category === 'dataServer' && canConfigureRuntime && <DataServerSection onRuntimeReady={() => void load()}/>}
    {category === 'plugins' && <PluginsSection amane={draft.amane ?? { enabled: false, baseUrl: 'http://127.0.0.1:18086/', apiToken: '', timeoutSeconds: 120, downloadImages: true, fillMissingOnly: true, actorProfilePriority: 3, maxConcurrent: 3, siteCookies: { javDb: '', javBus: '', javLibrary: '', dmm: '', fc2: '' } }} setAmane={(value) => updateDraft('amane', value)} metaTube={draft.metaTube} setMetaTube={(value) => updateDraft('metaTube', value)} javinizer={draft.javinizer ?? { enabled: false, baseUrl: 'http://127.0.0.1:8765/', apiToken: '', timeoutSeconds: 60, downloadImages: true, fillMissingOnly: true }} setJavinizer={(value) => updateDraft('javinizer', value)} providerNetwork={draft.providerNetwork} setProviderNetwork={(value) => updateDraft('providerNetwork', value)} onSyncAutoDetectedProxyUrl={(detectedUrl, autoSaved) => {
      setDraft(current => {
        if (!current) return current
        const prevNet = current.providerNetwork ?? { proxyMode: 'System' as const, proxyUrl: '', username: '', password: '' }
        if (prevNet.proxyUrl === detectedUrl) return current
        return { ...current, providerNetwork: { ...prevNet, proxyUrl: detectedUrl } }
      })
      if (autoSaved) {
        setOriginal(current => {
          if (!current) return current
          const prevNet = current.providerNetwork ?? { proxyMode: 'System' as const, proxyUrl: '', username: '', password: '' }
          if (prevNet.proxyUrl === detectedUrl) return current
          return { ...current, providerNetwork: { ...prevNet, proxyUrl: detectedUrl } }
        })
      }
    }} javBus={draft.javBus} setJavBus={(value) => updateDraft('javBus', value)} wikipediaJp={draft.wikipediaJp} setWikipediaJp={(value) => updateDraft('wikipediaJp', value)} setNotice={setNotice} onSave={() => saveAll()} onReloadSettings={load} onSaveAmane={(nextAmane) => saveAll(false, { amane: nextAmane })} onApplyScraperPreset={(nextAmane, nextMetaTube, nextJavinizer) => saveAll(false, { amane: nextAmane, metaTube: nextMetaTube, ...(nextJavinizer ? { javinizer: nextJavinizer } : {}) })} initialConfigureKey={initialConfigureKey} onInitialConfigureHandled={clearInitialPluginParam}/>}
    {category === 'rename' && <RenameSettingsSection value={draft.rename} setValue={(value) => updateDraft('rename', value)}/>}
    {category === 'mediaStorage' && <Stack spacing={2}>
      <MediaStorageSection metaTube={draft.metaTube} setMetaTube={(value) => updateDraft('metaTube', value)} scan={draft.scan} setScan={(value) => updateDraft('scan', value)} mediaStorage={draft.mediaStorage} defaults={defaults.mediaStorage} runtimeStorage={runtimeStorage} setMediaStorage={(value) => updateDraft('mediaStorage', value)} setNotice={setNotice}/>
      <ImagesSection cachePreview={cachePreview} setCachePreview={setCachePreview} onClean={() => setConfirm('cache')} onThumbs={() => setConfirm('thumbs')}/>
    </Stack>}
    {category === 'shortcuts' && <ShortcutSection system={draft.system} setSystem={(value) => updateDraft('system', value)}/>}
    {category === 'playback' && <PlaybackSection playback={draft.playback} setPlayback={(value) => updateDraft('playback', value)} isMobile={isMobile}/>}
    {category === 'data' && <DataSection overview={overview ?? emptyDataSafetyOverview} dataBackup={draft.dataBackup} setDataBackup={(value) => updateDraft('dataBackup', value)} backupPath={backupPath} setBackupPath={setBackupPath} validation={backupValidation} setValidation={setBackupValidation} setNotice={setNotice} onBackup={() => setConfirm('backup')} onRestore={() => setConfirm('restore')}/>}
    {category === 'automation' && <AutomationSection/>}
    {category === 'diagnostics' && <Stack spacing={2}>
      <LogsSection diagnostics={diagnostics} runDiagnostics={() => { void bridge.settingsDiagnostics().then(setDiagnostics).catch((reason: Error) => setError(reason.message)) }}/>
      <RuntimeLogsSection fnosManaged={runtimeStorage?.fnosManaged}/>
    </Stack>}
    {category === 'about' && <AboutSection overview={overview ?? emptyDataSafetyOverview} health={health} system={draft.system} setSystem={(value) => updateDraft('system', value)} updateResult={updateResult} checkUpdates={checkUpdates} fnosManaged={runtimeStorage?.fnosManaged}/>}
  </>

  const sharedDialogs = <>
    <Dialog open={confirm === 'backup'} onClose={() => !busy && setConfirm(undefined)} maxWidth="xs" fullWidth>
      <DialogTitle>创建数据备份</DialogTitle>
      <DialogContent>
        <DialogContentText>{confirmDescription('backup')}</DialogContentText>
        <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 1 }}>
          只读打包当前数据库与配置快照到备份目录，不会修改或删除任何现有数据。
        </Typography>
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setConfirm(undefined)} disabled={busy}>取消</Button>
        <Button variant="contained" disabled={busy} onClick={() => void run(() => bridge.createBackup({ includeConfig: true, includeGeneratedCache: false }), '备份已创建')}>
          {busy ? '正在备份…' : '开始备份'}
        </Button>
      </DialogActions>
    </Dialog>
    <DangerConfirmDialog open={Boolean(confirm && confirm !== 'backup')} title="确认危险操作" description={confirmDescription(confirm)} warnings={confirmWarnings(confirm)} confirmText={confirm === 'restore' ? 'CONFIRM' : undefined} busy={busy} onClose={() => setConfirm(undefined)} onConfirm={() => {
      if (confirm === 'cache' && cachePreview) void run(() => bridge.cleanupImageCache(cachePreview.confirmationToken), '缓存已清理')
      if (confirm === 'thumbs') void run(() => bridge.rebuildImageCache(), '缩略图重建任务已创建')
      if (confirm === 'restore') void run(() => bridge.createRestorePlan(backupPath, 'all'), '恢复计划已创建，请重启后按计划恢复')
    }}/>
    <Dialog open={restoreDefaultsOpen} onClose={() => setRestoreDefaultsOpen(false)}>
      <DialogTitle>恢复默认设置</DialogTitle>
      <DialogContent><DialogContentText>将恢复全部设置分类为默认值（保留已配置的媒体存储目录与备份目录），确认后会立即自动保存。</DialogContentText></DialogContent>
      <DialogActions><Button onClick={() => setRestoreDefaultsOpen(false)}>取消</Button><Button variant="contained" onClick={restoreDefaultsToDraft}>恢复默认值</Button></DialogActions>
    </Dialog>
    <Dialog open={createMediaRootOpen} onClose={() => setCreateMediaRootOpen(false)}>
      <DialogTitle>创建媒体存储根目录</DialogTitle>
      <DialogContent><DialogContentText>该目录不存在，是否创建并保存当前设置？只会创建根目录，不会移动、删除或重命名任何现有资源。</DialogContentText></DialogContent>
      <DialogActions>
        <Button onClick={() => setCreateMediaRootOpen(false)}>返回修改</Button>
        <Button variant="contained" disabled={busy} onClick={() => void saveAll(true)}>{busy ? '正在保存...' : '创建并保存'}</Button>
      </DialogActions>
    </Dialog>
    <Dialog open={leavePromptOpen} onClose={closeLeavePrompt}>
      <DialogTitle>设置尚未保存</DialogTitle>
      <DialogContent><DialogContentText>你有尚未保存的设置更改。</DialogContentText></DialogContent>
      <DialogActions>
        <Button onClick={() => void finishLeave('discard')}>放弃更改</Button>
        <Button onClick={closeLeavePrompt}>继续编辑</Button>
        <Button variant="contained" disabled={busy} onClick={() => void finishLeave('save')}>{busy ? '正在保存...' : '保存并离开'}</Button>
      </DialogActions>
    </Dialog>
  </>

  const mobileCategoryMeta = getMobileCategoryMeta(clientCapabilities().isDesktop)

  if (isMobile) {
    return <Box sx={{ minWidth: 0, bgcolor: 'background.paper' }}>
      {error && <Alert severity="error" sx={{ mb: 1 }}>{error}</Alert>}
      {mobileSettingsLevel === 'list' ? (
        <Stack spacing={1.5} sx={{ pb: 1.5 }}>
          <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between', px: 0.5 }}>
            <Typography variant="h5" sx={{ fontWeight: 800 }}>设置</Typography>
            {saveStatusBadge}
          </Stack>
          {visibleMobileCategoryGroups.map((group) => (
            <Box key={group.title}>
              <Typography variant="caption" color="text.secondary" sx={{ display: 'block', px: 1, mb: 0.5, fontWeight: 700 }}>{group.title}</Typography>
              <Paper variant="outlined" sx={{ borderRadius: 2.5, overflow: 'hidden' }}>
                <List disablePadding>
                  {group.keys.map((key, idx) => {
                    const label = visibleCategories.find(([itemKey]) => itemKey === key)?.[1] ?? key
                    const meta = mobileCategoryMeta[key]
                    return <Box key={key}>
                      {idx > 0 && <Divider sx={{ ml: 6 }}/>}
                      <ListItemButton onClick={() => { setCategory(key); setMobileSettingsLevel('detail'); scrollMainTo(0, 'auto') }} sx={{ py: 0.9, px: 1.25 }}>
                        <ListItemIcon sx={{ minWidth: 38 }}>
                          <Box sx={{ width: 28, height: 28, borderRadius: 1.5, bgcolor: alpha(meta.color, 0.16), color: meta.color, display: 'grid', placeItems: 'center' }}>
                            {meta.icon}
                          </Box>
                        </ListItemIcon>
                        <ListItemText
                          primary={label}
                          secondary={meta.subtitle}
                          slotProps={{
                            primary: { sx: { fontSize: '0.88rem', fontWeight: 600 } },
                            secondary: { noWrap: true, sx: { fontSize: '0.7rem' } },
                          }}
                        />
                        <ChevronRightRoundedIcon fontSize="small" sx={{ color: 'text.disabled', ml: 0.5 }}/>
                      </ListItemButton>
                    </Box>
                  })}
                </List>
              </Paper>
            </Box>
          ))}
        </Stack>
      ) : (
        <Stack spacing={1.25} sx={{ minWidth: 0, pb: 1.5 }}>
          <Paper square elevation={0} sx={{ position: 'sticky', top: 0, zIndex: 3, bgcolor: 'background.paper', borderBottom: 1, borderColor: 'divider', mx: -1, px: 1, py: 0.65, display: 'flex', alignItems: 'center', gap: 0.5 }}>
            <Button size="small" variant="text" startIcon={<ChevronLeftRoundedIcon/>} onClick={() => { setMobileSettingsLevel('list'); scrollMainTo(0, 'auto') }} sx={{ minWidth: 0, px: 0.5, flexShrink: 0 }}>
              设置
            </Button>
            <Typography variant="subtitle1" noWrap sx={{ fontWeight: 750, flex: 1, textAlign: 'center', minWidth: 0 }}>{currentTitle}</Typography>
            <Box sx={{ flexShrink: 0 }}>{saveStatusBadge}</Box>
          </Paper>
          <Box sx={{ pb: 5 }}>{activeCategorySection}</Box>
          <Paper elevation={3} sx={{ position: 'sticky', bottom: 0, zIndex: 4, mt: 1, px: 1.25, py: 0.75, borderTop: 1, borderColor: 'divider', bgcolor: 'background.paper', borderRadius: 2 }}>
            <Stack direction="row" spacing={1} sx={{ justifyContent: 'space-between', alignItems: 'center' }}>
              <Button size="small" variant="text" onClick={() => setRestoreDefaultsOpen(true)}>恢复默认</Button>
              {(hasUnsavedChanges || saveState === 'error' || busy) && (
                <Button size="small" variant="contained" disabled={!hasUnsavedChanges || busy} onClick={() => void saveAll()}>{busy ? '正在保存...' : '保存设置'}</Button>
              )}
            </Stack>
          </Paper>
        </Stack>
      )}
      {sharedDialogs}
    </Box>
  }

    return <WorkspacePage pageBackground="paper" headerMaxWidth={1146} headerAlign="left" title="设置" description="管理应用偏好、同步服务与数据安全。" error={error}>
    <Box sx={{ display: 'grid', gridTemplateColumns: { xs: 'minmax(0, 1fr)', lg: '230px minmax(0,1fr)' }, gap: 2, width: '100%', minWidth: 0, alignItems: 'stretch' }}>
      <Paper variant="outlined" sx={{ borderRadius: 3, p: { xs: .75, lg: 1 }, minWidth: 0, maxWidth: '100%', overflow: 'hidden', alignSelf: 'stretch', height: '100%', boxSizing: 'border-box', position: { lg: 'sticky' }, top: 16 }}>
        <List sx={{ display: 'flex', flexDirection: { xs: 'row', lg: 'column' }, overflowX: { xs: 'auto', lg: 'visible' }, gap: { xs: .5, lg: 0 }, px: { xs: .5, lg: 1 }, py: { xs: .5, lg: 1 }, scrollbarWidth: 'none', '&::-webkit-scrollbar': { display: 'none' } }}>{visibleCategories.map(([key, label]) => <ListItemButton key={key} selected={category === key} onClick={() => setCategory(key)} sx={{ flexShrink: 0, width: { xs: 'auto', lg: '100%' }, borderRadius: 1.75, mb: { xs: 0, lg: .4 }, px: { xs: 1.5, lg: 2 }, justifyContent: 'center', whiteSpace: 'nowrap' }}>
          <ListItemText primary={label} sx={{ textAlign: 'center', '& .MuiListItemText-primary': { fontSize: { xs: '.9rem', lg: '1rem' }, whiteSpace: 'nowrap' } }}/>
        </ListItemButton>)}</List>
      </Paper>
      <Box sx={{ minWidth: 0, width: '100%', bgcolor: 'background.paper', borderRadius: 3, alignSelf: 'stretch' }}>
      <Stack spacing={2} sx={{ minWidth: 0, width: '100%', maxWidth: 900, ml: 0 }}>
        <Box sx={{ px: 0.5, pb: 1.25, borderBottom: 1, borderColor: 'divider', minWidth: 0 }}>
          <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', justifyContent: 'space-between' }}>
            <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'baseline', flexWrap: 'wrap', minWidth: 0, flex: '1 1 auto' }}>
              <Typography variant="h5" sx={{ fontWeight: 900 }}>{currentTitle}</Typography>
              <Typography variant="caption" color="text.secondary">{category === 'automation' ? '· 自动执行开关即时保存，周期请在配置窗口中修改' : '· 开关即时保存，输入项停顿后自动保存；也可点底部「保存设置」立即保存'}</Typography>
            </Stack>
            {saveStatusBadge}
          </Stack>
        </Box>
        <Box sx={{ pb: 5 }}>{activeCategorySection}</Box>
    <Paper elevation={3} sx={{ position: 'sticky', bottom: 0, zIndex: 4, mt: 1, px: { xs: 1.5, md: 2 }, py: 1.25, border: 1, borderColor: 'divider', bgcolor: 'background.paper', width: '100%', maxWidth: '100%', boxSizing: 'border-box', borderRadius: 2 }}>
      <Stack direction="row" spacing={1.5} sx={{ justifyContent: 'space-between', alignItems: 'center' }}>
        <Button variant="text" onClick={() => setRestoreDefaultsOpen(true)}>恢复默认</Button>
        {(hasUnsavedChanges || saveState === 'error' || busy) && (
          <Button variant="contained" disabled={!hasUnsavedChanges || busy} onClick={() => void saveAll()}>{busy ? '正在保存...' : '保存设置'}</Button>
        )}
      </Stack>
    </Paper>
      </Stack>
      </Box>
    </Box>
    {sharedDialogs}
  </WorkspacePage>
}

function DataServerSection({ onRuntimeReady }: { onRuntimeReady?: () => void } = {}) {
  const canConfigure = clientCapabilities().canConfigureRuntime
  const [runtime, setRuntime] = useState<ClientRuntimeSettings>(() => currentClientRuntime() ?? { serverMode: 'Local', serverUrl: 'http://127.0.0.1:47831' })
  const [url, setUrl] = useState(runtime.serverUrl)
  const [info, setInfo] = useState<BridgeHealth & Partial<{ version: string; platform: string; databaseSchemaVersion: number }>>()
  const [message, setMessage] = useState('')
  if (!canConfigure) return <Paper variant="outlined" sx={{ p: 2, borderRadius: 3 }}><Stack spacing={1}><Typography variant="h6">数据服务器</Typography><Typography>当前通过 NAS 网页网关连接服务器。</Typography><Typography color="text.secondary">浏览器模式会自动连接当前服务器，无需手动配置连接地址，也不会保存 NAS 访问凭据。</Typography></Stack></Paper>
  const normalizedUrl = url.trim().replace(/\/+$/, '')
  const isHttpsUrl = /^https:\/\/[^\s]+$/i.test(normalizedUrl)
  const openCaCert = async () => {
    if (!isHttpsUrl) {
      setMessage('请先填写有效的 https:// NAS 服务器地址（例如 https://192.168.1.50:47931）。')
      return
    }
    try {
      await desktopPlatform.openUrl(`${normalizedUrl}/ca.crt`)
      setMessage('已在浏览器打开 NAS 证书下载页。请在浏览器放行首次提示并下载 lmm-local-ca.crt，双击安装到「受信任的根证书颁发机构」后再点击「测试连接」。')
    } catch (error) {
      setMessage(`打开证书下载页失败：${error instanceof Error ? error.message : String(error)}`)
    }
  }
  const test = async () => {
    const normalized = normalizedUrl
    if (!/^https?:\/\/[^\s]+$/i.test(normalized)) { setMessage('请输入有效的 http/https Server 地址。'); return }
    if (/^https?:\/\/(?:127\.0\.0\.1|localhost):47831$/i.test(normalized)) {
      setMessage('请输入 NAS 或 Docker Server 的局域网地址（例如 https://192.168.1.50:47931），不要填写本机 Bridge 地址。')
      return
    }
    try {
      const health = await fetch(`${normalized}/health`).then(r => { if (!r.ok) throw new Error(`HTTP ${r.status}`); return r.json() as Promise<BridgeHealth> })
      if (health.product !== 'Local Media Manager') throw new Error('Server 类型不兼容。')
      const saved = await bridge.saveClientRuntime({ serverMode: 'Remote', serverUrl: normalized })
      setRuntime(saved)
      const server = await bridge.serverInfo()
      setInfo({ ...health, ...server }); setMessage('地址可达。局域网 API 已连接，无需设备配对。'); onRuntimeReady?.()
    } catch (error) {
      const detail = error instanceof Error ? error.message : String(error)
      const certHint = normalized.toLowerCase().startsWith('https://') && /failed to fetch|load failed|networkerror|cert|tls|ssl/i.test(detail)
        ? '（如果是首次通过 HTTPS 连接 NAS，请先点击「下载 NAS 证书」，在浏览器放行并下载安装到「受信任的根证书颁发机构」后再重试）'
        : ''
      setMessage(`连接失败：${detail}${certHint}`)
    }
  }
  const local = async () => { try { const saved = await bridge.saveClientRuntime({ serverMode: 'Local', serverUrl: 'http://127.0.0.1:47831' }); setRuntime(saved); setUrl(saved.serverUrl); setInfo(undefined); setMessage('已切换为本机服务，已立即生效。'); onRuntimeReady?.() } catch (error) { setMessage(`切换失败：${error instanceof Error ? error.message : String(error)}`) } }
  return <SurfaceSection
    title="数据服务器"
    titleExtra={<HelpTip heading="远程连接说明" title="远程连接模式仅允许局域网内直连访问，不使用设备配对、访问令牌或令牌刷新机制。" />}
    description="选择运行本机服务或连接局域网 Docker / NAS 服务器。"
  >
    <Stack spacing={1.5}>
      <SettingRow
        label="运行方式"
        description={runtime.serverMode === 'Remote' ? '当前连接：Docker / NAS Server' : '当前连接：本机服务'}
        control={<Stack direction="row" spacing={1} sx={{ justifyContent: 'flex-end' }}><Button size="small" variant={runtime.serverMode === 'Local' ? 'contained' : 'outlined'} onClick={() => void local()}>本机服务</Button><Button size="small" variant={runtime.serverMode === 'Remote' ? 'contained' : 'outlined'} onClick={() => { setRuntime({ ...runtime, serverMode: 'Remote' }); if (/^https?:\/\/(?:127\.0\.0\.1|localhost):47831\/?$/i.test(url.trim())) setUrl('') }}>Docker / NAS Server</Button></Stack>}
      />
      <TextField label="服务器地址" placeholder="https://192.168.1.50:47931" value={url} onChange={e => setUrl(e.target.value)} disabled={runtime.serverMode !== 'Remote'} fullWidth helperText={runtime.serverMode === 'Remote' ? '建议使用稳定主机名（例如 my-nas.local）或当前局域网地址；地址变更后可直接修改并测试连接。' : undefined}/>
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center', justifyContent: 'flex-end' }}>
        <Button variant="outlined" onClick={() => void test()} disabled={runtime.serverMode !== 'Remote'}>测试连接</Button>
        <Button variant="outlined" startIcon={<CloudDownloadRoundedIcon/>} onClick={() => void openCaCert()} disabled={runtime.serverMode !== 'Remote' || !isHttpsUrl}>下载 NAS 证书</Button>
        <HelpTip
          heading="首次 HTTPS 连接证书说明（装一次管 20 年）"
          title={'1. 填写 https://<NAS地址>:47931 后点击「下载 NAS 证书」，在浏览器放行首次提示并下载 lmm-local-ca.crt（会同时把你的 NAS 局域网 IP 自动签入服务端证书）。\n2. 双击 lmm-local-ca.crt → 安装证书 → 将所有的证书都放入下列存储 → 受信任的根证书颁发机构 → 完成。\n3. 回到这里点击「测试连接」；后续 NAS 升级或更换局域网 IP 均无需重装证书。仅使用本机服务或 NAS 网页版时不需要安装证书。'}
        />
      </Stack>
      {info && <Typography color="success.main">已连接 · {info.version} · {info.platform} · Schema {info.databaseSchemaVersion}</Typography>}
      {message && <Alert severity={message.startsWith('地址可达') || message.startsWith('已切换') ? 'success' : message.startsWith('已在浏览器打开') ? 'info' : 'error'}>{message}</Alert>}
    </Stack>
  </SurfaceSection>
}

function GeneralSection({ system, setSystem, mode, setMode }: { system: SystemSettings; setSystem: (value: SystemSettings) => void; mode: 'light' | 'dark'; setMode: (value: 'light' | 'dark') => void }) {
  const isDesktop = clientCapabilities().isDesktop
  return <Stack spacing={2}>
    <SurfaceSection
      title="系统"
      titleExtra={<HelpTip heading="语言范围说明" title="语言设置只影响 Local Media Manager 界面，不影响同步、元数据或字幕语言。" />}
      description={isDesktop ? '设置界面语言与窗口关闭方式。' : '设置界面语言。'}
    >
      <Stack spacing={1.5}>
        <SettingRow label="应用语言" description="设置界面使用的语言。" control={<Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 148, sm: 220 }, flexShrink: 0 }}><SegmentedControl label="" value={system.language} options={[{ value: 'system', label: '跟随系统' }, { value: 'zh-CN', label: '简体中文' }]} onChange={language => setSystem({ ...system, language })}/></Box>}/>
        {isDesktop && <>
          <SettingRow label="关闭主窗口时" helpHeading="托盘说明" helpTip="托盘菜单包含显示主窗口、隐藏主窗口和退出；退出会结束主程序及 Bridge 子进程。" control={<Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 148, sm: 220 }, flexShrink: 0 }}><SegmentedControl label="" value={system.closeBehavior} options={[{ value: 'exit', label: '退出应用' }, { value: 'minimizeToTray', label: '最小化到托盘' }]} onChange={closeBehavior => setSystem({ ...system, closeBehavior })}/></Box>}/>
          <SettingRow label="启动后最小化到托盘" description="保存后下次启动生效。" control={<SettingSwitch checked={system.startMinimizedToTray} onChange={event => setSystem({ ...system, startMinimizedToTray: event.target.checked })}/>}/>
        </>}
      </Stack>
    </SurfaceSection>
    <SurfaceSection
      title="外观"
      description="浅色或深色主题"
      action={<Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 140, sm: 220 } }}><SegmentedControl label="" value={mode} options={[{ value: 'light', label: <><LightModeRoundedIcon sx={{ fontSize: 16, verticalAlign: 'middle', mr: .5 }}/>浅色</> }, { value: 'dark', label: <><DarkModeRoundedIcon sx={{ fontSize: 16, verticalAlign: 'middle', mr: .5 }}/>深色</> }]} onChange={setMode}/></Box>}
    />
  </Stack>
}

function normalizeAmaneCookiesDraft(value?: Partial<AmaneSiteCookies>): AmaneSiteCookies {
  return {
    javDb: value?.javDb ?? '',
    javBus: value?.javBus ?? '',
    javLibrary: value?.javLibrary ?? '',
    dmm: value?.dmm ?? '',
    fc2: value?.fc2 ?? '',
  }
}

function PluginsSection({ amane, setAmane, metaTube, setMetaTube, javinizer, setJavinizer, providerNetwork, setProviderNetwork, onSyncAutoDetectedProxyUrl, javBus, setJavBus, wikipediaJp, setWikipediaJp, setNotice, onSave, onReloadSettings, onSaveAmane, onApplyScraperPreset, initialConfigureKey, onInitialConfigureHandled }: {
  amane: AmaneSettings
  setAmane: (value: AmaneSettings) => void
  metaTube: MetaTubeSettings
  setMetaTube: (value: MetaTubeSettings) => void
  javinizer: JavinizerSettings
  setJavinizer: (value: JavinizerSettings) => void
  providerNetwork?: ProviderNetworkSettings
  setProviderNetwork: (value: ProviderNetworkSettings) => void
  onSyncAutoDetectedProxyUrl?: (detectedUrl: string, autoSaved: boolean) => void
  javBus: JavBusSettings
  setJavBus: (value: JavBusSettings) => void
  wikipediaJp?: WebMetadataSettings
  setWikipediaJp?: (value: WebMetadataSettings) => void
  setNotice: (value: string, severity?: NoticeSeverity) => void
  onSave: () => Promise<boolean>
  onReloadSettings: () => Promise<void>
  onSaveAmane: (nextAmane: AmaneSettings) => Promise<boolean>
  onApplyScraperPreset: (nextAmane: AmaneSettings, nextMetaTube: MetaTubeSettings, nextJavinizer?: JavinizerSettings) => Promise<boolean>
  initialConfigureKey?: string
  onInitialConfigureHandled?: () => void
}) {
  const capabilities = clientCapabilities()
  const [ffmpeg, setFfmpeg] = useState<FfmpegToolStatus>()
  const [ffmpegLoaded, setFfmpegLoaded] = useState(false)
  const [ffmpegError, setFfmpegError] = useState('')
  const [ffmpegSettingsOpen, setFfmpegSettingsOpen] = useState(false)
  const [ffmpegSettings, setFfmpegSettings] = useState<FfmpegPluginSettings>()
  const [personDetection, setPersonDetection] = useState<PersonDetectionStatus>()
  const [amaneStatus, setAmaneStatus] = useState<AmaneToolStatus>()
  const [diagnostics, setDiagnostics] = useState<ProviderDiagnosticResult[]>([])
  const [probingProviders, setProbingProviders] = useState<Record<string, boolean>>({})
  const [diagnosticsError, setDiagnosticsError] = useState('')
  const diagnosticsBusy = Object.values(probingProviders).some(Boolean)
  const [expandedPlugin, setExpandedPlugin] = useState<string>('')
  const [javBusCandidateUrl, setJavBusCandidateUrl] = useState('')
  const [javBusUrlTestBusy, setJavBusUrlTestBusy] = useState(false)
  const [javBusUrlTestResult, setJavBusUrlTestResult] = useState<{ success: boolean; url: string; message: string; elapsedMilliseconds: number }>()
  const [javBusMirrorBusy, setJavBusMirrorBusy] = useState(false)
  const [javBusMirrorResult, setJavBusMirrorResult] = useState<JavBusMirrorBatchTestResult>()
  const [dockerStatus, setDockerStatus] = useState<LocalDockerScrapersStatus>()
  const [dockerBusy, setDockerBusy] = useState(false)
  const [dockerError, setDockerError] = useState('')
  const [dockerAmanePort, setDockerAmanePort] = useState('18086')
  const [dockerMetaTubePort, setDockerMetaTubePort] = useState('8080')
  const [dockerJavinizerPort, setDockerJavinizerPort] = useState('8765')
  const [dockerPortCheck, setDockerPortCheck] = useState<ScraperPortCheckResult>()
  const [dockerPortChecking, setDockerPortChecking] = useState(false)
  const [dockerLogsService, setDockerLogsService] = useState<'amane' | 'metatube' | 'javinizer' | ''>('')
  const [dockerLogs, setDockerLogs] = useState<LocalDockerScraperLogs>()
  const [dockerLogsBusy, setDockerLogsBusy] = useState(false)
  const [dockerWaitingStart, setDockerWaitingStart] = useState(false)
  const dockerInitializedRef = useRef(false)
  const [ffmpegInstallBusy, setFfmpegInstallBusy] = useState(false)
  const [composeAmanePort, setComposeAmanePort] = useState('18086')
  const [composeMetaTubePort, setComposeMetaTubePort] = useState('8080')
  const [composeJavinizerPort, setComposeJavinizerPort] = useState('8765')
  const [composeDataDir, setComposeDataDir] = useState('./scraper-data')
  const [composePreviewOpen, setComposePreviewOpen] = useState(false)
  const [fnosScraper, setFnosScraper] = useState<FnosScraperDeployStatus>()
  const [fnosScraperBusy, setFnosScraperBusy] = useState(false)
  const [fnosScraperError, setFnosScraperError] = useState('')
  const [fnosAmanePort, setFnosAmanePort] = useState('18086')
  const [fnosMetaTubePort, setFnosMetaTubePort] = useState('8080')
  const [fnosJavinizerPort, setFnosJavinizerPort] = useState('8765')
  const fnosInitializedRef = useRef(false)
  const fnosAppliedRequestRef = useRef('')
  const metaTubeRef = useRef(metaTube)
  metaTubeRef.current = metaTube
  const javinizerRef = useRef(javinizer)
  javinizerRef.current = javinizer
  const javBusRef = useRef(javBus)
  javBusRef.current = javBus
  const [scraperVersions, setScraperVersions] = useState<ScraperVersionsOverview>()
  const [amaneWebOpening, setAmaneWebOpening] = useState(false)
  const [showAmaneToken, setShowAmaneToken] = useState(false)
  const [showJavinizerToken, setShowJavinizerToken] = useState(false)
  const [amaneCookieDraft, setAmaneCookieDraft] = useState<AmaneSiteCookies>(() => normalizeAmaneCookiesDraft(amane.siteCookies))
  const [amaneCookieDirty, setAmaneCookieDirty] = useState(false)
  const [cookieDialogOpen, setCookieDialogOpen] = useState(false)
  const [showAmaneCookies, setShowAmaneCookies] = useState<Record<keyof AmaneSiteCookies, boolean>>({
    javDb: false,
    javBus: false,
    javLibrary: false,
    dmm: false,
    fc2: false,
  })
  const [amaneRemoteCookieStatus, setAmaneRemoteCookieStatus] = useState<AmaneRemoteCookieStatus>()
  const [amaneCookieSyncBusy, setAmaneCookieSyncBusy] = useState(false)
  const [amaneCookieTestBusy, setAmaneCookieTestBusy] = useState<Record<string, boolean>>({})
  const [amaneCookieTestResults, setAmaneCookieTestResults] = useState<Record<string, AmaneSiteCookieTestItem>>({})
  const [amaneCookieProxySummary, setAmaneCookieProxySummary] = useState('')
  const [autoNetworkStatus, setAutoNetworkStatus] = useState<AutoProxyStatus>()
  const [autoNetworkBusy, setAutoNetworkBusy] = useState(false)
  const [autoNetworkError, setAutoNetworkError] = useState('')
  const network = providerNetwork ?? { proxyMode: 'System', proxyUrl: '', username: '', password: '' }
  const runAutoNetworkDetect = useCallback(async (forceRefresh: boolean) => {
    setAutoNetworkBusy(true)
    setAutoNetworkError('')
    try {
      const result = forceRefresh
        ? await bridge.detectAutoNetwork({ network, forceRefresh: true, autoSave: true })
        : await bridge.networkAutoStatus(false)
      setAutoNetworkStatus(result)
      if (result.detectedLocalProxyUrl) {
        onSyncAutoDetectedProxyUrl?.(result.detectedLocalProxyUrl, result.autoSavedToSettings)
      }
      if (forceRefresh) {
        setNotice(result.summary, result.effectiveChannel === 'Direct' && result.steps.every(s => s.status !== 'selected') ? 'warning' : 'success')
      }
    } catch (reason) {
      const msg = reason instanceof Error ? reason.message : '自动网络检测失败'
      setAutoNetworkError(msg)
      if (forceRefresh) setNotice(msg, 'warning')
    } finally {
      setAutoNetworkBusy(false)
    }
  }, [network, onSyncAutoDetectedProxyUrl, setNotice])
  useEffect(() => {
    void bridge.networkAutoStatus(false)
      .then((result) => {
        setAutoNetworkStatus(result)
        if (result.detectedLocalProxyUrl) {
          onSyncAutoDetectedProxyUrl?.(result.detectedLocalProxyUrl, result.autoSavedToSettings)
        }
      })
      .catch(() => undefined)
  }, [])
  const refreshAmaneCookieStatus = useCallback(() => {
    if (!amane.enabled || !amane.baseUrl.trim() || !amane.apiToken.trim()) {
      setAmaneRemoteCookieStatus(undefined)
      return
    }
    bridge.amaneCookieStatus().then(setAmaneRemoteCookieStatus).catch(() => undefined)
  }, [amane.apiToken, amane.baseUrl, amane.enabled])
  useEffect(() => {
    if (expandedPlugin !== 'amane' && !cookieDialogOpen) return
    setAmaneCookieDraft(normalizeAmaneCookiesDraft(amane.siteCookies))
    setAmaneCookieDirty(false)
    setAmaneCookieTestResults({})
    setAmaneCookieProxySummary('')
    refreshAmaneCookieStatus()
  }, [expandedPlugin, cookieDialogOpen])
  const amaneSiteApiKey: Record<keyof AmaneSiteCookies, 'javdb' | 'javbus' | 'javlibrary' | 'dmm' | 'fc2'> = {
    javDb: 'javdb',
    javBus: 'javbus',
    javLibrary: 'javlibrary',
    dmm: 'dmm',
    fc2: 'fc2',
  }
  const updateAmaneCookieField = (key: keyof AmaneSiteCookies, value: string) => {
    setAmaneCookieDraft(current => ({ ...current, [key]: value }))
    setAmaneCookieDirty(true)
    const apiKey = amaneSiteApiKey[key]
    setAmaneCookieTestResults(current => {
      if (!(apiKey in current)) return current
      const next = { ...current }
      delete next[apiKey]
      return next
    })
  }
  const cookieTestStatusMeta = (status: AmaneCookieTestStatus): { label: string; color: 'success' | 'error' | 'warning' | 'default' } => {
    const map: Record<AmaneCookieTestStatus, { label: string; color: 'success' | 'error' | 'warning' | 'default' }> = {
      valid: { label: 'Cookie 有效', color: 'success' },
      expired: { label: '已失效', color: 'error' },
      blocked: { label: '被反爬拦截', color: 'warning' },
      geo_restricted: { label: '地区受限', color: 'warning' },
      invalid_format: { label: '格式无效', color: 'error' },
      network_error: { label: '网络异常', color: 'error' },
      unconfigured: { label: '未配置', color: 'default' },
    }
    return map[status]
  }
  const testAmaneCookiesNow = async (siteKey?: 'javdb' | 'javbus' | 'javlibrary' | 'dmm' | 'fc2') => {
    const busyKey = siteKey ?? 'all'
    setAmaneCookieTestBusy(current => ({ ...current, [busyKey]: true }))
    try {
      const result = await bridge.testAmaneCookies({
        siteCookies: amaneCookieDraft,
        sites: siteKey ? [siteKey] : undefined,
        amane,
      })
      setAmaneCookieProxySummary(result.proxySummary || '')
      setAmaneCookieTestResults(current => {
        const next = { ...current }
        for (const item of result.items) next[item.site] = item
        return next
      })
      if (siteKey && result.items.length === 1) {
        const single = result.items[0]
        setNotice(`${single.label}：${single.message}`)
      } else if (result.message) {
        setNotice(result.message)
      }
    } catch (reason) {
      setNotice(reason instanceof Error ? reason.message : '站点 Cookie 检测失败。')
    } finally {
      setAmaneCookieTestBusy(current => ({ ...current, [busyKey]: false }))
    }
  }
  const saveAmaneDialog = async () => {
    const nextAmane: AmaneSettings = amaneCookieDirty
      ? { ...amane, siteCookies: amaneCookieDraft, siteCookiesUpdateRequested: true }
      : amane
    const saved = await onSaveAmane(nextAmane)
    if (saved) {
      setAmaneCookieDirty(false)
      refreshAmaneCookieStatus()
    }
    return saved
  }
  const syncAmaneCookiesNow = async () => {
    setAmaneCookieSyncBusy(true)
    try {
      if (amaneCookieDirty) {
        await onSaveAmane({ ...amane, siteCookies: amaneCookieDraft, siteCookiesUpdateRequested: true })
        setAmaneCookieDirty(false)
      } else {
        const result = await bridge.syncAmaneCookies()
        setNotice(result.message || (result.succeeded ? '已同步 Cookie 到 Amane。' : '同步 Cookie 到 Amane 失败。'))
      }
      refreshAmaneCookieStatus()
    } catch (reason) {
      setNotice(reason instanceof Error ? reason.message : '同步 Cookie 到 Amane 失败。')
    } finally {
      setAmaneCookieSyncBusy(false)
    }
  }
  const allCookieConfiguredCount = (['javDb', 'javBus', 'javLibrary', 'dmm', 'fc2'] as const)
    .filter(key => Boolean(amaneCookieDraft[key]?.trim()) || Boolean(amaneRemoteCookieStatus?.[key]))
    .length
  const refreshScraperVersions = useCallback((force = false) => {
    bridge.scraperVersions(force).then(setScraperVersions).catch(() => undefined)
  }, [])
  const refreshFfmpeg = () => bridge.ffmpegStatus()
    .then(value => { setFfmpegError(''); setFfmpeg(value); setFfmpegLoaded(true) })
    .catch((reason: Error) => { setFfmpegError(reason.message); setFfmpegLoaded(true) })
  const installLocalFfmpeg = async () => {
    if (!capabilities.canInstallLocalFfmpeg || ffmpegInstallBusy) return
    setFfmpegInstallBusy(true)
    setFfmpegError('')
    try {
      const result = await bridge.installFfmpeg()
      setFfmpeg(result.status)
      setFfmpegSettings(result.settings)
      setNotice(result.message || 'FFmpeg 下载并配置完成。')
    } catch (reason) {
      const message = reason instanceof Error ? reason.message : String(reason)
      setFfmpegError(message)
      setNotice(message)
    } finally {
      setFfmpegInstallBusy(false)
    }
  }
  const openFfmpegSettings = () => Promise.all([bridge.ffmpegSettings(), bridge.personDetectionStatus()])
    .then(([settings, detection]) => { setFfmpegSettings(settings); setPersonDetection(detection); setFfmpegSettingsOpen(true) })
    .catch((reason: Error) => setNotice(reason.message))
  const saveFfmpegSettings = () => ffmpegSettings && bridge.saveFfmpegSettings(ffmpegSettings)
    .then(value => { setFfmpegSettings(value); setFfmpegSettingsOpen(false); setNotice('FFmpeg 插件设置已保存'); void refreshFfmpeg() })
    .catch((reason: Error) => setNotice(reason.message))
  const refreshAmane = () => bridge.amaneStatus().then(setAmaneStatus).catch((reason: Error) => setAmaneStatus({ success: false, provider: 'Amane', message: reason.message, elapsedMilliseconds: 0 }))
  const toDiagnosticItem = useCallback((name: string, result: { success: boolean; provider: string; message: string; elapsedMilliseconds: number; diagnosticCode?: string }) => ({
    provider: result.provider,
    reachable: result.success,
    scope: name === 'JavBus' ? 'title / director / series / tags / cover' : name === 'AI' ? 'AI enrich / search / translation' : 'movie data / actors / tags / images',
    recommendation: result.success ? '当前无需处理' : '请检查配置、代理和服务状态',
    message: result.message,
    testedAt: new Date().toISOString(),
    elapsedMilliseconds: result.elapsedMilliseconds,
    status: (result.success ? 'Available' : 'Unavailable') as 'Available' | 'Unavailable',
    diagnosticCode: result.diagnosticCode,
    lastSuccessfulAt: result.success ? new Date().toISOString() : undefined,
  }), [])
  const refreshDiagnostics = useCallback(() => {
    setDiagnosticsError('')
    const currentMetaTube = metaTubeRef.current
    const currentJavinizer = javinizerRef.current
    const currentJavBus = javBusRef.current

    const targets: Array<{ key: string; name: string; run: () => Promise<{ success: boolean; provider: string; message: string; elapsedMilliseconds: number }> }> = []
    if (currentMetaTube.enabled && currentMetaTube.baseUrl.trim()) {
      targets.push({ key: 'MetaTube', name: 'MetaTube', run: () => bridge.testMetaTube(currentMetaTube) })
    }
    if (currentJavinizer.enabled && currentJavinizer.baseUrl.trim()) {
      targets.push({ key: 'Javinizer', name: 'Javinizer', run: () => bridge.testJavinizer(currentJavinizer) })
    }
    if (currentJavBus.enabled && (currentJavBus.baseUrl || 'https://www.javbus.com/').trim()) {
      targets.push({ key: 'JavBus', name: 'JavBus', run: () => bridge.testJavBus(currentJavBus) })
    }

    if (targets.length === 0) {
      setProbingProviders({})
      void bridge.providerDiagnostics()
        .then(results => {
          setDiagnostics(results.filter(item => item.provider !== 'Crawl4AI' && item.provider !== 'AI'))
          setNotice('网络来源检测已刷新；同步任务只会调用当前可达的来源。')
        })
        .catch((reason: Error) => setDiagnosticsError(reason.message))
      return
    }

    setProbingProviders(current => {
      const next = { ...current }
      for (const target of targets) next[target.key] = true
      return next
    })

    // Sync server diagnostics snapshot in the background without blocking individual UI rows.
    void bridge.providerDiagnostics().catch(() => undefined)

    let remaining = targets.length
    for (const target of targets) {
      target.run()
        .then(result => {
          setDiagnostics(current => [...current.filter(item => item.provider !== target.key), toDiagnosticItem(target.name, { ...result, provider: target.key })])
        })
        .catch((reason: Error) => {
          setDiagnostics(current => [
            ...current.filter(item => item.provider !== target.key),
            toDiagnosticItem(target.name, { success: false, provider: target.key, message: reason.message || `检测 ${target.name} 失败。`, elapsedMilliseconds: 0 }),
          ])
        })
        .finally(() => {
          setProbingProviders(current => ({ ...current, [target.key]: false }))
          remaining -= 1
          if (remaining === 0) {
            setNotice('网络来源检测已刷新；同步任务只会调用当前可达的来源。')
          }
        })
    }
  }, [setNotice, toDiagnosticItem])
  const refreshDockerScrapers = useCallback(() => {
    if (!capabilities.canManageLocalDockerScrapers) return
    setDockerBusy(true)
    setDockerError('')
    desktopPlatform.getLocalDockerScrapersStatus()
      .then(status => {
        setDockerStatus(status)
        if (status.dockerRunning) setDockerWaitingStart(false)
        if (!dockerInitializedRef.current) {
          dockerInitializedRef.current = true
          if (status.amanePort >= 1024) setDockerAmanePort(String(status.amanePort))
          if (status.metaTubePort >= 1024) setDockerMetaTubePort(String(status.metaTubePort))
          if (status.javinizerPort >= 1024) setDockerJavinizerPort(String(status.javinizerPort))
        }
      })
      .catch((reason: Error) => setDockerError(reason.message))
      .finally(() => setDockerBusy(false))
  }, [capabilities.canManageLocalDockerScrapers])
  useEffect(() => {
    if (!capabilities.canManageLocalDockerScrapers) return
    const a = Number.parseInt(dockerAmanePort, 10)
    const m = Number.parseInt(dockerMetaTubePort, 10)
    const j = Number.parseInt(dockerJavinizerPort, 10)
    if (![a, m, j].every(port => Number.isInteger(port) && port >= 1024 && port <= 65535)) {
      setDockerPortCheck(undefined)
      return
    }
    setDockerPortChecking(true)
    setDockerPortCheck(undefined)
    const timer = window.setTimeout(() => {
      desktopPlatform.checkLocalScraperPorts(a, m, j)
        .then(setDockerPortCheck)
        .catch(() => setDockerPortCheck(undefined))
        .finally(() => setDockerPortChecking(false))
    }, 450)
    return () => { window.clearTimeout(timer); setDockerPortChecking(false) }
  }, [capabilities.canManageLocalDockerScrapers, dockerAmanePort, dockerJavinizerPort, dockerMetaTubePort])
  useEffect(() => {
    if (!capabilities.canManageLocalDockerScrapers || !dockerWaitingStart) return
    let active = true
    let inFlight = false
    let ticks = 0
    const timer = window.setInterval(() => {
      if (!active || inFlight) return
      ticks += 1
      if (ticks > 30) {
        setDockerWaitingStart(false)
        return
      }
      inFlight = true
      void desktopPlatform.getLocalDockerScrapersStatus()
        .then(status => {
          if (!active) return
          setDockerStatus(status)
          if (status.dockerRunning) {
            setDockerWaitingStart(false)
            setNotice('Docker Desktop 已就绪，现在可以点击「一键安装并接入」。')
          }
        })
        .catch(() => undefined)
        .finally(() => { inFlight = false })
    }, 3_000)
    return () => {
      active = false
      window.clearInterval(timer)
    }
  }, [capabilities.canManageLocalDockerScrapers, dockerWaitingStart, setNotice])
  const applyFnosScraperPreset = useCallback(async (_status?: FnosScraperDeployStatus) => {
    try {
      const result = await bridge.fnosScraperSyncSettings()
      if (!result.success) {
        setNotice(result.message || 'NAS 同步地址与 Token 保存失败。', 'warning')
        return
      }
      // Reload draft & original from server so subsequent auto-saves never overwrite the newly synced
      // Amane / MetaTube / Javinizer URLs, enabled flags, or tokens with stale in-memory state.
      await onReloadSettings()
      void refreshAmane()
      refreshDiagnostics()
      refreshScraperVersions(true)
      window.setTimeout(() => { refreshDiagnostics(); refreshScraperVersions(true) }, 1800)
      window.setTimeout(() => refreshDiagnostics(), 5000)
      setNotice(result.message || 'NAS 同步服务地址与 Token 已由服务端写入软件设置。')
    } catch (reason) {
      setNotice(reason instanceof Error ? reason.message : String(reason), 'error')
    }
  }, [onReloadSettings, refreshAmane, refreshDiagnostics, refreshScraperVersions, setNotice])
  const handleFnosStatusUpdate = useCallback((status: FnosScraperDeployStatus) => {
    setFnosScraper(status)
    if (!fnosInitializedRef.current && status.supported) {
      fnosInitializedRef.current = true
      if (status.amanePort >= 1024) setFnosAmanePort(String(status.amanePort))
      if (status.metaTubePort >= 1024) setFnosMetaTubePort(String(status.metaTubePort))
      if (status.javinizerPort && status.javinizerPort >= 1024) setFnosJavinizerPort(String(status.javinizerPort))
    }
    if (status.state === 'failed' && status.error) {
      setFnosScraperError(status.error)
    } else if (status.state === 'succeeded') {
      setFnosScraperError('')
    }
    if (
      status.state === 'succeeded'
      && status.requestId
      && (status.action === 'deploy' || status.action === 'pull' || status.action === 'start')
      && (status.amaneRunning || status.metaTubeRunning || status.javinizerRunning)
      && fnosAppliedRequestRef.current !== status.requestId
    ) {
      fnosAppliedRequestRef.current = status.requestId
      void applyFnosScraperPreset(status)
    }
  }, [applyFnosScraperPreset])
  const refreshFnosScrapers = useCallback((forceHostRefresh = false) => {
    if (capabilities.canManageLocalDockerScrapers) return
    setFnosScraperBusy(true)
    setFnosScraperError('')
    bridge.fnosScraperStatus(forceHostRefresh)
      .then(handleFnosStatusUpdate)
      .catch((reason: Error) => setFnosScraperError(reason.message))
      .finally(() => setFnosScraperBusy(false))
  }, [capabilities.canManageLocalDockerScrapers, handleFnosStatusUpdate])
  const triggerFnosScraperAction = async (action: FnosScraperDeployAction) => {
    if (action === 'remove') {
      const confirmed = await appConfirm({
        title: '移除 NAS 同步容器',
        message: '确认移除 NAS 独立项目 lmm-scraper 中的容器（lmm-amane、lmm-metatube 与 lmm-javinizer）吗？独立数据目录与模型配置会保留，不影响 LMM 主程序，随时可重新一键部署。',
        confirmText: '移除容器',
        tone: 'warning',
      })
      if (!confirmed) return
    }
    setFnosScraperBusy(true)
    setFnosScraperError('')
    try {
      const status = await bridge.fnosScraperAction({
        action,
        amanePort: Number.parseInt(fnosAmanePort, 10) || 18086,
        metaTubePort: Number.parseInt(fnosMetaTubePort, 10) || 8080,
        javinizerPort: Number.parseInt(fnosJavinizerPort, 10) || 8765,
        proxyUrl: UNIFIED_CONTAINER_PROXY_RELAY_URL,
      })
      handleFnosStatusUpdate(status)
      setNotice(status.message || '已提交 NAS 同步服务操作。')
    } catch (reason) {
      setFnosScraperError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setFnosScraperBusy(false)
    }
  }
  useEffect(() => {
    void refreshFfmpeg()
    refreshScraperVersions(false)
    void bridge.ffmpegSettings().then(setFfmpegSettings).catch((reason: Error) => setNotice(reason.message))
    if (capabilities.canManageLocalDockerScrapers) refreshDockerScrapers()
    if (!capabilities.canManageLocalDockerScrapers) {
      void bridge.fnosScraperStatus(true).then(handleFnosStatusUpdate).catch(() => undefined)
    }
  }, [])
  useEffect(() => {
    if (capabilities.canManageLocalDockerScrapers) return
    if (fnosScraper?.state !== 'queued' && fnosScraper?.state !== 'running') return
    const controller = new AbortController()
    const stop = serialPoll(() => bridge.fnosScraperStatus(false, controller.signal).then(handleFnosStatusUpdate), 2_000)
    return () => { controller.abort(); stop() }
  }, [capabilities.canManageLocalDockerScrapers, fnosScraper?.state, handleFnosStatusUpdate])
  const composeYamlText = useMemo(() => buildScraperComposeYaml({
    amanePort: Number.parseInt(composeAmanePort, 10) || 18086,
    metaTubePort: Number.parseInt(composeMetaTubePort, 10) || 8080,
    javinizerPort: Number.parseInt(composeJavinizerPort, 10) || 8765,
    proxyUrl: UNIFIED_CONTAINER_PROXY_RELAY_URL,
    dataDir: composeDataDir,
  }), [composeAmanePort, composeDataDir, composeJavinizerPort, composeMetaTubePort])
  const normalizedComposeDataDir = (composeDataDir.trim().replace(/[\\/]+$/, '') || './scraper-data').replace(/^\.[\\/]/, '')
  const copyScraperCompose = async () => {
    if (await copyTextToClipboard(composeYamlText)) {
      setNotice('已复制 Amane + MetaTube + Javinizer Docker Compose 模板到剪贴板。')
    } else {
      setComposePreviewOpen(true)
      setNotice('无法直接访问剪贴板，已展开下方模板请全选复制。')
    }
  }
  const downloadScraperCompose = () => {
    const blob = new Blob([composeYamlText], { type: 'text/yaml;charset=utf-8' })
    const url = URL.createObjectURL(blob)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = 'docker-compose.yml'
    anchor.click()
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
    setNotice('已生成 docker-compose.yml 下载文件（推荐项目名称：lmm-scraper）。')
  }
  const syncLocalDockerPreset = async () => {
    if (!dockerStatus) return
    const nextAmane: AmaneSettings = dockerStatus.amaneRunning && dockerStatus.amaneTokenReady
      ? { ...amane, enabled: true, baseUrl: dockerStatus.amaneUrl, apiToken: dockerStatus.amaneToken }
      : dockerStatus.amaneRunning
        ? { ...amane, enabled: true, baseUrl: dockerStatus.amaneUrl }
        : amane
    const nextMetaTube: MetaTubeSettings = dockerStatus.metaTubeRunning
      ? { ...metaTube, enabled: true, baseUrl: dockerStatus.metaTubeUrl }
      : metaTube
    const nextJavinizer: JavinizerSettings = dockerStatus.javinizerRunning && dockerStatus.javinizerTokenReady
      ? { ...javinizer, enabled: true, baseUrl: dockerStatus.javinizerUrl, apiToken: dockerStatus.javinizerToken, apiTokenUpdateRequested: true }
      : dockerStatus.javinizerRunning
        ? { ...javinizer, enabled: true, baseUrl: dockerStatus.javinizerUrl }
        : javinizer
    const saved = await onApplyScraperPreset(nextAmane, nextMetaTube, nextJavinizer)
    if (saved) {
      void refreshAmane()
      refreshDiagnostics()
      setNotice('已同步本机 Amane / MetaTube / Javinizer 地址与 Token 并保存。')
    }
  }
  const launchDesktopDocker = async () => {
    setDockerBusy(true)
    setDockerError('')
    try {
      const msg = await desktopPlatform.launchDockerDesktop()
      setDockerWaitingStart(true)
      setNotice(msg)
    } catch (reason) {
      setDockerError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setDockerBusy(false)
    }
  }
  const deployDockerScrapers = async (pullLatest = false) => {
    setDockerBusy(true)
    setDockerError('')
    try {
      const status = await desktopPlatform.deployLocalDockerScrapers(
        UNIFIED_CONTAINER_PROXY_RELAY_URL,
        pullLatest,
        {
          amanePort: Number.parseInt(dockerAmanePort, 10) || 18086,
          metaTubePort: Number.parseInt(dockerMetaTubePort, 10) || 8080,
          javinizerPort: Number.parseInt(dockerJavinizerPort, 10) || 8765,
        },
      )
      setDockerStatus(status)
      if (status.amanePort >= 1024) setDockerAmanePort(String(status.amanePort))
      if (status.metaTubePort >= 1024) setDockerMetaTubePort(String(status.metaTubePort))
      if (status.javinizerPort >= 1024) setDockerJavinizerPort(String(status.javinizerPort))
      if (status.amaneRunning || status.metaTubeRunning || status.javinizerRunning) {
        const nextAmane: AmaneSettings = status.amaneRunning && status.amaneTokenReady
          ? { ...amane, enabled: true, baseUrl: status.amaneUrl, apiToken: status.amaneToken }
          : status.amaneRunning
            ? { ...amane, enabled: true, baseUrl: status.amaneUrl }
            : amane
        const nextMetaTube: MetaTubeSettings = status.metaTubeRunning
          ? { ...metaTube, enabled: true, baseUrl: status.metaTubeUrl }
          : metaTube
        const nextJavinizer: JavinizerSettings = status.javinizerRunning && status.javinizerTokenReady
          ? { ...javinizer, enabled: true, baseUrl: status.javinizerUrl, apiToken: status.javinizerToken, apiTokenUpdateRequested: true }
          : status.javinizerRunning
            ? { ...javinizer, enabled: true, baseUrl: status.javinizerUrl }
            : javinizer
        const saved = await onApplyScraperPreset(nextAmane, nextMetaTube, nextJavinizer)
        if (saved) {
          void refreshAmane()
          refreshDiagnostics()
          refreshScraperVersions(pullLatest)
          window.setTimeout(() => { refreshDiagnostics(); refreshScraperVersions(true) }, 1800)
          window.setTimeout(() => refreshDiagnostics(), 5000)
        }
      } else if (pullLatest) {
        refreshScraperVersions(true)
      }
      setNotice(status.message || '已完成本机 Docker 同步服务部署。')
    } catch (reason) {
      setDockerError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setDockerBusy(false)
    }
  }
  const controlDockerScrapers = async (action: 'start' | 'stop' | 'restart' | 'remove') => {
    if (action === 'remove') {
      const confirmed = await appConfirm({
        title: '移除本机同步容器',
        message: '确认移除本机 Docker 同步容器（lmm-amane、lmm-metatube 与 lmm-javinizer）吗？数据目录与配置将保留，随时可重新一键启动。',
        confirmText: '移除容器',
        tone: 'warning',
      })
      if (!confirmed) return
    }
    setDockerBusy(true)
    setDockerError('')
    try {
      const status = await desktopPlatform.controlLocalDockerScrapers(action)
      setDockerStatus(status)
      if (status.amanePort >= 1024) setDockerAmanePort(String(status.amanePort))
      if (status.metaTubePort >= 1024) setDockerMetaTubePort(String(status.metaTubePort))
      if (status.javinizerPort >= 1024) setDockerJavinizerPort(String(status.javinizerPort))
      if (action === 'start' || action === 'restart') {
        const portsChanged = (status.switchedPorts?.length ?? 0) > 0
          || (status.amaneRunning && status.amaneUrl && status.amaneUrl !== amane.baseUrl)
          || (status.metaTubeRunning && status.metaTubeUrl && status.metaTubeUrl !== metaTube.baseUrl)
          || (status.javinizerRunning && status.javinizerUrl && status.javinizerUrl !== javinizer.baseUrl)
        const tokenUpdated = Boolean(status.amaneToken || (status.javinizerRunning && status.javinizerTokenReady && status.javinizerToken))
        if (portsChanged || tokenUpdated) {
          const nextAmane: AmaneSettings = status.amaneToken
            ? { ...amane, enabled: true, baseUrl: status.amaneUrl, apiToken: status.amaneToken }
            : status.amaneRunning
              ? { ...amane, enabled: true, baseUrl: status.amaneUrl }
              : amane
          const nextMetaTube: MetaTubeSettings = status.metaTubeRunning
            ? { ...metaTube, enabled: true, baseUrl: status.metaTubeUrl }
            : metaTube
          const nextJavinizer: JavinizerSettings = status.javinizerRunning && status.javinizerTokenReady && status.javinizerToken
            ? { ...javinizer, enabled: true, baseUrl: status.javinizerUrl, apiToken: status.javinizerToken, apiTokenUpdateRequested: true }
            : status.javinizerRunning
              ? { ...javinizer, enabled: true, baseUrl: status.javinizerUrl }
              : javinizer
          await onApplyScraperPreset(nextAmane, nextMetaTube, nextJavinizer)
        }
        void refreshAmane()
        refreshDiagnostics()
      }
      setNotice(status.message || 'Docker 操作完成。')
    } catch (reason) {
      setDockerError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setDockerBusy(false)
    }
  }
  const importDockerScraperArchive = async () => {
    try {
      const selected = await desktopPlatform.chooseArchiveFile()
      if (!selected) return
      setDockerBusy(true)
      setDockerError('')
      const status = await desktopPlatform.loadLocalDockerScraperArchive(selected)
      setDockerStatus(status)
      setNotice(status.message || '离线镜像导入完成。')
    } catch (reason) {
      setDockerError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setDockerBusy(false)
    }
  }
  const toggleDockerLogs = async (service: 'amane' | 'metatube' | 'javinizer') => {
    if (dockerLogsService === service) { setDockerLogsService(''); setDockerLogs(undefined); return }
    setDockerLogsService(service)
    setDockerLogsBusy(true)
    try {
      setDockerLogs(await desktopPlatform.getLocalDockerScraperLogs(service, 50))
    } catch (reason) {
      setDockerLogs({ service, lines: [], message: reason instanceof Error ? reason.message : String(reason) })
    } finally {
      setDockerLogsBusy(false)
    }
  }
  useEffect(() => {
    if (!initialConfigureKey) return
    if (initialConfigureKey === 'Amane') setExpandedPlugin('amane')
    else if (initialConfigureKey === 'MetaTube') setExpandedPlugin('metatube')
    else if (initialConfigureKey === 'Javinizer') setExpandedPlugin('javinizer')
    else if (initialConfigureKey === 'JavBus') setExpandedPlugin('javbus')
    else if (initialConfigureKey === 'FFmpeg') {
      void Promise.all([bridge.ffmpegSettings(), bridge.personDetectionStatus()])
        .then(([settings, detection]) => { setFfmpegSettings(settings); setPersonDetection(detection); setFfmpegSettingsOpen(true) })
        .catch((reason: Error) => setNotice(reason.message))
    }
    onInitialConfigureHandled?.()
  }, [initialConfigureKey, onInitialConfigureHandled, setNotice])
  const toggleFfmpeg = (enabled: boolean) => {
    if (!ffmpegSettings) return
    const next = { ...ffmpegSettings, enabled }
    setFfmpegSettings(next)
    void bridge.saveFfmpegSettings(next).then(setFfmpegSettings).catch((reason: Error) => setNotice(reason.message))
  }
  const resultFor = (provider: string) => diagnostics.find(item => item.provider === provider)
  const statusFor = (provider: string, configured = true) => {
    if (!configured) return '未配置'
    if (probingProviders[provider]) return '检测中'
    const result = resultFor(provider)
    if (!result) return '未检测'
    if (result.reachable) return '已连接'
    const codeLabel: Record<string, string> = {
      ContainerNotRunning: '容器未运行',
      Initializing: '首次初始化中',
      ConnectionRefused: '连接被拒',
      Timeout: '探活超时',
      AuthenticationFailed: '认证失败',
      UpstreamError: '服务返回异常',
      Available: '已连接',
    }
    if (result.diagnosticCode && codeLabel[result.diagnosticCode]) return codeLabel[result.diagnosticCode]
    const text = result.message.toLowerCase()
    if (text.includes('timeout') || text.includes('超时')) return '连接超时'
    if (text.includes('未完成首次初始化') || text.includes('not initialized')) return '未初始化'
    if (text.includes('402') || text.includes('余额不足')) return '额度不足'
    if (text.includes('429') || text.includes('限流')) return '请求限流'
    if (provider === 'JavBus' && (text.includes('cloudflare') || text.includes('driver-verify') || text.includes('verification'))) {
      return javBus.cookie ? 'Cookie可能已失效 / 需要重新验证' : '需要验证 / 未配置 Cookie'
    }
    if (text.includes('auth') || text.includes('401') || text.includes('403') || text.includes('密钥无效') || text.includes('认证失败')) return '认证失败'
    if (text.includes('json') || text.includes('format')) return '返回异常'
    return '不可用'
  }
  const statusTone = (status: string) => (status === '已连接' || status === '已连接并认证')
    ? 'success'
    : status === '检测中' || status === '首次初始化中'
      ? 'info'
      : status === '未初始化' || status === '容器未运行' || status === '探活超时' || status === '额度不足' || status === '请求限流' || status === '未配置密钥' || status === '未配置完整'
        ? 'warning'
        : status === '未检测' || status === '未配置'
          ? 'neutral'
          : 'error'
  const updateTestResult = (name: string, work: Promise<{ success: boolean; provider: string; message: string; elapsedMilliseconds: number; diagnosticCode?: string }>) => {
    setProbingProviders(current => ({ ...current, [name]: true }))
    work.then(result => {
      setDiagnostics(current => [...current.filter(item => item.provider !== result.provider), toDiagnosticItem(name, result)])
      setNotice(result.message, result.success ? 'success' : 'warning')
    }).catch((reason: Error) => setDiagnosticsError(reason.message))
      .finally(() => setProbingProviders(current => ({ ...current, [name]: false })))
  }
  const amaneStatusLabel = !amane.enabled
    ? '未启用'
    : !amaneStatus || amaneStatus.message.includes('未启用')
      ? '未检测'
      : amaneStatus.success
        ? '已连接并认证'
        : /401|403|unauthori[sz]ed|forbidden|token/i.test(amaneStatus.message) ? '认证失败'
          : /timeout|timed out|超时/i.test(amaneStatus.message) ? '连接超时'
            : '连接失败'
  const amaneStatusTone: 'success' | 'info' | 'neutral' | 'error' = amaneStatusLabel === '已连接并认证' ? 'success' : amaneStatusLabel === '未启用' || amaneStatusLabel === '未检测' ? 'neutral' : 'error'
  const openExternalLink = (rawUrl: string) => {
    const url = rawUrl.trim()
    if (!url) return
    if (capabilities.isDesktop) {
      desktopPlatform.openUrl(url).catch((reason: Error) => setNotice(reason.message))
    } else {
      window.open(url, '_blank', 'noopener,noreferrer')
    }
  }
  const openAmaneWebConsole = async () => {
    const targetUrl = amane.baseUrl.trim()
    const apiToken = amane.apiToken.trim()
    if (!targetUrl) {
      setNotice('请先填写 Amane 服务地址。')
      return
    }
    setAmaneWebOpening(true)
    if (capabilities.isDesktop) {
      try {
        const message = await desktopPlatform.openAmaneWeb(targetUrl, apiToken)
        setNotice(message)
      } catch (reason) {
        setNotice(reason instanceof Error ? reason.message : '打开 Amane 网页失败。')
      } finally {
        setAmaneWebOpening(false)
      }
      return
    }
    const popup = window.open('about:blank', '_blank')
    try {
      const session = await bridge.prepareAmaneWebSession(targetUrl, apiToken)
      if (session.mode === 'clipboard' && apiToken) {
        await copyTextToClipboard(apiToken)
      }
      if (popup && !popup.closed) {
        popup.opener = null
        popup.location.href = session.targetUrl
      } else {
        window.open(session.targetUrl, '_blank', 'noopener,noreferrer')
      }
      setNotice(session.message)
    } catch (reason) {
      if (popup && !popup.closed) popup.close()
      setNotice(reason instanceof Error ? reason.message : '打开 Amane 网页失败。')
    } finally {
      setAmaneWebOpening(false)
    }
  }
  const scraperUpdateItems = [
    scraperVersions?.amane?.status === 'update-available' && scraperVersions.amane.latestVersion
      ? `Amane v${scraperVersions.amane.latestVersion}`
      : '',
    scraperVersions?.metaTube?.status === 'update-available' && scraperVersions.metaTube.latestVersion
      ? `MetaTube v${scraperVersions.metaTube.latestVersion}`
      : '',
    scraperVersions?.javinizer?.status === 'update-available' && scraperVersions.javinizer.latestVersion
      ? `Javinizer-Go v${scraperVersions.javinizer.latestVersion}`
      : '',
  ].filter(Boolean)
  const scraperUpdateSummary = scraperUpdateItems.join(' · ')
  const renderVersionBadge = (info?: ScraperServiceVersion) => {
    if (!info) return undefined
    const hasUpdate = info.status === 'update-available' && Boolean(info.latestVersion)
    if (!info.currentVersion && !hasUpdate) return undefined
    return (
      <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
        {info.currentVersion && (
          <Chip size="small" variant="outlined" label={`v${info.currentVersion}`} sx={{ height: 22, fontSize: '0.7rem' }}/>
        )}
        {hasUpdate && (
          <Tooltip title={info.message || `上游已发布新版本 v${info.latestVersion}，可在上方点击「更新镜像」拉取升级`}>
            <Chip
              size="small"
              color="warning"
              label={`有新版本 v${info.latestVersion}`}
              clickable={Boolean(info.releaseUrl)}
              onClick={() => info.releaseUrl && openExternalLink(info.releaseUrl)}
              sx={{ height: 22, fontSize: '0.7rem', fontWeight: 700 }}
            />
          </Tooltip>
        )}
      </Stack>
    )
  }
  const testCandidateJavBusUrl = () => {
    const raw = javBusCandidateUrl.trim()
    if (!raw) {
      setJavBusUrlTestResult({ success: false, url: '', message: '请先输入要测试的新域名地址。', elapsedMilliseconds: 0 })
      return
    }
    setJavBusUrlTestBusy(true)
    bridge.testJavBusUrl({ url: raw, cookie: javBus.cookie, timeoutSeconds: javBus.timeoutSeconds, network })
      .then((result) => {
        setJavBusUrlTestResult({ success: result.success, url: raw, message: result.message, elapsedMilliseconds: result.elapsedMilliseconds })
        if (result.success) {
          const normalized = raw.replace(/\/+$/, '') + '/'
          setJavBus({ ...javBus, baseUrl: normalized })
          setNotice(`新域名测试通过，已更新为主域名：${normalized}`)
        }
      })
      .catch((reason: Error) => setJavBusUrlTestResult({ success: false, url: raw, message: reason.message, elapsedMilliseconds: 0 }))
      .finally(() => setJavBusUrlTestBusy(false))
  }
  const testAllJavBusMirrors = () => {
    setJavBusMirrorBusy(true)
    bridge.testJavBusMirrors({
      baseUrl: javBus.baseUrl || 'https://www.javbus.com/',
      mirrorUrls: javBus.mirrorUrls,
      cookie: javBus.cookie,
      timeoutSeconds: javBus.timeoutSeconds,
      network,
    })
      .then((result) => {
        setJavBusMirrorResult(result)
        const okCount = result.items.filter(item => item.reachable).length
        setNotice(`镜像池测通完成：${okCount}/${result.items.length} 个域名可用${result.recommendedBaseUrl ? `，推荐主域名：${result.recommendedBaseUrl}` : ''}。`)
      })
      .catch((reason: Error) => setNotice(`镜像池测试失败：${reason.message}`))
      .finally(() => setJavBusMirrorBusy(false))
  }
  const dockerEnvironment = (() => {
    if (!dockerStatus) return { label: dockerBusy ? '检测 Docker 中…' : '等待检测', tone: 'neutral' as const }
    if (!dockerStatus.environmentState) return dockerStatus.dockerRunning
      ? { label: '已就绪', tone: 'success' as const }
      : dockerStatus.dockerInstalled ? { label: 'Docker 未启动', tone: 'warning' as const } : { label: '未安装 Docker Desktop', tone: 'neutral' as const }
    switch (dockerStatus.environmentState) {
      case 'ready': return { label: '已就绪', tone: 'success' as const }
      case 'not_installed': return { label: '未安装 Docker Desktop', tone: 'neutral' as const }
      case 'daemon_stopped': return { label: 'Docker 未启动', tone: 'warning' as const }
      case 'permission_or_wsl_error': return { label: '权限或 WSL2 异常', tone: 'error' as const }
      case 'compose_missing': return { label: '缺少 Compose v2', tone: 'warning' as const }
      default: return { label: '环境状态未知', tone: 'neutral' as const }
    }
  })()

  return <Stack spacing={2}>
    {capabilities.canManageLocalDockerScrapers && (
      <SurfaceSection
        title="本机同步服务部署"
        titleExtra={<HelpTip heading="本机 Docker 部署说明" title="仅 Windows 桌面端本机模式可用；Amane、MetaTube 与 Javinizer-Go 容器数据放在独立目录，与 LMM 媒体数据隔离。部署完成后自动回填服务地址、Amane 与 Javinizer API Token。" />}
        description="通过 Docker Desktop 在独立目录运行 Amane、MetaTube 与 Javinizer-Go 三件套。"
        action={<Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={dockerBusy} onClick={refreshDockerScrapers}>{dockerBusy ? '检测中…' : '重新检测'}</Button>}
      >
        <Stack spacing={1.5}>
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
            <StatusBadge tone={dockerEnvironment.tone} label={dockerEnvironment.label}/>
            <StatusBadge
              tone={dockerStatus?.amaneRunning ? 'success' : dockerStatus?.amaneExists ? 'warning' : 'neutral'}
              label={`Amane：${dockerStatus?.amaneRunning ? '运行中' : dockerStatus?.amaneStatus || '未部署'}`}
            />
            <StatusBadge
              tone={dockerStatus?.metaTubeRunning ? 'success' : dockerStatus?.metaTubeExists ? 'warning' : 'neutral'}
              label={`MetaTube：${dockerStatus?.metaTubeRunning ? '运行中' : dockerStatus?.metaTubeStatus || '未部署'}`}
            />
            <StatusBadge
              tone={dockerStatus?.javinizerRunning ? 'success' : dockerStatus?.javinizerExists ? 'warning' : 'neutral'}
              label={`Javinizer：${dockerStatus?.javinizerRunning ? '运行中' : dockerStatus?.javinizerStatus || '未部署'}`}
            />
            {dockerStatus?.amaneTokenReady && <Chip size="small" color="success" variant="outlined" label="Amane Token 已就绪"/>}
            {dockerStatus?.javinizerTokenReady && <Chip size="small" color="success" variant="outlined" label="Javinizer Token 已就绪"/>}
            {dockerStatus?.dockerVersion && <Chip size="small" variant="outlined" label={dockerStatus.dockerVersion}/>}
            {dockerStatus?.dockerDesktopInstalled && <Chip size="small" variant="outlined" label="Docker Desktop 已安装"/>}
            {dockerStatus?.dockerComposeAvailable && <Chip size="small" variant="outlined" label={`Compose ${dockerStatus.dockerComposeVersion || 'v2'}`}/>}
            {scraperUpdateSummary && <Chip size="small" color="warning" label={`有新版可更新：${scraperUpdateSummary}`}/>}
          </Stack>
          {(dockerStatus?.environmentReason || dockerStatus?.environmentHint) && (
            <Alert severity={dockerStatus?.environmentState === 'ready' ? 'success' : dockerStatus?.environmentState === 'permission_or_wsl_error' ? 'error' : 'info'}>
              {dockerStatus?.environmentReason && <Typography variant="body2">{dockerStatus.environmentReason}</Typography>}
              {dockerStatus?.environmentHint && <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.35 }}>{dockerStatus.environmentHint}</Typography>}
            </Alert>
          )}
          {dockerBusy && (
            <Stack spacing={0.5}>
              <LinearProgress/>
              <Typography variant="caption" color="primary.main">
                正在操作本机 Docker 同步服务（首次拉取镜像视网络约需 1～3 分钟），请耐心等待…
              </Typography>
            </Stack>
          )}
          {dockerWaitingStart && !dockerBusy && (
            <Stack spacing={0.5}>
              <LinearProgress/>
              <Typography variant="caption" color="primary.main">
                正在等待 Docker Desktop 启动就绪，就绪后会自动启用部署按钮…
              </Typography>
            </Stack>
          )}
          {dockerStatus?.environmentState === 'not_installed' && (
            <Alert
              severity="info"
              action={<Button size="small" color="inherit" variant="outlined" onClick={() => openExternalLink('https://www.docker.com/products/docker-desktop/')}>下载 Docker Desktop</Button>}
            >
              未检测到 Docker Desktop（仅用内置 JavBus 时无需安装）；安装并启动后点击「重新检测」即可一键部署。若安装过程提示 WSL 2 下载缓慢，可直接用微软官方 `wsl.x64.msi` 离线安装，无需安装 Ubuntu。
            </Alert>
          )}
          {dockerStatus?.environmentState === 'daemon_stopped' && (
            <Alert
              severity="warning"
              action={<Button size="small" color="inherit" variant="outlined" disabled={dockerBusy} onClick={() => void launchDesktopDocker()}>一键启动 Docker Desktop</Button>}
            >
              Docker CLI 已安装，但后台服务尚未启动。可点击右侧「一键启动 Docker Desktop」。
            </Alert>
          )}
          {dockerStatus?.environmentState === 'permission_or_wsl_error' && (
            <Alert severity="error">
              无法访问 Docker 后台：请确认当前 Windows 用户有 Docker Desktop 权限，并检查 WSL 2 是否正常运行（若在线安装 WSL 2 缓慢，可用微软官方 `wsl.x64.msi` 离线安装，无需安装 Ubuntu）。修复后点击「重新检测」。
            </Alert>
          )}
          {dockerStatus?.environmentState === 'compose_missing' && (
            <Alert severity="warning">
              当前 Docker 缺少 Compose v2（`docker compose` 不可用）。请更新 Docker Desktop 后重新检测。
            </Alert>
          )}
          {dockerStatus && !dockerStatus.composeExists && (dockerStatus.amaneExists || dockerStatus.metaTubeExists || dockerStatus.javinizerExists) && (
            <Alert severity="info">
              检测到本机已存在同名容器（lmm-amane、lmm-metatube 或 lmm-javinizer）；如需改由此处一键托管，请先在 Docker Desktop 移除旧容器。
            </Alert>
          )}
          {(dockerStatus?.switchedPorts?.length ?? 0) > 0 && (
            <Alert severity="warning">
              <Typography variant="body2" sx={{ fontWeight: 800 }}>已自动切换冲突端口</Typography>
              {dockerStatus!.switchedPorts.map(item => <Typography key={`${item.service}:${item.oldPort}:${item.newPort}`} variant="body2">
                {item.service === 'amane' ? 'Amane' : item.service === 'metatube' ? 'MetaTube' : 'Javinizer'}：{item.oldPort} → {item.newPort}（{item.reason}）
              </Typography>)}
            </Alert>
          )}
          {dockerStatus?.dockerRunning && (
            <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
              <Typography variant="caption" color="text.secondary">本机镜像状态：</Typography>
              <StatusBadge tone={dockerStatus.amaneImageExists ? 'success' : 'warning'} label={dockerStatus.amaneImageExists ? 'Amane 镜像已就绪' : '缺少 Amane 镜像'}/>
              <StatusBadge tone={dockerStatus.metaTubeImageExists ? 'success' : 'warning'} label={dockerStatus.metaTubeImageExists ? 'MetaTube 镜像已就绪' : '缺少 MetaTube 镜像'}/>
              <StatusBadge tone={dockerStatus.javinizerImageExists ? 'success' : 'warning'} label={dockerStatus.javinizerImageExists ? 'Javinizer-Go 镜像已就绪' : '缺少 Javinizer-Go 镜像'}/>
            </Stack>
          )}
          {dockerStatus?.dockerRunning && (dockerStatus.missingImages?.length ?? 0) > 0 && (
            <Alert severity="warning">
              <Typography variant="body2" sx={{ fontWeight: 750 }}>缺失镜像：{dockerStatus.missingImages!.join('、')}</Typography>
              <Typography variant="caption" component="div" sx={{ mt: 0.35 }}>
                点击「一键部署 / 更新镜像」时若直连 ghcr.io 失败，将自动回退国内镜像（ghcr.nju.edu.cn / ghcr.m.daocloud.io）；如仍受限，可在 Docker Desktop 配置代理或使用下方「导入离线镜像 (.tar)」。
              </Typography>
            </Alert>
          )}
          {dockerStatus?.javinizerError && <Alert severity="error">Javinizer 诊断：{dockerStatus.javinizerError}</Alert>}
          {dockerError && <Alert severity="error">{dockerError}</Alert>}
          {dockerStatus?.message && !dockerError && dockerStatus.dockerInstalled && (
            <Typography variant="body2" color="text.secondary">{dockerStatus.message}</Typography>
          )}
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(3, minmax(0, 1fr))' }, gap: 1 }}>
            <TextField
              size="small"
              type="number"
              label="Amane 端口"
              value={dockerAmanePort}
              disabled={dockerBusy}
              onChange={event => setDockerAmanePort(event.target.value)}
            />
            <TextField
              size="small"
              type="number"
              label="MetaTube 端口"
              value={dockerMetaTubePort}
              disabled={dockerBusy}
              onChange={event => setDockerMetaTubePort(event.target.value)}
            />
            <TextField
              size="small"
              type="number"
              label="Javinizer 端口"
              value={dockerJavinizerPort}
              disabled={dockerBusy}
              onChange={event => setDockerJavinizerPort(event.target.value)}
            />
          </Box>
          <Stack spacing={0.5}>
            {dockerPortChecking && <Typography variant="caption" color="text.secondary">正在预检端口…</Typography>}
            {dockerPortCheck && [dockerPortCheck.amane, dockerPortCheck.metaTube, dockerPortCheck.javinizer].map((check, index) => (
              <Typography key={`${check.port}:${index}`} variant="caption" sx={{ color: check.status === 'free' ? 'success.main' : 'error.main', fontWeight: check.status === 'free' ? 500 : 700 }}>
                {index === 0 ? 'Amane' : index === 1 ? 'MetaTube' : 'Javinizer'} 端口 {check.port}：{check.status === 'free' ? '可用' : check.message}
              </Typography>
            ))}
          </Stack>
          <Stack spacing={0.75}>
            <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
              <Typography variant="caption" color="text.secondary">查看容器最近日志：</Typography>
              {(['amane', 'metatube', 'javinizer'] as const).map(service => (
                <Button key={service} size="small" variant={dockerLogsService === service ? 'contained' : 'outlined'} disabled={dockerLogsBusy} onClick={() => void toggleDockerLogs(service)}>
                  {service === 'amane' ? 'Amane' : service === 'metatube' ? 'MetaTube' : 'Javinizer'}
                </Button>
              ))}
            </Stack>
            {dockerLogsService && <Paper variant="outlined" sx={{ p: 1, borderRadius: 1.5, bgcolor: 'action.hover' }}>
              {dockerLogsBusy ? <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}><CircularProgress size={14}/><Typography variant="caption">读取中…</Typography></Stack>
                : dockerLogs ? <Box component="pre" sx={{ m: 0, maxHeight: 220, overflow: 'auto', fontSize: '0.7rem', lineHeight: 1.35, whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{dockerLogs.lines.length ? dockerLogs.lines.join('\n') : dockerLogs.message}</Box>
                  : null}
            </Paper>}
          </Stack>
          <Alert severity="info">
            容器网络已自动接入 LMM 统一代理中继（<code>{UNIFIED_CONTAINER_PROXY_RELAY_URL}</code>），自动跟随下方「外网刮削与更新代理」设置并实时热生效，无需单独填容器代理或开启代理软件的「允许局域网」。
          </Alert>
          {dockerStatus?.composeExists && (dockerStatus.configuredProxy || '').trim() !== UNIFIED_CONTAINER_PROXY_RELAY_URL && (
            <Alert severity="warning">
              检测到当前本机同步容器仍使用旧版独立代理配置（{dockerStatus.configuredProxy || '未配置/直连'}）；建议点击下方「应用配置并重新部署」（或「启动」）切换为 LMM 统一代理中继，后续改代理无需再重建容器。
            </Alert>
          )}
          {(() => {
            const dockerDeployed = Boolean(dockerStatus?.composeExists)
            const dockerAnyRunning = Boolean(dockerStatus?.amaneRunning || dockerStatus?.metaTubeRunning || dockerStatus?.javinizerRunning)
            const dockerAllRunning = Boolean(dockerStatus?.amaneRunning && dockerStatus?.metaTubeRunning && dockerStatus?.javinizerRunning)
            const dockerPortAmane = Number.parseInt(dockerAmanePort, 10) || 18086
            const dockerPortMeta = Number.parseInt(dockerMetaTubePort, 10) || 8080
            const dockerPortJavinizer = Number.parseInt(dockerJavinizerPort, 10) || 8765
            const dockerConfigDirty = dockerDeployed && Boolean(dockerStatus) && (
              (dockerStatus!.amanePort >= 1024 && dockerPortAmane !== dockerStatus!.amanePort)
              || (dockerStatus!.metaTubePort >= 1024 && dockerPortMeta !== dockerStatus!.metaTubePort)
              || (dockerStatus!.javinizerPort >= 1024 && dockerPortJavinizer !== dockerStatus!.javinizerPort)
              || (dockerStatus!.configuredProxy || '').trim() !== UNIFIED_CONTAINER_PROXY_RELAY_URL
            )
            return (
              <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
                {(!dockerDeployed || dockerConfigDirty) && (
                  <Button
                    size="small"
                    variant="contained"
                    disabled={dockerBusy || !dockerStatus?.dockerRunning}
                    onClick={() => void deployDockerScrapers(false)}
                  >
                    {dockerBusy ? '处理中…' : (dockerDeployed ? '应用配置并重新部署' : '一键安装并接入')}
                  </Button>
                )}
                {dockerDeployed && (
                  <>
                    {!dockerAllRunning && (
                      <Button
                        size="small"
                        variant={dockerConfigDirty ? 'outlined' : 'contained'}
                        disabled={dockerBusy || !dockerStatus?.dockerRunning}
                        onClick={() => void controlDockerScrapers('start')}
                      >
                        {dockerBusy ? '处理中…' : '启动'}
                      </Button>
                    )}
                    {dockerAnyRunning && (
                      <Button size="small" variant="outlined" disabled={dockerBusy || !dockerStatus?.dockerRunning} onClick={() => void controlDockerScrapers('stop')}>停止</Button>
                    )}
                    {dockerAnyRunning && (
                      <Button size="small" variant="outlined" disabled={dockerBusy || !dockerStatus?.dockerRunning} onClick={() => void controlDockerScrapers('restart')}>重启</Button>
                    )}
                    <Button size="small" variant={scraperUpdateSummary ? 'contained' : 'outlined'} color={scraperUpdateSummary ? 'warning' : 'primary'} disabled={dockerBusy || !dockerStatus?.dockerRunning} onClick={() => void deployDockerScrapers(true)}>
                      {scraperUpdateSummary ? '更新镜像（有新版）' : '更新镜像'}
                    </Button>
                    {dockerAnyRunning && (
                      <Button size="small" variant="outlined" color="success" disabled={dockerBusy} onClick={() => void syncLocalDockerPreset()}>
                        同步地址与 Token
                      </Button>
                    )}
                    <Button size="small" variant="outlined" color="warning" disabled={dockerBusy || !dockerStatus?.dockerRunning} onClick={() => void controlDockerScrapers('remove')}>移除容器</Button>
                    {dockerStatus?.stackDir && (
                      <Button size="small" variant="text" onClick={() => desktopPlatform.openDirectory(dockerStatus.stackDir).catch((reason: Error) => setNotice(reason.message))}>
                        打开数据目录
                      </Button>
                    )}
                  </>
                )}
                <Button size="small" variant="outlined" disabled={dockerBusy || !dockerStatus?.dockerRunning} onClick={() => void importDockerScraperArchive()}>
                  导入离线镜像 (.tar)
                </Button>
              </Stack>
            )
          })()}
        </Stack>
      </SurfaceSection>
    )}
    {!capabilities.canManageLocalDockerScrapers && fnosScraper?.supported && (
      <SurfaceSection
        title="一键部署 NAS 同步服务（Amane + MetaTube + Javinizer）"
        description="在 NAS 后台独立部署 Amane（多源同步）、MetaTube（备用同步）与 Javinizer-Go（多站聚合），与 LMM 主程序隔离，完成后自动回填地址与 Token。"
        action={<Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={fnosScraperBusy} onClick={() => refreshFnosScrapers(true)}>{fnosScraperBusy ? '刷新中…' : '刷新状态'}</Button>}
      >
        <Stack spacing={1.5}>
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
            <Chip size="small" variant="outlined" color="primary" label={`独立项目：${fnosScraper.projectName || 'lmm-scraper'}`}/>
            <StatusBadge
              tone={fnosScraper.dockerAvailable ? 'success' : fnosScraper.state === 'queued' || fnosScraper.state === 'running' ? 'info' : 'warning'}
              label={fnosScraper.dockerAvailable ? 'NAS Docker 已就绪' : fnosScraper.state === 'queued' || fnosScraper.state === 'running' ? '正在连接 NAS Docker…' : 'Docker 未就绪'}
            />
            <StatusBadge
              tone={fnosScraper.amaneRunning ? 'success' : fnosScraper.amaneExists ? 'warning' : 'neutral'}
              label={`Amane：${fnosScraper.amaneRunning ? '运行中' : fnosScraper.amaneStatus || '未创建'}`}
            />
            <StatusBadge
              tone={fnosScraper.metaTubeRunning ? 'success' : fnosScraper.metaTubeExists ? 'warning' : 'neutral'}
              label={`MetaTube：${fnosScraper.metaTubeRunning ? '运行中' : fnosScraper.metaTubeStatus || '未创建'}`}
            />
            <StatusBadge
              tone={fnosScraper.javinizerRunning ? 'success' : fnosScraper.javinizerExists ? 'warning' : 'neutral'}
              label={`Javinizer：${fnosScraper.javinizerRunning ? '运行中' : fnosScraper.javinizerStatus || '未创建'}`}
            />
            {fnosScraper.amaneTokenReady && <Chip size="small" color="success" variant="outlined" label="Amane Token 已就绪"/>}
            {fnosScraper.javinizerTokenReady && <Chip size="small" color="success" variant="outlined" label="Javinizer Token 已就绪"/>}
            {fnosScraper.hostLanIp && <Chip size="small" variant="outlined" label={`NAS IP：${fnosScraper.hostLanIp}`}/>}
            {scraperUpdateSummary && <Chip size="small" color="warning" label={`有新版可更新：${scraperUpdateSummary}`}/>}
          </Stack>
          {(() => {
            const missingImages = fnosScraper.dockerAvailable
              ? (fnosScraper.missingImages && fnosScraper.missingImages.length > 0
                  ? fnosScraper.missingImages
                  : [
                      ...(fnosScraper.amaneImageExists === false ? ['Amane'] : []),
                      ...(fnosScraper.metaTubeImageExists === false ? ['MetaTube'] : []),
                      ...(fnosScraper.javinizerImageExists === false ? ['Javinizer'] : []),
                    ])
              : []
            const missingContainers = fnosScraper.dockerAvailable && fnosScraper.composeExists
              ? [
                  ...(!fnosScraper.amaneExists ? ['Amane'] : []),
                  ...(!fnosScraper.metaTubeExists ? ['MetaTube'] : []),
                  ...(!fnosScraper.javinizerExists ? ['Javinizer'] : []),
                ]
              : []
            const missingServices = fnosScraper.missingServices ?? []
            const javinizerNeedsToken = Boolean(fnosScraper.javinizerRunning && !fnosScraper.javinizerTokenReady)
            const hasGap = fnosScraper.dockerAvailable && (
              missingImages.length > 0
              || (fnosScraper.composeExists && (
                missingContainers.length > 0
                || missingServices.length > 0
                || Boolean(fnosScraper.composeOutdated)
                || javinizerNeedsToken
              ))
            )
            if (!hasGap) return null
            const imageRefs: Record<string, string> = {
              Amane: 'ghcr.io/sqzw-x/amane:latest',
              MetaTube: 'ghcr.io/metatube-community/metatube-server:latest',
              Javinizer: 'ghcr.io/javinizer/javinizer-go:latest',
            }
            const missingImageDetail = missingImages
              .map(name => imageRefs[name] ? `${name}（${imageRefs[name]}）` : name)
              .join('、')
            return (
              <Alert severity="warning">
                {missingImages.length > 0 && (
                  <>
                    NAS Docker 尚未找到以下同步镜像：{missingImageDetail}。若 NAS Docker 可直接联网，请点击下方「{fnosScraper.composeExists ? '补齐并重新部署' : '一键部署并接入 NAS 同步服务'}」或「更新镜像」自动拉取；若连接 ghcr.io 受限，请先在飞牛 Docker「本地镜像」导入上述镜像后再部署。
                  </>
                )}
                {missingImages.length === 0 && (missingServices.length > 0 || missingContainers.length > 0 || fnosScraper.composeOutdated) && (
                  <>
                    检测到现有 NAS 同步配置或容器不完整
                    {missingServices.length > 0 ? `（旧配置缺少服务：${missingServices.join('、')}）` : missingContainers.length > 0 ? `（未创建容器：${missingContainers.join('、')}）` : '（需要更新受信任网段或代理绕过配置）'}
                    ，请点击下方「补齐并重新部署」创建并接入。
                  </>
                )}
                {missingImages.length === 0 && missingServices.length === 0 && missingContainers.length === 0 && !fnosScraper.composeOutdated && javinizerNeedsToken && (
                  <>
                    Javinizer 容器已运行但尚未自动生成 API Token，请点击下方「补齐并重新部署」自动完成初始化与 Token 回填。
                  </>
                )}
              </Alert>
            )
          })()}
          {fnosScraper.lastFailure && (
            <Alert severity="warning">
              <Typography variant="body2" sx={{ fontWeight: 800 }}>
                上次失败：{fnosScraper.lastFailure.action || fnosScraper.lastFailure.stage} · {new Date(fnosScraper.lastFailure.updatedAt * 1000).toLocaleString()}
              </Typography>
              <Typography variant="body2">{fnosScraper.lastFailure.error || fnosScraper.lastFailure.message}</Typography>
              {fnosScraper.lastFailure.serviceDiagnostics && Object.entries(fnosScraper.lastFailure.serviceDiagnostics).map(([service, text]) => (
                <Box component="details" key={service} sx={{ mt: 0.5 }}>
                  <Typography component="summary" variant="caption" sx={{ cursor: 'pointer' }}>{service} 诊断</Typography>
                  <Box component="pre" sx={{ m: 0, mt: 0.25, maxHeight: 160, overflow: 'auto', whiteSpace: 'pre-wrap', fontSize: '0.68rem' }}>{text}</Box>
                </Box>
              ))}
            </Alert>
          )}
          {fnosScraper.javinizerError && (
            <Alert severity="error">
              <Typography variant="body2" sx={{ fontWeight: 800 }}>Javinizer 容器诊断</Typography>
              <Typography variant="body2">{fnosScraper.javinizerError}</Typography>
              {(fnosScraper.javinizerDiagnostic || fnosScraper.javinizerError) && <Box component="pre" sx={{ m: 0, mt: 0.5, maxHeight: 160, overflow: 'auto', whiteSpace: 'pre-wrap', fontSize: '0.68rem', lineHeight: 1.35 }}>{fnosScraper.javinizerDiagnostic || fnosScraper.javinizerError}</Box>}
            </Alert>
          )}
          {!fnosScraper.composeExists && (fnosScraper.amaneExists || fnosScraper.metaTubeExists || fnosScraper.javinizerExists) && (
            <Alert severity="info">
              检测到宿主机已存在同名容器（lmm-amane / lmm-metatube / lmm-javinizer）；如需改由此处一键托管，请先在飞牛 Docker 移除旧容器。
            </Alert>
          )}
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(3, minmax(0, 1fr))' }, gap: 1 }}>
            <TextField
              size="small"
              type="number"
              label="Amane 对外端口"
              value={fnosAmanePort}
              disabled={fnosScraperBusy || fnosScraper.state === 'running' || fnosScraper.state === 'queued'}
              onChange={event => setFnosAmanePort(event.target.value)}
            />
            <TextField
              size="small"
              type="number"
              label="MetaTube 对外端口"
              value={fnosMetaTubePort}
              disabled={fnosScraperBusy || fnosScraper.state === 'running' || fnosScraper.state === 'queued'}
              onChange={event => setFnosMetaTubePort(event.target.value)}
            />
            <TextField
              size="small"
              type="number"
              label="Javinizer 对外端口"
              value={fnosJavinizerPort}
              disabled={fnosScraperBusy || fnosScraper.state === 'running' || fnosScraper.state === 'queued'}
              onChange={event => setFnosJavinizerPort(event.target.value)}
            />
          </Box>
          <Alert severity="info">
            NAS 同步容器自动通过 LMM 统一代理中继（<code>{UNIFIED_CONTAINER_PROXY_RELAY_URL}</code>）联网，保存下方「外网刮削与更新代理」后立即热生效，无需重复填写容器代理。
          </Alert>
          {fnosScraper.composeExists && (fnosScraper.configuredProxy || '').trim() !== UNIFIED_CONTAINER_PROXY_RELAY_URL && (
            <Alert severity="warning">
              检测到当前已部署的同步容器仍使用旧版独立代理配置（{fnosScraper.configuredProxy || '未配置/直连'}）；建议点击下方「应用配置并重新部署」切换为 LMM 统一代理中继，后续改代理无需再重建容器。
            </Alert>
          )}
          {(fnosScraperBusy || fnosScraper.state === 'queued' || fnosScraper.state === 'running') && (
            <Stack spacing={0.5}>
              <LinearProgress/>
              <Typography variant="caption" color="primary.main">
                {fnosScraper.message || '正在后台部署 NAS 同步服务（首次拉取镜像视网络约需 30～120 秒），页面会自动刷新进度…'}
              </Typography>
            </Stack>
          )}
          {fnosScraperError && <Alert severity="error">{fnosScraperError}</Alert>}
          {fnosScraper.message && !fnosScraperError && fnosScraper.state !== 'queued' && fnosScraper.state !== 'running' && (
            <Typography variant="body2" color="text.secondary">{fnosScraper.message}</Typography>
          )}
          {(() => {
            const fnosActionRunning = fnosScraperBusy || fnosScraper.state === 'queued' || fnosScraper.state === 'running'
            const fnosDeployed = fnosScraper.composeExists
            const fnosAnyRunning = fnosScraper.amaneRunning || fnosScraper.metaTubeRunning || Boolean(fnosScraper.javinizerRunning)
            const fnosAllRunning = fnosScraper.amaneRunning && fnosScraper.metaTubeRunning && Boolean(fnosScraper.javinizerRunning)
            const fnosPortAmane = Number.parseInt(fnosAmanePort, 10) || 18086
            const fnosPortMeta = Number.parseInt(fnosMetaTubePort, 10) || 8080
            const fnosPortJavinizer = Number.parseInt(fnosJavinizerPort, 10) || 8765
            const fnosConfigDirty = fnosDeployed && (
              (fnosScraper.amanePort >= 1024 && fnosPortAmane !== fnosScraper.amanePort)
              || (fnosScraper.metaTubePort >= 1024 && fnosPortMeta !== fnosScraper.metaTubePort)
              || (Boolean(fnosScraper.javinizerPort) && fnosScraper.javinizerPort! >= 1024 && fnosPortJavinizer !== fnosScraper.javinizerPort)
              || (fnosScraper.configuredProxy || '').trim() !== UNIFIED_CONTAINER_PROXY_RELAY_URL
            )
            const missingImagesCount = fnosScraper.missingImages?.length ?? 0
            const missingContainers = fnosDeployed && fnosScraper.dockerAvailable && (!fnosScraper.amaneExists || !fnosScraper.metaTubeExists || !fnosScraper.javinizerExists)
            const javinizerNeedsToken = Boolean(fnosScraper.javinizerRunning && !fnosScraper.javinizerTokenReady)
            const fnosNeedsRepair = fnosDeployed && (Boolean(fnosScraper.composeOutdated) || missingImagesCount > 0 || missingContainers || javinizerNeedsToken)
            return (
              <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
                {(!fnosDeployed || fnosConfigDirty || fnosNeedsRepair) && (
                  <Button
                    size="small"
                    variant="contained"
                    disabled={fnosActionRunning}
                    onClick={() => void triggerFnosScraperAction('deploy')}
                  >
                    {fnosScraper.state === 'queued' || fnosScraper.state === 'running'
                      ? '部署执行中…'
                      : (fnosDeployed ? (fnosConfigDirty ? '应用配置并重新部署' : '补齐并重新部署') : '一键部署并接入 NAS 同步服务')}
                  </Button>
                )}
                {fnosDeployed && (
                  <>
                    {!fnosAllRunning && (
                      <Button
                        size="small"
                        variant={fnosConfigDirty || fnosNeedsRepair ? 'outlined' : 'contained'}
                        disabled={fnosActionRunning}
                        onClick={() => void triggerFnosScraperAction('start')}
                      >
                        启动
                      </Button>
                    )}
                    {fnosAnyRunning && (
                      <Button size="small" variant="outlined" disabled={fnosActionRunning} onClick={() => void triggerFnosScraperAction('stop')}>停止</Button>
                    )}
                    {fnosAnyRunning && (
                      <Button size="small" variant="outlined" disabled={fnosActionRunning} onClick={() => void triggerFnosScraperAction('restart')}>重启</Button>
                    )}
                    <Button size="small" variant={scraperUpdateSummary ? 'contained' : 'outlined'} color={scraperUpdateSummary ? 'warning' : 'primary'} disabled={fnosActionRunning} onClick={() => void triggerFnosScraperAction('pull')}>
                      {scraperUpdateSummary ? '更新镜像（有新版）' : '更新镜像'}
                    </Button>
                    {fnosAnyRunning && (
                      <Button size="small" variant="outlined" color="success" disabled={fnosScraperBusy} onClick={() => void applyFnosScraperPreset(fnosScraper)}>
                        同步地址与 Token
                      </Button>
                    )}
                    <Button size="small" variant="outlined" color="warning" disabled={fnosActionRunning} onClick={() => void triggerFnosScraperAction('remove')}>移除容器</Button>
                  </>
                )}
              </Stack>
            )
          })()}
        </Stack>
      </SurfaceSection>
    )}
    {!capabilities.canManageLocalDockerScrapers && fnosScraper !== undefined && !fnosScraper.supported && (
      <SurfaceSection
        title="NAS 独立部署同步服务模板（Amane + MetaTube + Javinizer）"
        description="如果你使用群晖 / 绿联 / 威联通等通用 NAS，或希望手工管理容器，可按下方模板在 Docker Compose 新建独立项目「lmm-scraper」。"
      >
        <Stack spacing={1.5}>
          <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2, bgcolor: 'action.hover' }}>
            <Typography variant="caption" color="text.secondary" component="div">
              • <strong>推荐项目名称：</strong>「lmm-scraper」（与 LMM 主程序完全独立，互不影响）。<br/>
              • <strong>Amane（默认端口 18086）</strong>：多源增强同步 · <strong>MetaTube（默认端口 8080）</strong>：备用同步源 · <strong>Javinizer-Go（默认端口 8765）</strong>：多站聚合。
            </Typography>
          </Paper>
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(4, minmax(0, 1fr))' }, gap: 1 }}>
            <TextField
              size="small"
              label="Amane 端口"
              type="number"
              value={composeAmanePort}
              onChange={event => setComposeAmanePort(event.target.value)}
            />
            <TextField
              size="small"
              label="MetaTube 端口"
              type="number"
              value={composeMetaTubePort}
              onChange={event => setComposeMetaTubePort(event.target.value)}
            />
            <TextField
              size="small"
              label="Javinizer 端口"
              type="number"
              value={composeJavinizerPort}
              onChange={event => setComposeJavinizerPort(event.target.value)}
            />
            <TextField
              size="small"
              label="数据目录前缀"
              value={composeDataDir}
              onChange={event => setComposeDataDir(event.target.value)}
            />
          </Box>
          <Typography variant="caption" color="text.secondary">
            模板已自动配置 <code>HTTP_PROXY / HTTPS_PROXY = {UNIFIED_CONTAINER_PROXY_RELAY_URL}</code>，直接跟随下方「外网刮削与更新代理」并实时热生效（请确保 LMM 主容器已映射端口 47839）。
          </Typography>
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            <Button size="small" variant="outlined" onClick={() => void copyScraperCompose()}>
              一键复制 Compose 模板
            </Button>
            <Button size="small" variant="outlined" startIcon={<CloudDownloadRoundedIcon/>} onClick={downloadScraperCompose}>
              下载 docker-compose.yml
            </Button>
            <Button size="small" variant="outlined" onClick={() => setComposePreviewOpen(value => !value)}>
              {composePreviewOpen ? '收起 YAML 预览' : '展开 YAML 预览'}
            </Button>
          </Stack>
          {composePreviewOpen && (
            <TextField
              multiline
              minRows={10}
              maxRows={18}
              label="docker-compose.yml 模板"
              value={composeYamlText}
              slotProps={{ input: { readOnly: true } }}
              sx={{ '& textarea': { fontFamily: 'monospace', fontSize: '0.8rem' } }}
            />
          )}
          <Typography variant="caption" color="text.secondary">
            使用方法：在 NAS Docker「Compose」新建项目（项目名称建议填「lmm-scraper」）粘贴模板或导入下载的 docker-compose.yml 启动；Amane Token 保存在项目目录下的 {normalizedComposeDataDir}/amane-data/token 文件中，回到下方填入 http://&lt;NAS_IP&gt;:{composeAmanePort || '18086'}/、Token、http://&lt;NAS_IP&gt;:{composeMetaTubePort || '8080'}/ 与 http://&lt;NAS_IP&gt;:{composeJavinizerPort || '8765'}/ 并测试保存即可。
          </Typography>
        </Stack>
      </SurfaceSection>
    )}
    <SurfaceSection
      title="外部同步服务"
      titleExtra={<HelpTip heading="同步服务说明" title="Amane / MetaTube 支持上方一键部署自动接入；JavBus 为内置直连来源，连接检测按需触发。点击「站点 Cookie」可集中测试并同步 5 站 Cookie 到 Amane。" />}
      description="管理元数据与图片同步来源开关与连接配置。"
      action={
        <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
          <Button size="small" variant="outlined" onClick={() => setCookieDialogOpen(true)}>
            {allCookieConfiguredCount > 0 ? `站点 Cookie (${allCookieConfiguredCount}/5)` : '站点 Cookie'}
          </Button>
          <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={diagnosticsBusy} onClick={() => { void refreshAmane(); refreshScraperVersions(true); refreshDiagnostics() }}>{diagnosticsBusy ? '检测中…' : '检测全部来源'}</Button>
        </Stack>
      }
    >
      <Stack spacing={1}>
        <PluginRow title="Amane 增强同步" description="多源影片元数据、演员和图片资料补充。" status={amaneStatusLabel} tone={amaneStatusTone} versionBadge={renderVersionBadge(scraperVersions?.amane)} enabled={amane.enabled} onEnabledChange={enabled => setAmane({ ...amane, enabled })} expanded={expandedPlugin === 'amane'} onToggle={() => setExpandedPlugin(expandedPlugin === 'amane' ? '' : 'amane')} onSave={saveAmaneDialog} actions={<Button size="small" variant="outlined" onClick={() => updateTestResult('Amane', bridge.testAmane(amane))}>测试同步</Button>}>
          <TextField size="small" fullWidth label="Amane 服务地址" placeholder="http://127.0.0.1:18086/" value={amane.baseUrl} onChange={event => setAmane({ ...amane, baseUrl: event.target.value })}/>
          <TextField
            size="small"
            fullWidth
            label="API Token"
            type={showAmaneToken ? 'text' : 'password'}
            autoComplete="new-password"
            helperText="一键部署会自动填入；如需手工部署或排障，请查看安装与配置指南。"
            value={amane.apiToken}
            onChange={event => setAmane({ ...amane, apiToken: event.target.value })}
            slotProps={{
              input: {
                endAdornment: (
                  <InputAdornment position="end">
                    <Tooltip title={showAmaneToken ? '隐藏 API Token' : '查看明文'}>
                      <IconButton
                        size="small"
                        aria-label="显示或隐藏 Amane API Token"
                        onClick={() => setShowAmaneToken(value => !value)}
                      >
                        {showAmaneToken ? <VisibilityOffRoundedIcon fontSize="small"/> : <VisibilityRoundedIcon fontSize="small"/>}
                      </IconButton>
                    </Tooltip>
                    <Tooltip title="复制 API Token">
                      <span>
                        <IconButton
                          size="small"
                          edge="end"
                          aria-label="复制 Amane API Token"
                          disabled={!amane.apiToken.trim()}
                          onClick={() => {
                            void copyTextToClipboard(amane.apiToken.trim()).then((copied) => {
                              setNotice(copied ? '已复制 Amane API Token' : '复制失败，请点击眼睛图标显示后手动复制。')
                            })
                          }}
                        >
                          <ContentCopyRoundedIcon fontSize="small"/>
                        </IconButton>
                      </span>
                    </Tooltip>
                  </InputAdornment>
                ),
              },
            }}
          />
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(2, minmax(0, 1fr))' }, gap: 1.5 }}>
            <TextField size="small" type="number" label="单次等待超时（秒）" value={amane.timeoutSeconds ?? 120} onChange={event => setAmane({ ...amane, timeoutSeconds: Number(event.target.value) })} slotProps={{ htmlInput: { min: 15, max: 180 } }} helperText="Amane 单片刮削等待上限（15–180 秒），外部队列较慢时可调高。"/>
            <TextField size="small" type="number" label="最大同步并发数" value={amane.maxConcurrent ?? 3} onChange={event => setAmane({ ...amane, maxConcurrent: Number(event.target.value) })} slotProps={{ htmlInput: { min: 1, max: 12 } }} helperText="智能自适应并发的硬上限（1–12，推荐 2–4），避免一次塞爆 Amane 队列。"/>
          </Box>
          <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2, bgcolor: 'action.hover' }}>
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
              <Box>
                <Typography variant="body2" sx={{ fontWeight: 700 }}>站点 Cookie（自动同步到 Amane）</Typography>
                <Typography variant="caption" color="text.secondary">
                  {allCookieConfiguredCount > 0
                    ? `已配置 ${allCookieConfiguredCount}/5 个站点 Cookie（JavDB / JavBus / JavLibrary / DMM / FC2）。`
                    : '支持集中配置 JavDB / JavBus / JavLibrary / DMM / FC2 Cookie，一键测试并同步到 Amane。'}
                </Typography>
              </Box>
              <Button size="small" variant="outlined" onClick={() => setCookieDialogOpen(true)}>
                打开站点 Cookie 设置
              </Button>
            </Stack>
          </Paper>
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            <Button size="small" variant="outlined" startIcon={<OpenInNewRoundedIcon/>} disabled={amaneWebOpening || !amane.baseUrl.trim()} onClick={() => void openAmaneWebConsole()}>
              {amaneWebOpening ? '打开中…' : '打开 Amane 网页'}
            </Button>
            <Button size="small" variant="text" onClick={() => openExternalLink('https://github.com/sqzw-x/amane')}>打开 Amane 项目页</Button>
          </Stack>
        </PluginRow>
        <PluginRow title="MetaTube 同步服务" description="备用同步服务：影片搜索、演员、标签、封面和图片。" status={statusFor('MetaTube', Boolean(metaTube.baseUrl.trim()))} tone={statusTone(statusFor('MetaTube', Boolean(metaTube.baseUrl.trim())))} versionBadge={renderVersionBadge(scraperVersions?.metaTube)} enabled={metaTube.enabled} onEnabledChange={enabled => setMetaTube({ ...metaTube, enabled })} expanded={expandedPlugin === 'metatube'} onToggle={() => setExpandedPlugin(expandedPlugin === 'metatube' ? '' : 'metatube')} onSave={onSave} actions={<Button size="small" variant="outlined" onClick={() => updateTestResult('MetaTube', bridge.testMetaTube(metaTube))}>测试同步</Button>}>
          <TextField size="small" fullWidth label="服务地址" placeholder="http://127.0.0.1:8080/" helperText="一键部署会自动填入；如需手工部署或查看端口说明，请参考安装与配置指南。" value={metaTube.baseUrl} onChange={event => setMetaTube({ ...metaTube, baseUrl: event.target.value })}/>
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            <Button size="small" variant="text" onClick={() => openExternalLink('https://github.com/metatube-community/metatube-sdk-go')}>打开 MetaTube 项目页</Button>
          </Stack>
        </PluginRow>
        {(() => {
          const baseStatus = javinizer.enabled ? statusFor('Javinizer', Boolean(javinizer.baseUrl.trim())) : '未启用'
          const javinizerStatusLabel = baseStatus === '已连接' && javinizer.apiToken.trim()
            ? '已连接并认证'
            : baseStatus === '认证失败' && !javinizer.apiToken.trim()
              ? '未配置密钥'
              : baseStatus
          return (
        <PluginRow title="Javinizer-Go 同步服务" description="多站聚合：影片元数据、演员、封面与预览图补充。" status={javinizerStatusLabel} tone={javinizer.enabled ? statusTone(javinizerStatusLabel) : 'neutral'} versionBadge={renderVersionBadge(scraperVersions?.javinizer)} enabled={javinizer.enabled} onEnabledChange={enabled => setJavinizer({ ...javinizer, enabled })} expanded={expandedPlugin === 'javinizer'} onToggle={() => setExpandedPlugin(expandedPlugin === 'javinizer' ? '' : 'javinizer')} onSave={onSave} actions={<Button size="small" variant="outlined" onClick={() => updateTestResult('Javinizer', bridge.testJavinizer(javinizer))}>测试同步</Button>}>
          <TextField size="small" fullWidth label="Javinizer 服务地址" placeholder="http://127.0.0.1:8765/" helperText="支持上方飞牛 NAS 一键部署自动接入，也可填写本机或局域网 self-hosted javinizer-go 容器地址（默认端口 8765）。" value={javinizer.baseUrl} onChange={event => setJavinizer({ ...javinizer, baseUrl: event.target.value })}/>
          <TextField
            size="small"
            fullWidth
            label="API Token"
            type={showJavinizerToken ? 'text' : 'password'}
            autoComplete="new-password"
            helperText="一键部署会自动初始化并填入；如为手动部署，可在容器终端执行 javinizer token create 获取。修改或清空后保存会替换或清除已保存的值。"
            value={javinizer.apiToken}
            onChange={event => setJavinizer({ ...javinizer, apiToken: event.target.value, apiTokenUpdateRequested: true })}
            slotProps={{
              input: {
                endAdornment: (
                  <InputAdornment position="end">
                    <Tooltip title={showJavinizerToken ? '隐藏 API Token' : '查看明文'}>
                      <IconButton
                        size="small"
                        aria-label="显示或隐藏 Javinizer API Token"
                        onClick={() => setShowJavinizerToken(value => !value)}
                      >
                        {showJavinizerToken ? <VisibilityOffRoundedIcon fontSize="small"/> : <VisibilityRoundedIcon fontSize="small"/>}
                      </IconButton>
                    </Tooltip>
                  </InputAdornment>
                ),
              },
            }}
          />
          {javinizer.apiToken && (
            <Button size="small" variant="text" color="warning" sx={{ alignSelf: 'flex-start' }} onClick={() => setJavinizer({ ...javinizer, apiToken: '', apiTokenUpdateRequested: true })}>
              清除已保存 Token
            </Button>
          )}
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            <Button size="small" variant="text" onClick={() => openExternalLink('https://github.com/javinizer/javinizer-go')}>打开 Javinizer-Go 项目页</Button>
          </Stack>
        </PluginRow>
          )
        })()}
        <PluginRow title="JavBus 在线数据源" description="内置直连：影片标题、导演、系列与封面补充。" status={statusFor('JavBus', Boolean((javBus.baseUrl || 'https://www.javbus.com/').trim()))} tone={statusTone(statusFor('JavBus', Boolean((javBus.baseUrl || 'https://www.javbus.com/').trim())))} enabled={javBus.enabled} onEnabledChange={enabled => setJavBus({ ...javBus, enabled })} expanded={expandedPlugin === 'javbus'} onToggle={() => setExpandedPlugin(expandedPlugin === 'javbus' ? '' : 'javbus')} onSave={onSave} actions={<Button size="small" variant="outlined" onClick={() => updateTestResult('JavBus', bridge.testJavBus(javBus))}>测试搜索</Button>}>
          <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
            <Typography variant="caption" color="text.secondary">内置直连来源，无需额外下载服务或放入插件目录。</Typography>
            <HelpTip heading="JavBus 直连与排障说明" title={'内置直连来源，无需额外下载服务或放入插件目录。如国内直连超时，请在下方「来源网络」配置 HTTP 代理。\n\n遇到验证页或 Cookie 失效时：\n1) 在电脑浏览器打开当前 JavBus 域名并完成一次人机验证；\n2) 按 F12 → Network → 刷新首页 → 复制任意文档请求头中的 Cookie 整行值；\n3) 粘贴到下方保存，或补充可用镜像域名后点「批量测通镜像池」。'} />
          </Stack>
          <TextField size="small" fullWidth label="当前域名" value={javBus.baseUrl} placeholder="https://www.javbus.com/" onChange={event => setJavBus({ ...javBus, baseUrl: event.target.value })}/>
          <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
            <Stack spacing={1}>
              <Typography variant="body2" sx={{ fontWeight: 700 }}>安全更换域名（测通才替换）</Typography>
              <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' } }}>
                <TextField size="small" fullWidth label="测试新域名" placeholder="https://www.javbus.com/" value={javBusCandidateUrl} onChange={event => setJavBusCandidateUrl(event.target.value)}/>
                <Button size="small" variant="outlined" disabled={javBusUrlTestBusy} onClick={testCandidateJavBusUrl} sx={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
                  {javBusUrlTestBusy ? '测试中…' : '测通并应用'}
                </Button>
                <Button size="small" variant="text" onClick={() => { setJavBus({ ...javBus, baseUrl: 'https://www.javbus.com/' }); setJavBusUrlTestResult(undefined) }} sx={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
                  恢复默认
                </Button>
              </Stack>
              {javBusUrlTestResult && (
                <Alert severity={javBusUrlTestResult.success ? 'success' : 'warning'}>
                  {javBusUrlTestResult.success
                    ? `检测通过（${javBusUrlTestResult.elapsedMilliseconds}ms），已填入主域名；原镜像配置未丢失。`
                    : `新域名未通过检测，已保留原可用域名：${javBusUrlTestResult.message}`}
                </Alert>
              )}
            </Stack>
          </Paper>
          <TextField size="small" fullWidth type="password" label="Cookie" value={javBus.cookie} autoComplete="new-password" helperText="修改或清空后点击保存，会替换或删除已保存的 Cookie。" onChange={event => setJavBus({ ...javBus, cookie: event.target.value, cookieUpdateRequested: true })}/>
          {javBus.cookie && <Button size="small" variant="text" color="warning" sx={{ alignSelf: 'flex-start' }} onClick={() => setJavBus({ ...javBus, cookie: '', cookieUpdateRequested: true })}>清除已保存 Cookie</Button>}
          <MirrorField label="镜像域名" value={javBus.mirrorUrls} onChange={mirrorUrls => setJavBus({ ...javBus, mirrorUrls })}/>
          {javBusMirrorResult && (
            <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
              <Stack spacing={0.75}>
                <Typography variant="body2" sx={{ fontWeight: 700 }}>镜像池连通性与抗拦截检测结果</Typography>
                {javBusMirrorResult.items.map(item => (
                  <Stack key={item.url} direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between', py: .5, borderTop: '1px solid', borderColor: 'divider' }}>
                    <Stack spacing={0.25} sx={{ minWidth: 0, flex: 1 }}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                        <Typography variant="caption" sx={{ fontWeight: 700, wordBreak: 'break-all' }}>{item.url}</Typography>
                        <StatusBadge tone={item.reachable ? 'success' : item.status === 'RateLimited' || item.status === 'Timeout' ? 'warning' : 'error'} label={`${item.statusLabel} (${item.elapsedMilliseconds}ms)`}/>
                      </Stack>
                      <Typography variant="caption" color="text.secondary" sx={{ wordBreak: 'break-all' }}>{item.message}</Typography>
                    </Stack>
                    {item.reachable && item.url !== javBus.baseUrl && (
                      <Button size="small" variant="outlined" onClick={() => { setJavBus({ ...javBus, baseUrl: item.url }); setNotice(`已切换主域名为：${item.url}（将自动保存）`) }} sx={{ whiteSpace: 'nowrap', flexShrink: 0 }}>
                        设为主域名
                      </Button>
                    )}
                  </Stack>
                ))}
              </Stack>
            </Paper>
          )}
          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
            <Button size="small" variant="outlined" disabled={javBusMirrorBusy} onClick={testAllJavBusMirrors}>{javBusMirrorBusy ? '测通中…' : '批量测通镜像池'}</Button>
            <Button size="small" variant="outlined" onClick={() => setNotice('JavBus 网络配置在当前设置区域修改后会自动保存。')}>网络配置</Button>
            <Button size="small" variant="outlined" onClick={() => openExternalLink(javBus.baseUrl || 'https://www.javbus.com/')}>打开网站</Button>
          </Stack>
        </PluginRow>
        {wikipediaJp && setWikipediaJp && (
          <PluginRow
            showSettingsButton={false}
            title="Wikipedia JP 日文维基百科（演员资料兜底）"
            description="内置直连兜底：当 Amane / MetaTube 未补齐演员生日、身高、罩杯、三围或简介时自动补充。"
            status={wikipediaJp.enabled ? '已启用（兜底）' : '未启用'}
            tone={wikipediaJp.enabled ? 'success' : 'neutral'}
            enabled={wikipediaJp.enabled}
            onEnabledChange={enabled => setWikipediaJp({ ...wikipediaJp, enabled })}
            expanded={false}
            onToggle={() => undefined}
          >
            <></>
          </PluginRow>
        )}
      </Stack>
    </SurfaceSection>
    <Dialog open={cookieDialogOpen} onClose={() => setCookieDialogOpen(false)} fullWidth maxWidth="md">
      <DialogTitle sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', pr: 1.5 }}>
        <Box component="span">站点 Cookie 设置（自动同步到 Amane）</Box>
        <IconButton size="small" aria-label="关闭站点 Cookie 弹窗" onClick={() => setCookieDialogOpen(false)}>
          <CloseRoundedIcon fontSize="small"/>
        </IconButton>
      </DialogTitle>
      <DialogContent dividers>
        <Stack spacing={1.75}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
            <Box sx={{ flex: 1, minWidth: 260 }}>
              <Typography variant="body2" color="text.secondary">
                直接粘贴浏览器请求头中的 Cookie 整行（如 key1=val1; key2=val2），可先测试有效性，点击「保存并同步」后自动写入 Amane（留空保存不会覆盖 Amane 已有值）。
              </Typography>
              {amaneCookieProxySummary && (
                <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: 0.5 }}>
                  最近检测通道：{amaneCookieProxySummary}
                </Typography>
              )}
            </Box>
            <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap' }}>
              <Button
                size="small"
                variant="outlined"
                startIcon={<FactCheckRoundedIcon/>}
                disabled={Boolean(amaneCookieTestBusy.all) || amaneCookieSyncBusy}
                onClick={() => void testAmaneCookiesNow()}
              >
                {amaneCookieTestBusy.all ? '测试中…' : '测试全部 Cookie'}
              </Button>
              <Button
                size="small"
                variant="outlined"
                startIcon={<PublishedWithChangesRoundedIcon/>}
                disabled={amaneCookieSyncBusy || !amane.enabled || !amane.baseUrl.trim() || !amane.apiToken.trim()}
                onClick={() => void syncAmaneCookiesNow()}
              >
                {amaneCookieSyncBusy ? '同步中…' : '立即同步 Cookie 到 Amane'}
              </Button>
            </Stack>
          </Stack>
          <Stack spacing={1.25}>
            {([
              { key: 'javDb', apiKey: 'javdb', label: 'JavDB Cookie（FC2 与绝版老片核心）', remoteKey: 'javDb', placeholder: '例如：_jdb_session=xxx; over18=1' },
              { key: 'javBus', apiKey: 'javbus', label: 'JavBus Cookie', remoteKey: 'javBus', placeholder: 'key1=val1; key2=val2' },
              { key: 'javLibrary', apiKey: 'javlibrary', label: 'JavLibrary Cookie', remoteKey: 'javLibrary', placeholder: 'key1=val1; key2=val2' },
              { key: 'dmm', apiKey: 'dmm', label: 'DMM Cookie', remoteKey: 'dmm', placeholder: 'key1=val1; key2=val2' },
              { key: 'fc2', apiKey: 'fc2', label: 'FC2 Cookie', remoteKey: 'fc2', placeholder: 'key1=val1; key2=val2' },
            ] as const).map(site => {
              const siteResult = amaneCookieTestResults[site.apiKey]
              const canTestSite = Boolean(amaneCookieDraft[site.key].trim()) || Boolean(amaneRemoteCookieStatus?.reachable && amaneRemoteCookieStatus[site.remoteKey])
              return (
                <Paper key={site.key} variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
                  <Stack spacing={0.6}>
                    <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                      <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                        <Typography variant="body2" sx={{ fontWeight: 700 }}>{site.label}</Typography>
                        {amaneRemoteCookieStatus?.reachable && amaneRemoteCookieStatus[site.remoteKey] && (
                          <Chip size="small" color="success" variant="outlined" label="Amane 已配置" sx={{ height: 20, fontSize: '0.7rem' }}/>
                        )}
                        {siteResult && (
                          <Chip
                            size="small"
                            color={cookieTestStatusMeta(siteResult.status).color}
                            variant="outlined"
                            label={cookieTestStatusMeta(siteResult.status).label}
                            sx={{ height: 20, fontSize: '0.7rem' }}
                          />
                        )}
                      </Stack>
                      <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
                        {site.key === 'javBus' && Boolean(javBus.cookie?.trim()) && (
                          <Button size="small" variant="text" sx={{ py: 0, minHeight: 22 }} onClick={() => updateAmaneCookieField('javBus', javBus.cookie.trim())}>
                            复用 JavBus 插件 Cookie
                          </Button>
                        )}
                        <Button
                          size="small"
                          variant="text"
                          disabled={Boolean(amaneCookieTestBusy[site.apiKey]) || Boolean(amaneCookieTestBusy.all) || !canTestSite}
                          onClick={() => void testAmaneCookiesNow(site.apiKey)}
                          sx={{ py: 0, minHeight: 22, minWidth: 'auto', px: 0.75 }}
                        >
                          {amaneCookieTestBusy[site.apiKey] ? '测试中…' : '测试'}
                        </Button>
                      </Stack>
                    </Stack>
                    <TextField
                      size="small"
                      fullWidth
                      type={showAmaneCookies[site.key] ? 'text' : 'password'}
                      autoComplete="new-password"
                      placeholder={site.placeholder}
                      value={amaneCookieDraft[site.key]}
                      onChange={event => updateAmaneCookieField(site.key, event.target.value)}
                      slotProps={{
                        input: {
                          endAdornment: (
                            <InputAdornment position="end">
                              <Tooltip title={showAmaneCookies[site.key] ? '隐藏 Cookie' : '查看明文'}>
                                <IconButton size="small" aria-label={`显示或隐藏 ${site.label}`} onClick={() => setShowAmaneCookies(s => ({ ...s, [site.key]: !s[site.key] }))}>
                                  {showAmaneCookies[site.key] ? <VisibilityOffRoundedIcon fontSize="small"/> : <VisibilityRoundedIcon fontSize="small"/>}
                                </IconButton>
                              </Tooltip>
                              {amaneCookieDraft[site.key] && (
                                <Button size="small" color="warning" sx={{ minWidth: 'auto', px: 0.75 }} onClick={() => updateAmaneCookieField(site.key, '')}>
                                  清空
                                </Button>
                              )}
                            </InputAdornment>
                          ),
                        },
                      }}
                    />
                    {siteResult && (
                      <Typography variant="caption" color={siteResult.status === 'valid' ? 'success.main' : 'text.secondary'}>
                        {siteResult.message}{siteResult.elapsedMs > 0 ? ` (${siteResult.elapsedMs}ms)` : ''}
                      </Typography>
                    )}
                  </Stack>
                </Paper>
              )
            })}
          </Stack>
        </Stack>
      </DialogContent>
      <DialogActions sx={{ px: 2.5, py: 1.5 }}>
        <Button onClick={() => setCookieDialogOpen(false)}>关闭</Button>
        <Button
          variant="contained"
          onClick={() => {
            void saveAmaneDialog().then((saved) => {
              if (saved) setCookieDialogOpen(false)
            })
          }}
        >
          保存并同步
        </Button>
      </DialogActions>
    </Dialog>
    <SurfaceSection
      title="外网刮削与更新代理"
      titleExtra={<HelpTip heading="自动网络与统一代理说明" title={'• 默认「自动（推荐）」模式无需手填，按顺序自动选择：1) 直连能通就直连（兼容 TUN / 旁路由 / 海外）→ 2) 系统代理 / 环境变量 → 3) 已填备用代理 → 4) 自动扫描本机常用代理端口并填入。\n• 这是全软件唯一的代理配置入口，同时作用于本机刮削、图片下载、软件更新，以及通过 LMM 内置中继（47839 端口）联网的 Amane / MetaTube / Javinizer 容器，实时热生效，无需开启「允许局域网」。\n• 只有代理跑在局域网另一台独立设备（或自定义冷门端口/需账密）时才需填写地址；仅支持 http:// 或 https://（不支持 socks5://）。\n• 本机、局域网及国内主流网盘默认直连；「直连排除域名」用于补充必须直连的外网域名。'} />}
      description="默认全自动探测（直连 → 系统代理 → 备用地址 → 自动查找本机端口），统一作用于本机与同步容器。"
    >
      <Stack spacing={1.5}>
        <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: '180px minmax(0,1fr)' }, gap: 1.5 }}>
          <TextField select size="small" label="代理模式" value={network.proxyMode} onChange={event => setProviderNetwork({ ...network, proxyMode: event.target.value as ProviderNetworkSettings['proxyMode'] })}>
            <MenuItem value="System">自动（推荐）</MenuItem>
            <MenuItem value="Manual">仅手动代理</MenuItem>
            <MenuItem value="Direct">仅直连</MenuItem>
          </TextField>
          <TextField
            size="small"
            label={network.proxyMode === 'Manual' ? '手动代理地址' : '备用 / 自动发现代理地址（可选）'}
            placeholder={network.proxyMode === 'Manual' ? 'http://127.0.0.1:7897' : '留空将自动查找本机代理端口（如 7897 / 7890 / 10809）'}
            value={network.proxyUrl}
            disabled={network.proxyMode === 'Direct'}
            onChange={event => setProviderNetwork({ ...network, proxyUrl: event.target.value })}
          />
        </Box>
        <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2 }}>
          <Stack spacing={1}>
            <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
                <StatusBadge
                  tone={autoNetworkBusy ? 'info' : (autoNetworkError || autoNetworkStatus?.allProbesFailed) ? 'warning' : autoNetworkStatus ? 'success' : 'neutral'}
                  label={autoNetworkBusy
                    ? '检测中…'
                    : autoNetworkStatus?.allProbesFailed
                      ? '未检测到代理'
                      : autoNetworkStatus?.effectiveChannel === 'DetectedLocalPort'
                        ? '自动发现端口'
                        : autoNetworkStatus?.effectiveChannel === 'SystemProxy'
                          ? '系统代理'
                          : autoNetworkStatus?.effectiveChannel === 'SavedManual' || autoNetworkStatus?.effectiveChannel === 'ManualProxy'
                            ? '已填代理'
                            : autoNetworkStatus?.effectiveChannel === 'Direct'
                              ? '直连'
                              : '未检测'}
                />
                <Typography variant="caption" color="text.secondary">
                  {autoNetworkError || autoNetworkStatus?.summary || '打开页面后自动探测外网通道，也可点击右侧立即重新检测。'}
                </Typography>
              </Stack>
              <Button
                size="small"
                variant="outlined"
                startIcon={<RefreshRoundedIcon/>}
                disabled={autoNetworkBusy}
                onClick={() => void runAutoNetworkDetect(true)}
                sx={{ whiteSpace: 'nowrap', flexShrink: 0 }}
              >
                {autoNetworkBusy ? '检测中…' : '自动检测网络'}
              </Button>
            </Stack>
            {autoNetworkStatus && autoNetworkStatus.steps.length > 0 && (
              <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap' }}>
                {autoNetworkStatus.steps.map(step => (
                  <Tooltip key={step.step} title={step.detail}>
                    <Chip
                      size="small"
                      variant={step.status === 'selected' ? 'filled' : 'outlined'}
                      color={step.status === 'selected' ? 'success' : step.status === 'failed' ? 'warning' : 'default'}
                      label={`${step.label}：${step.status === 'selected' ? (step.proxyUrl ? `已用 ${step.proxyUrl.replace(/^https?:\/\//, '')}` : '已采用') : step.status === 'failed' ? '不可达' : '跳过'}`}
                    />
                  </Tooltip>
                ))}
              </Stack>
            )}
          </Stack>
        </Paper>
        <TextField
          size="small"
          label="直连排除域名（可选）"
          placeholder="example.com, media.example.net"
          value={network.directBypassDomains ?? ''}
          onChange={event => setProviderNetwork({ ...network, directBypassDomains: event.target.value })}
          helperText="逗号或换行分隔；命中域名始终直连，不走本页代理。"
        />
      </Stack>
    </SurfaceSection>
    {diagnosticsError && <Alert severity="warning">{diagnosticsError}</Alert>}
    <SurfaceSection
      title="FFmpeg 截图工具"
      titleExtra={<HelpTip heading={(capabilities.isWeb || capabilities.isRemoteServer) ? 'NAS 内置 FFmpeg 说明' : 'Windows FFmpeg 安装指引'} title={(capabilities.isWeb || capabilities.isRemoteServer)
        ? 'Docker / NAS Server 镜像默认内置 FFmpeg。如检测异常，请点击「重新检测」或在 NAS 上检查容器状态。'
        : '1. 点击「一键下载并配置 FFmpeg」自动安装，或前往官方构建站下载 ffmpeg-release-essentials.zip 解压得到 ffmpeg.exe 与 ffprobe.exe；\n2. 将两个文件放入 plugins\\ffmpeg 目录，或点击「设置」手动选择 ffmpeg.exe；\n3. 点击「重新检测」并开启右上角开关即可使用截图与 GIF 功能；若未检测到，不影响扫描、播放与同步。'} />}
      description="负责视频截图、缩略图、预览图、GIF 与视频信息读取。"
    >
      <Stack spacing={1.5}>
        <PluginRow
          showSettingsButton={false}
          title={(capabilities.isWeb || capabilities.isRemoteServer) ? '容器内置 FFmpeg' : '本机 FFmpeg'}
          description={!ffmpegLoaded && !ffmpegError ? '正在检测 FFmpeg…' : ffmpeg?.found ? `${ffmpeg.message}（来源：${ffmpeg.source}）` : (!capabilities.isWeb && !capabilities.isRemoteServer ? `插件目录：${ffmpeg?.pluginDirectory || 'plugins\\ffmpeg'}` : 'Docker / NAS 内置 FFmpeg')}
          status={!ffmpegLoaded && !ffmpegError ? '检测中…' : (ffmpeg?.found ? '已检测到' : (ffmpegSettings?.enabled ? '未检测到' : '未检测到（默认关闭）'))}
          tone={!ffmpegLoaded && !ffmpegError ? 'info' : (ffmpeg?.found ? 'success' : 'warning')}
          enabled={ffmpegSettings?.enabled ?? false}
          onEnabledChange={toggleFfmpeg}
          expanded={false}
          onToggle={() => undefined}
          actions={<>
            <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} onClick={() => { void refreshFfmpeg(); void bridge.ffmpegSettings().then(setFfmpegSettings).catch((reason: Error) => setNotice(reason.message)) }}>重新检测</Button>
            <Button size="small" variant="outlined" onClick={openFfmpegSettings}>设置</Button>
          </>}
        >
          <></>
        </PluginRow>
        {(ffmpegLoaded || Boolean(ffmpegError)) && !ffmpeg?.found && (
          <Alert severity={ffmpegSettings?.enabled ? 'warning' : 'info'}>
            {ffmpegError || ffmpeg?.message || '未检测到 FFmpeg。视频自动截图、缩略图和预览图功能已默认关闭（不影响媒体库扫描、播放与同步）。'}
          </Alert>
        )}
        <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center', justifyContent: 'flex-end' }}>
          {ffmpeg?.version && <Chip size="small" label={ffmpeg.version}/>}
          {ffmpeg?.probeVersion && <Chip size="small" label={ffmpeg.probeVersion}/>}
          {capabilities.canInstallLocalFfmpeg && (
            <Button
              size="small"
              variant={ffmpeg?.found ? 'outlined' : 'contained'}
              startIcon={<CloudDownloadRoundedIcon/>}
              disabled={ffmpegInstallBusy}
              onClick={() => void installLocalFfmpeg()}
            >
              {ffmpegInstallBusy ? '正在下载并配置…' : (ffmpeg?.found ? '重新一键下载 FFmpeg' : '一键下载并配置 FFmpeg')}
            </Button>
          )}
          {capabilities.canOpenLocalFolder && (
            <Button size="small" variant="outlined" startIcon={<FolderRoundedIcon/>} onClick={() => {
              const directory = ffmpeg?.pluginDirectory
              if (!directory) return
              desktopPlatform.openDirectory(directory).then(setNotice).catch((reason: Error) => setNotice(reason.message))
            }}>打开插件目录</Button>
          )}
          {!capabilities.isWeb && !capabilities.isRemoteServer && (
            <Button size="small" variant="outlined" startIcon={<CloudDownloadRoundedIcon/>} onClick={() => openExternalLink('https://www.gyan.dev/ffmpeg/builds/')}>手动下载主页</Button>
          )}
        </Stack>
        {ffmpegInstallBusy && (
          <Stack spacing={0.5}>
            <LinearProgress/>
            <Typography variant="caption" color="text.secondary">
              正在从官网下载 ffmpeg-release-essentials.zip 并自动提取 ffmpeg.exe 与 ffprobe.exe，请耐心等待…
            </Typography>
          </Stack>
        )}
      </Stack>
    </SurfaceSection>
    <FfmpegSettingsDialog open={ffmpegSettingsOpen} value={ffmpegSettings} detection={personDetection}
      onChange={setFfmpegSettings} onClose={() => setFfmpegSettingsOpen(false)} onSave={() => void saveFfmpegSettings()}/>
  </Stack>
}

function PluginRow({ title, description, status, tone, versionBadge, enabled, onEnabledChange, expanded, onToggle, onSave, actions, children, showSettingsButton = true }: { title: string; description: string; status: string; tone: 'success' | 'info' | 'neutral' | 'warning' | 'error'; versionBadge?: ReactNode; enabled?: boolean; onEnabledChange?: (enabled: boolean) => void; expanded: boolean; onToggle: () => void; onSave?: () => Promise<boolean>; actions?: ReactNode; children: ReactNode; showSettingsButton?: boolean }) {
  return <Paper variant="outlined" sx={{ borderRadius: 2, overflow: 'hidden' }}>
    <Box sx={{ px: { xs: 1.5, md: 2 }, py: 1.25 }}>
      <Stack direction={{ xs: 'column', md: 'row' }} spacing={1.5} sx={{ alignItems: { md: 'center' }, justifyContent: 'space-between' }}>
        <Box sx={{ minWidth: 0, flex: 1 }}><Typography sx={{ fontWeight: 850 }}>{title}</Typography><Typography variant="body2" color="text.secondary">{description}</Typography></Box>
        <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', justifyContent: { xs: 'flex-start', md: 'flex-end' } }}>
          {versionBadge}
          <StatusBadge tone={tone} label={status}/>
          {onEnabledChange && <SettingSwitch size="small" checked={Boolean(enabled)} onChange={event => onEnabledChange(event.target.checked)}/>}
          {actions}
          {showSettingsButton && <Button size="small" variant="outlined" onClick={onToggle}>设置</Button>}
        </Stack>
      </Stack>
    </Box>
    {showSettingsButton && <Dialog open={expanded} onClose={onToggle} fullWidth maxWidth={false} sx={{ '& .MuiDialog-container': { alignItems: 'center', justifyContent: { xs: 'center', md: 'flex-start' } }, '& .MuiDialog-paper': { ml: { xs: 1.5, md: 'calc(220px + 24px)', lg: 'calc(220px + 24px + 230px + 16px)' }, mr: { xs: 1.5, md: 3 }, width: { xs: 'calc(100vw - 24px)', md: 'min(900px, calc(100vw - 220px - 48px))', lg: 'min(900px, calc(100vw - 220px - 230px - 24px - 16px - 48px))' }, maxWidth: 'none' } }}>
      <DialogTitle>{title} 设置</DialogTitle>
      <DialogContent dividers><Stack spacing={1.5}>{children}</Stack></DialogContent>
      <DialogActions sx={{ flexWrap: 'wrap', gap: 1 }}><Button onClick={onToggle}>关闭</Button>{onSave && <Button variant="contained" onClick={async () => { const saved = await onSave(); if (saved) onToggle() }}>保存插件设置</Button>}</DialogActions>
    </Dialog>}
  </Paper>
}

function MirrorField({ label, value, onChange }: { label: string; value?: string[]; onChange: (value: string[]) => void }) {
  const joined = (value ?? []).join(', ')
  const [text, setText] = useState(joined)
  const focusedRef = useRef(false)
  useEffect(() => {
    if (!focusedRef.current) setText(joined)
  }, [joined])
  const parse = (raw: string) => raw.split(/[,，\n]/).map(item => item.trim()).filter(Boolean)
  return <TextField
    size="small"
    label={label}
    placeholder="https://example.com/, https://example2.com/"
    value={text}
    onFocus={() => { focusedRef.current = true }}
    onChange={event => {
      const next = event.target.value
      setText(next)
      onChange(parse(next))
    }}
    onBlur={() => {
      focusedRef.current = false
      const parsed = parse(text)
      setText(parsed.join(', '))
      onChange(parsed)
    }}
    helperText="多个地址用英文或中文逗号分隔"
  />
}
function ImagesSection({ cachePreview, setCachePreview, onClean, onThumbs }: { cachePreview?: ImageCachePreview; setCachePreview: (v: ImageCachePreview) => void; onClean: () => void; onThumbs: () => void }) {
  return <SurfaceSection
    title="图片与缓存"
    titleExtra={<HelpTip heading="缓存安全说明" title="清理只影响 .lmm-cache 中可重建的缩略图缓存，绝不删除海报、背景图、预览图等源图。" />}
    description="清理或重建可恢复的缩略图缓存。"
  >
    <Stack spacing={1.5}>
      {cachePreview && <Alert severity="warning">预计可清理 {cachePreview.entries} 条，{formatBytes(cachePreview.bytes, { empty: '0 MB', decimals: 1 })}，缺失记录 {cachePreview.missingEntries} 条。</Alert>}
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
        <Button variant="outlined" onClick={() => bridge.imageCachePreview().then(setCachePreview)}>检查缓存</Button>
        <Button color="error" variant="outlined" disabled={!cachePreview} onClick={onClean}>清理缓存</Button>
        <Button variant="outlined" onClick={onThumbs}>重建缩略图</Button>
      </Stack>
    </Stack>
  </SurfaceSection>
}
function MediaStorageSection({ metaTube, setMetaTube, scan, setScan, mediaStorage, defaults, runtimeStorage, setMediaStorage, setNotice }: { metaTube: MetaTubeSettings; setMetaTube: (value: MetaTubeSettings) => void; scan: ScanSettings; setScan: (value: ScanSettings) => void; mediaStorage: MediaStorageSettings; defaults: MediaStorageSettings; runtimeStorage?: RuntimeStorageInfo; setMediaStorage: (v: MediaStorageSettings) => void; setNotice: (v: string, severity?: NoticeSeverity) => void }) {
  const [visibleRootPath, setVisibleRootPath] = useState('')
  const [authorizedRoots, setAuthorizedRoots] = useState<MediaDirectoryListing>()
  const [authorizedRootsLoading, setAuthorizedRootsLoading] = useState(false)
  const [authorizedRootsError, setAuthorizedRootsError] = useState('')
  const [layoutDialogOpen, setLayoutDialogOpen] = useState(false)
  const mappingsVersion = useVisiblePathMappings()
  const capabilities = clientCapabilities()
  const remoteServerMode = capabilities.isWeb || capabilities.isRemoteServer
  const reloadAuthorizedRoots = useCallback(async (signal?: AbortSignal) => {
    if (!remoteServerMode) return
    setAuthorizedRootsLoading(true)
    setAuthorizedRootsError('')
    try {
      const value = await bridge.mediaDirectories('/media-roots')
      if (!signal?.aborted) setAuthorizedRoots(value)
    } catch (reason) {
      if (!signal?.aborted) {
        setAuthorizedRoots(undefined)
        setAuthorizedRootsError(reason instanceof Error ? reason.message : '')
      }
    } finally {
      if (!signal?.aborted) setAuthorizedRootsLoading(false)
    }
  }, [remoteServerMode])
  useEffect(() => {
    if (!remoteServerMode) return
    const controller = new AbortController()
    void reloadAuthorizedRoots(controller.signal)
    return () => { controller.abort() }
  }, [remoteServerMode, runtimeStorage?.changeMethod, reloadAuthorizedRoots])
  useEffect(() => {
    if (!remoteServerMode || !mediaStorage.rootPath) {
      setVisibleRootPath('')
      return
    }
    const localFormatted = formatVisiblePath(mediaStorage.rootPath)
    if (localFormatted && localFormatted !== mediaStorage.rootPath) {
      setVisibleRootPath(localFormatted)
      return
    }
    let active = true
    void describeFolder(mediaStorage.rootPath).then(value => { if (active) setVisibleRootPath(value) }).catch(() => undefined)
    return () => { active = false }
  }, [remoteServerMode, mediaStorage.rootPath, mappingsVersion])
  const [pickerOpen, setPickerOpen] = useState(false)
  const [authorizingFnos, setAuthorizingFnos] = useState(false)
  const [authProgress, setAuthProgress] = useState('')
  const [authError, setAuthError] = useState('')
  const [authGuidance, setAuthGuidance] = useState('')
  const authPollRef = useRef<number | undefined>(undefined)
  const authPollAliveRef = useRef(true)
  useEffect(() => {
    authPollAliveRef.current = true
    return () => {
      authPollAliveRef.current = false
      if (authPollRef.current !== undefined) {
        window.clearInterval(authPollRef.current)
        authPollRef.current = undefined
      }
    }
  }, [])
  const [confirmMoveSubtitlesOpen, setConfirmMoveSubtitlesOpen] = useState(false)
  const subtitleAutoManageEnabled = Boolean(mediaStorage.subtitleAutoManageEnabled)
  const subtitleAutoManageMode = mediaStorage.subtitleAutoManageMode === 'move' ? 'move' : 'copy'
  const chooseRoot = async () => {
    try {
      if (remoteServerMode) { setPickerOpen(true); return }
      const selected = await selectFolder({ purpose: 'local-directory', title: '选择媒体资源存储文件夹' })
      if (selected) setMediaStorage({ ...mediaStorage, rootPath: selected.path })
    } catch (reason) {
      setNotice((reason as Error).message)
    }
  }
  const stopFnosAuthPoll = () => {
    if (authPollRef.current !== undefined) {
      window.clearInterval(authPollRef.current)
      authPollRef.current = undefined
    }
  }
  const handleAuthorizeFnosFolder = async () => {
    if (authorizingFnos) return
    setAuthorizingFnos(true)
    setAuthError('')
    setAuthGuidance('')
    setAuthProgress('正在打开飞牛「应用设置」…')
    stopFnosAuthPoll()
    try {
      const baseline = new Set(
        (await bridge.mediaDirectories('/media-roots').catch(() => undefined))?.directories.map(directory => directory.path) ?? [],
      )
      await openFnosAppSettings()
      if (!authPollAliveRef.current) return
      setAuthProgress('')
      setAuthGuidance('已打开飞牛「应用设置」，请切换到「可访问的文件」添加或勾选媒体目录并点击保存；系统约 10～15 秒自动挂载，列表会自动刷新（也可点击「重新检测」）。')
      let ticks = 0
      let inFlight = false
      authPollRef.current = window.setInterval(() => {
        if (inFlight) return
        ticks += 1
        if (ticks > 20) {
          stopFnosAuthPoll()
          return
        }
        inFlight = true
        void bridge.mediaDirectories('/media-roots')
          .then(listing => {
            if (!authPollAliveRef.current) return
            const current = new Set(listing.directories.map(directory => directory.path))
            const changed = current.size !== baseline.size || Array.from(current).some(path => !baseline.has(path))
            if (!changed) return
            stopFnosAuthPoll()
            setAuthorizedRoots(listing)
            setAuthGuidance('')
            setNotice('已检测到新授权的媒体目录，列表已自动刷新。')
          })
          .catch(() => undefined)
          .finally(() => { inFlight = false })
      }, 3_000)
    } catch (reason) {
      setAuthProgress('')
      const msg = reason instanceof Error ? reason.message : String(reason)
      setAuthError(msg)
      setNotice(msg, 'warning')
    } finally {
      setAuthorizingFnos(false)
    }
  }
  const openRoot = () => {
    if (!capabilities.canOpenLocalFolder) {
      setNotice('远程媒体无法直接打开文件位置。')
      return
    }
    desktopPlatform.openDirectory(mediaStorage.rootPath).then(setNotice).catch((reason: Error) => setNotice(reason.message))
  }
  return <Stack spacing={2}>
    <AuthorizedDirectoryDialog open={pickerOpen} title="选择媒体文件夹" fnosManaged={Boolean(runtimeStorage?.fnosManaged)} onClose={() => setPickerOpen(false)} onSelect={path => setMediaStorage({ ...mediaStorage, rootPath: path })}/>
    {remoteServerMode && <SurfaceSection
      title={runtimeStorage?.changeMethod === 'DockerCompose' ? 'Docker 挂载媒体目录' : '媒体目录授权'}
      titleExtra={<HelpTip heading={runtimeStorage?.changeMethod === 'DockerCompose' ? 'Docker 挂载说明' : 'fnOS 媒体授权说明'} title={runtimeStorage?.changeMethod === 'DockerCompose'
        ? '请在 Docker Compose 的 volumes 中挂载宿主目录到 /media-roots/<名称>，例如 /volume1/movies:/media-roots/movies，增减目录后重建容器生效。'
        : '点击「授权新媒体目录」会打开飞牛「应用设置 → 可访问的文件」，添加并保存后约 10～15 秒自动同步挂载（无需手动重启应用），此后其下新增子目录直接可见。建议一次性授权顶层媒体根文件夹。'} />}
      description={runtimeStorage?.changeMethod === 'DockerCompose'
        ? '自动识别挂载到 /media-roots/ 下的目录。'
        : '管理 NAS 已授权访问的媒体根目录。'}
      action={
        <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
          {!authorizedRootsLoading && (
            <Button size="small" variant="text" startIcon={<RefreshRoundedIcon/>} onClick={() => { setAuthError(''); setAuthGuidance(''); stopFnosAuthPoll(); void reloadAuthorizedRoots() }}>重新检测</Button>
          )}
          {runtimeStorage?.fnosManaged && capabilities.isWeb && (
            <Button size="small" variant="outlined" disabled={authorizingFnos} onClick={() => void handleAuthorizeFnosFolder()}>
              {authorizingFnos ? '打开应用设置中…' : '授权新媒体目录'}
            </Button>
          )}
        </Stack>
      }
    >
      <Stack spacing={1}>
        {authorizedRootsLoading
          ? <Typography variant="body2" color="text.secondary">正在检测挂载目录…</Typography>
          : authorizedRoots?.available && authorizedRoots.directories.length > 0
            ? <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>{authorizedRoots.directories.map(item => <Chip key={item.path} label={item.name}/>)}</Stack>
            : <Typography variant="body2" color="text.secondary">{authorizedRoots?.message || authorizedRootsError || (runtimeStorage?.changeMethod === 'DockerCompose'
              ? '尚未检测到挂载到 /media-roots/ 的媒体目录。请在 Docker Compose 中配置挂载并重启容器。'
              : '尚未读取到已授权的媒体根目录。可点击右上角「授权新媒体目录」，在飞牛「应用设置 → 可访问的文件」中添加并保存顶层媒体文件夹。')}</Typography>}
        {authorizingFnos && (
          <Stack spacing={0.5}>
            <LinearProgress/>
            <Typography variant="caption" color="primary.main">{authProgress || '正在打开应用设置…'}</Typography>
          </Stack>
        )}
        {authGuidance && (
          <Alert severity="info" onClose={() => setAuthGuidance('')}>
            <Typography variant="body2">{authGuidance}</Typography>
          </Alert>
        )}
        {authError && (
          <Alert severity="warning" onClose={() => setAuthError('')}>
            <Typography variant="body2">{authError}</Typography>
            {!authError.includes('应用中心') && (
              <Typography variant="caption" sx={{ display: 'block', mt: 0.5 }}>{FNOS_AUTH_FALLBACK_HINT}</Typography>
            )}
          </Alert>
        )}
      </Stack>
    </SurfaceSection>}
    <SurfaceSection
      title="扫描与同步"
      titleExtra={<HelpTip heading="同步与数据保护原则" title={'• 同步元数据：只补缺，不覆盖已有内容。\n• 重新同步：覆盖同步元数据和同步资源。\n• 受保护数据：收藏、评分、自定义标签、播放记录始终受保护。\n• NFO 固定生成独立 .nfo 文件；若元数据错误，请重新同步或重新导入 NFO。'} />}
      description="控制扫描文件过滤、自动同步与失败保护。"
    >
      <Stack spacing={1.25}>
        <SettingRow
          label="最小影片文件大小（MB）"
          description="忽略小于此大小的视频文件；0 表示不跳过"
          helpHeading="文件过滤说明"
          helpTip="可用于自动跳过广告短片或样片文件，按实际视频体积判断；修改保存后从下次扫描开始生效。"
          control={
            <TextField
              type="number"
              size="small"
              value={scan.minFileSizeMb}
              onChange={event => {
                const parsed = Number(event.target.value)
                setScan({ ...scan, minFileSizeMb: Number.isFinite(parsed) ? parsed : 0 })
              }}
              slotProps={{ htmlInput: { min: 0, max: 1048576, step: 1 } }}
              sx={{ width: 140 }}
            />
          }
        />
        <Divider/>
        <SettingRow label="扫描后自动同步" description="扫描完成后自动补全元数据" control={<SettingSwitch checked={metaTube.autoExecute} onChange={event => setMetaTube({ ...metaTube, autoExecute: event.target.checked })}/>}/>
        <SettingRow
          label="失败 3 次后暂停自动同步"
          description="连续无匹配或资源不存在后跳过自动重试"
          helpHeading="失败统计范围"
          helpTip={'仅统计自动同步中的番号不可用、无匹配结果和资源不存在。\n代理未开启、Docker 未启动、网络或网络盘异常、图片与 NFO 写入失败均不计入；手动同步始终可用。'}
          control={<SettingSwitch disabled={!metaTube.autoExecute} checked={metaTube.skipRepeatedResourceFailures} onChange={event => setMetaTube({ ...metaTube, skipRepeatedResourceFailures: event.target.checked })}/>}/>
      </Stack>
    </SurfaceSection>
    {capabilities.canOpenLocalFolder && mediaStorage.usingFallbackDefault && <Typography variant="caption" color="text.secondary">检测到默认数据目录不可写，当前默认使用“我的文档\Local Media Manager\MediaStorage”。</Typography>}
    <SurfaceSection
      title={remoteServerMode ? '媒体资源存储目录' : '媒体资源根目录'}
      titleExtra={<HelpTip heading={remoteServerMode ? 'NAS 存储挂载说明' : 'Windows 存储目录说明'} title={remoteServerMode ? '由 Docker 持久卷提供，保存同步生成的海报、缩略图、背景图、预览图、截图、GIF、NFO 与托管外挂字幕；fnOS 更换目录保存时会自动复制迁移已有资源，并把所选 NAS 目录挂载到 /media-storage。' : '仅用于保存软件同步生成的图片、NFO 与托管外挂字幕；更换目录保存时会自动复制迁移已有资源。'} />}
      description="仅用于存储同步图片与 NFO，不会移动或修改你的电影原文件。"
      action={
        <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
          <Button size="small" variant="text" color="inherit" onClick={() => setLayoutDialogOpen(true)}>目录结构</Button>
          <HelpTip heading="两种目录结构说明" title={'【集中托管模式】不碰原片，所有资源按 Emby / 飞牛规范保存在 <媒体资源根目录>/<影片编号>/ 下，后续放入影片即可直接识别。\n【自动归档影片模式】在标准库影片目录内按 <番号/片名>/ 存放原片、poster/fanart/thumb、extrafanart/、字幕与 <原片名>.nfo；wallcrop 仍保存在软件资源目录。'} />
        </Stack>
      }
    >
      <Stack spacing={1.5}>
        {remoteServerMode && <SettingRow label="已选择 NAS 目录" helpHeading="显示说明" helpTip="这里显示 fnOS 返回的实际可见目录；后台保存的挂载标识不会展示给用户。" control={<TextField size="small" fullWidth label="已选择 NAS 目录" value={visibleRootPath || (mediaStorage.rootPath ? '正在读取目录名称…' : '未选择')} slotProps={{ input: { readOnly: true } }}/>}/>}
        <SettingRow
          label={remoteServerMode ? '容器实际路径' : '当前位置'}
          helpHeading={remoteServerMode ? '容器映射说明' : '目录迁移说明'}
          helpTip={remoteServerMode ? 'Server 在容器内始终使用固定路径；fnOS 会把上面的 NAS 目录挂载到这里。' : '可点击「更换文件夹」选择，也可直接输入或粘贴本机目录路径；更换目录保存时会自动将旧目录中已登记的图片与 NFO 复制迁移到新位置。'}
          control={<TextField
            size="small"
            fullWidth
            label={remoteServerMode ? '容器实际路径' : '当前位置'}
            value={remoteServerMode ? (runtimeStorage?.mediaStorageContainerPath || SERVER_MEDIA_STORAGE_ROOT) : mediaStorage.rootPath}
            placeholder={remoteServerMode ? undefined : (defaults.rootPath || '默认位置')}
            onChange={remoteServerMode ? undefined : (event) => setMediaStorage({ ...mediaStorage, rootPath: event.target.value })}
            slotProps={remoteServerMode ? { input: { readOnly: true } } : undefined}
          />}
        />
        <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
          <Button variant="outlined" onClick={chooseRoot}>{remoteServerMode ? '选择 NAS 目录' : '更换文件夹'}</Button>
          {capabilities.canOpenLocalFolder && <Button variant="outlined" onClick={openRoot}>打开文件夹</Button>}
          <Button variant="text" onClick={() => setMediaStorage({ ...mediaStorage, rootPath: remoteServerMode ? SERVER_MEDIA_STORAGE_ROOT : defaults.rootPath })}>使用默认路径</Button>
        </Stack>
        {capabilities.canOpenLocalFolder && mediaStorage.rootPath && <Box component="details"><Typography component="summary" variant="caption" color="text.secondary" sx={{ cursor: 'pointer' }}>高级信息</Typography><Typography variant="caption" color="text.secondary">本机路径：{mediaStorage.rootPath}</Typography></Box>}
      </Stack>
    </SurfaceSection>
    <Dialog open={layoutDialogOpen} onClose={() => setLayoutDialogOpen(false)} fullWidth maxWidth="sm">
      <DialogTitle sx={{ display: 'flex', alignItems: 'center', gap: 0.75 }}>
        <span>媒体目录结构说明</span>
        <HelpTip title="支持「资源集中托管」与「标准自动归档影片」双模式；只读/本地/文件夹库始终保持原片不动。" />
      </DialogTitle>
      <DialogContent dividers>
        <Stack spacing={2}>
          <Stack spacing={1}>
            <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
              模式 1：资源集中托管（默认 · 不碰原片）
            </Typography>
            <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 600 }}>
              示例路径：{remoteServerMode ? `${visibleRootPath || formatVisiblePath(mediaStorage.rootPath || '/media-storage')} > ABC-123` : `${mediaStorage.rootPath || 'MediaStorage'}/ABC-123/`}
            </Typography>
            <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2, bgcolor: 'action.hover' }}>
              <Box component="ul" sx={{ m: 0, pl: 2.25, color: 'text.secondary', '& li': { mb: 0.25 }, '& li:last-of-type': { mb: 0 } }}>
                {[
                  'poster.jpg（海报）',
                  'thumb.jpg（缩略图）',
                  'fanart.jpg（背景图）',
                  'ABC-123-wallcrop.jpg（影片墙裁切图）',
                  'extrafanart/（剧照、预览图、截图与 GIF 动图）',
                  'ABC-123.nfo（NFO 元数据，对齐原视频名）',
                  'ABC-123.srt（托管外挂字幕，同目录存放，兼容读取旧 subtitles/）',
                ].map(item => <Typography component="li" variant="caption" key={item} sx={{ fontSize: '0.78rem', lineHeight: 1.55 }}>{item}</Typography>)}
              </Box>
              <Typography variant="caption" sx={{ display: 'block', mt: 1, fontWeight: 700 }} color="success.main">
                不移动影片原文件位置（原片保留在原文件夹不动）
              </Typography>
            </Paper>
          </Stack>
          <Stack spacing={1}>
            <Typography variant="subtitle2" sx={{ fontWeight: 700 }}>
              模式 2：标准自动归档影片（影音一体 · 兼容 Emby / Jellyfin / Kodi / 飞牛影视）
            </Typography>
            <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 600 }}>
              示例路径：当前媒体库 / ABC-123 /
            </Typography>
            <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 2, bgcolor: 'action.hover' }}>
              <Box component="ul" sx={{ m: 0, pl: 2.25, color: 'text.secondary', '& li': { mb: 0.25 }, '& li:last-of-type': { mb: 0 } }}>
                {[
                  'ABC-123.mp4（影片原文件）',
                  'ABC-123.nfo（Emby / Jellyfin 标准配套 NFO）',
                  'poster.jpg（海报）',
                  'fanart.jpg（背景图）',
                  'thumb.jpg（缩略图）',
                  'extrafanart/（剧照、预览图、截图与 GIF 动图）',
                  'ABC-123.srt（同目录外挂字幕）',
                  '影片墙裁切图（wallcrop）仍保存在软件资源目录，不污染媒体库文件夹',
                ].map(item => <Typography component="li" variant="caption" key={item} sx={{ fontSize: '0.78rem', lineHeight: 1.55 }}>{item}</Typography>)}
              </Box>
            </Paper>
          </Stack>
        </Stack>
      </DialogContent>
      <DialogActions><Button variant="contained" onClick={() => setLayoutDialogOpen(false)}>关闭</Button></DialogActions>
    </Dialog>
    <Dialog open={confirmMoveSubtitlesOpen} onClose={() => setConfirmMoveSubtitlesOpen(false)} maxWidth="sm" fullWidth>
      <DialogTitle>确认切换为「迁移托管」？</DialogTitle>
      <DialogContent>
        <DialogContentText component="div">
          <Stack spacing={1}>
            <Typography variant="body2">切换为「迁移托管」后，扫描识别并复制校验通过同目录外挂字幕后，会自动移除电影目录中的原字幕文件。</Typography>
            <Typography variant="body2" color="text.secondary">• 外部播放器（如 PotPlayer / VLC）、飞牛影视 / Emby / Jellyfin 将无法再从原电影目录读取该字幕。</Typography>
            <Typography variant="body2" color="text.secondary">• 若你正在使用 BT / PT 做种，移除原字幕会导致做种校验失败。</Typography>
            <Typography variant="body2" color="text.secondary">如果不确定，建议保持推荐的「复制托管」（原字幕保留不动，软件内仍会自动去重只显示一份）。</Typography>
          </Stack>
        </DialogContentText>
      </DialogContent>
      <DialogActions>
        <Button onClick={() => setConfirmMoveSubtitlesOpen(false)}>保持复制托管</Button>
        <Button color="warning" variant="contained" onClick={() => { setConfirmMoveSubtitlesOpen(false); setMediaStorage({ ...mediaStorage, subtitleAutoManageEnabled: true, subtitleAutoManageMode: 'move' }) }}>
          确认切换为迁移托管
        </Button>
      </DialogActions>
    </Dialog>
    <SurfaceSection
      title="外挂字幕统一托管"
      description="将同目录外挂字幕收纳到媒体资源目录的影片专属文件夹。">
      <Stack spacing={1.5}>
        <SettingRow
          label="自动托管识别到的外挂字幕"
          description="支持 .srt / .ass / .ssa / .vtt，默认关闭"
          helpHeading="自动托管详情"
          helpTip="开启后将在媒体库扫描识别到高置信度匹配的外挂字幕时自动执行，并按内容去重避免重复副本。电影文件移动后重新扫描关联回原片，字幕仍会跟随影片保留。"
          control={<SettingSwitch
            checked={subtitleAutoManageEnabled}
            onChange={event => setMediaStorage({
              ...mediaStorage,
              subtitleAutoManageEnabled: event.target.checked,
              subtitleAutoManageMode,
            })}/>}/>
        {subtitleAutoManageEnabled && (
          <>
            <SettingRow
              label="托管方式"
              description="推荐「复制托管」，原字幕保留不动"
              helpHeading="迁移托管风险说明"
              helpTip="「复制托管」保留电影目录原字幕（软件内自动去重）；「迁移托管」会在复制校验成功后移除电影目录中的原字幕，可能影响 PotPlayer / Emby 读取或 BT / PT 做种校验。"
              control={(
                <Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 156, sm: 220 } }}>
                  <SegmentedControl
                    label=""
                    value={subtitleAutoManageMode}
                    options={[{ value: 'copy', label: '复制托管' }, { value: 'move', label: '迁移托管' }]}
                    onChange={nextMode => {
                      if (nextMode === 'move' && subtitleAutoManageMode !== 'move') {
                        setConfirmMoveSubtitlesOpen(true)
                        return
                      }
                      setMediaStorage({ ...mediaStorage, subtitleAutoManageMode: 'copy' })
                    }}/>
                </Box>
              )}/>
            {subtitleAutoManageMode === 'move' && (
              <Alert severity="warning">
                当前为「迁移托管」：复制并校验通过后会移除电影目录里的原字幕，可能影响 PotPlayer / VLC、飞牛影视 / Emby / Jellyfin 以及 BT / PT 做种校验。
              </Alert>
            )}
          </>
        )}
      </Stack>
    </SurfaceSection>
  </Stack>
}
function PlaybackSection({ playback, setPlayback, isMobile }: { playback: PlaybackSettings; setPlayback: (v: PlaybackSettings) => void; isMobile: boolean }) {
  const capabilities = clientCapabilities()
  const [pickerError, setPickerError] = useState('')
  const choosePlayer = async () => {
    try {
      setPickerError('')
      const selected = await selectFile('executable', '.exe')
      if (selected?.path) setPlayback({ ...playback, playerPath: selected.path, useSystemDefault: false })
    } catch (reason) { setPickerError((reason as Error).message) }
  }
  const hasDesktopCustomPlayer = Boolean(playback.playerPath.trim()) && !playback.useSystemDefault
  const playerName = hasDesktopCustomPlayer ? pathBaseName(playback.playerPath, '软件内置播放器（默认）') : '软件内置播放器（默认）'
  const webKind = playback.webPlayerKind ?? 'default'
  const webTemplate = playback.webCustomPlayerTemplate ?? ''
  const webTemplateInvalid = webKind === 'custom' && Boolean(webTemplate.trim()) && !buildCustomPlayerHref(webTemplate, 'https://example.invalid/v.mp4')
  return <SurfaceSection
    title="播放器"
    titleExtra={<HelpTip heading="设置持久化说明" title="这些偏好保存在当前 LMM 数据库中，软件升级时随现有设置保留。" />}
    description="选择默认播放器并配置内置播放器习惯。"
  ><Stack spacing={1.5}>
    {capabilities.canUseExternalPlayer && <>
      <SettingRow
        label="自定义播放器"
        description="未设置时使用软件内置播放器"
        helpHeading="自定义播放器说明"
        helpTip="可指定 Windows 外部播放器（.exe）；未设置时自动使用软件内置播放器，下方所有播放偏好均生效。"
        control={
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', width: '100%', minWidth: 0 }}>
            <Tooltip title={hasDesktopCustomPlayer ? playback.playerPath : '当前使用软件内置播放器'}>
              <TextField
                size="small"
                fullWidth
                value={playerName}
                slotProps={{ input: { readOnly: true } }}
              />
            </Tooltip>
            <Button variant="outlined" size="small" onClick={() => void choosePlayer()} sx={{ flexShrink: 0, whiteSpace: 'nowrap' }}>
              选择播放器
            </Button>
            {hasDesktopCustomPlayer && (
              <Button
                variant="text"
                size="small"
                color="inherit"
                onClick={() => setPlayback({ ...playback, playerPath: '', useSystemDefault: true })}
                sx={{ flexShrink: 0, whiteSpace: 'nowrap' }}
              >
                恢复默认
              </Button>
            )}
          </Stack>
        }
      />
      {pickerError && <Alert severity="warning">{pickerError}</Alert>}
      <Divider/>
    </>}
    {capabilities.isWeb && !isMobile && <>
      <SettingRow
        label="自定义播放器"
        description="仅对当前电脑浏览器生效，不影响手机端"
        helpHeading="自定义播放器说明"
        helpTip="未设置时使用网页内置默认播放器，上方选择外部桌面播放器或自定义 URL 协议唤起本机播放器；下方悬浮窗/快进/进度选项仅在内置播放器播放时生效。"
        control={
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', width: '100%', minWidth: 0 }}>
            <TextField
              select
              size="small"
              fullWidth
              value={webKind}
              onChange={(event) => {
                const nextKind = event.target.value as WebDesktopPlayerKind
                setPlayback({
                  ...playback,
                  webPlayerKind: nextKind,
                  ...(nextKind === 'default' ? { webCustomPlayerTemplate: '' } : {}),
                })
              }}
            >
              <MenuItem value="default">默认（网页内置播放器）</MenuItem>
              <MenuItem value="potplayer">PotPlayer</MenuItem>
              <MenuItem value="vlc">VLC</MenuItem>
              <MenuItem value="iina">IINA（macOS）</MenuItem>
              <MenuItem value="native">浏览器新窗口</MenuItem>
              <MenuItem value="custom">自定义协议模板</MenuItem>
            </TextField>
            {webKind !== 'default' && (
              <Button
                variant="text"
                size="small"
                color="inherit"
                onClick={() => setPlayback({ ...playback, webPlayerKind: 'default', webCustomPlayerTemplate: '' })}
                sx={{ flexShrink: 0, whiteSpace: 'nowrap' }}
              >
                恢复默认
              </Button>
            )}
          </Stack>
        }
      />
      {webKind === 'custom' && (
        <TextField
          size="small"
          fullWidth
          label="自定义播放器协议模板"
          placeholder="例如 potplayer://{url}、mpv://{url} 或 vlc://"
          value={webTemplate}
          onChange={(event) => setPlayback({ ...playback, webCustomPlayerTemplate: event.target.value })}
          error={webTemplateInvalid}
          helperText={webTemplateInvalid ? '请输入合法的自定义协议前缀或包含 {url} / {encodedUrl} 的模板。' : '留空时自动使用网页内置默认播放器；支持 {url} / {encodedUrl} 占位符或直接填写协议前缀。'}
        />
      )}
      <Divider/>
    </>}
    <SettingRow label="记住播放器位置" description="下次打开播放器时恢复窗口位置。" control={<SettingSwitch checked={playback.rememberPosition} onChange={event => setPlayback({ ...playback, rememberPosition: event.target.checked })}/>}/>
    <SettingRow label="记住播放器大小" description="下次打开播放器时恢复窗口尺寸。" control={<SettingSwitch checked={playback.rememberSize} onChange={event => setPlayback({ ...playback, rememberSize: event.target.checked })}/>}/>
    <SettingRow label="默认播放模式" description="选择播放器打开时的窗口模式。" control={<Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 148, sm: 220 } }}><SegmentedControl label="" value={playback.defaultMode} options={[{ value: 'floating', label: '悬浮窗口' }, { value: 'fullscreen', label: '全屏播放' }]} onChange={defaultMode => setPlayback({ ...playback, defaultMode })}/></Box>}/>
    <SettingRow label="快进一次" description="右方向键或快进操作跳过的时间。" control={<Box sx={{ width: { xs: '100%', sm: 220 } }}><SegmentedControl label="" value={String(playback.seekForwardSeconds)} options={[5, 10, 20, 30, 60].map(item => ({ value: String(item), label: String(item) }))} onChange={next => setPlayback({ ...playback, seekForwardSeconds: Number(next) })}/></Box>}/>
    <SettingRow label="快退一次" description="左方向键或快退操作返回的时间。" control={<Box sx={{ width: { xs: '100%', sm: 220 } }}><SegmentedControl label="" value={String(playback.seekBackwardSeconds)} options={[3, 5, 10, 20, 30].map(item => ({ value: String(item), label: String(item) }))} onChange={next => setPlayback({ ...playback, seekBackwardSeconds: Number(next) })}/></Box>}/>
    <SettingRow label="记住播放进度" description="下次打开同一影片时从上次位置继续播放。" control={<SettingSwitch checked={playback.rememberProgress} onChange={event => setPlayback({ ...playback, rememberProgress: event.target.checked })}/>}/>
    <SettingRow label="播完自动播放下一部" description="使用内置播放器播放结束时，自动续播合集下一集、分集下一段或列表下一部影片。" control={<SettingSwitch checked={playback.autoPlayNext} onChange={event => setPlayback({ ...playback, autoPlayNext: event.target.checked })}/>}/>
    <SettingRow label="记住播放音量" description="下次打开播放器时恢复上次音量。" control={<SettingSwitch checked={playback.rememberVolume} onChange={event => setPlayback({ ...playback, rememberVolume: event.target.checked })}/>}/>
    <SettingRow label="默认静音播放" description="每次打开影片时默认以静音开始播放。" control={<SettingSwitch checked={playback.defaultMuted} onChange={event => setPlayback({ ...playback, defaultMuted: event.target.checked })}/>}/>
  </Stack></SurfaceSection>
}
function SegmentedControl<T extends string>({ label, value, options, onChange, disabled = false }: { label: string; value: T; options: { value: T; label: ReactNode }[]; onChange: (value: T) => void; disabled?: boolean }) {
  const selectedIndex = options.findIndex(option => option.value === value)
  return <Box sx={{ minWidth: 0 }}>
    {label && <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mb: .35 }}>{label}</Typography>}
    <Box sx={{ position: 'relative', display: 'grid', gridTemplateColumns: `repeat(${options.length}, minmax(0, 1fr))`, gap: .4, p: .35, minHeight: { xs: 28, md: 36 }, borderRadius: 999, bgcolor: theme => disabled ? theme.palette.action.disabledBackground : theme.palette.mode === 'dark' ? 'rgba(255,255,255,.08)' : 'rgba(0,0,0,.06)', opacity: disabled ? .6 : 1 }}>
      {selectedIndex >= 0 && <Box aria-hidden sx={{ position: 'absolute', zIndex: 0, top: 3, bottom: 3, left: 3, width: `calc((100% - 6px - ${(options.length - 1) * 4}px) / ${options.length})`, borderRadius: 999, bgcolor: 'primary.main', transform: `translateX(calc(${selectedIndex} * (100% + 4px)))`, transition: 'transform 180ms ease, background-color 180ms ease' }}/>}
      {options.map(option => <ButtonBase key={option.value} disabled={disabled} onClick={() => onChange(option.value)} sx={{ position: 'relative', zIndex: 1, minWidth: 0, minHeight: { xs: 24, md: 30 }, px: { xs: .65, md: .75 }, fontSize: { xs: '0.74rem', md: '0.875rem' }, borderRadius: 999, color: value === option.value ? 'primary.contrastText' : 'text.secondary', fontWeight: value === option.value ? 800 : 500, whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}>{option.label}</ButtonBase>)}
    </Box>
  </Box>
}

function ShortcutSection({ system, setSystem }: { system: SystemSettings; setSystem: (value: SystemSettings) => void }) {
  const keys = [
    ['←', '影片墙上一页', '仅列表聚焦且无弹窗/输入框时生效'],
    ['→', '影片墙下一页', '仅列表聚焦且无弹窗/输入框时生效'],
    ['Space', '播放器播放 / 暂停', '播放器打开时切换播放状态'],
    ['← / →', '播放器快退 / 快进', '按播放器设置中的快退和快进时长调整'],
    ['↑ / ↓', '播放器音量调整', '播放器打开时每次调整 5% 音量（也可用鼠标滚轮）'],
    ['M', '播放器静音切换', '播放器打开时切换静音'],
    ['S', '播放器一键截图', '播放器打开时截取当前画面并置顶锁定'],
    ['F', '播放器全屏切换', '播放器打开时进入或退出全屏'],
    ['Ctrl+G', '聚焦页码输入', '仅影片墙分页出现时可用'],
    ['Enter', '确认搜索或页码输入', '仅当前输入控件内生效'],
    ['Esc', '关闭播放器或弹层', '播放器打开时关闭播放器；其他场景交给当前弹层或输入框'],
    ['Ctrl+F', '聚焦搜索', '作为可管理快捷键列入；当前页面级搜索框不会抢输入焦点'],
    ['Delete', '危险删除', '默认不启用，只能通过 Safe Delete 确认流程'],
  ]
  return <SurfaceSection
    title="快捷键"
    titleExtra={<HelpTip heading="防误触说明" title="输入框、弹窗和菜单打开时不会误触发页面级快捷键；可在下方开关全局快捷键。" />}
    description="管理页面翻页与内置播放器快捷键。"
  >
    <Stack spacing={1.5}>
       <SettingRow label="启用全局快捷键" description="关闭后禁用页面级快捷键，播放器内部操作仍可用" control={<SettingSwitch checked={system.globalShortcutsEnabled} onChange={event => setSystem({ ...system, globalShortcutsEnabled: event.target.checked })}/>}/>
       <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: 'repeat(2,minmax(0,1fr))' }, gap: 1 }}>
         {keys.map(([key, label, detail]) => <Card key={key} variant="outlined"><CardContent sx={{ py: 1, '&:last-child': { pb: 1 } }}><Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ justifyContent: 'space-between', alignItems: { sm: 'center' } }}><Box><Typography sx={{ fontWeight: 850 }}>{label}</Typography><Typography variant="caption" color="text.secondary">{detail}</Typography></Box><Box sx={{ width: { xs: 'auto', sm: 96 }, flexShrink: 0, display: 'flex', justifyContent: { xs: 'flex-start', sm: 'center' }, '& .MuiChip-root': { width: 64, justifyContent: 'center' } }}><StatusBadge label={key} tone="info"/></Box></Stack></CardContent></Card>)}
       </Box>
    </Stack>
  </SurfaceSection>
}
function DataSection({ overview, dataBackup, setDataBackup, backupPath, setBackupPath, validation, setValidation, setNotice, onBackup, onRestore }: {
  overview: DataSafetyOverview
  dataBackup: DataBackupSettings
  setDataBackup: (v: DataBackupSettings) => void
  backupPath: string
  setBackupPath: (v: string) => void
  validation?: BackupValidation
  setValidation: (v?: BackupValidation) => void
  setNotice: (v: string, severity?: NoticeSeverity) => void
  onBackup: () => void
  onRestore: () => void
}) {
  const [pickerOpen, setPickerOpen] = useState(false)
  const [visibleBackupDirectory, setVisibleBackupDirectory] = useState('')
  const [backupSchedule, setBackupSchedule] = useState<Awaited<ReturnType<typeof bridge.automationPlans>>[number]['schedules'][number]>()
  const [backupPlanEnabled, setBackupPlanEnabled] = useState(false)
  const [backupScheduleOpen, setBackupScheduleOpen] = useState(false)
  const [backupRunAt, setBackupRunAt] = useState('10:00')
  const [backupScheduleBusy, setBackupScheduleBusy] = useState(false)
  useEffect(() => { void bridge.automationPlans().then(plans => { const plan = plans.find(item => item.planKey === 'database_backup'); const schedule = plan?.schedules[0]; setBackupPlanEnabled(Boolean(plan?.isEnabled)); if (schedule) { setBackupSchedule(schedule); setBackupRunAt(schedule.runAt || '10:00') } }).catch(() => undefined) }, [])
  const toggleScheduledBackup = async (enabled: boolean) => {
    if (!backupSchedule) return
    setBackupScheduleBusy(true)
    try { await bridge.automationPlanEnabled(backupSchedule.planId, enabled); if (enabled && !backupSchedule.isEnabled) await bridge.automationSchedule(backupSchedule.id, { isEnabled: true, scheduleKind: 'daily', intervalMinutes: null, runAt: backupRunAt, daysOfWeekMask: 127 }); setBackupPlanEnabled(enabled); setBackupSchedule({ ...backupSchedule, isEnabled: enabled || backupSchedule.isEnabled, runAt: backupRunAt }); setNotice('定时备份设置已保存') }
    catch (reason) { setNotice(`定时备份保存失败：${(reason as Error).message}`) }
    finally { setBackupScheduleBusy(false) }
  }
  const saveScheduledBackup = async () => {
    if (!backupSchedule || !/^([01]\d|2[0-3]):[0-5]\d$/.test(backupRunAt)) return setNotice('请输入有效的备份时间，格式为 HH:mm。')
    setBackupScheduleBusy(true)
    try { await bridge.automationSchedule(backupSchedule.id, { isEnabled: backupSchedule.isEnabled, scheduleKind: 'daily', intervalMinutes: null, runAt: backupRunAt, daysOfWeekMask: 127 }); setBackupSchedule({ ...backupSchedule, scheduleKind: 'daily', runAt: backupRunAt }); setBackupScheduleOpen(false); setNotice('定时备份时间已保存') }
    catch (reason) { setNotice(`定时备份保存失败：${(reason as Error).message}`) }
    finally { setBackupScheduleBusy(false) }
  }
  const uploadBackup = async (file?: File) => {
    if (!file) return
    try {
      const result = await bridge.uploadBackup(file)
      setBackupPath(result.backupPath)
      setValidation(result)
      setNotice(result.valid ? '备份文件已上传并校验通过。' : result.errors.join('；'))
    } catch (reason) {
      setNotice((reason as Error).message)
    }
  }
  const chooseBackup = async () => {
    try {
      const selected = await selectFile('backup', '.zip,application/zip', overview.backupDirectory)
      if (!selected) return
      if (selected.file) {
        await uploadBackup(selected.file)
      } else if (selected.path) {
        setBackupPath(selected.path)
        const result = await bridge.validateBackup(selected.path)
        setValidation(result)
      }
    } catch (reason) {
      setNotice((reason as Error).message)
    }
  }
  const remoteServerMode = clientCapabilities().isWeb || clientCapabilities().isRemoteServer
  const chooseBackupDirectory = async () => {
    try {
      if (remoteServerMode) { setPickerOpen(true); return }
      const selected = await selectFolder({ purpose: 'local-directory', title: '选择备份目录' })
      if (selected) setDataBackup({ ...dataBackup, backupDirectory: selected.path })
    } catch (reason) {
      setNotice((reason as Error).message)
    }
  }
  const backupMappingsVersion = useVisiblePathMappings()
  const backupDirectory = dataBackup.backupDirectory || overview.backupDirectory
  useEffect(() => {
    if (!backupDirectory) { setVisibleBackupDirectory(''); return }
    if (!remoteServerMode) { setVisibleBackupDirectory(backupDirectory); return }
    const mapped = formatVisiblePath(backupDirectory)
    if (mapped && mapped !== backupDirectory) { setVisibleBackupDirectory(mapped); return }
    if (backupDirectory.startsWith('/media-roots/')) {
      let active = true
      void describeFolder(backupDirectory).then(value => { if (active) setVisibleBackupDirectory(value) }).catch(() => { if (active) setVisibleBackupDirectory('') })
      return () => { active = false }
    }
    if (backupDirectory.startsWith('/backup-storage')) {
      setVisibleBackupDirectory('应用备份目录' + backupDirectory.slice('/backup-storage'.length))
      return
    }
    setVisibleBackupDirectory(backupDirectory.replace(/\/media-roots\/[^/]+/i, '当前已授权媒体目录'))
  }, [backupDirectory, remoteServerMode, backupMappingsVersion])
  return <Stack spacing={2}>
    <AuthorizedDirectoryDialog open={pickerOpen} title="选择备份文件夹" onClose={() => setPickerOpen(false)} onSelect={path => setDataBackup({ ...dataBackup, backupDirectory: path })}/>
    <SurfaceSection
      title="自动备份"
      titleExtra={<HelpTip heading="自动备份范围说明" title="退出时备份和定时备份共用同一套安全备份能力，彼此独立保存。仅备份数据库与配置，不包含原始影片与原始图片。" />}
      description="定期创建数据库与配置备份。"
    >
      <Stack spacing={1.5}>
        <SettingRow label="退出时自动备份" description="应用退出时按间隔创建备份" control={<SettingSwitch checked={dataBackup.enabled} onChange={event => setDataBackup({ ...dataBackup, enabled: event.target.checked })}/>}/>
        {backupSchedule && <SettingRow label="定时自动备份" description={`每天按设定时间执行 · 最多保留 ${dataBackup.retentionCount} 份`} control={<Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}><SettingSwitch checked={backupPlanEnabled && backupSchedule.isEnabled} disabled={backupScheduleBusy} onChange={(_, value) => void toggleScheduledBackup(value)}/><Button size="small" onClick={() => { setBackupRunAt(backupSchedule.runAt || '10:00'); setBackupScheduleOpen(true) }}>配置</Button></Stack>}/>}
        <SettingRow label="备份频率" description="自动备份数据库和配置的间隔。" control={<Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 156, sm: 220 } }}><SegmentedControl label="" value={String(dataBackup.frequencyDays)} options={[{ value: '1', label: '每天' }, { value: '3', label: '每 3 天' }, { value: '7', label: '每 7 天' }]} onChange={next => setDataBackup({ ...dataBackup, frequencyDays: Number(next) as DataBackupSettings['frequencyDays'] })}/></Box>}/>
        <SettingRow label="保留数量" description="自动备份最多保留的份数。" control={<Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 156, sm: 220 } }}><SegmentedControl label="" value={String(dataBackup.retentionCount)} options={[5, 10, 20].map(item => ({ value: String(item), label: String(item) }))} onChange={next => setDataBackup({ ...dataBackup, retentionCount: Number(next) as DataBackupSettings['retentionCount'] })}/></Box>}/>
        <SettingRow
          label="备份目录"
          helpHeading="备份目录说明"
          helpTip={remoteServerMode ? '选择后保存，fnOS 会由应用中心更新 /backup-storage 挂载；已有历史备份不会自动搬迁。' : '新创建的备份保存到此目录；已有历史备份保持原位置不移动。'}
          control={<Stack direction="row" spacing={1} sx={{ width: { xs: '100%', sm: 420 } }}><TextField size="small" fullWidth label="备份目录" value={visibleBackupDirectory || (backupDirectory ? '正在读取目录名称…' : '未返回')} slotProps={{ input: { readOnly: true } }}/><Button variant="outlined" onClick={chooseBackupDirectory}>选择</Button><Button variant="text" onClick={() => setDataBackup({ ...dataBackup, backupDirectory: '' })}>默认</Button></Stack>}
        />
        <Typography variant="body2" color="text.secondary">已有备份文件：{overview.backupCount ?? 0} 个 · 最近备份：{overview.lastBackupAt ? new Date(overview.lastBackupAt).toLocaleString() : '暂无'}</Typography>
      </Stack>
    </SurfaceSection>
    <Dialog open={backupScheduleOpen} onClose={() => setBackupScheduleOpen(false)} fullWidth maxWidth="sm"><DialogTitle>配置定时自动备份</DialogTitle><DialogContent dividers><Stack spacing={1.5} sx={{ pt: .5 }}><Typography variant="body2" color="text.secondary">每天创建并校验数据库与配置备份，不包含原始影片和原始图片。保存后更新后续调度；自动备份保留最近 {dataBackup.retentionCount} 份有效备份。</Typography><TextField label="执行时间" type="time" value={backupRunAt} onChange={event => setBackupRunAt(event.target.value)} fullWidth/></Stack></DialogContent><DialogActions><Button onClick={() => setBackupScheduleOpen(false)}>取消</Button><Button variant="contained" onClick={() => void saveScheduledBackup()} disabled={backupScheduleBusy}>保存</Button></DialogActions></Dialog>
    <SurfaceSection
      title="备份与恢复"
      titleExtra={<HelpTip heading="恢复安全机制" title="恢复备份时会先校验文件完整性并创建恢复计划，替换操作在重启流程中完成，避免运行中覆盖数据库。" />}
      description="手动创建备份或从已有备份文件恢复。"
    >
      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
        <Button variant="outlined" startIcon={<BackupRoundedIcon/>} onClick={onBackup}>立即备份</Button>
        <Button variant="outlined" onClick={chooseBackup}>选择备份文件</Button>
        <Button color="error" variant="outlined" startIcon={<RestoreRoundedIcon/>} disabled={!validation?.valid} onClick={onRestore}>恢复备份</Button>
      </Stack>
      {backupPath && <Typography variant="body2" color="text.secondary" sx={{ mt: 1, overflowWrap: 'anywhere' }}>已选择：{pathBaseName(backupPath)}</Typography>}
      {validation && <Alert severity={validation.valid ? 'success' : 'error'} sx={{ mt: 1 }}>{validation.valid ? '备份校验通过' : validation.errors.join('；')}</Alert>}
    </SurfaceSection>
  </Stack>
}
function RuntimeLogsSection({ fnosManaged }: { fnosManaged?: boolean }) {
  const [status, setStatus] = useState<RuntimeLogStatus>()
  const [hideMediaFileNames, setHideMediaFileNames] = useState(true)
  const [busy, setBusy] = useState(false)
  const [exporting, setExporting] = useState(false)
  const setMessage = useCallback((msg: string) => {
    if (!msg) return
    showToast({
      message: msg,
      severity: classifyNoticeSeverity(msg, 'info'),
    })
  }, [])
  const refresh = useCallback(() => bridge.runtimeLogStatus().then(setStatus).catch(reason => setMessage((reason as Error).message)), [setMessage])
  useEffect(() => { void refresh() }, [refresh])
  const isVerbose = status?.mode === 'verbose'
  useEffect(() => {
    if (!isVerbose) return
    return serialPoll(() => refresh(), 8000)
  }, [isVerbose, refresh])

  const switchMode = async (nextMode: 'normal' | 'verbose') => {
    if (busy || status?.mode === nextMode) return
    setBusy(true)
    try {
      if (nextMode === 'verbose') {
        savePerformanceDiagnosticsPreference(true)
        startBrowserPerformanceObservers()
      } else {
        await flushPerformanceEvents().catch(() => undefined)
        savePerformanceDiagnosticsPreference(false)
      }
      const next = await bridge.setRuntimeLogMode(nextMode)
      setStatus(next)
      setMessage(nextMode === 'verbose'
        ? '已切换为「详细档」排障日志（≤50 MB 滚动），24 小时或重启后自动切回「普通档」。'
        : '已切回「普通档」运行日志（≤15 MB 滚动）。')
    } catch (reason) {
      setMessage((reason as Error).message)
    } finally {
      setBusy(false)
    }
  }

  const exportBundle = async () => {
    if (exporting) return
    setExporting(true)
    try {
      if (isVerbose) {
        await flushPerformanceEvents().catch(() => undefined)
      }
      const [desktopSnapshot, frontendErrors] = await Promise.all([
        desktopPlatform.collectDesktopLogSnapshot(),
        Promise.resolve(getFrontendErrorSnapshot()),
      ])
      await bridge.exportRuntimeLogBundle({
        hideMediaFileNames,
        frontendErrors,
        desktopSnapshot,
      })
      setMessage('日志包已导出（已自动脱敏，不含数据库、凭据与原始媒体文件）。')
      await refresh()
    } catch (reason) {
      setMessage((reason as Error).message)
    } finally {
      setExporting(false)
    }
  }

  const cleanupLogs = async () => {
    const confirmed = await appConfirm({
      title: '清理日志',
      message: '将清空当前运行日志、历史滚动日志、旧排障追踪与临时导出压缩包，不会影响数据库、配置或媒体文件。确定继续吗？',
      confirmText: '确认清理',
      tone: 'warning',
    })
    if (!confirmed) return
    setBusy(true)
    try {
      const result = await bridge.cleanupRuntimeLogs()
      setMessage(`已清理 ${result.deletedFiles} 个日志文件与 ${result.deletedDiagnosticSessions} 个排障会话（释放 ${formatBytes(result.freedBytes, { empty: '0 B', decimals: 1 })}）。`)
      await refresh()
    } catch (reason) {
      setMessage((reason as Error).message)
    } finally {
      setBusy(false)
    }
  }

  const openDir = async () => {
    setBusy(true)
    try {
      await bridge.openRuntimeLogDirectory()
      setMessage('已打开日志目录。')
    } catch (reason) {
      setMessage((reason as Error).message)
    } finally {
      setBusy(false)
    }
  }

  return <SurfaceSection
    title="运行日志"
    titleExtra={<HelpTip heading="日志包范围与隐私脱敏" title={'一键导出日志包包含 8 项运行诊断信息：系统与报错摘要、后端运行日志、桌面端部署日志、Docker 刮削器状态与最近 150 行日志、网盘/远程故障日志、最近 30 条失败任务日志、前端异常缓冲，以及详细档下的耗时与 SQLite 锁追踪。\n任何档位均不打包数据库、原始影片或图片，并自动剔除密码、Token、Cookie、API Key、代理账密与签名直链参数。'} />}
    description="默认常开「普通档」记录报错与关键节点；反馈问题时可随时一键导出脱敏日志包。"
  >
    <Stack spacing={1.75}>
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
        <Box>
          <Typography variant="body2" sx={{ fontWeight: 750 }}>日志记录级别</Typography>
          <Typography variant="caption" color="text.secondary">
            {isVerbose
              ? `详细档（≤50 MB 滚动）：含全量 API/SQLite/刮削明细，将于 ${status?.verboseExpiresAt ? new Date(status.verboseExpiresAt).toLocaleString() : '24 小时后'} 或重启后自动切回普通档。`
              : '普通档（默认常开 · ≤15 MB 滚动）：持续记录全部 Error/Warn、扫描同步、网盘风控与 Docker 部署输出。'}
          </Typography>
        </Box>
        <Stack direction="row" spacing={0.75} sx={{ flexShrink: 0 }}>
          <Button size="small" variant={!isVerbose ? 'contained' : 'outlined'} disabled={busy} onClick={() => void switchMode('normal')}>
            普通
          </Button>
          <Button size="small" variant={isVerbose ? 'contained' : 'outlined'} color={isVerbose ? 'warning' : 'primary'} disabled={busy} onClick={() => void switchMode('verbose')}>
            详细
          </Button>
        </Stack>
      </Stack>

      <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(2, minmax(0, 1fr))' }, gap: 1 }}>
        <DiagnosticValue label="当前日志档位" value={isVerbose ? '详细（排障专用）' : '普通（常开）'}/>
        <DiagnosticValue label="当前日志体积" value={formatBytes(status?.totalBytes, { empty: '0 B', decimals: 1 })}/>
      </Box>

      {status?.logDirectory && (
        <Typography variant="caption" color="text.secondary" sx={{ overflowWrap: 'anywhere' }}>
          日志目录：{status.logDirectory}
        </Typography>
      )}

      <SettingRow
        label="导出时隐藏媒体文件名"
        description="默认开启；隐藏本地/NAS 影片文件路径与文件名，只保留问题定位所需的错误上下文。"
        control={<SettingSwitch checked={hideMediaFileNames} onChange={event => setHideMediaFileNames(event.target.checked)}/>}
      />

      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', justifyContent: 'flex-end' }}>
        {clientCapabilities().canOpenLocalFolder && (
          <Button variant="outlined" startIcon={<FolderRoundedIcon/>} disabled={busy || exporting} onClick={() => void openDir()}>
            打开日志目录
          </Button>
        )}
        <Button color="warning" variant="outlined" disabled={busy || exporting} onClick={() => void cleanupLogs()}>
          清理日志
        </Button>
        <Button variant="outlined" startIcon={<FeedbackOutlinedIcon/>} onClick={() => openFeedbackPage({ template: 'bug_report.yml', version: buildInfo.version, fnosManaged })}>
          去 GitHub 反馈问题
        </Button>
        <Button variant="contained" startIcon={exporting ? <CircularProgress size={16} color="inherit"/> : <CloudDownloadRoundedIcon/>} disabled={exporting} onClick={() => void exportBundle()}>
          {exporting ? '正在打包日志…' : '一键导出日志包'}
        </Button>
      </Stack>
    </Stack>
  </SurfaceSection>
}

function DiagnosticValue({ label, value }: { label: string; value: string }) {
  return <Paper variant="outlined" sx={{ p: 1.25, borderRadius: 1.5 }}><Typography variant="caption" color="text.secondary">{label}</Typography><Typography sx={{ fontWeight: 800, overflowWrap: 'anywhere' }}>{value}</Typography></Paper>
}

function LogsSection({ diagnostics, runDiagnostics }: {
  diagnostics?: SystemDiagnostic
  runDiagnostics: () => void
}) {
  return <SurfaceSection
    title="基础诊断"
    titleExtra={<HelpTip heading="隐私与清理说明" title="诊断检查不会导出或暴露影片列表、原始图片、Cookie、Token 或完整个人路径；历史日志由「自动化任务 → 自动清理」按 30 天周期自动维护。" />}
    description="检查数据库、存储路径与核心服务运行状态。"
    action={<Button startIcon={<RefreshRoundedIcon/>} size="small" variant="outlined" onClick={runDiagnostics}>执行基础诊断</Button>}
  >
    {diagnostics?.checks.length
      ? <Stack spacing={1}>{diagnostics.checks.map(check => <DiagnosticRow key={check.key} check={check}/>)}</Stack>
      : <Typography variant="body2" color="text.secondary">点击右上角「执行基础诊断」以检查数据库、路径与服务状态。</Typography>}
  </SurfaceSection>
}
function DiagnosticRow({ check }: { check: DiagnosticCheck }) {
  return <Card variant="outlined"><CardContent sx={{ py: 1, '&:last-child': { pb: 1 } }}><Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}><StatusBadge tone={check.status === 'success' ? 'success' : check.status === 'error' ? 'error' : 'warning'} label={check.label}/><Typography variant="body2" color="text.secondary" sx={{ overflowWrap: 'anywhere' }}>{check.detail}</Typography></Stack></CardContent></Card>
}
function AboutSection({ overview, health, system, setSystem, updateResult, checkUpdates, fnosManaged }: {
  overview: DataSafetyOverview
  health?: BridgeHealth
  system: SystemSettings
  setSystem: (value: SystemSettings) => void
  updateResult?: UpdateCheckResult
  checkUpdates: () => void
  fnosManaged?: boolean
}) {
  const showGatewayStatus = !clientCapabilities().canConfigureRuntime
  const desktopUpdate = useDesktopOneClickUpdate(updateResult)
  return <Stack spacing={2}>
    <SurfaceSection
      title="关于"
      description="本地优先、可维护的现代媒体管理工具。"
      action={
        <Button
          size="small"
          variant="outlined"
          startIcon={<FeedbackOutlinedIcon/>}
          endIcon={<OpenInNewRoundedIcon fontSize="small"/>}
          onClick={() => openFeedbackPage({ template: 'choose', version: buildInfo.version, fnosManaged })}
        >
          问题反馈与建议
        </Button>
      }
    >
      <Stack spacing={1}>
        <BrandMark/>
        <Typography>软件版本：{buildInfo.version}</Typography>
        <Typography>构建时间：{buildInfo.buildTime}</Typography>
        {showGatewayStatus && (
          <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
            <Typography>服务器连接：通过 NAS 网页网关自动连接</Typography>
            <HelpTip heading="网关连接说明" title="浏览器模式通过同源网关连接当前服务器，无需手动配置连接地址，也不会保存长期访问凭据。" />
          </Stack>
        )}
        <HealthMeter label="数据库状态" value={overview.databaseBytes > 0 ? 100 : 0} detail={health?.writeEnabled ? '正常' : '只读'} tone={health?.writeEnabled ? 'success' : 'warning'}/>
      </Stack>
    </SurfaceSection>
    <SurfaceSection
      title="检查更新"
      titleExtra={<HelpTip heading="更新机制说明" title={desktopUpdate.supported ? 'Windows 桌面端支持在核对官方 SHA-256 后自动拉起安装程序并退出覆盖升级；NAS / Docker 环境请手动更新镜像或安装包。网络不可达时不会影响应用启动。' : '当前仅检查 GitHub Release 并打开官方下载页面，不执行后台静默下载或强制安装；网络不可达时不会影响应用启动。'} />}
      description={desktopUpdate.supported ? '检查 GitHub Release 新版本，支持桌面端校验后一键更新或打开官方发布页。' : '检查 GitHub Release 新版本并跳转官方下载页。'}
      action={
        <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
          <Button size="small" variant="outlined" disabled={desktopUpdate.busy} onClick={checkUpdates}>检查更新</Button>
          <Button size="small" variant="outlined" onClick={() => openExternalUrl(updateResult?.releaseUrl || 'https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases')}>打开发布页面</Button>
          {desktopUpdate.supported && (
            <DesktopOneClickUpdateButton busy={desktopUpdate.busy} launching={desktopUpdate.launching} onClick={() => void desktopUpdate.start()}/>
          )}
        </Stack>
      }
    >
      <Stack spacing={1.5}>
        <SettingRow label="启动后自动检查更新" control={<SettingSwitch checked={system.autoCheckUpdates} onChange={event => setSystem({ ...system, autoCheckUpdates: event.target.checked })}/>}/>
        <Typography variant="body2" color="text.secondary">最近检查：{system.lastUpdateCheckAt ? new Date(system.lastUpdateCheckAt).toLocaleString() : '暂无'}</Typography>
        {updateResult && <Alert severity={updateResult.status === 'update-available' ? 'warning' : updateResult.status === 'network-error' ? 'info' : 'success'}>
          {updateResult.message}{updateResult.latestVersion ? ` 最新版本：${updateResult.latestVersion}` : ''}
        </Alert>}
        <DesktopUpdateProgressPanel
          status={desktopUpdate.status}
          launching={desktopUpdate.launching}
          error={desktopUpdate.error}
          onCancel={() => void desktopUpdate.cancel()}
        />
        {updateResult?.releaseNotes && <TextField multiline minRows={4} label="更新说明" value={updateResult.releaseNotes} slotProps={{ input: { readOnly: true } }}/>}
      </Stack>
    </SurfaceSection>
  </Stack>
}
function confirmDescription(value?: string) {
  if (value === 'backup') return '将创建数据库和配置备份，默认不包含原始影片与原始图片。'
  if (value === 'cache') return '将清理应用生成的可重建图片缓存，不会删除源图。'
  if (value === 'restore') return '将创建恢复计划。数据库替换会在重启流程中完成。'
  if (value === 'thumbs') return '将创建全量 Thumbnail 重建任务。'
  return '将执行维护操作。'
}
function confirmWarnings(value?: string) {
  if (value === 'restore') return ['恢复前会先创建当前状态安全备份。', '应用可能需要重启。', '输入 CONFIRM 后才会创建计划。']
  if (value === 'cache') return ['只删除 .lmm-cache 中的生成缓存。', '不删除海报、背景图、预览图。']
  return []
}

function FfmpegSettingsDialog({ open, value, detection, onChange, onClose, onSave }: {
  open: boolean
  value?: FfmpegPluginSettings
  detection?: PersonDetectionStatus
  onChange: (value: FfmpegPluginSettings) => void
  onClose: () => void
  onSave: () => void
}) {
  const capabilities = clientCapabilities()
  const set = <K extends keyof FfmpegPluginSettings>(key: K, next: FfmpegPluginSettings[K]) => value && onChange({ ...value, [key]: next })
  const chooseExecutable = async () => {
    const selected = await selectFile('executable', '.exe')
    if (selected?.path) set('executablePath', selected.path)
  }
  return <Dialog open={open} onClose={onClose} fullWidth maxWidth="md">
    <DialogTitle>FFmpeg 插件设置</DialogTitle>
    <DialogContent dividers>
      {!value ? <Typography color="text.secondary">正在加载...</Typography> : <Stack spacing={2}>
        {(capabilities.isWeb || capabilities.isRemoteServer)
          ? <Typography variant="body2" color="text.secondary">FFmpeg 由 Server 容器自动检测和管理，Web/远程模式不暴露服务器内部路径。</Typography>
          : <Stack spacing={1}><TextField label="FFmpeg" value={pathBaseName(value.executablePath, '自动检测')} slotProps={{ input: { readOnly: true } }} helperText="默认自动检测；只有需要覆盖时才指定 FFmpeg.exe。"/><Stack direction="row" spacing={1}><Button variant="outlined" onClick={() => void chooseExecutable()}>选择 FFmpeg.exe</Button><Button variant="text" onClick={() => set('executablePath', '')}>恢复自动检测</Button></Stack></Stack>}
        <Divider/><Typography variant="subtitle2">截图</Typography>
        <TextField type="number" label="截图任务并行数量" value={value.parallelCount} onChange={event => set('parallelCount', Number(event.target.value))} slotProps={{ htmlInput: { min: 1, max: 5, step: 1 } }} helperText="默认 1，范围 1–5；FFmpeg 自动管理单个任务的线程。"/>
        <FormControlLabel control={<SettingSwitch checked={value.autoScreenshotAfterLocalImport} onChange={event => set('autoScreenshotAfterLocalImport', event.target.checked)}/>} label="导入媒体库后自动生成截图"/>
        <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mt: -1.25, ml: 0.5 }}>
          覆盖全部媒体库（含标准库）；大批量导入时自动排在扫描与元数据同步之后执行，不覆盖正式海报。
        </Typography>
        <FormControlLabel control={<SettingSwitch checked={value.skipWhenScreenshotsExist} onChange={event => set('skipWhenScreenshotsExist', event.target.checked)}/>} label="已有截图时跳过"/>
        <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(2,minmax(0,1fr))' }, gap: 1.5 }}>
          <TextField type="number" label="候选截图数量" value={value.candidateCount} onChange={event => set('candidateCount', Number(event.target.value) || 10)} slotProps={{ htmlInput: { min: 10, max: 100, step: 1 } }} helperText="默认 30 张，支持 10-100。"/>
          <TextField type="number" label="保留最佳截图数量" value={value.retainedCount} onChange={event => set('retainedCount', Number(event.target.value) || 1)} slotProps={{ htmlInput: { min: 1, max: 30, step: 1 } }} helperText="默认 12 张，保存到详情页截图。"/>
        </Box>
        <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1fr 140px 1fr 140px' }, gap: 1.5 }}>
          <TextField type="number" label="跳过开头" value={value.skipStartValue} onChange={event => set('skipStartValue', Number(event.target.value))}/>
          <TextField select label="单位" value={value.skipStartUnit} onChange={event => set('skipStartUnit', event.target.value as 'Percent' | 'Minutes')}><MenuItem value="Percent">百分比</MenuItem><MenuItem value="Minutes">分钟</MenuItem></TextField>
          <TextField type="number" label="跳过结尾" value={value.skipEndValue} onChange={event => set('skipEndValue', Number(event.target.value))}/>
          <TextField select label="单位" value={value.skipEndUnit} onChange={event => set('skipEndUnit', event.target.value as 'Percent' | 'Minutes')}><MenuItem value="Percent">百分比</MenuItem><MenuItem value="Minutes">分钟</MenuItem></TextField>
        </Box>
        <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
          <FormControlLabel control={<SettingSwitch checked={value.filterBlackFrames} onChange={event => set('filterBlackFrames', event.target.checked)}/>} label="过滤黑屏"/>
          <FormControlLabel control={<SettingSwitch checked={value.filterDarkFrames} onChange={event => set('filterDarkFrames', event.target.checked)}/>} label="过滤过暗"/>
          <FormControlLabel control={<SettingSwitch checked={value.filterBlurredFrames} onChange={event => set('filterBlurredFrames', event.target.checked)}/>} label="过滤模糊"/>
          <FormControlLabel control={<SettingSwitch checked={value.filterDuplicateFrames} onChange={event => set('filterDuplicateFrames', event.target.checked)}/>} label="过滤重复截图"/>
          <FormControlLabel control={<SettingSwitch checked={value.filterNoPerson} onChange={event => set('filterNoPerson', event.target.checked)}/>} label="过滤无人场景"/>
        </Stack>
        <Alert severity={detection?.available ? 'success' : 'warning'}>{detection?.available ? '人物检测可用，检测完全在本机执行。' : detection?.unavailableReason || '人物检测不可用，将自动降级为基础画质过滤。'}</Alert>
      </Stack>}
    </DialogContent>
    <DialogActions><Button onClick={onClose}>取消</Button><Button variant="contained" disabled={!value} onClick={onSave}>保存插件设置</Button></DialogActions>
  </Dialog>
}

function renderRenamePreview(template: string, separator: string, sampleOverrides: Record<string, string>) {
  const hasRating = template.includes('{Rating}')
  const tokens: Record<string, string> = {
    '{VID}': 'IPZZ-354',
    '{Rating}': '五星',
    '{Label}': hasRating
      ? `高颜值${separator}制服${separator}有码`
      : `五星${separator}高颜值${separator}制服`,
    '{ActorNames}': `RARA${separator}演员乙`,
    '{Title}': '示例标题',
    '{Year}': '2026',
    '{Director}': '导演甲',
    '{Series}': '系列甲',
    '{Category}': '类别甲',
    '{Publisher}': '发行商甲',
    '{ReleaseDate}': '2026-07-23',
    ...sampleOverrides,
  }
  let text = renameTemplateWithImplicitSeparators(template, separator)
  for (const [k, v] of Object.entries(tokens)) text = text.replaceAll(k, v)
  if (separator === '+') {
    text = text.replace(/\s*\+\s*/g, '+').replace(/\+{2,}/g, '+')
  } else {
    text = text.replace(/\s*\+\s*/g, separator).replace(/(?:\s+-\s+){2,}/g, separator)
  }
  return text.replace(/^[+\-\s]+|[+\-\s]+$/g, '').trim()
}

function RenameTemplateEditor({
  label,
  template,
  separator,
  tokens,
  inputRef,
  onChange,
  previewLabel,
  previewValue,
}: {
  label: string
  template: string
  separator: string
  tokens: ReadonlyArray<{ readonly token: string; readonly label: string }>
  inputRef: React.RefObject<HTMLInputElement | null>
  onChange: (nextTemplate: string) => void
  previewLabel: string
  previewValue: string
}) {
  const [dragIndex, setDragIndex] = useState<number | null>(null)
  const [dragOverIndex, setDragOverIndex] = useState<number | null>(null)
  const orderedTokens = useMemo(() => extractOrderedRenameTokens(template), [template])
  const tokenLabelMap = useMemo(() => new Map<string, string>(tokens.map((item) => [item.token, item.label])), [tokens])
  const separatorDisplay = separator === ' ' ? '空格' : separator.trim()

  const toggleToken = (token: string) => {
    const next = toggleRenameToken(template, token, separator)
    onChange(next)
    requestAnimationFrame(() => {
      inputRef.current?.focus()
      const end = renameTemplateDisplay(next, separator).length
      inputRef.current?.setSelectionRange(end, end)
    })
  }

  const labelForToken = (token: string) =>
    tokenLabelMap.get(token) ?? renameTemplateDisplay(token, separator)

  return (
    <Stack spacing={1.25}>
      <Box
        sx={{
          display: 'flex',
          flexWrap: 'wrap',
          alignItems: 'center',
          gap: 0.75,
          px: 1.25,
          py: 0.9,
          minHeight: 42,
          borderRadius: 1.5,
          border: 1,
          borderColor: 'divider',
          bgcolor: 'action.hover',
        }}
      >
        {orderedTokens.length === 0 ? (
          <Typography variant="caption" color="text.secondary">
            未选任何字段，请点击下方按钮按需要依次添加
          </Typography>
        ) : (
          orderedTokens.map((token, idx) => {
            const isOver = dragOverIndex === idx && dragIndex !== null && dragIndex !== idx
            return (
              <Stack key={`${token}-${idx}`} direction="row" spacing={0.5} sx={{ alignItems: 'center' }}>
                {idx > 0 && (
                  <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700, px: 0.25 }}>
                    {separatorDisplay}
                  </Typography>
                )}
                <Box
                  draggable
                  onDragStart={(event) => {
                    setDragIndex(idx)
                    event.dataTransfer.effectAllowed = 'move'
                  }}
                  onDragOver={(event) => {
                    if (dragIndex === null) return
                    event.preventDefault()
                    setDragOverIndex(idx)
                  }}
                  onDragLeave={() => {
                    if (dragOverIndex === idx) setDragOverIndex(null)
                  }}
                  onDrop={(event) => {
                    event.preventDefault()
                    if (dragIndex !== null && dragIndex !== idx) {
                      onChange(reorderRenameTokens(template, dragIndex, idx, separator))
                    }
                    setDragIndex(null)
                    setDragOverIndex(null)
                  }}
                  onDragEnd={() => {
                    setDragIndex(null)
                    setDragOverIndex(null)
                  }}
                  sx={(theme) => ({
                    display: 'inline-flex',
                    alignItems: 'center',
                    gap: 0.35,
                    px: 0.75,
                    py: 0.25,
                    borderRadius: 1.25,
                    cursor: 'grab',
                    userSelect: 'none',
                    border: `1px solid ${alpha(theme.palette.primary.main, isOver ? 0.9 : 0.38)}`,
                    bgcolor: alpha(theme.palette.primary.main, isOver ? 0.18 : 0.1),
                    color: 'primary.main',
                  })}
                >
                  <Box
                    component="span"
                    sx={{
                      width: 17,
                      height: 17,
                      borderRadius: '50%',
                      bgcolor: 'primary.main',
                      color: 'primary.contrastText',
                      fontSize: 11,
                      fontWeight: 700,
                      display: 'inline-grid',
                      placeItems: 'center',
                      lineHeight: 1,
                    }}
                  >
                    {idx + 1}
                  </Box>
                  <Tooltip title="左移">
                    <span>
                      <IconButton
                        size="small"
                        aria-label={`左移 ${labelForToken(token)}`}
                        disabled={idx === 0}
                        onClick={() => onChange(moveRenameToken(template, idx, -1, separator))}
                        sx={{ p: 0.15, color: 'inherit' }}
                      >
                        <ChevronLeftRoundedIcon sx={{ fontSize: 16 }} />
                      </IconButton>
                    </span>
                  </Tooltip>
                  <Typography variant="caption" sx={{ fontWeight: 700, color: 'text.primary' }}>
                    {labelForToken(token)}
                  </Typography>
                  <Tooltip title="右移">
                    <span>
                      <IconButton
                        size="small"
                        aria-label={`右移 ${labelForToken(token)}`}
                        disabled={idx === orderedTokens.length - 1}
                        onClick={() => onChange(moveRenameToken(template, idx, 1, separator))}
                        sx={{ p: 0.15, color: 'inherit' }}
                      >
                        <ChevronRightRoundedIcon sx={{ fontSize: 16 }} />
                      </IconButton>
                    </span>
                  </Tooltip>
                  <Tooltip title="移除">
                    <IconButton
                      size="small"
                      aria-label={`移除 ${labelForToken(token)}`}
                      onClick={() => onChange(toggleRenameToken(template, token, separator))}
                      sx={{ p: 0.15, color: 'text.secondary', '&:hover': { color: 'error.main' } }}
                    >
                      <CloseRoundedIcon sx={{ fontSize: 14 }} />
                    </IconButton>
                  </Tooltip>
                </Box>
              </Stack>
            )
          })
        )}
      </Box>

      <TextField
        label={label}
        value={renameTemplateDisplay(template, separator)}
        inputRef={inputRef}
        onChange={(event) => onChange(renameTemplateValue(event.target.value))}
      />

      <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>
        {tokens.map((item) => {
          const orderIndex = orderedTokens.indexOf(item.token)
          const selected = orderIndex >= 0
          return (
            <Button
              key={item.token}
              size="small"
              variant="outlined"
              color={selected ? 'primary' : 'inherit'}
              sx={selected ? { fontWeight: 800, borderWidth: 2, gap: 0.75 } : undefined}
              onClick={() => toggleToken(item.token)}
            >
              {selected && (
                <Box
                  component="span"
                  sx={{
                    width: 17,
                    height: 17,
                    borderRadius: '50%',
                    bgcolor: 'primary.main',
                    color: 'primary.contrastText',
                    fontSize: 11,
                    fontWeight: 700,
                    display: 'inline-grid',
                    placeItems: 'center',
                    lineHeight: 1,
                  }}
                >
                  {orderIndex + 1}
                </Box>
              )}
              <span>{item.label}</span>
            </Button>
          )
        })}
      </Stack>

      <TextField label={previewLabel} value={previewValue} slotProps={{ input: { readOnly: true } }} />
    </Stack>
  )
}

function RenameSettingsSection({ value, setValue }: { value: RenameSettings; setValue: (value: RenameSettings) => void }) {
  const codedInputRef = useRef<HTMLInputElement>(null)
  const uncodedInputRef = useRef<HTMLInputElement>(null)
  const [newNoiseWord, setNewNoiseWord] = useState('')
  const [newAliasFrom, setNewAliasFrom] = useState('')
  const [newAliasTo, setNewAliasTo] = useState('')

  const uncodedTemplate = value.uncodedTemplate ?? '{Title}+{Label}'
  const customNoiseWords = value.customNoiseWords ?? []
  const customAliasRules = value.customAliasRules ?? []

  const addNoiseWord = () => {
    const word = newNoiseWord.trim()
    if (!word) return
    if (customNoiseWords.some(item => item.toLowerCase() === word.toLowerCase())) {
      setNewNoiseWord('')
      return
    }
    setValue({ ...value, customNoiseWords: [...customNoiseWords, word] })
    setNewNoiseWord('')
  }

  const addAliasRule = () => {
    const from = newAliasFrom.trim()
    const to = newAliasTo.trim()
    if (!from) return
    const next = customAliasRules.filter(r => r.from.toLowerCase() !== from.toLowerCase())
    next.push({ from, to })
    setValue({ ...value, customAliasRules: next })
    setNewAliasFrom('')
    setNewAliasTo('')
  }

  const sep = value.informationSeparator || '+'
  const codedPreview = renderRenamePreview(value.template, sep, {})
  const uncodedHasRating = uncodedTemplate.includes('{Rating}')
  const uncodedPreview = renderRenamePreview(uncodedTemplate, sep, {
    '{VID}': '',
    '{Title}': '热带鱼-徐州极品鲍鱼小妹',
    '{Rating}': '四星',
    '{Label}': uncodedHasRating ? `丝袜${sep}制服` : `四星${sep}丝袜`,
    '{ActorNames}': '玩偶姐姐',
  })

  return <Stack spacing={2}>
    <SurfaceSection
      title="基础"
      titleExtra={<HelpTip heading="重命名保护规则" title="重命名继续使用预览检查、直接改名与确认执行；标题首尾空格清理、同步干净标题和关联自定义演员默认开启。" />}
      description="全局重命名触发条件与字段分隔符。"
    >
      <Stack spacing={1}>
        <SettingRow label="添加已收藏标签后自动重命名" description="收藏标签变化后按当前规则重命名。" control={<SettingSwitch checked={value.renameAfterFavorite} onChange={event => setValue({ ...value, renameAfterFavorite: event.target.checked })}/>}/>
        <SettingRow label="分隔符" description="统一用于字段与标签之间。" control={<Box sx={{ width: { xs: 'auto', sm: 220 }, minWidth: { xs: 156, sm: 220 } }}><SegmentedControl label="" value={renameSeparatorChoices.some(item => item.value === value.informationSeparator) ? value.informationSeparator : ' - '} options={renameSeparatorChoices.map(item => ({ value: item.value, label: item.label }))} onChange={separator => setValue({ ...value, informationSeparator: separator, listSeparator: separator })}/></Box>}/>
      </Stack>
    </SurfaceSection>

    <SurfaceSection
      title="有番号影片规则"
      titleExtra={<HelpTip heading="调整方式" title="点击下方按钮增删字段，可通过拖动芯片或点左右箭头自由调整顺序。" />}
      description="识别出标准番号的影片使用本模板。"
    >
      <RenameTemplateEditor
        label="有番号重命名规则"
        template={value.template}
        separator={sep}
        tokens={codedRenameTokens}
        inputRef={codedInputRef}
        onChange={(template) => setValue({ ...value, template })}
        previewLabel="有番号改名预览"
        previewValue={`${codedPreview || 'IPZZ-354'}.mp4`}
      />
    </SurfaceSection>

    <SurfaceSection
      title="无番号影片规则"
      titleExtra={<HelpTip heading="无番号与 NAS 限制" title="适用于国产、欧美及文件夹库无番号影片；支持清空重排与自由调整字段顺序，所有输出文件名均严格限制在 240 UTF-8 字节内以兼容 NAS 文件系统。" />}
      description="国产、欧美及文件夹库无番号影片使用本模板。"
    >
      <Stack spacing={1.5}>
        <SettingRow label="批量整理跳过无番号影片" helpHeading="跳过无番号说明" helpTip="开启后，批量重命名只处理有番号影片；单部详情页手动点击重命名仍允许改名。" control={<SettingSwitch checked={value.skipUncodedMovies ?? false} onChange={event => setValue({ ...value, skipUncodedMovies: event.target.checked })}/>}/>
        <RenameTemplateEditor
          label="无番号重命名规则"
          template={uncodedTemplate}
          separator={sep}
          tokens={uncodedRenameTokens}
          inputRef={uncodedInputRef}
          onChange={(next) => setValue({ ...value, uncodedTemplate: next })}
          previewLabel="无番号改名预览"
          previewValue={`${uncodedPreview || '热带鱼-徐州极品鲍鱼小妹'}.mp4`}
        />
        <Divider />
        <SettingRow label="自动清理片名杂质" description="剥离域名前缀、站点水印与无用符号" helpHeading="清理细节说明" helpTip="自动剥离域名前缀、好色 / XVIDEOS / Pornhub / Beeg 等站点水印与画质尾巴，并清除【】「」『』！，和 Emoji 等无用符号（保留欧美点号日期命名）。" control={<SettingSwitch checked={(value.cleanNoiseWords ?? true) || (value.stripMeaninglessSymbols ?? true)} onChange={event => setValue({ ...value, cleanNoiseWords: event.target.checked, stripMeaninglessSymbols: event.target.checked })}/>}/>
        <SettingRow label="文件夹库前置作者文件夹名" description="按作者/系列目录整理时自动加前缀" helpHeading="去重说明" helpTip="已含同名或已匹配自定义演员时会自动去重，避免重复拼接。" control={<SettingSwitch checked={value.prependFolderForFolderLibrary ?? true} onChange={event => setValue({ ...value, prependFolderForFolderLibrary: event.target.checked })}/>}/>
        <SettingRow
          label="标题主体柔和截断上限"
          description="超长国产/欧美片名按词句柔和截断并保护末尾分集号，只影响文件名不改动数据库原标题。"
          control={
            <TextField
              select
              size="small"
              value={value.maxTitleWidth ?? 40}
              onChange={event => setValue({ ...value, maxTitleWidth: Number(event.target.value) })}
              sx={{ width: 170 }}
            >
              <MenuItem value={0}>不限制</MenuItem>
              <MenuItem value={28}>约 14 汉字</MenuItem>
              <MenuItem value={32}>约 16 汉字</MenuItem>
              <MenuItem value={40}>约 20 汉字（推荐）</MenuItem>
              <MenuItem value={50}>约 25 汉字</MenuItem>
              <MenuItem value={60}>约 30 汉字</MenuItem>
            </TextField>
          }
        />
        <SettingRow label="纯乱码 / 短序号自动编号" description="将 UUID、哈希、随机串及 1–3 位纯数字序号自动编为统一序号，防止撞名。" control={<SettingSwitch checked={value.enableGibberishNumbering ?? true} onChange={event => setValue({ ...value, enableGibberishNumbering: event.target.checked })}/>}/>
        {(value.enableGibberishNumbering ?? true) && (
          <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.25}>
            <TextField
              size="small"
              label="默认乱码前缀（无作者目录时）"
              value={value.gibberishPrefix ?? '短视频'}
              onChange={event => setValue({ ...value, gibberishPrefix: event.target.value })}
              sx={{ flex: 1 }}
            />
            <TextField
              select
              size="small"
              label="自动编号位数"
              value={value.gibberishDigits ?? 4}
              onChange={event => setValue({ ...value, gibberishDigits: Number(event.target.value) })}
              sx={{ width: { xs: '100%', sm: 170 } }}
            >
              <MenuItem value={3}>3 位（001）</MenuItem>
              <MenuItem value={4}>4 位（0001）</MenuItem>
              <MenuItem value={5}>5 位（00001）</MenuItem>
              <MenuItem value={6}>6 位（000001）</MenuItem>
            </TextField>
          </Stack>
        )}
      </Stack>
    </SurfaceSection>

    <SurfaceSection title="本地学习词表与简称替换" description="在重命名确认弹窗勾选记住的规则会自动保存在这里，也可随时手动增删。">
      <Stack spacing={1.5}>
        <Box>
          <Typography variant="subtitle2" sx={{ fontWeight: 800, mb: 0.75 }}>自动去掉的干扰词 / 套话</Typography>
          <Stack direction="row" spacing={1} sx={{ mb: 1 }}>
            <TextField
              size="small"
              fullWidth
              placeholder="输入想自动去掉的词或括号，例如：最新流出"
              value={newNoiseWord}
              onChange={event => setNewNoiseWord(event.target.value)}
              onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); addNoiseWord() } }}
            />
            <Button variant="outlined" onClick={addNoiseWord} disabled={!newNoiseWord.trim()} sx={{ flexShrink: 0 }}>添加清理词</Button>
          </Stack>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.75 }}>
            {customNoiseWords.map(word => (
              <Chip
                key={word}
                size="small"
                label={word}
                onDelete={() => setValue({ ...value, customNoiseWords: customNoiseWords.filter(item => item !== word) })}
              />
            ))}
            {customNoiseWords.length === 0 && <Typography variant="caption" color="text.secondary">暂无自定义清理词</Typography>}
          </Box>
        </Box>
        <Divider />
        <Box>
          <Typography variant="subtitle2" sx={{ fontWeight: 800, mb: 0.75 }}>系列 / 主播简称替换表</Typography>
          <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ mb: 1 }}>
            <TextField size="small" label="原名称（例如：太子极品探花）" value={newAliasFrom} onChange={event => setNewAliasFrom(event.target.value)} sx={{ flex: 1 }}/>
            <TextField size="small" label="替换为简称（例如：太子探花）" value={newAliasTo} onChange={event => setNewAliasTo(event.target.value)} onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); addAliasRule() } }} sx={{ flex: 1 }}/>
            <Button variant="outlined" onClick={addAliasRule} disabled={!newAliasFrom.trim()} sx={{ flexShrink: 0 }}>添加替换</Button>
          </Stack>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.75 }}>
            {customAliasRules.map(rule => (
              <Chip
                key={rule.from}
                size="small"
                color="primary"
                variant="outlined"
                label={`${rule.from} → ${rule.to || '(删除)'}`}
                onDelete={() => setValue({ ...value, customAliasRules: customAliasRules.filter(item => item.from !== rule.from) })}
              />
            ))}
            {customAliasRules.length === 0 && <Typography variant="caption" color="text.secondary">暂无自定义简称替换规则</Typography>}
          </Box>
        </Box>
      </Stack>
    </SurfaceSection>
  </Stack>
}
