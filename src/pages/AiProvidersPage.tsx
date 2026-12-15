import ArrowForwardRoundedIcon from '@mui/icons-material/ArrowForwardRounded'
import AutoAwesomeRoundedIcon from '@mui/icons-material/AutoAwesomeRounded'
import CloudDoneRoundedIcon from '@mui/icons-material/CloudDoneRounded'
import ImageSearchRoundedIcon from '@mui/icons-material/ImageSearchRounded'
import InsightsRoundedIcon from '@mui/icons-material/InsightsRounded'
import ManageSearchRoundedIcon from '@mui/icons-material/ManageSearchRounded'
import PeopleAltRoundedIcon from '@mui/icons-material/PeopleAltRounded'
import RestartAltRoundedIcon from '@mui/icons-material/RestartAltRounded'
import SettingsRoundedIcon from '@mui/icons-material/SettingsRounded'
import TranslateRoundedIcon from '@mui/icons-material/TranslateRounded'
import { Alert, Box, Button, Card, CardActionArea, CardContent, Chip, CircularProgress, Divider, Paper, Stack, Typography } from '@mui/material'
import { useCallback, useEffect, useState } from 'react'
import { useNavigate, useSearchParams } from 'react-router'
import { appConfirm } from '@/components/AppConfirmDialog'
import { AiBatchTranslateDialog } from '@/components/workspace/AiBatchTranslateDialog'
import { AiProviderConfigDialog } from '@/components/workspace/AiProviderConfigDialog'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { WorkspacePage } from '@/components/workspace/Workspace'
import { bridge, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { showToast } from '@/services/toast'
import type { TaskItem } from '@/types/media'
import type { AiProviderSettings, AiProviderStatus, AiUsageStatsSnapshot } from '@/types/settings'

function taskStatusBadge(status: string): { label: string; tone: 'success' | 'warning' | 'error' | 'info' | 'neutral' } {
  if (status === 'Completed') return { label: '已完成', tone: 'success' }
  if (status === 'CompletedWithErrors' || status === 'CompletedWithWarnings' || status === 'NoResult') return { label: status === 'NoResult' ? '无新增' : '部分完成', tone: 'warning' }
  if (status === 'Failed' || status === 'Blocked') return { label: status === 'Blocked' ? '受阻' : '失败', tone: 'error' }
  if (status === 'Preparing') return { label: '准备中', tone: 'info' }
  if (status === 'Cancelling') return { label: '正在取消', tone: 'warning' }
  if (status === 'Cancelled') return { label: '已取消', tone: 'neutral' }
  if (status === 'Paused') return { label: '已暂停', tone: 'warning' }
  if (status === 'Running' || status === 'Pending' || status === 'Retrying') return { label: '进行中', tone: 'info' }
  return { label: status, tone: 'neutral' }
}

function reasoningChipLabel(mode?: string): string {
  if (mode === 'low') return '思考：低'
  if (mode === 'medium') return '思考：中'
  if (mode === 'high') return '思考：高'
  if (mode === 'default') return '思考：模型默认'
  return '思考：智能分级'
}

function formatTokenCount(value: number): string {
  if (value >= 1_000_000) return `${(value / 1_000_000).toFixed(2)}M`
  if (value >= 10_000) return `${(value / 1_000).toFixed(1)}k`
  return String(value)
}

const reservedSlots = [
  {
    title: '多模型分场景路由',
    description: '联网补全、翻译与视觉识图分别指定不同模型。',
  },
  {
    title: '批量标签整理 / 提示词模板',
    description: '按库自动建议标签并支持自定义微调指令。',
  },
] as const

export default function AiProvidersPage() {
  const navigate = useNavigate()
  const [searchParams, setSearchParams] = useSearchParams()
  const [status, setStatus] = useState<AiProviderStatus>()
  const [aiSettings, setAiSettings] = useState<AiProviderSettings>()
  const [usageStats, setUsageStats] = useState<AiUsageStatsSnapshot>()
  const [recentTasks, setRecentTasks] = useState<TaskItem[]>([])
  const [pendingMetaCount, setPendingMetaCount] = useState<number>()
  const [loading, setLoading] = useState(true)
  const [testing, setTesting] = useState(false)
  const [resettingStats, setResettingStats] = useState(false)
  const [configOpen, setConfigOpen] = useState(false)
  const [batchTranslateOpen, setBatchTranslateOpen] = useState(false)
  const [error, setError] = useState('')

  const loadHub = useCallback((showLoading = true) => {
    if (showLoading) setLoading(true)
    setError('')
    Promise.all([
      bridge.aiProviderStatus(),
      bridge.allSettings(true).catch(() => undefined),
      bridge.tasksPage(8, 0, 'all', 'WebEnrich,AiBatchTranslate,AiActorDuplicateScan,AiActorRecommendFilter').catch(() => ({ items: [] as TaskItem[], total: 0 })),
      bridge.smartOrganization('metadata', 1).catch(() => undefined),
      bridge.aiUsageStats().catch(() => undefined),
    ])
      .then(([providerStatus, allSettings, tasksRes, smartOrg, statsRes]) => {
        setStatus(providerStatus)
        if (allSettings?.aiProvider) setAiSettings(allSettings.aiProvider)
        setRecentTasks(tasksRes.items ?? [])
        const metaCategory = smartOrg?.categories.find(item => item.key === 'metadata')
        if (metaCategory) setPendingMetaCount(metaCategory.count)
        if (statsRes) setUsageStats(statsRes)
      })
      .catch((reason: Error) => setError(reason.message || '读取 AI 智能助手状态失败。'))
      .finally(() => {
        if (showLoading) setLoading(false)
      })
  }, [])

  useEffect(() => {
    loadHub(true)
    const onUpdated = () => loadHub(false)
    window.addEventListener('lmm:settings-updated', onUpdated)
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onUpdated)
    return () => {
      window.removeEventListener('lmm:settings-updated', onUpdated)
      window.removeEventListener(LMM_DATA_CHANGED_EVENT, onUpdated)
    }
  }, [loadHub])

  useEffect(() => {
    if (searchParams.get('configure') !== '1') return
    setConfigOpen(true)
    const next = new URLSearchParams(searchParams)
    next.delete('configure')
    setSearchParams(next, { replace: true })
  }, [searchParams, setSearchParams])

  const configured = Boolean(status?.configured)
  const enabled = Boolean(status?.enabled)
  const openConfig = () => setConfigOpen(true)

  const testConnection = async () => {
    if (!configured || !aiSettings) {
      showToast({
        message: '请先在下方弹窗中填写并开启 AI 服务密钥，再测试连接。',
        severity: 'warning',
      })
      openConfig()
      return
    }
    setTesting(true)
    try {
      const result = await bridge.testAiProvider(aiSettings)
      showToast({
        message: `${result.message}（${result.elapsedMilliseconds} ms）`,
        severity: result.success ? 'success' : 'warning',
      })
    } catch (reason) {
      showToast({ message: (reason as Error).message || '测试 AI 连接失败。', severity: 'error' })
    } finally {
      setTesting(false)
    }
  }

  const handleResetUsageStats = async () => {
    if (resettingStats) return
    const confirmed = await appConfirm({
      title: '重置 AI 用量统计',
      message: '确定清空本地保存的今日与累计 Token 用量及耗时统计吗？',
      confirmText: '重置',
      tone: 'warning',
    })
    if (!confirmed) return
    setResettingStats(true)
    try {
      const next = await bridge.resetAiUsageStats()
      setUsageStats(next)
      showToast({ message: '已重置 AI 用量与耗时统计。', severity: 'success' })
    } catch (reason) {
      showToast({ message: reason instanceof Error ? reason.message : '重置用量统计失败。', severity: 'error' })
    } finally {
      setResettingStats(false)
    }
  }

  const quickTools = [
    {
      key: 'enrich',
      title: '缺失资料 AI 补全',
      description: '在问题中心批量勾选任意数量影片发起 AI 文本与图片补全。会消耗 Token，建议在普通同步和深度同步无效时使用。',
      icon: <AutoAwesomeRoundedIcon fontSize="small"/>,
      badge: typeof pendingMetaCount === 'number' && pendingMetaCount > 0 ? `${pendingMetaCount} 部待补` : undefined,
      actionText: '前往问题中心发起',
      onClick: () => navigate('/smart-organization?category=metadata'),
    },
    {
      key: 'translate',
      title: 'AI 一键翻译（影片标题 / 简介）',
      description: '一键将外语影片标题与简介翻译为简体中文（自动保留原片名，后台持久执行）。',
      icon: <TranslateRoundedIcon fontSize="small"/>,
      actionText: '打开一键翻译',
      onClick: () => setBatchTranslateOpen(true),
    },
    {
      key: 'actors',
      title: '演员 AI 查重与合并',
      description: '识别同一演员的日文原名、繁/简译名与别名分组并预览合并。',
      icon: <PeopleAltRoundedIcon fontSize="small"/>,
      actionText: '前往演员页查重',
      onClick: () => navigate('/actors?action=duplicates'),
    },
    {
      key: 'vision',
      title: '视觉识图查番号',
      description: '挑选无番号影片截图交由视觉模型识别片名与番号线索并返回候选。',
      icon: <ImageSearchRoundedIcon fontSize="small"/>,
      actionText: '筛选未识别番号影片',
      onClick: () => navigate('/media?metadata=missing'),
    },
    {
      key: 'search',
      title: '自然语言搜索',
      description: '常见「五星以上 / 2022到2024年」本地秒解析，复杂描述可一键转 AI 语义筛选。',
      icon: <ManageSearchRoundedIcon fontSize="small"/>,
      actionText: '打开搜索页',
      onClick: () => navigate('/search'),
    },
  ]

  return (
    <WorkspacePage
      title="AI 智能助手"
      description="统一配置 AI 接口与模型、管理智能增强能力、查看 AI 补全动态并直达各功能入口。"
      primaryActions={[
        {
          key: 'test',
          label: testing ? '测试中…' : '测试连接',
          icon: testing ? <CircularProgress size={14}/> : <CloudDoneRoundedIcon/>,
          variant: 'outlined',
          disabled: testing || loading,
          onClick: () => void testConnection(),
        },
        {
          key: 'configure',
          label: '配置 AI 服务',
          icon: <SettingsRoundedIcon/>,
          variant: 'contained',
          onClick: openConfig,
        },
      ]}
    >
      <Stack spacing={2.5}>
        {error && <Alert severity="error">{error}</Alert>}

        {/* ① Status Bar */}
        {loading && !status ? (
          <Paper variant="outlined" sx={{ p: 2.5, display: 'flex', alignItems: 'center', gap: 1.5, borderRadius: 2 }}>
            <CircularProgress size={20}/>
            <Typography variant="body2" color="text.secondary">正在读取 AI 服务配置状态…</Typography>
          </Paper>
        ) : configured && status ? (
          <Paper variant="outlined" sx={{ px: 2, py: 1.5, borderRadius: 2 }}>
            <Stack direction={{ xs: 'column', md: 'row' }} spacing={1.5} sx={{ alignItems: { md: 'center' }, justifyContent: 'space-between' }}>
              <Stack direction="row" spacing={1.25} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                <StatusBadge label="已就绪" tone="success"/>
                <Chip size="small" icon={<AutoAwesomeRoundedIcon/>} label={status.model} variant="outlined" sx={{ fontFamily: 'monospace', fontWeight: 700 }}/>
                <Typography variant="caption" color="text.secondary" noWrap sx={{ maxWidth: 360 }}>
                  {status.baseUrl} · {status.protocolMode === 'responses' ? 'Responses API' : 'Chat Completions'}
                </Typography>
              </Stack>
              <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                <Chip size="small" label={status.enableWebSearch ? '联网检索 ✓' : '仅离线推理'} color={status.enableWebSearch ? 'primary' : 'default'} variant="outlined"/>
                <Chip size="small" label={status.allowVisionLookup ? '视觉识图 ✓' : '视觉识图关'} color={status.allowVisionLookup ? 'primary' : 'default'} variant="outlined"/>
                <Chip size="small" label={status.preferForWebEnrich ? 'AI 优先补全 ✓' : '手动单部触发'} variant="outlined"/>
                <Chip size="small" label={reasoningChipLabel(status.reasoningEffort)} variant="outlined"/>
              </Stack>
            </Stack>
          </Paper>
        ) : (
          <Alert
            severity="warning"
            action={
              <Button size="small" variant="contained" color="warning" onClick={openConfig} sx={{ whiteSpace: 'nowrap' }}>
                前往填写 API
              </Button>
            }
          >
            <Typography variant="subtitle2" sx={{ fontWeight: 750 }}>
              {enabled ? 'AI 服务已开启，但配置尚未填写完整' : '尚未配置 AI 服务密钥'}
            </Typography>
            <Typography variant="caption" component="div" color="text.secondary">
              本地自然语言基础筛选可免 AI 秒搜；点击右上角「配置 AI 服务」填写 Base URL、API Key 与模型后即可解锁联网补全、补图、识图与演员查重。
            </Typography>
          </Alert>
        )}

        {/* ①.5 Usage & Latency Stats */}
        {usageStats && (
          <Paper variant="outlined" sx={{ p: 2, borderRadius: 2 }}>
            <Stack spacing={1.5}>
              <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                  <InsightsRoundedIcon fontSize="small" color="primary"/>
                  <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>
                    AI 用量与耗时统计
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    统计周期 {usageStats.todayDate}
                  </Typography>
                </Stack>
                <Button
                  size="small"
                  variant="outlined"
                  color="inherit"
                  startIcon={resettingStats ? <CircularProgress size={13}/> : <RestartAltRoundedIcon fontSize="small"/>}
                  disabled={resettingStats || (usageStats.total.calls === 0 && usageStats.total.cacheHits === 0)}
                  onClick={() => void handleResetUsageStats()}
                >
                  重置统计
                </Button>
              </Stack>

              <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(3, minmax(0, 1fr))' }, gap: 1.5 }}>
                <Box sx={{ p: 1.25, borderRadius: 1.5, bgcolor: 'action.hover' }}>
                  <Typography variant="caption" color="text.secondary">今日调用 / Token</Typography>
                  <Typography variant="subtitle2" sx={{ fontWeight: 800, fontFamily: 'monospace', fontVariantNumeric: 'tabular-nums', mt: 0.25 }}>
                    {usageStats.today.calls} 次 · {formatTokenCount(usageStats.today.totalTokens)} tok
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    输入 {formatTokenCount(usageStats.today.inputTokens)} / 输出 {formatTokenCount(usageStats.today.outputTokens)}
                    {usageStats.today.reasoningTokens > 0 ? ` · 思考 ${formatTokenCount(usageStats.today.reasoningTokens)}` : ''}
                  </Typography>
                </Box>

                <Box sx={{ p: 1.25, borderRadius: 1.5, bgcolor: 'action.hover' }}>
                  <Typography variant="caption" color="text.secondary">今日平均耗时 &amp; 缓存</Typography>
                  <Typography variant="subtitle2" sx={{ fontWeight: 800, fontFamily: 'monospace', fontVariantNumeric: 'tabular-nums', mt: 0.25 }}>
                    {usageStats.today.calls > 0 ? `${(usageStats.today.totalElapsedMs / usageStats.today.calls / 1000).toFixed(2)}s / 次` : '—'}
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    今日命中缓存 {usageStats.today.cacheHits} 次 · 失败 {usageStats.today.failedCalls} 次
                  </Typography>
                </Box>

                <Box sx={{ p: 1.25, borderRadius: 1.5, bgcolor: 'action.hover' }}>
                  <Typography variant="caption" color="text.secondary">累计统计</Typography>
                  <Typography variant="subtitle2" sx={{ fontWeight: 800, fontFamily: 'monospace', fontVariantNumeric: 'tabular-nums', mt: 0.25 }}>
                    {usageStats.total.calls} 次 · {formatTokenCount(usageStats.total.totalTokens)} tok
                  </Typography>
                  <Typography variant="caption" color="text.secondary">
                    累计缓存命中 {usageStats.total.cacheHits} 次 · 总耗时 {(usageStats.total.totalElapsedMs / 1000).toFixed(1)}s
                  </Typography>
                </Box>
              </Box>

              {usageStats.byFeature.length > 0 && (
                <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                  <Typography variant="caption" color="text.secondary" sx={{ mr: 0.5 }}>按功能分布：</Typography>
                  {usageStats.byFeature.slice(0, 6).map(item => (
                    <Chip
                      key={item.feature}
                      size="small"
                      variant="outlined"
                      label={`${item.label} ${item.calls}次 · ${formatTokenCount(item.totalTokens)}t`}
                      sx={{ fontSize: '0.72rem' }}
                    />
                  ))}
                </Stack>
              )}
            </Stack>
          </Paper>
        )}

        {/* ② Quick AI Tools (2x2 Grid) */}
        <Stack spacing={1.25}>
          <Typography variant="subtitle2" color="text.secondary" sx={{ fontWeight: 800 }}>
            快捷智能工具
          </Typography>
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(2, minmax(0, 1fr))' }, gap: 1.5 }}>
            {quickTools.map(tool => (
              <Card key={tool.key} variant="outlined" sx={{ borderRadius: 2 }}>
                <CardActionArea onClick={tool.onClick} sx={{ height: '100%' }}>
                  <CardContent sx={{ height: '100%', display: 'flex', flexDirection: 'column', justifyContent: 'space-between', gap: 1.25 }}>
                    <Stack spacing={0.75}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                        <Stack direction="row" spacing={1} sx={{ alignItems: 'center', minWidth: 0 }}>
                          <Box sx={{ width: 32, height: 32, borderRadius: 1.5, bgcolor: 'action.hover', color: 'primary.main', display: 'grid', placeItems: 'center', flexShrink: 0 }}>
                            {tool.icon}
                          </Box>
                          <Typography variant="subtitle2" sx={{ fontWeight: 800 }} noWrap>{tool.title}</Typography>
                        </Stack>
                        {tool.badge && <Chip size="small" color="warning" variant="outlined" label={tool.badge}/>}
                      </Stack>
                      <Typography variant="caption" color="text.secondary" sx={{ lineHeight: 1.55 }}>
                        {tool.description}
                      </Typography>
                    </Stack>
                    <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', color: 'primary.main' }}>
                      <Typography variant="caption" sx={{ fontWeight: 700 }}>{tool.actionText}</Typography>
                      <ArrowForwardRoundedIcon sx={{ fontSize: 14 }}/>
                    </Stack>
                  </CardContent>
                </CardActionArea>
              </Card>
            ))}
          </Box>
        </Stack>

        {/* ③ Recent AI Tasks */}
        <Stack spacing={1}>
          <Stack direction="row" sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
            <Typography variant="subtitle2" color="text.secondary" sx={{ fontWeight: 800 }}>
              近期 AI 任务动态
            </Typography>
            <Button size="small" endIcon={<ArrowForwardRoundedIcon fontSize="small"/>} onClick={() => navigate('/tasks?type=WebEnrich')}>
              查看全部任务
            </Button>
          </Stack>
          <Paper variant="outlined" sx={{ borderRadius: 2, overflow: 'hidden' }}>
            {recentTasks.length === 0 ? (
              <Box sx={{ px: 2, py: 2 }}>
                <Typography variant="caption" color="text.secondary">
                  暂无 AI 补全任务记录，可在数据问题处理或影片详情页发起。
                </Typography>
              </Box>
            ) : (
              recentTasks.map((task, idx) => {
                const badge = taskStatusBadge(task.status)
                const detail = task.errorMessage || task.resultSummary || '等待调度或正在处理…'
                return (
                  <Box key={task.id}>
                    {idx > 0 && <Divider/>}
                    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} sx={{ px: 2, py: 1.25, alignItems: { sm: 'center' }, justifyContent: 'space-between' }}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', minWidth: 0 }}>
                        <Typography variant="body2" sx={{ fontWeight: 750 }} noWrap>
                          {task.name || `任务 #${task.id}`}
                        </Typography>
                        <StatusBadge label={badge.label} tone={badge.tone}/>
                      </Stack>
                      <Typography variant="caption" color="text.secondary" noWrap sx={{ maxWidth: { sm: 460 } }} title={detail}>
                        {detail}
                      </Typography>
                    </Stack>
                  </Box>
                )
              })
            )}
          </Paper>
        </Stack>

        {/* ④ Reserved Extension Slots */}
        <Stack spacing={1}>
          <Typography variant="subtitle2" color="text.secondary" sx={{ fontWeight: 800 }}>
            后续扩展预留区
          </Typography>
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: 'repeat(2, minmax(0, 1fr))' }, gap: 1.25 }}>
            {reservedSlots.map(slot => (
              <Paper key={slot.title} variant="outlined" sx={{ p: 1.75, borderRadius: 2, borderStyle: 'dashed' }}>
                <Stack spacing={0.75}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                    <Typography variant="body2" sx={{ fontWeight: 750 }}>{slot.title}</Typography>
                    <Chip size="small" label="规划中" variant="outlined" sx={{ height: 20, fontSize: '0.68rem' }}/>
                  </Stack>
                  <Typography variant="caption" color="text.secondary">
                    {slot.description}
                  </Typography>
                </Stack>
              </Paper>
            ))}
          </Box>
        </Stack>
      </Stack>
      <AiProviderConfigDialog
        open={configOpen}
        initialSettings={aiSettings}
        onClose={() => setConfigOpen(false)}
        onSaved={(merged) => {
          setAiSettings(merged.aiProvider)
          loadHub(false)
        }}
      />
      <AiBatchTranslateDialog
        open={batchTranslateOpen}
        configured={configured}
        onClose={() => setBatchTranslateOpen(false)}
        onCompleted={() => loadHub(false)}
      />
    </WorkspacePage>
  )
}
