import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import { Alert, Box, Button, Chip, Paper, Stack, Typography } from '@mui/material'
import { useCallback, useEffect, useState } from 'react'
import { SurfaceSection } from '@/components/ProductComponents'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { LMM_DATA_CHANGED_EVENT, bridge } from '@/services/bridge'
import { clientCapabilities } from '@/services/clientPlatform'
import { desktopPlatform } from '@/services/desktopPlatform'
import type { DiagnosticsOverview, FnosScraperLogs, LocalDockerScraperLogs } from '@/types/settings'

function diagnosticStatus(item: DiagnosticsOverview['items'][number]) {
  switch (item.diagnosticCode) {
    case 'ContainerNotRunning': return { label: '容器未运行', tone: 'warning' as const }
    case 'Initializing': return { label: '首次初始化中', tone: 'info' as const }
    case 'ConnectionRefused': return { label: '连接被拒', tone: 'error' as const }
    case 'Timeout': return { label: '探活超时', tone: 'warning' as const }
    case 'AuthenticationFailed': return { label: '认证失败', tone: 'error' as const }
    case 'UpstreamError': return { label: '服务返回异常', tone: 'error' as const }
    case 'Available': return { label: '已连接', tone: 'success' as const }
  }
  if (item.reachable) return { label: '已连接', tone: 'success' as const }
  const text = `${item.statusLabel} ${item.message} ${item.recommendation}`
  if (/容器未运行|not running|ContainerNotRunning|未创建/i.test(text)) return { label: '容器未运行', tone: 'warning' as const }
  if (/初始化|503|Initializing/i.test(text)) return { label: '首次初始化中', tone: 'info' as const }
  if (/连接被拒|refused|ConnectionRefused/i.test(text)) return { label: '连接被拒', tone: 'error' as const }
  if (/超时|timeout|Timeout/i.test(text)) return { label: '探活超时', tone: 'warning' as const }
  if (/认证|token|401|403|AuthenticationFailed/i.test(text)) return { label: '认证失败', tone: 'error' as const }
  return { label: item.statusLabel, tone: item.tone }
}

export function DiagnosticsCardWall({
  onConfigure,
}: {
  onConfigure?: (serviceKey: string) => void
}) {
  const [overview, setOverview] = useState<DiagnosticsOverview>()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [logsKey, setLogsKey] = useState('')
  const [logsBusy, setLogsBusy] = useState(false)
  const [logs, setLogs] = useState<FnosScraperLogs | LocalDockerScraperLogs>()

  const loadSnapshot = useCallback(() => {
    bridge.diagnosticsOverview(false)
      .then((value) => { setOverview(value); setError('') })
      .catch((reason: Error) => setError(reason.message))
  }, [])

  const runProbe = useCallback(() => {
    setBusy(true)
    setError('')
    bridge.diagnosticsOverview(true)
      .then(setOverview)
      .catch((reason: Error) => setError(reason.message))
      .finally(() => setBusy(false))
  }, [])

  const loadServiceLogs = async (itemKey: string) => {
    if (logsKey === itemKey) { setLogsKey(''); setLogs(undefined); return }
    const service = itemKey.toLowerCase().includes('javinizer') ? 'javinizer' : itemKey.toLowerCase().includes('metatube') ? 'metatube' : 'amane'
    setLogsKey(itemKey)
    setLogs(undefined)
    setLogsBusy(true)
    try {
      setLogs(clientCapabilities().canManageLocalDockerScrapers
        ? await desktopPlatform.getLocalDockerScraperLogs(service, 50)
        : await bridge.getFnosScraperLogs(service, 50))
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : String(reason))
    } finally {
      setLogsBusy(false)
    }
  }

  useEffect(() => {
    loadSnapshot()
  }, [loadSnapshot])

  useEffect(() => {
    const onSettingsUpdated = () => loadSnapshot()
    const onDataChanged = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      if (path.startsWith('/api/plugins/ffmpeg/settings') || path.startsWith('/api/settings/all')) {
        loadSnapshot()
      }
    }
    window.addEventListener('lmm:settings-updated', onSettingsUpdated)
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    return () => {
      window.removeEventListener('lmm:settings-updated', onSettingsUpdated)
      window.removeEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    }
  }, [loadSnapshot])

  return (
    <SurfaceSection
      title="来源与工具诊断总览"
      description="一屏查看影片来源、演员资料源与本地 FFmpeg 是否可用，以及不可用时会影响哪些功能。"
      action={
        <Button
          size="small"
          variant="outlined"
          startIcon={<RefreshRoundedIcon/>}
          disabled={busy}
          onClick={runProbe}
          sx={{ whiteSpace: 'nowrap', flexShrink: 0 }}
        >
          {busy ? '检测中…' : '一键检测全部'}
        </Button>
      }
    >
      <Stack spacing={1.5}>
        {error && <Alert severity="warning">{error}</Alert>}
        <Box
          sx={{
            display: 'grid',
            gridTemplateColumns: { xs: 'minmax(0, 1fr)', sm: 'repeat(auto-fill, minmax(min(100%, 260px), 1fr))' },
            gap: 1.25,
            minWidth: 0,
          }}
        >
          {(overview?.items ?? []).map((item) => {
            const status = diagnosticStatus(item)
            const keyLower = item.key.toLowerCase()
            const canShowLogs = keyLower === 'amane' || keyLower === 'metatube' || keyLower === 'javinizer'
            return (
            <Paper
              key={item.key}
              variant="outlined"
              sx={{
                p: 1.5,
                borderRadius: 2,
                minWidth: 0,
                display: 'flex',
                flexDirection: 'column',
                gap: 0.75,
                justifyContent: 'space-between',
              }}
            >
              <Stack spacing={0.75}>
                <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                  <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', minWidth: 0 }}>
                    <Typography sx={{ fontWeight: 850 }} noWrap>{item.name}</Typography>
                    <Chip size="small" variant="outlined" label={item.category}/>
                  </Stack>
                  <StatusBadge tone={status.tone} label={busy && item.enabled ? '检测中' : status.label}/>
                </Stack>
                <Typography variant="caption" color="text.secondary">
                  影响范围：{item.impactScope}
                </Typography>
                <Typography
                  variant="caption"
                  color={item.reachable || !item.enabled ? 'text.secondary' : 'warning.main'}
                  sx={{ fontWeight: item.reachable || !item.enabled ? 400 : 700, whiteSpace: 'pre-wrap' }}
                >
                  {item.message || item.recommendation}
                </Typography>
                {item.message && item.recommendation && item.message !== item.recommendation && (
                  <Typography variant="caption" color="text.secondary" sx={{ whiteSpace: 'pre-wrap' }}>{item.recommendation}</Typography>
                )}
              </Stack>
              <Stack direction="row" spacing={0.5} useFlexGap sx={{ alignItems: 'center', justifyContent: 'space-between', pt: 0.5, flexWrap: 'wrap' }}>
                <Typography variant="caption" color="text.secondary">
                  {item.elapsedMilliseconds > 0 ? `耗时 ${item.elapsedMilliseconds}ms` : (item.enabled ? '已启用' : '已关闭')}
                </Typography>
                <Stack direction="row" spacing={0.25} sx={{ alignItems: 'center' }}>
                  {canShowLogs && <Button size="small" variant="text" onClick={() => void loadServiceLogs(item.key)} sx={{ minWidth: 0, px: 0.6 }}>{logsKey === item.key ? '收起日志' : '查看最近日志'}</Button>}
                  <Button size="small" variant="text" disabled={busy} onClick={runProbe} sx={{ minWidth: 0, px: 0.6 }}>重试</Button>
                  {onConfigure && (keyLower === 'amane' || keyLower === 'metatube' || keyLower === 'javinizer' || keyLower === 'javbus' || keyLower === 'ffmpeg') && (
                    <Button size="small" variant="text" onClick={() => onConfigure(item.key)} sx={{ minWidth: 0, px: 0.6 }}>
                      设置
                    </Button>
                  )}
                </Stack>
              </Stack>
              {logsKey === item.key && <Box component="pre" sx={{ m: 0, mt: 0.5, p: 0.75, maxHeight: 180, overflow: 'auto', borderRadius: 1, bgcolor: 'action.hover', fontSize: '0.66rem', lineHeight: 1.35, whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>
                {logsBusy ? '读取中…' : (logs?.lines.length ? logs.lines.join('\n') : logs?.message || '暂无日志。')}
              </Box>}
            </Paper>
          )})}
        </Box>
      </Stack>
    </SurfaceSection>
  )
}
