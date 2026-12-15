export interface BuildInfo {
  version: string
  devTag?: string
  commit: string
  revision: string
  buildTime: string
}

const rawDevTag = (import.meta.env.VITE_LMM_DEV_TAG || '').trim()

export const buildInfo: BuildInfo = {
  version: import.meta.env.VITE_LMM_VERSION || 'unknown',
  devTag: rawDevTag || undefined,
  commit: import.meta.env.VITE_LMM_COMMIT || 'unknown',
  revision: import.meta.env.VITE_LMM_REVISION || import.meta.env.VITE_LMM_COMMIT || 'unknown',
  buildTime: import.meta.env.VITE_LMM_BUILD_TIME || 'unknown',
}

