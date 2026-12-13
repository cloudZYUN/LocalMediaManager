import { invoke } from '@tauri-apps/api/core'
import { listen } from '@tauri-apps/api/event'
import { getCurrentWindow } from '@tauri-apps/api/window'
import { clientCapabilities } from '@/services/clientPlatform'

function requireDesktop() {
  if (!clientCapabilities().isDesktop) throw new Error('当前操作仅适用于 Windows Desktop。')
}

export async function onDesktopCloseRequested(handler: (event: { preventDefault: () => void }) => void | Promise<void>) {
  requireDesktop()
  return getCurrentWindow().onCloseRequested(handler)
}

export async function onDesktopTrayQuit(handler: () => void | Promise<void>) {
  requireDesktop()
  return listen('lmm-tray-quit', handler)
}

export async function hideDesktopWindow() {
  requireDesktop()
  await invoke('hide_main_window').catch(() => getCurrentWindow().hide())
}

export async function closeDesktopApp() {
  requireDesktop()
  await invoke('close_local_media_manager').catch(() => getCurrentWindow().destroy())
}

export async function markDesktopFrontendReady() {
  if (!clientCapabilities().isDesktop) return
  await invoke('mark_frontend_ready').catch(() => undefined)
}

export async function pauseDesktopExitWatchdog() {
  if (!clientCapabilities().isDesktop) return
  await invoke('pause_exit_watchdog').catch(() => undefined)
}

export async function cancelDesktopExitWatchdog() {
  if (!clientCapabilities().isDesktop) return
  await invoke('cancel_exit_watchdog').catch(() => undefined)
}

export async function destroyDesktopWindow() {
  requireDesktop()
  await getCurrentWindow().destroy()
}
