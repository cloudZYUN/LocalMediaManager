export interface RemoteConnection {
  id: number
  name: string
  protocol: 'openlist' | 'webdav' | 'OpenList' | 'WebDav' | string
  baseUrl: string
  username: string
  rootPath: string
  enabled: boolean
  hasCredential: boolean
  tokenReady: boolean
  lastTestStatus: string
  lastTestError: string
  lastTestAt?: string | null
  createdAt: string
  updatedAt: string
}

export type NormalizedRemoteProtocol = 'openlist' | 'webdav'
export function normalizeRemoteProtocol(protocol?: string | null): NormalizedRemoteProtocol {
  return (protocol ?? '').trim().toLowerCase() === 'webdav' ? 'webdav' : 'openlist'
}
export function remoteProtocolLabel(protocol?: string | null): string {
  return normalizeRemoteProtocol(protocol) === 'webdav' ? 'WebDAV' : 'OpenList'
}

export interface RemoteConnectionCommand {
  name: string
  protocol: string
  baseUrl: string
  username?: string
  password?: string | null
  token?: string | null
  rootPath?: string
  enabled?: boolean
  networkPolicy?: 'direct' | 'proxy'
  connectionId?: number
}

export interface RemoteConnectionTestResult {
  success: boolean
  message: string
  elapsedMilliseconds: number
}

export interface RemoteDirectoryEntry {
  name: string
  path: string
  isDirectory: boolean
  size: number
  modifiedAt?: string | null
}

export interface RemoteDirectoryPage {
  path: string
  entries: RemoteDirectoryEntry[]
  total: number
  page: number
  pageSize: number
  fromCache: boolean
}
