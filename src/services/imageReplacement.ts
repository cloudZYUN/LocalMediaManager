import { invoke } from '@tauri-apps/api/core'
import { bridge, currentClientRuntime } from '@/services/bridge'
import { invalidateActorAvatar, invalidateMovieImages } from '@/services/imageResources'
import { clearImageMemoryCacheForMovie } from '@/components/SmartImage'
import { isDesktopClient } from '@/services/clientPlatform'
import { selectFile } from '@/services/pathPicker'
import { pathBaseName } from '@/utils/format'

const mimeFor = (path: string) => path.toLowerCase().endsWith('.png') ? 'image/png'
  : path.toLowerCase().endsWith('.webp') ? 'image/webp'
    : path.toLowerCase().endsWith('.gif') ? 'image/gif' : 'image/jpeg'

export async function chooseAndReplaceMovieImage(movieId: number, type: string, accept = '.jpg,.jpeg,.png,.webp,.gif') {
  let path: string | null = null
  let result
  const selected = await selectFile('image', accept)
  if (!selected) return undefined
  if (selected.file) result = await bridge.uploadMovieImage(movieId, type, selected.file, selected.file.name)
  path = selected.path ?? null
  const selectedPath = path
  if (isDesktopClient() && currentClientRuntime()?.serverMode === 'Remote') {
    if (!selectedPath) return undefined
    const raw = await invoke<ArrayBuffer | number[]>('read_image_file', { path: selectedPath })
    const bytes = raw instanceof ArrayBuffer ? new Uint8Array(raw) : new Uint8Array(raw)
    const fileName = pathBaseName(selectedPath, `image-${Date.now()}.jpg`)
    result = await bridge.uploadMovieImage(movieId, type, new Blob([bytes], { type: mimeFor(selectedPath) }), fileName)
  } else if (isDesktopClient()) {
    if (!selectedPath) return undefined
    result = await bridge.replaceMovieImage(movieId, type, selectedPath)
  }
  invalidateMovieImages(movieId)
  clearImageMemoryCacheForMovie(movieId)
  return result
}

export interface ActorAvatarCropPayload {
  x: number
  y: number
  width: number
  height: number
}

export interface PendingActorAvatarSelection {
  previewUrl: string
  fileName: string
  mode: 'upload' | 'replace'
  file?: Blob
  path?: string
}

export async function pickActorAvatarForCrop(): Promise<PendingActorAvatarSelection | undefined> {
  const selected = await selectFile('image', '.jpg,.jpeg,.png,.webp,.gif')
  if (!selected) return undefined
  if (selected.file) {
    return {
      mode: 'upload',
      file: selected.file,
      fileName: selected.file.name,
      previewUrl: URL.createObjectURL(selected.file),
    }
  }
  const selectedPath = selected.path ?? null
  if (!selectedPath || !isDesktopClient()) return undefined
  const raw = await invoke<ArrayBuffer | number[]>('read_image_file', { path: selectedPath })
  const bytes = raw instanceof ArrayBuffer ? new Uint8Array(raw) : new Uint8Array(raw)
  const blob = new Blob([bytes], { type: mimeFor(selectedPath) })
  const fileName = pathBaseName(selectedPath, `avatar-${Date.now()}.jpg`)
  const previewUrl = URL.createObjectURL(blob)
  if (currentClientRuntime()?.serverMode === 'Remote') {
    return { mode: 'upload', file: blob, fileName, previewUrl }
  }
  return { mode: 'replace', path: selectedPath, fileName, previewUrl }
}

export async function commitActorAvatarSelection(
  actorId: number,
  selection: PendingActorAvatarSelection,
  crop?: ActorAvatarCropPayload,
) {
  let result
  if (selection.mode === 'upload' && selection.file) {
    result = await bridge.uploadActorAvatar(actorId, selection.file, selection.fileName, crop)
  } else if (selection.mode === 'replace' && selection.path) {
    result = await bridge.replaceActorAvatar(actorId, selection.path, crop)
  }
  if (result) invalidateActorAvatar(actorId)
  return result
}

export async function chooseAndReplaceActorAvatar(actorId: number, crop?: ActorAvatarCropPayload) {
  const picked = await pickActorAvatarForCrop()
  if (!picked) return undefined
  try {
    return await commitActorAvatarSelection(actorId, picked, crop)
  } finally {
    URL.revokeObjectURL(picked.previewUrl)
  }
}
