import { bridge } from '@/services/bridge'
import { clearAccessToken, setAccessToken } from '@/services/accessTokenStore'
import { clearImageTicketCaches } from '@/services/imageResources'
import type { AccessLockResult, AccessLockStatus } from '@/types/accessLock'

export type { AccessLockResult, AccessLockStatus }

export const accessLock = {
  status: () => bridge.accessLockStatus(),
  unlock: async (password: string, remember: boolean) => {
    const result = await bridge.accessLockUnlock(password, remember)
    if (result.success) {
      setAccessToken(result.accessToken, remember)
      clearImageTicketCaches()
    }
    return result
  },
  reset: async (securityAnswer: string, newPassword: string, confirmPassword: string) => {
    const result = await bridge.accessLockReset(securityAnswer, newPassword, confirmPassword)
    if (result.success) {
      setAccessToken(result.accessToken, false)
      clearImageTicketCaches()
    }
    return result
  },
  configure: async (password: string, confirmPassword: string, securityQuestion: string, securityAnswer: string, currentPassword?: string) => {
    const result = await bridge.accessLockConfigure(password, confirmPassword, securityQuestion, securityAnswer, currentPassword)
    if (result.success) {
      clearAccessToken()
      clearImageTicketCaches()
    }
    return result
  },
  disable: async (currentPassword?: string) => {
    const result = await bridge.accessLockDisable(currentPassword)
    if (result.success) {
      clearAccessToken()
      clearImageTicketCaches()
    }
    return result
  },
  lock: async () => {
    const result = await bridge.accessLockLock()
    clearAccessToken()
    clearImageTicketCaches()
    return result
  },
}

export const ACCESS_LOCK_CHANGED_EVENT = 'lmm:access-lock-changed'
