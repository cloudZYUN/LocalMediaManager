import ArrowBackRoundedIcon from '@mui/icons-material/ArrowBackRounded'
import CheckRoundedIcon from '@mui/icons-material/CheckRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import { Alert, Box, Button, CircularProgress, Slider, Stack, Typography } from '@mui/material'
import { alpha } from '@mui/material/styles'
import { useEffect, useMemo, useRef, useState, type CSSProperties, type PointerEvent as ReactPointerEvent } from 'react'
import { normalizeWebAssetUrl } from '@/services/clientPlatform'
import { imageResourceFromUrl, resolveImageResource } from '@/services/imageResources'

export interface NormalizedCropRect {
  x: number
  y: number
  width: number
  height: number
}

export interface ActorAvatarCropperProps {
  imageUrl: string
  title?: string
  busy?: boolean
  onBack: () => void
  onConfirm: (crop: NormalizedCropRect) => void | Promise<void>
}

const CROP_ASPECT = 4 / 5 // width / height = 0.8 (4:5 portrait actor card)
const MIN_SCALE = 0.25
const MAX_SCALE = 1
const DEFAULT_SCALE = 0.8
const MAX_PREVIEW_HEIGHT = 380
const PREVIEW_CARD_WIDTH = 128
const PREVIEW_CARD_HEIGHT = 160

const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value))

interface DragState {
  pointerId: number
  startX: number
  startY: number
  centerX: number
  centerY: number
  width: number
  height: number
}

export function ActorAvatarCropper({ imageUrl, title, busy, onBack, onConfirm }: ActorAvatarCropperProps) {
  const stageRef = useRef<HTMLDivElement | null>(null)
  const imageBoxRef = useRef<HTMLDivElement | null>(null)
  const imageRef = useRef<HTMLImageElement | null>(null)
  const dragRef = useRef<DragState | null>(null)
  const [natural, setNatural] = useState({ width: 0, height: 0 })
  const [boxScale, setBoxScale] = useState(DEFAULT_SCALE)
  const [center, setCenter] = useState({ x: 0.5, y: 0.5 })
  const [loaded, setLoaded] = useState(false)
  const [imageError, setImageError] = useState('')
  const [reloadTick, setReloadTick] = useState(0)
  const [resolvedUrl, setResolvedUrl] = useState('')
  const [fallbackUsed, setFallbackUsed] = useState(false)

  const preferredSourceUrl = useMemo(() => {
    const trimmed = (imageUrl || '').trim()
    if (!trimmed) return ''
    if (!fallbackUsed && /\/api\/images\/\d+\/thumbnail(\?|$)/i.test(trimmed)) {
      return trimmed.replace(/\/thumbnail(\?|$)/i, '/original$1')
    }
    return trimmed
  }, [fallbackUsed, imageUrl])

  useEffect(() => {
    setFallbackUsed(false)
  }, [imageUrl])

  useEffect(() => {
    let active = true
    setLoaded(false)
    setImageError('')
    setNatural({ width: 0, height: 0 })
    setBoxScale(DEFAULT_SCALE)
    setCenter({ x: 0.5, y: 0.5 })
    if (!preferredSourceUrl) {
      setResolvedUrl('')
      setImageError('所选作品暂无可用源图。')
      return () => { active = false }
    }
    if (preferredSourceUrl.startsWith('blob:') || preferredSourceUrl.startsWith('data:')) {
      setResolvedUrl(preferredSourceUrl)
      return () => { active = false }
    }
    const normalized = normalizeWebAssetUrl(preferredSourceUrl)
    if (!normalized) {
      setResolvedUrl('')
      setImageError('所选作品暂无可用源图。')
      return () => { active = false }
    }
    const resource = imageResourceFromUrl(normalized)
    if (!resource) {
      setResolvedUrl(normalized)
      return () => { active = false }
    }
    void resolveImageResource(resource)
      .then(url => { if (active) setResolvedUrl(url) })
      .catch(() => { if (active) setResolvedUrl(normalized) })
    return () => { active = false }
  }, [preferredSourceUrl, reloadTick])

  const applyNaturalSize = () => {
    const image = imageRef.current
    if (!image) return
    const width = image.naturalWidth
    const height = image.naturalHeight
    if (!width || !height) return
    setNatural({ width, height })
    setLoaded(true)
    setBoxScale(DEFAULT_SCALE)
    setCenter({ x: 0.5, y: 0.5 })
  }

  useEffect(() => {
    const image = imageRef.current
    if (resolvedUrl && image?.complete && image.naturalWidth > 0 && image.naturalHeight > 0) applyNaturalSize()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [resolvedUrl])

  const crop = useMemo<NormalizedCropRect>(() => {
    if (!natural.width || !natural.height) return { x: 0.18, y: 0.1, width: 0.64, height: 0.8 }
    const maxCropPixelWidth = Math.min(natural.width, natural.height * CROP_ASPECT)
    const maxCropPixelHeight = maxCropPixelWidth / CROP_ASPECT
    const width = (boxScale * maxCropPixelWidth) / natural.width
    const height = (boxScale * maxCropPixelHeight) / natural.height
    const maxX = Math.max(0, 1 - width)
    const maxY = Math.max(0, 1 - height)
    return {
      x: clamp(center.x - width / 2, 0, maxX),
      y: clamp(center.y - height / 2, 0, maxY),
      width,
      height,
    }
  }, [boxScale, center, natural])

  useEffect(() => {
    if (!natural.width || !natural.height) return
    const maxCropPixelWidth = Math.min(natural.width, natural.height * CROP_ASPECT)
    const maxCropPixelHeight = maxCropPixelWidth / CROP_ASPECT
    const halfWidth = ((boxScale * maxCropPixelWidth) / natural.width) / 2
    const halfHeight = ((boxScale * maxCropPixelHeight) / natural.height) / 2
    setCenter(current => {
      const x = clamp(current.x, halfWidth, 1 - halfWidth)
      const y = clamp(current.y, halfHeight, 1 - halfHeight)
      return x === current.x && y === current.y ? current : { x, y }
    })
  }, [boxScale, natural])

  useEffect(() => {
    const stage = stageRef.current
    if (!stage) return
    const onWheel = (event: WheelEvent) => {
      if (!loaded) return
      event.preventDefault()
      setBoxScale(current => clamp(Number((current + (event.deltaY > 0 ? -0.04 : 0.04)).toFixed(2)), MIN_SCALE, MAX_SCALE))
    }
    stage.addEventListener('wheel', onWheel, { passive: false })
    return () => stage.removeEventListener('wheel', onWheel)
  }, [loaded])

  const beginDrag = (event: ReactPointerEvent<HTMLDivElement>) => {
    if (!loaded || busy) return
    const rect = imageBoxRef.current?.getBoundingClientRect()
    if (!rect || !rect.width || !rect.height) return
    event.preventDefault()
    const pointerX = clamp((event.clientX - rect.left) / rect.width, 0, 1)
    const pointerY = clamp((event.clientY - rect.top) / rect.height, 0, 1)
    const inside = pointerX >= crop.x && pointerX <= crop.x + crop.width && pointerY >= crop.y && pointerY <= crop.y + crop.height
    const nextCenter = inside
      ? { x: crop.x + crop.width / 2, y: crop.y + crop.height / 2 }
      : { x: clamp(pointerX, crop.width / 2, 1 - crop.width / 2), y: clamp(pointerY, crop.height / 2, 1 - crop.height / 2) }
    if (!inside) setCenter(nextCenter)
    dragRef.current = {
      pointerId: event.pointerId,
      startX: event.clientX,
      startY: event.clientY,
      centerX: nextCenter.x,
      centerY: nextCenter.y,
      width: rect.width,
      height: rect.height,
    }
    event.currentTarget.setPointerCapture(event.pointerId)
  }

  const moveDrag = (event: ReactPointerEvent<HTMLDivElement>) => {
    const drag = dragRef.current
    if (!drag || drag.pointerId !== event.pointerId) return
    const deltaX = (event.clientX - drag.startX) / drag.width
    const deltaY = (event.clientY - drag.startY) / drag.height
    setCenter({
      x: clamp(drag.centerX + deltaX, crop.width / 2, 1 - crop.width / 2),
      y: clamp(drag.centerY + deltaY, crop.height / 2, 1 - crop.height / 2),
    })
  }

  const endDrag = (event: ReactPointerEvent<HTMLDivElement>) => {
    if (dragRef.current?.pointerId !== event.pointerId) return
    dragRef.current = null
    if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId)
  }

  const resetBox = () => {
    setBoxScale(DEFAULT_SCALE)
    setCenter({ x: 0.5, y: 0.5 })
  }

  const previewBackground = (frameWidth: number, frameHeight: number): CSSProperties => {
    if (!loaded || !natural.width || !natural.height) return {}
    const cropPixelWidth = crop.width * natural.width
    const cropPixelHeight = crop.height * natural.height
    if (!cropPixelWidth || !cropPixelHeight) return {}
    const scale = Math.max(frameWidth / cropPixelWidth, frameHeight / cropPixelHeight)
    return {
      backgroundImage: resolvedUrl ? `url(${JSON.stringify(resolvedUrl)})` : undefined,
      backgroundSize: `${natural.width * scale}px ${natural.height * scale}px`,
      backgroundPosition: `${-(crop.x * natural.width * scale) - (cropPixelWidth * scale - frameWidth) / 2}px ${-(crop.y * natural.height * scale) - (cropPixelHeight * scale - frameHeight) / 2}px`,
      backgroundRepeat: 'no-repeat',
    }
  }

  const maskSx = {
    position: 'absolute' as const,
    bgcolor: 'common.black',
    opacity: 0.56,
    pointerEvents: 'none' as const,
  }

  return <Stack spacing={1.5}>
    {title && <Typography variant="subtitle2" sx={{ fontWeight: 800 }}>{title}</Typography>}
    <Box sx={{ display: 'flex', flexDirection: { xs: 'column', md: 'row' }, gap: 1.75, alignItems: 'stretch' }}>
      <Box sx={{ flex: '1 1 auto', minWidth: 0 }}>
        <Box
          ref={stageRef}
          sx={{
            minHeight: 220,
            maxHeight: MAX_PREVIEW_HEIGHT,
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            p: 1.25,
            borderRadius: 2,
            bgcolor: 'grey.900',
            overflow: 'hidden',
            userSelect: 'none',
            touchAction: 'none',
          }}
        >
          <Box
            ref={imageBoxRef}
            onPointerDown={beginDrag}
            onPointerMove={moveDrag}
            onPointerUp={endDrag}
            onPointerCancel={endDrag}
            sx={{
              position: 'relative',
              display: 'inline-block',
              lineHeight: 0,
              maxWidth: '100%',
              cursor: loaded ? 'grab' : 'default',
              touchAction: 'none',
              userSelect: 'none',
              '&:active': { cursor: loaded ? 'grabbing' : 'default' },
            }}
          >
            {!loaded && !imageError && (
              <Stack spacing={1} sx={{ alignItems: 'center', justifyContent: 'center', py: 5, color: 'grey.300' }}>
                <CircularProgress size={26} color="inherit"/>
                <Typography variant="caption" color="inherit">
                  {imageUrl.startsWith('blob:') ? '正在加载本地图片…' : '正在加载封面源图…'}
                </Typography>
              </Stack>
            )}
            {imageError && (
              <Alert
                severity="error"
                sx={{ m: 1 }}
                action={<Button size="small" color="inherit" onClick={() => setReloadTick(v => v + 1)}>重试</Button>}
              >
                {imageError}
              </Alert>
            )}
            <Box
              component="img"
              ref={imageRef}
              src={resolvedUrl || undefined}
              alt={title || '头像裁切源图'}
              draggable={false}
              onLoad={() => { setImageError(''); applyNaturalSize() }}
              onError={() => {
                if (!fallbackUsed && preferredSourceUrl !== imageUrl) setFallbackUsed(true)
                else setImageError(imageUrl.startsWith('blob:')
                  ? '本地图片预览加载失败，请重试或重新选择其他图片。'
                  : '封面源图加载失败，请重试或选择其他作品。')
              }}
              sx={{
                display: imageError ? 'none' : 'block',
                maxWidth: '100%',
                maxHeight: MAX_PREVIEW_HEIGHT - 26,
                width: 'auto',
                height: 'auto',
                pointerEvents: 'none',
                userSelect: 'none',
              }}
            />
            {loaded && <>
              <Box sx={{ ...maskSx, left: 0, top: 0, width: '100%', height: `${crop.y * 100}%` }}/>
              <Box sx={{ ...maskSx, left: 0, top: `${(crop.y + crop.height) * 100}%`, width: '100%', bottom: 0 }}/>
              <Box sx={{ ...maskSx, left: 0, top: `${crop.y * 100}%`, width: `${crop.x * 100}%`, height: `${crop.height * 100}%` }}/>
              <Box sx={{ ...maskSx, left: `${(crop.x + crop.width) * 100}%`, top: `${crop.y * 100}%`, right: 0, height: `${crop.height * 100}%` }}/>
              <Box
                sx={{
                  position: 'absolute',
                  left: `${crop.x * 100}%`,
                  top: `${crop.y * 100}%`,
                  width: `${crop.width * 100}%`,
                  height: `${crop.height * 100}%`,
                  border: '2px solid',
                  borderColor: 'common.white',
                  boxShadow: theme => `0 0 0 1px ${alpha(theme.palette.common.black, 0.55)}`,
                  pointerEvents: 'none',
                }}
              />
            </>}
          </Box>
        </Box>
        <Stack direction="row" spacing={1.25} sx={{ alignItems: 'center', mt: 1 }}>
          <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700, flexShrink: 0 }}>选框大小</Typography>
          <Slider
            size="small"
            min={MIN_SCALE * 100}
            max={MAX_SCALE * 100}
            step={1}
            value={Math.round(boxScale * 100)}
            onChange={(_, value) => setBoxScale((Array.isArray(value) ? value[0] : value) / 100)}
            disabled={!loaded || busy}
            aria-label="调整头像选框大小"
          />
          <Typography variant="caption" color="text.secondary" sx={{ width: 38, textAlign: 'right', flexShrink: 0 }}>{Math.round(boxScale * 100)}%</Typography>
        </Stack>
      </Box>
      <Stack spacing={1.25} sx={{ width: { xs: '100%', md: 200 }, flexShrink: 0, alignItems: 'center', justifyContent: 'center' }}>
        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>实时预览（4:5 演员卡片）</Typography>
        <Stack spacing={0.5} sx={{ alignItems: 'center' }}>
          <Box
            sx={{
              width: PREVIEW_CARD_WIDTH,
              height: PREVIEW_CARD_HEIGHT,
              borderRadius: 1.5,
              overflow: 'hidden',
              border: 1,
              borderColor: 'divider',
              bgcolor: 'action.hover',
              ...previewBackground(PREVIEW_CARD_WIDTH, PREVIEW_CARD_HEIGHT),
            }}
          />
          <Typography variant="caption" color="text.secondary">演员卡片</Typography>
        </Stack>
        <Typography variant="caption" color="text.secondary" sx={{ textAlign: 'center', lineHeight: 1.5 }}>
          拖动图片移动 4:5 选框，滚轮或滑块缩放；保存效果与卡片展示 1:1 一致。
        </Typography>
      </Stack>
    </Box>
    <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', pt: 0.5 }}>
      <Button size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} onClick={resetBox} disabled={!loaded || busy}>重置选框</Button>
      <Button size="small" variant="text" startIcon={<ArrowBackRoundedIcon/>} onClick={onBack} disabled={busy}>重新选图</Button>
      <Box sx={{ flex: 1 }}/>
      <Button size="small" variant="contained" startIcon={<CheckRoundedIcon/>} onClick={() => void onConfirm(crop)} disabled={!loaded || busy}>
        {busy ? '保存中…' : '保存裁切头像'}
      </Button>
    </Stack>
  </Stack>
}

export default ActorAvatarCropper
