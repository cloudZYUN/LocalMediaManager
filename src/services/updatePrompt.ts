export interface UpdatePromptCandidate {
  status: string
  latestVersion?: string | null
}

export const DEFAULT_RELEASES_URL = 'https://github.com/xiaoxuan19911030-commits/LocalMediaManager/releases'
export const UPDATE_PROMPT_DISMISSED_STORAGE_KEY = 'lmm.updateNotice.dismissedVersion'
export const UPDATE_PROMPT_SNOOZED_STORAGE_KEY = 'lmm.updateNotice.snoozedVersion'

export function normalizeUpdateVersionKey(version?: string | null): string {
  return (version ?? '').trim().replace(/^[vV]+/, '').toLowerCase()
}

function readStorageValue(kind: 'local' | 'session', key: string): string | null {
  try {
    if (typeof window === 'undefined') return null
    const store = kind === 'local' ? window.localStorage : window.sessionStorage
    return store?.getItem(key) ?? null
  } catch {
    return null
  }
}

function writeStorageValue(kind: 'local' | 'session', key: string, value: string): void {
  try {
    if (typeof window === 'undefined') return
    const store = kind === 'local' ? window.localStorage : window.sessionStorage
    store?.setItem(key, value)
  } catch {
    // Ignore restricted browser storage environments.
  }
}

export function shouldShowUpdateDialog(
  result?: UpdatePromptCandidate,
  overrideState?: { dismissedVersion?: string | null; snoozedVersion?: string | null },
): boolean {
  if (!result || result.status !== 'update-available') return false
  const latestKey = normalizeUpdateVersionKey(result.latestVersion)
  if (!latestKey) return false
  const dismissedKey = normalizeUpdateVersionKey(
    overrideState !== undefined
      ? overrideState.dismissedVersion
      : readStorageValue('local', UPDATE_PROMPT_DISMISSED_STORAGE_KEY),
  )
  if (dismissedKey && dismissedKey === latestKey) return false
  const snoozedKey = normalizeUpdateVersionKey(
    overrideState !== undefined
      ? overrideState.snoozedVersion
      : readStorageValue('session', UPDATE_PROMPT_SNOOZED_STORAGE_KEY),
  )
  if (snoozedKey && snoozedKey === latestKey) return false
  return true
}

export function dismissUpdateDialogForVersion(version?: string | null): void {
  const key = normalizeUpdateVersionKey(version)
  if (!key) return
  writeStorageValue('local', UPDATE_PROMPT_DISMISSED_STORAGE_KEY, key)
  writeStorageValue('session', UPDATE_PROMPT_SNOOZED_STORAGE_KEY, key)
}

export function snoozeUpdateDialogForSession(version?: string | null): void {
  const key = normalizeUpdateVersionKey(version)
  if (!key) return
  writeStorageValue('session', UPDATE_PROMPT_SNOOZED_STORAGE_KEY, key)
}
