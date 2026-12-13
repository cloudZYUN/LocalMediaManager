import React from 'react'
import { createRoot } from 'react-dom/client'
import { RouterProvider } from 'react-router'
import { Box, Typography } from '@mui/material'
import { router } from '@/app/router'
import { LmmThemeProvider } from '@/themes/ThemeContext'
import { AppConfirmDialogHost } from '@/components/AppConfirmDialog'
import { AccessLockGate } from '@/components/AccessLockGate'
import { BrandSplash } from '@/components/BrandSplash'
import { BrandMark } from '@/components/BrandMark'
import { bridge, initializeClientRuntime } from '@/services/bridge'
import { clientPlatform, isWebClient } from '@/services/clientPlatform'
import { buildInfo } from '@/buildInfo'
import { performanceDiagnosticsEnabled, startBrowserPerformanceObservers } from '@/services/performanceDiagnostics'
import './styles.css'
import { installWebViewBootstrap, markWebViewStage } from '@/services/webviewDiagnostic'
import { installFrontendErrorBuffer, recordFrontendError } from '@/services/frontendErrorBuffer'

installWebViewBootstrap()
installFrontendErrorBuffer()
markWebViewStage('REACT_BOOT_START')
const root = document.getElementById('root')
markWebViewStage(root ? 'REACT_ROOT_FOUND' : 'REACT_ROOT_MISSING')
if (!root) throw new Error('Missing root element')

class BootErrorBoundary extends React.Component<React.PropsWithChildren, { hasError: boolean }> {
  state = { hasError: false }
  static getDerivedStateFromError() { return { hasError: true } }
  componentDidCatch(error: unknown) {
    console.error('WEB_REACT_STARTUP_ERROR', error)
    recordFrontendError({
      type: 'react_error',
      message: error instanceof Error ? `${error.name}: ${error.message}` : String(error),
    })
  }
  render() {
    if (this.state.hasError) return <div style={{ padding: 24 }}>应用加载失败，请刷新后重试。</div>
    return this.props.children
  }
}

const renderApp = (desktopContent?: React.ReactNode) => {
  markWebViewStage('REACT_MOUNT_ATTEMPT')
  try {
    createRoot(root).render(
      <React.StrictMode>
        <BootErrorBoundary>
          <LmmThemeProvider>
            {desktopContent ?? <>
              <BrandSplash />
              <AppConfirmDialogHost />
              <AccessLockGate><RouterProvider router={router} /></AccessLockGate>
            </>}
          </LmmThemeProvider>
        </BootErrorBoundary>
      </React.StrictMode>,
    )
    markWebViewStage('REACT_RENDER_REQUESTED')
  } catch (error) {
    markWebViewStage('REACT_MOUNT_FAILED', error)
    throw error
  }
}

const initializePerformanceDiagnostics = async () => {
  if (!performanceDiagnosticsEnabled()) return
  startBrowserPerformanceObservers()
  const status = await bridge.performanceDiagnosticsStatus()
  if (!status.enabled) await bridge.startPerformanceDiagnostics({
    clientKind: clientPlatform(), clientVersion: buildInfo.version, browser: navigator.userAgent,
  })
}

function DesktopRuntimeBootstrap() {
  const [runtimeReady, setRuntimeReady] = React.useState(false)
  React.useEffect(() => {
    let active = true
    void import('@/services/desktopWindow').then(m => m.markDesktopFrontendReady()).catch(() => undefined)
    const timeout = new Promise<void>(resolve => { window.setTimeout(resolve, 4000) })
    void Promise.race([initializeClientRuntime(), timeout]).catch(() => undefined).finally(() => {
      if (!active) return
      setRuntimeReady(true)
      void initializePerformanceDiagnostics().catch(() => undefined)
    })
    return () => { active = false }
  }, [])
  if (!runtimeReady) return <>
    <BrandSplash />
    <Box sx={{ position: 'fixed', inset: 0, zIndex: 1999, bgcolor: 'background.default', display: 'grid', placeItems: 'center' }}>
      <Box sx={{ textAlign: 'center' }}>
        <Box sx={{ transform: 'scale(1.35)', mb: 2.5 }}><BrandMark /></Box>
        <Typography variant="body2" color="text.secondary">正在连接媒体服务</Typography>
      </Box>
    </Box>
  </>
  return <AccessLockGate><RouterProvider router={router} /></AccessLockGate>
}

// Web must render its shell even when the Gateway/runtime is temporarily unavailable.
if (isWebClient()) {
  renderApp()
  void initializeClientRuntime().then(initializePerformanceDiagnostics).catch(error => console.error('WEB_RUNTIME_INIT_ERROR', error))
} else {
  renderApp(<><AppConfirmDialogHost /><DesktopRuntimeBootstrap /></>)
}
