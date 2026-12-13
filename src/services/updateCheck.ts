import { bridge } from '@/services/bridge'
import { clientCapabilities } from '@/services/clientPlatform'
import { desktopPlatform } from '@/services/desktopPlatform'
import type { UpdateCheckResult } from '@/types/settings'
import { buildFeedbackUrl, type FeedbackTemplateKind } from '@/utils/feedbackLinks'
export {
  DEFAULT_RELEASES_URL,
  UPDATE_PROMPT_DISMISSED_STORAGE_KEY,
  UPDATE_PROMPT_SNOOZED_STORAGE_KEY,
  dismissUpdateDialogForVersion,
  normalizeUpdateVersionKey,
  shouldShowUpdateDialog,
  snoozeUpdateDialogForSession,
} from '@/services/updatePrompt'

export const LMM_UPDATE_CHECK_EVENT = 'lmm:update-check-result'

let cachedUpdateResult: UpdateCheckResult | undefined
let startupCheckPromise: Promise<UpdateCheckResult | undefined> | undefined

export function getCachedUpdateCheckResult(): UpdateCheckResult | undefined {
  return cachedUpdateResult
}

export function publishUpdateCheckResult(result: UpdateCheckResult): UpdateCheckResult {
  cachedUpdateResult = result
  if (typeof window !== 'undefined' && typeof window.dispatchEvent === 'function') {
    window.dispatchEvent(new CustomEvent(LMM_UPDATE_CHECK_EVENT, { detail: result }))
  }
  return result
}

export function runStartupUpdateCheckOnce(): Promise<UpdateCheckResult | undefined> {
  if (startupCheckPromise) return startupCheckPromise
  startupCheckPromise = bridge.checkUpdates()
    .then(result => publishUpdateCheckResult(result))
    .catch(() => undefined)
  return startupCheckPromise
}

export function openExternalUrl(url: string): void {
  if (clientCapabilities().isDesktop) {
    void desktopPlatform.openUrl(url).catch(() => {
      window.open(url, '_blank', 'noopener,noreferrer')
    })
    return
  }
  window.open(url, '_blank', 'noopener,noreferrer')
}

export function openFeedbackPage(options?: {
  template?: FeedbackTemplateKind
  version?: string
  fnosManaged?: boolean
  isMobile?: boolean
}): void {
  const caps = clientCapabilities()
  openExternalUrl(buildFeedbackUrl({
    ...options,
    isDesktop: caps.isDesktop,
    isRemoteServer: caps.isRemoteServer,
  }))
}
