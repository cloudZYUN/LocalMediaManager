import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

test('rust desktop log and exit watchdog are wired into every close path', () => {
  const rust = read('src-tauri/src/lib.rs')
  assert.match(rust, /fn append_desktop_log\(app: &AppHandle, message: &str\)/)
  assert.match(rust, /fn append_desktop_log_to\(path: &Path, message: &str\)/)
  assert.match(rust, /let _ = rotate_log\(path\);/)
  assert.match(rust, /struct ExitWatchdog\(Mutex<ExitWatchdogState>\)/)
  assert.match(rust, /fn mark_frontend_ready\(app: AppHandle\)/)
  assert.match(rust, /fn pause_exit_watchdog\(app: AppHandle\)/)
  assert.match(rust, /fn cancel_exit_watchdog\(app: AppHandle\)/)

  const handlerStart = rust.indexOf('tauri::generate_handler![')
  const handler = rust.slice(handlerStart, rust.indexOf('])', handlerStart))
  assert.match(handler, /mark_frontend_ready/)
  assert.match(handler, /pause_exit_watchdog/)
  assert.match(handler, /cancel_exit_watchdog/)

  const closeStart = rust.indexOf('tauri::WindowEvent::CloseRequested')
  const closeBlock = rust.slice(closeStart, rust.indexOf('tauri::WindowEvent::Destroyed', closeStart))
  assert.match(closeBlock, /window_close_requested frontend_ready=\{frontend_ready\} pending=\{pending\}/)
  assert.match(closeBlock, /arm_exit_watchdog\(&app_handle, "window_close"\)/)

  const trayStart = rust.indexOf('fn init_tray')
  const trayBlock = rust.slice(trayStart, rust.indexOf('#[cfg_attr(mobile', trayStart))
  assert.match(trayBlock, /tray_quit_requested frontend_ready=\{frontend_ready\} pending=\{pending\}/)
  assert.match(trayBlock, /arm_exit_watchdog\(app, "tray_quit"\)/)
  assert.match(trayBlock, /app\.emit\("lmm-tray-quit"/)
  assert.match(rust, /force_exit_before_frontend_ready source=\{source\}/)
  assert.match(rust, /force_exit_second_attempt source=\{source\}/)
  assert.match(rust, /watchdog_forced_exit source=\{source\} timeout_secs=4/)
  assert.match(rust, /fn desktop_log_writes_and_rotates_cleanly/)
  assert.match(rust, /fn rotating_log_writer_caps_runtime_output_and_rolls_cleanly/)
  assert.match(rust, /struct RotatingLogWriter/)
  assert.match(rust, /attach_rotating_process_logs\(&mut child, log_path, MAX_LOG_BYTES\)/)
  assert.match(rust, /fn exit_watchdog_forces_exit_before_frontend_ready_and_on_second_attempt/)
})

test('desktop shutdown checks are fast, zero-retry, and remote-backup safe', () => {
  const shutdown = read('src/services/desktopShutdown.ts')
  assert.match(shutdown, /const EXIT_CHECK_TIMEOUT_MS = 2500/)
  assert.match(shutdown, /const EXIT_BACKUP_CHECK_TIMEOUT_MS = 3000/)
  assert.match(shutdown, /bridge\.tasksPage\(1, 0, 'active', '', undefined, EXIT_CHECK_TIMEOUT_MS, 0\)/)
  assert.match(shutdown, /await pauseDesktopExitWatchdog\(\)\s*const confirmed = clientCapabilities\(\)\.isRemoteServer/)
  assert.match(shutdown, /if \(confirmed === false\) await cancelDesktopExitWatchdog\(\)/)

  const backup = shutdown.slice(shutdown.indexOf('export async function runAutoBackupIfDue'))
  assert.match(backup, /if \(clientCapabilities\(\)\.isRemoteServer\) return/)
  assert.match(backup, /bridge\.allSettings\(false, EXIT_BACKUP_CHECK_TIMEOUT_MS, 0\)/)
  assert.match(backup, /bridge\.dataSafetyOverview\(undefined, EXIT_BACKUP_CHECK_TIMEOUT_MS, 0\)/)
  assert.match(backup, /await pauseDesktopExitWatchdog\(\)\s*await bridge\.createBackup/)
})

test('desktop React mounts immediately and marks frontend readiness without blocking on IPC', () => {
  const main = read('src/main.tsx')
  assert.match(main, /function DesktopRuntimeBootstrap\(\)/)
  assert.match(main, /<DesktopRuntimeBootstrap \/>/)
  assert.match(main, /void import\('@\/services\/desktopWindow'\)\.then\(m => m\.markDesktopFrontendReady\(\)\)\.catch\(\(\) => undefined\)/)
  assert.match(main, /Promise\.race\(\[initializeClientRuntime\(\), timeout\]\)/)
  assert.match(main, /window\.setTimeout\(resolve, 4000\)/)
  assert.match(main, /if \(isWebClient\(\)\) \{\s*renderApp\(\)\s*void initializeClientRuntime\(\)/)
  assert.match(main, /renderApp\(<><AppConfirmDialogHost \/><DesktopRuntimeBootstrap \/><\/>\)/)
  assert.doesNotMatch(main, /initializeClientRuntime\(\)\.catch\(\(\) => undefined\)\.finally/)
  assert.doesNotMatch(main, /\.finally\(\(\) => \{\s*renderApp\(\)/)
})

test('window shell and settings prompt pause and cancel the watchdog safely', () => {
  const shell = read('src/layouts/AppShell.tsx')
  assert.match(shell, /const quittingRef=useRef\(false\)/)
  assert.match(shell, /if\(quittingRef\.current\)return/)
  assert.match(shell, /if\(closeBehavior\.current==='minimizeToTray'\)\{void hideDesktopWindow\(\)/)
  assert.match(shell, /void cancelDesktopExitWatchdog\(\)\s*quittingRef\.current=false/)

  const settings = read('src/pages/SettingsPage.tsx')
  assert.match(settings, /void pauseDesktopExitWatchdog\(\)\s*leaveIntentRef\.current = 'window'/)
  assert.match(settings, /void cancelDesktopExitWatchdog\(\)\s*allowWindowCloseRef\.current = false/)
  assert.match(settings, /const canExit = await confirmExitIfTasksRunning\(\)\s*if \(!canExit\) \{\s*void cancelDesktopExitWatchdog\(\)/)
})
