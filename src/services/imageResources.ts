import { bridge, serverOrigin } from '@/services/bridge'
import { normalizeWebAssetUrl } from '@/services/clientPlatform'
import { createOneShotRetry, ImageTicketUrlCache } from '@/services/imageTicketCache'
import { useCallback, useEffect, useRef, useState } from 'react'

export type ImageResourceType = 'movie' | 'asset' | 'actor'
export interface ImageResource { type: ImageResourceType; id: number; path: string }

const cache = new ImageTicketUrlCache(15_000, 1000)
const inflight = new Map<string, Promise<string>>()
const inflightPrefetch = new Map<string, Promise<void>>()
const prefetchedTickets = new Map<string, { token: string; expiresAt: number }>()
const noImageActors = new Map<string, number>()
const missingActorRetryMs = 30_000
const maxPrefetchedTickets = 1000

export function clearImageTicketCaches() {
  cache.clear()
  prefetchedTickets.clear()
  inflight.clear()
  inflightPrefetch.clear()
}

function setPrefetchedTicket(key: string, value: { token: string; expiresAt: number }) {
  prefetchedTickets.delete(key)
  prefetchedTickets.set(key, value)
  while (prefetchedTickets.size > maxPrefetchedTickets) {
    const oldest = prefetchedTickets.keys().next().value
    if (oldest === undefined) break
    prefetchedTickets.delete(oldest)
  }
}

function ticketlessPath(path: string) {
  return path.replace(/([?&])ticket=[^&]*&?/i, '$1').replace(/[?&]$/, '')
}

function resourceCacheKey(resource: ImageResource) {
  return `${serverOrigin()}:${resource.type}:${resource.id}:${ticketlessPath(resource.path)}`
}

function ticketUrl(resource: ImageResource, token: string) {
  const path = ticketlessPath(resource.path)
  const separator = path.includes('?') ? '&' : '?'
  return `${path.startsWith('http') ? '' : serverOrigin()}${path}${separator}ticket=${encodeURIComponent(token)}`
}

function ticketPrefetchKey(type: ImageResourceType, id: number) {
  return `${serverOrigin()}:${type}:${id}`
}

function actorNoImageKey(id: number) {
  return `${serverOrigin()}:actor:${id}`
}

function chunkIds(ids: number[], size = 96): number[][] {
  const unique = [...new Set(ids.filter(id => Number.isInteger(id) && id > 0))]
  const chunks: number[][] = []
  for (let i = 0; i < unique.length; i += size) chunks.push(unique.slice(i, i + size))
  return chunks
}

type TicketPrefetchFetcher = (ids: number[]) => Promise<Record<string, { token?: string; expiresAt?: string; hasImage?: boolean }>>

async function prefetchImageTicketsChunk(type: ImageResourceType, ids: number[], fetcher: TicketPrefetchFetcher) {
  const now = Date.now()
  const missing = ids.filter(id => {
    const key = ticketPrefetchKey(type, id)
    const existing = prefetchedTickets.get(key)
    if (existing && existing.expiresAt > now + 15_000) return false
    if (existing) prefetchedTickets.delete(key)
    if (type === 'actor') {
      const retryAt = noImageActors.get(actorNoImageKey(id))
      if (retryAt && retryAt > now) return false
    }
    return !inflightPrefetch.has(key)
  })
  if (missing.length === 0) return
  const batchPromise = (async () => {
    try {
      const values = await fetcher(missing)
      for (const id of missing) {
        const ticket = values[String(id)]
        if (type === 'actor' && ticket?.hasImage === false) {
          noImageActors.set(actorNoImageKey(id), Date.now() + missingActorRetryMs)
          continue
        }
        if (!ticket?.token || !ticket.expiresAt) continue
        setPrefetchedTicket(ticketPrefetchKey(type, id), { token: ticket.token, expiresAt: Date.parse(ticket.expiresAt) })
      }
    } catch {
      // Individual resolution remains the fallback when the batch prefetch fails.
    }
  })()
  for (const id of missing) inflightPrefetch.set(ticketPrefetchKey(type, id), batchPromise)
  try { await batchPromise } finally {
    for (const id of missing) {
      const key = ticketPrefetchKey(type, id)
      if (inflightPrefetch.get(key) === batchPromise) inflightPrefetch.delete(key)
    }
  }
}

export async function prefetchMovieImageTickets(ids: number[]) {
  await Promise.all(chunkIds(ids).map(chunk => prefetchImageTicketsChunk('movie', chunk, (batch) => bridge.movieImageTickets(batch))))
}

export async function prefetchActorImageTickets(ids: number[]) {
  await Promise.all(chunkIds(ids).map(chunk => prefetchImageTicketsChunk('actor', chunk, (batch) => bridge.actorImageTickets(batch))))
}

export async function prefetchAssetImageTickets(ids: number[]) {
  await Promise.all(chunkIds(ids).map(chunk => prefetchImageTicketsChunk('asset', chunk, (batch) => bridge.assetImageTickets(batch))))
}

const movieThumbnailRevisions = new Map<number, number>()
const actorAvatarRevisions = new Map<number, number>()

export function movieThumbnailUrl(movieId: number) {
  const rev = movieThumbnailRevisions.get(movieId) ?? 0
  return `${serverOrigin()}/api/images/${movieId}/primary?variant=thumbnail${rev > 0 ? `&rv=${rev}` : ''}`
}

export function mediaFileFrameUrl(movieId: number, fileId?: number | null, t?: number | null, size: 'sm' | 'lg' = 'sm') {
  const params = new URLSearchParams()
  if (fileId && fileId > 0) params.set('fileId', String(fileId))
  if (typeof t === 'number' && Number.isFinite(t) && t >= 0) params.set('t', String(Math.round(t * 10) / 10))
  if (size !== 'sm') params.set('size', size)
  const qs = params.toString()
  return `${serverOrigin()}/api/images/${movieId}/frame${qs ? `?${qs}` : ''}`
}

export function actorAvatarUrl(actorId: number) {
  const rev = actorAvatarRevisions.get(actorId) ?? 0
  return `${serverOrigin()}/api/actors/${actorId}/image?variant=thumbnail${rev > 0 ? `&rv=${rev}` : ''}`
}

export function peekResolvedImageResource(src?: string): string | undefined {
  const normalized = normalizeWebAssetUrl(src)
  if (!normalized) return undefined
  const resource = imageResourceFromUrl(normalized)
  if (!resource) return normalized
  const key = resourceCacheKey(resource)
  const cached = cache.get(key)
  if (cached) return cached
  const prefetched = prefetchedTickets.get(ticketPrefetchKey(resource.type, resource.id))
  if (prefetched && prefetched.expiresAt > Date.now() + 5_000) {
    const url = ticketUrl(resource, prefetched.token)
    cache.set(key, { url, expiresAt: prefetched.expiresAt })
    return url
  }
  return undefined
}

export function imageResourceFromUrl(src?: string): ImageResource | undefined {
  src = normalizeWebAssetUrl(src)
  if (!src) return undefined
  let url: URL
  try { url = new URL(src, serverOrigin()) } catch { return undefined }
  const basePath = new URL(serverOrigin(), typeof window === 'undefined' ? 'http://localhost' : window.location.origin).pathname.replace(/\/$/, '')
  const resourcePath = basePath && url.pathname.startsWith(`${basePath}/`) ? url.pathname.slice(basePath.length) : url.pathname
  const patterns: Array<[RegExp, ImageResourceType]> = [
    [/^\/api\/images\/(\d+)\/primary$/, 'movie'],
    [/^\/api\/images\/(\d+)\/frame$/, 'movie'],
    [/^\/api\/image-assets\/(\d+)\/content$/, 'asset'],
    [/^\/api\/actors\/(\d+)\/image$/, 'actor'],
  ]
  for (const [pattern, type] of patterns) {
    const match = resourcePath.match(pattern)
    if (match) return { type, id: Number(match[1]), path: `${resourcePath}${url.search}` }
  }
  return undefined
}

export async function resolveImageResource(resource: ImageResource, force = false) {
  const key = resourceCacheKey(resource)
  if (resource.type === 'actor' && !force) {
    const noImageKey = actorNoImageKey(resource.id)
    const retryAt = noImageActors.get(noImageKey)
    if (retryAt && retryAt > Date.now()) throw new Error('演员没有图片。')
    if (retryAt) noImageActors.delete(noImageKey)
  }
  const cached = cache.get(key)
  if (!force && cached) return cached
  const prefetchKey = ticketPrefetchKey(resource.type, resource.id)
  const consumePrefetched = () => {
    const prefetched = prefetchedTickets.get(prefetchKey)
    if (!prefetched) return undefined
    if (prefetched.expiresAt > Date.now() + 5_000) {
      const url = ticketUrl(resource, prefetched.token)
      cache.set(key, { url, expiresAt: prefetched.expiresAt })
      return url
    }
    prefetchedTickets.delete(prefetchKey)
    return undefined
  }
  if (!force) {
    const ready = consumePrefetched()
    if (ready) return ready
  }
  const active = !force ? inflight.get(key) : undefined
  if (active) return active
  const request = (async () => {
    if (!force) {
      const pendingBatch = inflightPrefetch.get(prefetchKey)
      if (pendingBatch) {
        await pendingBatch
        const batchReady = consumePrefetched()
        if (batchReady) return batchReady
      }
    }
    const ticket = await bridge.imageTicket(resource.type, resource.id)
    if (resource.type === 'actor' && ticket.hasImage === false) {
      noImageActors.set(actorNoImageKey(resource.id), Date.now() + missingActorRetryMs)
      throw new Error('演员没有图片。')
    }
    if (!ticket.token || !ticket.expiresAt) throw new Error('图片凭证缺失。')
    const path = ticketlessPath(resource.path)
    const separator = path.includes('?') ? '&' : '?'
    const url = `${path.startsWith('http') ? '' : serverOrigin()}${path}${separator}ticket=${encodeURIComponent(ticket.token)}`
    cache.set(key, { url, expiresAt: Date.parse(ticket.expiresAt) })
    return url
  })()
  inflight.set(key, request)
  try { return await request } finally { if (inflight.get(key) === request) inflight.delete(key) }
}

export function invalidateImageResource(resource: ImageResource) {
  const key = resourceCacheKey(resource)
  cache.delete(key)
  prefetchedTickets.delete(ticketPrefetchKey(resource.type, resource.id))
  if (resource.type === 'actor') {
    noImageActors.delete(actorNoImageKey(resource.id))
    cache.deleteMatching?.(`:actor:${resource.id}:`)
  }
}
export function invalidateActorAvatar(actorId: number) {
  actorAvatarRevisions.set(actorId, (actorAvatarRevisions.get(actorId) ?? 0) + 1)
  noImageActors.delete(actorNoImageKey(actorId))
  prefetchedTickets.delete(ticketPrefetchKey('actor', actorId))
  cache.deleteMatching?.(`:actor:${actorId}:`)
}
export function invalidateMovieImages(movieId: number) {
  movieThumbnailRevisions.set(movieId, (movieThumbnailRevisions.get(movieId) ?? 0) + 1)
  prefetchedTickets.delete(ticketPrefetchKey('movie', movieId))
  const marker = `:movie:${movieId}:`
  cache.deleteMatching?.(marker)
}
function clearImageResourceCache() { cache.clear(); prefetchedTickets.clear(); noImageActors.clear(); movieThumbnailRevisions.clear(); actorAvatarRevisions.clear() }

if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
  window.addEventListener('lmm:runtime-changed', clearImageResourceCache)
}

export function useResolvedImageResource(src?: string) {
  src = normalizeWebAssetUrl(src)
  const [url, setUrl] = useState<string | undefined>(() => peekResolvedImageResource(src))
  const retry = useRef(createOneShotRetry())
  useEffect(() => {
    let active = true
    retry.current = createOneShotRetry()
    const resource = imageResourceFromUrl(src)
    if (!resource) { setUrl(src); return () => { active = false } }
    const immediate = peekResolvedImageResource(src)
    if (immediate) { setUrl(immediate); return () => { active = false } }
    resolveImageResource(resource).then(value => { if (active) setUrl(value) }).catch(() => { if (active) setUrl(undefined) })
    return () => { active = false }
  }, [src])
  const retryOnce = useCallback(async () => {
    const resource = imageResourceFromUrl(src)
    if (!resource) return false
    try { return await retry.current.run(async () => {
      invalidateImageResource(resource)
      setUrl(await resolveImageResource(resource, true))
    }) } catch { setUrl(undefined); return false }
  }, [src])
  return { url, retryOnce }
}

