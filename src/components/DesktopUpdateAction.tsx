import DownloadRoundedIcon from '@mui/icons-material/DownloadRounded'
import { Alert, Button, LinearProgress, Stack, Typography } from '@mui/material'
import { useCallback, useEffect, useRef, useState } from 'react'
import { bridge } from '@/services/bridge'
import { clientCapabilities } from '@/services/clientPlatform'
import { desktopPlatform } from '@/services/desktopPlatform'
import { formatBytes } from '@/utils/format'
import type { DesktopUpdateDownloadStatus, UpdateCheckResult } from '@/types/settings'

export function canUseDesktopOneClickUpdate(result?: UpdateCheckResult): boolean {
  const caps = clientCapabilities()
  return Boolean(
    caps.isDesktop
    && !caps.isRemoteServer
    && result?.status === 'update-available'
    && result.installerDownloadUrl
    && result.installerFileName
    && result.installerSha256,
  )
}

export function useDesktopOneClickUpdate(result?: UpdateCheckResult) {
  const [status, setStatus] = useState<DesktopUpdateDownloadStatus>()
  const [localError, setLocalError] = useState('')
  const [launching, setLaunching] = useState(false)
  const pollRef = useRef<number | undefined>(undefined)
  const launchedPathRef = useRef<string>('')

  const stopPolling = useCallback(() => {
    if (pollRef.current !== undefined) {
      window.clearInterval(pollRef.current)
      pollRef.current = undefined
    }
  }, [])

  useEffect(() => stopPolling, [stopPolling])

  const triggerInstall = useCallback(async (filePath: string) => {
    if (launchedPathRef.current === filePath) return
    launchedPathRef.current = filePath
    setLaunching(true)
    setLocalError('')
    try {
      await desktopPlatform.launchDownloadedInstaller(filePath)
    } catch (error) {
      launchedPathRef.current = ''
      setLaunching(false)
      setLocalError(error instanceof Error ? error.message : '启动安装程序失败，请手动前往发布页下载。')
    }
  }, [])

  const start = useCallback(async () => {
    if (!canUseDesktopOneClickUpdate(result) || !result?.installerDownloadUrl || !result.installerFileName || !result.installerSha256) return
    stopPolling()
    launchedPathRef.current = ''
    setLocalError('')
    setLaunching(false)
    try {
      const started = await bridge.startDesktopUpdateDownload({
        downloadUrl: result.installerDownloadUrl,
        fileName: result.installerFileName,
        expectedSha256: result.installerSha256,
        version: result.latestVersion,
        expectedSizeBytes: result.installerSizeBytes,
      })
      setStatus(started)
      pollRef.current = window.setInterval(() => {
        void bridge.getDesktopUpdateDownloadStatus().then((next) => {
          setStatus(next)
          if (next.state === 'ready' && next.filePath) {
            stopPolling()
            void triggerInstall(next.filePath)
          } else if (next.state === 'failed' || next.state === 'cancelled' || next.state === 'idle') {
            stopPolling()
          }
        }).catch((error: unknown) => {
          stopPolling()
          setLocalError(error instanceof Error ? error.message : '读取下载进度失败。')
        })
      }, 450)
    } catch (error) {
      setLocalError(error instanceof Error ? error.message : '启动更新下载失败。')
    }
  }, [result, stopPolling, triggerInstall])

  const cancel = useCallback(async () => {
    stopPolling()
    try {
      const next = await bridge.cancelDesktopUpdateDownload()
      setStatus(next)
    } catch {
      setStatus(undefined)
    }
  }, [stopPolling])

  const busy = status?.state === 'downloading' || status?.state === 'verifying' || launching

  return {
    supported: canUseDesktopOneClickUpdate(result),
    status,
    busy,
    launching,
    error: localError || (status?.state === 'failed' ? status.error || '下载或校验失败。' : ''),
    start,
    cancel,
  }
}

export function DesktopUpdateProgressPanel({
  status,
  launching,
  error,
  onCancel,
}: {
  status?: DesktopUpdateDownloadStatus
  launching: boolean
  error: string
  onCancel: () => void
}) {
  if (!status && !error && !launching) return null
  const active = status?.state === 'downloading' || status?.state === 'verifying'
  return (
    <Stack spacing={0.75}>
      {(active || launching) && (
        <Stack spacing={0.5}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
            <Typography variant="caption" color="text.secondary">
              {launching
                ? 'SHA-256 校验通过，正在启动安装程序并退出当前软件…'
                : status?.state === 'verifying'
                  ? '下载完成，正在核对 SHA-256 校验值…'
                  : `正在下载安装包… ${formatBytes(status?.downloadedBytes, { empty: '0 B', decimals: 1 })}${status?.totalBytes ? ` / ${formatBytes(status.totalBytes, { decimals: 1 })}` : ''}`}
            </Typography>
            {active && (
              <Button size="small" color="inherit" onClick={onCancel} sx={{ minWidth: 'auto', px: 0.75, py: 0 }}>
                取消
              </Button>
            )}
          </Stack>
          <LinearProgress
            variant={status?.state === 'downloading' && status.totalBytes ? 'determinate' : 'indeterminate'}
            value={status?.progress ?? 0}
          />
        </Stack>
      )}
      {error && <Alert severity="error">{error}</Alert>}
    </Stack>
  )
}

export function DesktopOneClickUpdateButton({
  busy,
  launching,
  size = 'small',
  onClick,
}: {
  busy: boolean
  launching: boolean
  size?: 'small' | 'medium'
  onClick: () => void
}) {
  return (
    <Button
      size={size}
      variant="contained"
      startIcon={<DownloadRoundedIcon fontSize="small"/>}
      disabled={busy}
      onClick={onClick}
    >
      {launching ? '正在启动安装…' : busy ? '下载校验中…' : '一键更新'}
    </Button>
  )
}
