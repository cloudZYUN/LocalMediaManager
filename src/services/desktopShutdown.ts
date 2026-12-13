import { appConfirm } from '@/components/AppConfirmDialog'
import { bridge } from '@/services/bridge'
import { clientCapabilities } from '@/services/clientPlatform'
import { cancelDesktopExitWatchdog, pauseDesktopExitWatchdog } from '@/services/desktopWindow'

const EXIT_CHECK_TIMEOUT_MS = 2500
const EXIT_BACKUP_CHECK_TIMEOUT_MS = 3000

export async function confirmExitIfTasksRunning() {
  try {
    const activeTasks = await bridge.tasksPage(1, 0, 'active', '', undefined, EXIT_CHECK_TIMEOUT_MS, 0)
    if (activeTasks.total === 0) return true
    await pauseDesktopExitWatchdog()
    const confirmed = clientCapabilities().isRemoteServer
      ? await appConfirm({
        title: '远程服务器仍有任务运行',
        message: `NAS / 远程服务器仍有 ${activeTasks.total} 个任务正在后台运行。关闭桌面端不会中断这些任务，确定退出桌面端吗？`,
        confirmText: '退出桌面端',
        tone: 'primary',
      })
      : await appConfirm({
        title: '仍有任务正在运行',
        message: `仍有 ${activeTasks.total} 个任务未完成，退出后会中断当前任务。确定退出吗？`,
        confirmText: '确认退出',
        tone: 'warning',
      })
    if (confirmed === false) await cancelDesktopExitWatchdog()
    return confirmed
  } catch {
    return true
  }
}

export async function runAutoBackupIfDue() {
  if (clientCapabilities().isRemoteServer) return
  try {
    const [settings, overview] = await Promise.all([
      bridge.allSettings(false, EXIT_BACKUP_CHECK_TIMEOUT_MS, 0),
      bridge.dataSafetyOverview(undefined, EXIT_BACKUP_CHECK_TIMEOUT_MS, 0),
    ])
    if (!settings.dataBackup?.enabled) return
    const last = overview.lastBackupAt ? new Date(overview.lastBackupAt).getTime() : 0
    const interval = Math.max(1, settings.dataBackup.frequencyDays) * 24 * 60 * 60 * 1000
    if (!last || Date.now() - last >= interval) {
      await pauseDesktopExitWatchdog()
      await bridge.createBackup({ includeConfig: true, includeGeneratedCache: false })
    }
  } catch {
    // 退出备份失败不能阻塞用户关闭应用；失败详情保留在 Bridge 日志中。
  }
}
