import { isWebClient } from '@/services/clientPlatform'

const SESSION_KEY = 'lmm.accessToken.session'
const REMEMBER_KEY = 'lmm.accessToken.remember'

function safeRead(storage: Storage | undefined, key: string) {
  try { return storage?.getItem(key) || '' } catch { return '' }
}
function safeWrite(storage: Storage | undefined, key: string, value: string) {
  try { if (value) storage?.setItem(key, value); else storage?.removeItem(key) } catch { }
}

/**
 * Same-origin Web/fnOS relies on the server-issued HttpOnly cookie (lmm_access_unlock),
 * keeping tokens out of Web Storage and URLs (DEC-027).
 * Cross-origin Desktop (tauri.localhost -> local Bridge / Remote Edge) carries
 * the unlock token via the X-LMM-Access-Token request header on fetch() calls,
 * while <img>/<video>/<track> elements use short-lived resource tickets (?ticket=).
 */
export function currentAccessToken(): string {
  if (typeof window === 'undefined' || isWebClient()) return ''
  return safeRead(window.sessionStorage, SESSION_KEY) || safeRead(window.localStorage, REMEMBER_KEY)
}

export function setAccessToken(token: string | null | undefined, remember = false) {
  if (typeof window === 'undefined' || isWebClient() || !token) return
  if (remember) {
    safeWrite(window.localStorage, REMEMBER_KEY, token)
    safeWrite(window.sessionStorage, SESSION_KEY, '')
  } else {
    safeWrite(window.sessionStorage, SESSION_KEY, token)
    safeWrite(window.localStorage, REMEMBER_KEY, '')
  }
}

export function clearAccessToken() {
  if (typeof window === 'undefined') return
  safeWrite(window.sessionStorage, SESSION_KEY, '')
  safeWrite(window.localStorage, REMEMBER_KEY, '')
}
