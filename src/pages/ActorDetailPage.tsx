import AddAPhotoRoundedIcon from '@mui/icons-material/AddAPhotoRounded'
import ArrowBackRoundedIcon from '@mui/icons-material/ArrowBackRounded'
import AutoAwesomeRoundedIcon from '@mui/icons-material/AutoAwesomeRounded'
import AutoFixHighRoundedIcon from '@mui/icons-material/AutoFixHighRounded'
import BadgeRoundedIcon from '@mui/icons-material/BadgeRounded'
import BloodtypeRoundedIcon from '@mui/icons-material/BloodtypeRounded'
import CakeRoundedIcon from '@mui/icons-material/CakeRounded'
import CallMergeRoundedIcon from '@mui/icons-material/CallMergeRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import CollectionsRoundedIcon from '@mui/icons-material/CollectionsRounded'
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded'
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded'
import EditRoundedIcon from '@mui/icons-material/EditRounded'
import EventAvailableRoundedIcon from '@mui/icons-material/EventAvailableRounded'
import ExpandLessRoundedIcon from '@mui/icons-material/ExpandLessRounded'
import ExpandMoreRoundedIcon from '@mui/icons-material/ExpandMoreRounded'
import FitnessCenterRoundedIcon from '@mui/icons-material/FitnessCenterRounded'
import FolderOutlinedIcon from '@mui/icons-material/FolderOutlined'
import LinkOffRoundedIcon from '@mui/icons-material/LinkOffRounded'
import LinkRoundedIcon from '@mui/icons-material/LinkRounded'
import LocalOfferRoundedIcon from '@mui/icons-material/LocalOfferRounded'
import LockOpenRoundedIcon from '@mui/icons-material/LockOpenRounded'
import LockRoundedIcon from '@mui/icons-material/LockRounded'
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded'
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded'
import PlaceRoundedIcon from '@mui/icons-material/PlaceRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import RestoreRoundedIcon from '@mui/icons-material/RestoreRounded'
import StarBorderRoundedIcon from '@mui/icons-material/StarBorderRounded'
import StarRoundedIcon from '@mui/icons-material/StarRounded'
import StraightenRoundedIcon from '@mui/icons-material/StraightenRounded'
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  Card,
  CardActionArea,
  CardContent,
  Checkbox,
  Chip,
  CircularProgress,
  Dialog,
  DialogActions,
  DialogContent,
  DialogContentText,
  DialogTitle,
  Divider,
  FormControlLabel,
  IconButton,
  InputAdornment,
  Link as MuiLink,
  List,
  ListItemButton,
  ListItemIcon,
  ListItemText,
  Menu,
  MenuItem,
  Paper,
  Stack,
  TextField,
  Tooltip,
  Typography,
} from '@mui/material'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useNavigate, useParams, useSearchParams } from 'react-router'
import { appConfirm } from '@/components/AppConfirmDialog'
import { ResourceAvatar } from '@/components/ResourceAvatar'
import { SmartImage } from '@/components/SmartImage'
import { ActorAvatarCropper, type NormalizedCropRect } from '@/components/ActorAvatarCropDialog'
import { MovieWall } from '@/components/workspace/MovieWall'
import { MovieWallContextOverlay, useMovieWallBatchControls } from '@/components/workspace/MovieWallBatchControls'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { useMobileLayout } from '@/hooks/useMobileLayout'
import { bridge, isUserStateOrPlaybackPath, LMM_DATA_CHANGED_EVENT, LMM_DELETION_CHANGED_EVENT } from '@/services/bridge'
import { showToast } from '@/services/toast'
import { commitActorAvatarSelection, pickActorAvatarForCrop, type PendingActorAvatarSelection } from '@/services/imageReplacement'
import { actorAvatarUrl, invalidateActorAvatar, invalidateImageResource, prefetchMovieImageTickets } from '@/services/imageResources'
import type { ActorCategory, ActorDetail, ActorProfileCandidate, ActorProfileFieldSource, EntityCard, LibraryFolderOption, MediaItem } from '@/types/media'
import { copyTextToClipboard } from '@/utils/clipboard'
import { localizeMetadataText } from '@/utils/metadataTermLabels'

const CUP_OPTIONS = ['', 'A', 'B', 'C', 'D', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M', 'N'] as const
const BLOOD_OPTIONS = ['', 'A', 'B', 'O', 'AB'] as const

const FIELD_LABELS: Record<string, string> = {
  Alias: '别名',
  Gender: '性别',
  BirthDate: '生日',
  HeightCm: '身高',
  Cup: '罩杯',
  Measurements: '三围',
  BloodType: '血型',
  DebutDate: '出道日期',
  BirthPlace: '出生地',
  ActivityPeriod: '活动时期',
  Description: '简介',
  SourceUrl: '来源页',
  Avatar: '头像',
}

const genderText = (value?: number) => value === 1 ? '男' : value === 2 ? '女' : value === 0 ? '未知' : ''
const normalizeActorKey = (value: string) => value.normalize('NFKC').trim().toLocaleLowerCase().replace(/[\s_.\-·'’]+/g, '')

const splitAliases = (name?: string, alias?: string): string[] => {
  if (!alias?.trim()) return []
  const primaryKey = name ? normalizeActorKey(name) : ''
  const seen = new Set<string>()
  const result: string[] = []
  for (const part of alias.split(/[,，/／]/).map(s => s.trim()).filter(Boolean)) {
    const key = normalizeActorKey(part)
    if (!key || (primaryKey && key === primaryKey) || seen.has(key)) continue
    seen.add(key)
    result.push(part)
  }
  return result
}

const formatAgeLabel = (birthDate?: string): string | null => {
  if (!birthDate?.trim()) return null
  const match = birthDate.trim().match(/^(\d{4})-(\d{2})-(\d{2})/)
  if (!match) return null
  const y = Number(match[1])
  const m = Number(match[2])
  const d = Number(match[3])
  const now = new Date()
  let age = now.getFullYear() - y
  if (now.getMonth() + 1 < m || (now.getMonth() + 1 === m && now.getDate() < d)) age -= 1
  return age >= 0 && age <= 110 ? `${age}岁` : null
}

const parseMeasurementsTriplet = (raw?: string): { bust: string; waist: string; hip: string } => {
  if (!raw?.trim()) return { bust: '', waist: '', hip: '' }
  const bMatch = raw.match(/B\s*[:=]?\s*(\d{2,3})/i)
  const wMatch = raw.match(/W\s*[:=]?\s*(\d{2,3})/i)
  const hMatch = raw.match(/H\s*[:=]?\s*(\d{2,3})/i)
  if (bMatch || wMatch || hMatch) {
    return {
      bust: bMatch?.[1] ?? '',
      waist: wMatch?.[1] ?? '',
      hip: hMatch?.[1] ?? '',
    }
  }
  const nums = raw.match(/\d{2,3}/g)
  if (nums && nums.length >= 3) {
    return { bust: nums[0], waist: nums[1], hip: nums[2] }
  }
  return { bust: '', waist: '', hip: '' }
}

const formatMeasurementsString = (bust: string, waist: string, hip: string): string => {
  const parts: string[] = []
  if (bust.trim()) parts.push(`B${bust.trim()}`)
  if (waist.trim()) parts.push(`W${waist.trim()}`)
  if (hip.trim()) parts.push(`H${hip.trim()}`)
  return parts.join(' / ')
}

const isSafeHttpUrl = (value?: string): boolean => {
  if (!value?.trim()) return false
  try {
    const parsed = new URL(value.trim())
    return parsed.protocol === 'http:' || parsed.protocol === 'https:'
  } catch {
    return false
  }
}

const translateFieldList = (items: string[]): string[] => {
  const seen = new Set<string>()
  const labels: string[] = []
  for (const raw of items) {
    const key = raw.split(':')[0]
    const label = FIELD_LABELS[key] ?? key
    if (!seen.has(label)) {
      seen.add(label)
      labels.push(label)
    }
  }
  return labels
}

const fieldSourceEntry = (
  sources: Record<string, ActorProfileFieldSource> | undefined,
  field: string,
): ActorProfileFieldSource | undefined => {
  if (!sources) return undefined
  if (sources[field]) return sources[field]
  const target = field.toLowerCase()
  for (const [k, v] of Object.entries(sources)) {
    if (k.toLowerCase() === target) return v
  }
  return undefined
}

function FieldLockBadge({
  field,
  isEmpty,
  sources,
  lockOverrides,
  onToggle,
}: {
  field: string
  isEmpty: boolean
  sources?: Record<string, ActorProfileFieldSource>
  lockOverrides: Record<string, boolean>
  onToggle: (field: string, nextLocked: boolean) => void
}) {
  if (isEmpty) {
    return <Chip size="small" variant="outlined" label="空字段 · 允许补全" sx={{ height: 22, fontSize: '0.72rem', color: 'text.secondary' }}/>
  }
  const existing = fieldSourceEntry(sources, field)
  const locked = field in lockOverrides ? lockOverrides[field] : Boolean(existing?.userEdited)
  const sourceName = existing?.source && !existing.userEdited ? existing.source : (existing?.userEdited ? '手动锁定' : '已填写')

  if (locked) {
    return (
      <Tooltip title="点击解除保护锁（允许下次联网补全更新此字段）">
        <Chip
          size="small"
          color="primary"
          variant="outlined"
          icon={<LockRoundedIcon sx={{ fontSize: '14px !important' }}/>}
          label="已手动锁定"
          onClick={() => onToggle(field, false)}
          sx={{ height: 22, fontSize: '0.72rem', cursor: 'pointer' }}
        />
      </Tooltip>
    )
  }

  return (
    <Tooltip title="点击锁定此字段以防同步来源覆盖">
      <Chip
        size="small"
        variant="outlined"
        icon={<LockOpenRoundedIcon sx={{ fontSize: '14px !important' }}/>}
        label={`来自 ${sourceName} · 可更新`}
        onClick={() => onToggle(field, true)}
        sx={{ height: 22, fontSize: '0.72rem', color: 'text.secondary', cursor: 'pointer' }}
      />
    </Tooltip>
  )
}

const EDIT_ALIAS_COLLAPSE_LIMIT = 10

function ActorEditDialog({
  actor,
  open,
  avatarUrl,
  avatarVersion,
  uploadingAvatar,
  completing,
  linkingMatched,
  onUploadAvatar,
  onOpenCoverPicker,
  onRefreshAvatar,
  onScanMatched,
  onClose,
  onSaved,
  onError,
}: {
  actor?: ActorDetail
  open: boolean
  avatarUrl: string
  avatarVersion: number
  uploadingAvatar: boolean
  completing: boolean
  linkingMatched: boolean
  onUploadAvatar: () => Promise<void>
  onOpenCoverPicker: () => Promise<void>
  onRefreshAvatar: () => Promise<void>
  onScanMatched: () => Promise<void>
  onClose: () => void
  onSaved: (updated: ActorDetail, linkedMessage?: string, linkedCount?: number) => void
  onError: (message: string) => void
}) {
  const [editName, setEditName] = useState('')
  const [editAliases, setEditAliases] = useState<string[]>([])
  const [editAliasesExpanded, setEditAliasesExpanded] = useState(false)
  const [aliasDraft, setAliasDraft] = useState('')
  const [editGender, setEditGender] = useState('')
  const [editBirthDate, setEditBirthDate] = useState('')
  const [editHeightCm, setEditHeightCm] = useState('')
  const [editCup, setEditCup] = useState('')
  const [editBust, setEditBust] = useState('')
  const [editWaist, setEditWaist] = useState('')
  const [editHip, setEditHip] = useState('')
  const [editBloodType, setEditBloodType] = useState('')
  const [editDebutDate, setEditDebutDate] = useState('')
  const [editBirthPlace, setEditBirthPlace] = useState('')
  const [editActivityPeriod, setEditActivityPeriod] = useState('')
  const [editSourceUrl, setEditSourceUrl] = useState('')
  const [editDescription, setEditDescription] = useState('')
  const [editCategoryId, setEditCategoryId] = useState('')
  const [categories, setCategories] = useState<ActorCategory[]>([])
  const [lockOverrides, setLockOverrides] = useState<Record<string, boolean>>({})
  const [autoLinkMatched, setAutoLinkMatched] = useState(false)
  const [libraryFolders, setLibraryFolders] = useState<LibraryFolderOption[]>([])
  const [foldersLoading, setFoldersLoading] = useState(false)
  const [selectedFolders, setSelectedFolders] = useState<LibraryFolderOption[]>([])
  const [savingEdit, setSavingEdit] = useState(false)
  const [localError, setLocalError] = useState('')
  const [leaveConfirmOpen, setLeaveConfirmOpen] = useState(false)

  const populateFromActor = (source: ActorDetail) => {
    setEditName(source.name)
    setEditAliases(splitAliases(source.name, source.alias))
    setEditAliasesExpanded(false)
    setAliasDraft('')
    setEditGender(source.gender === undefined || source.gender === null ? '' : String(source.gender))
    setEditBirthDate(source.birthDate?.slice(0, 10) || '')
    setEditHeightCm(source.heightCm ? String(source.heightCm) : '')
    setEditCup(source.cup?.trim().toUpperCase() || '')
    const bwh = parseMeasurementsTriplet(source.measurements)
    setEditBust(bwh.bust)
    setEditWaist(bwh.waist)
    setEditHip(bwh.hip)
    setEditBloodType(source.bloodType?.trim().toUpperCase() || '')
    setEditDebutDate(source.debutDate?.trim() || '')
    setEditBirthPlace(source.birthPlace?.trim() || '')
    setEditActivityPeriod(source.activityPeriod?.trim() || '')
    setEditSourceUrl(source.sourceUrl?.trim() || '')
    setEditDescription(source.description || '')
    setEditCategoryId(source.categoryId ? String(source.categoryId) : '')
    setLockOverrides({})
    setAutoLinkMatched(false)
    setSelectedFolders([])
    setLocalError('')
  }

  useEffect(() => {
    if (!open || !actor) return
    populateFromActor(actor)
    setLeaveConfirmOpen(false)
    let active = true
    bridge.actorGroups()
      .then((groups) => { if (active) setCategories(groups) })
      .catch(() => { /* Category move stays optional if groups fail to load */ })
    setFoldersLoading(true)
    bridge.actorLibraryFolders('', 400)
      .then((folders) => { if (active) setLibraryFolders(folders) })
      .catch(() => { if (active) setLibraryFolders([]) })
      .finally(() => { if (active) setFoldersLoading(false) })
    return () => { active = false }
  }, [actor, open])

  const composedMeasurements = useMemo(
    () => formatMeasurementsString(editBust, editWaist, editHip),
    [editBust, editWaist, editHip],
  )

  const dirtyFields = useMemo(() => {
    if (!actor) return [] as string[]
    const changed: string[] = []
    if (editName.trim() !== actor.name.trim()) changed.push('姓名')
    if (editAliases.join(', ') !== splitAliases(actor.name, actor.alias).join(', ')) changed.push('别名')
    if (editGender !== (actor.gender === undefined || actor.gender === null ? '' : String(actor.gender))) changed.push('性别')
    if (editBirthDate.trim() !== (actor.birthDate?.slice(0, 10) || '')) changed.push('生日')
    if (editHeightCm.trim() !== (actor.heightCm ? String(actor.heightCm) : '')) changed.push('身高')
    if (editCup !== (actor.cup?.trim().toUpperCase() || '')) changed.push('罩杯')
    const origBwh = parseMeasurementsTriplet(actor.measurements)
    if (composedMeasurements !== formatMeasurementsString(origBwh.bust, origBwh.waist, origBwh.hip)) changed.push('三围')
    if (editBloodType !== (actor.bloodType?.trim().toUpperCase() || '')) changed.push('血型')
    if (editDebutDate.trim() !== (actor.debutDate?.trim() || '')) changed.push('出道日期')
    if (editBirthPlace.trim() !== (actor.birthPlace?.trim() || '')) changed.push('出生地')
    if (editActivityPeriod.trim() !== (actor.activityPeriod?.trim() || '')) changed.push('活动时期')
    if (editSourceUrl.trim() !== (actor.sourceUrl?.trim() || '')) changed.push('来源页')
    if (editDescription.trim() !== (actor.description?.trim() || '')) changed.push('简介')
    if (editCategoryId !== (actor.categoryId ? String(actor.categoryId) : '')) changed.push('所属分类')
    if (selectedFolders.length > 0) changed.push('指定文件夹')
    if (Object.keys(lockOverrides).length > 0) changed.push('字段保护锁')
    return changed
  }, [
    actor,
    composedMeasurements,
    editActivityPeriod,
    editAliases,
    editBirthDate,
    editBirthPlace,
    editBloodType,
    editCategoryId,
    editCup,
    editDebutDate,
    editDescription,
    editGender,
    editHeightCm,
    editName,
    editSourceUrl,
    lockOverrides,
    selectedFolders,
  ])

  const markEditedField = (field: string, isNowEmpty: boolean) => {
    setLockOverrides(prev => {
      if (isNowEmpty) {
        return { ...prev, [field]: false }
      }
      return { ...prev, [field]: true }
    })
  }

  const toggleLockOverride = (field: string, nextLocked: boolean) => {
    setLockOverrides(prev => ({ ...prev, [field]: nextLocked }))
  }

  const addAliasFromDraft = () => {
    const candidate = aliasDraft.trim()
    if (!candidate) return
    const next = splitAliases(editName, [...editAliases, candidate].join(', '))
    setEditAliases(next)
    if (next.length > EDIT_ALIAS_COLLAPSE_LIMIT) setEditAliasesExpanded(true)
    setAliasDraft('')
    markEditedField('Alias', next.length === 0)
  }

  const removeAliasAt = (index: number) => {
    const next = editAliases.filter((_, idx) => idx !== index)
    setEditAliases(next)
    markEditedField('Alias', next.length === 0)
  }

  const handleCloseAttempt = () => {
    if (savingEdit) return
    if (dirtyFields.length > 0) {
      setLeaveConfirmOpen(true)
      return
    }
    onClose()
  }

  const saveEdit = async () => {
    if (!actor || savingEdit) return
    const name = editName.trim()
    if (!name) {
      setLocalError('演员姓名不能为空。')
      return
    }
    let parsedHeight: number | undefined
    let clearHeightCm = false
    if (editHeightCm.trim()) {
      const h = Number(editHeightCm.trim())
      if (!Number.isInteger(h) || h < 100 || h > 250) {
        setLocalError('身高请填写 100 至 250 之间的整数 (cm)。')
        return
      }
      parsedHeight = h
    } else if (actor.heightCm) {
      clearHeightCm = true
    }

    const anyBwh = Boolean(editBust.trim() || editWaist.trim() || editHip.trim())
    if (anyBwh) {
      for (const [label, raw] of [['胸围', editBust], ['腰围', editWaist], ['臀围', editHip]] as const) {
        if (!raw.trim()) continue
        const n = Number(raw.trim())
        if (!Number.isInteger(n) || n < 40 || n > 200) {
          setLocalError(`${label}请填写 40 至 200 之间的整数 (cm)。`)
          return
        }
      }
    }

    if (editSourceUrl.trim() && !isSafeHttpUrl(editSourceUrl)) {
      setLocalError('来源主页链接必须是有效的 http:// 或 https:// 网址。')
      return
    }

    setLocalError('')
    setSavingEdit(true)
    try {
      const unlockedFields = Object.entries(lockOverrides).filter(([, locked]) => !locked).map(([k]) => k)
      const lockedFields = Object.entries(lockOverrides).filter(([, locked]) => locked).map(([k]) => k)

      await bridge.updateActor(actor.id, {
        name,
        alias: editAliases.join(', '),
        gender: editGender === '' ? undefined : Number(editGender),
        clearGender: editGender === '' && actor.gender !== undefined && actor.gender !== null,
        birthDate: editBirthDate.trim(),
        heightCm: parsedHeight,
        clearHeightCm,
        cup: editCup,
        measurements: composedMeasurements,
        bloodType: editBloodType,
        debutDate: editDebutDate.trim(),
        birthPlace: editBirthPlace.trim(),
        activityPeriod: editActivityPeriod.trim(),
        sourceUrl: editSourceUrl.trim(),
        description: editDescription.trim(),
        unlockedFields: unlockedFields.length > 0 ? unlockedFields : undefined,
        lockedFields: lockedFields.length > 0 ? lockedFields : undefined,
      })

      const origCat = actor.categoryId ? String(actor.categoryId) : ''
      if (editCategoryId && editCategoryId !== origCat) {
        await bridge.moveActorCategory(actor.id, Number(editCategoryId))
      }

      const linkedMessages: string[] = []
      let linkedCount = 0
      if (selectedFolders.length > 0) {
        const folderBindings = selectedFolders.map(item => ({ libraryId: item.libraryId, folderPath: item.folderPath }))
        const folderRes = await bridge.linkActorFolders(actor.id, folderBindings)
        if (folderRes.message) linkedMessages.push(folderRes.message)
        linkedCount += folderRes.linkedCount
      }
      if (autoLinkMatched) {
        const linkRes = await bridge.linkActorMatchedMovies(actor.id)
        if (linkRes.message) linkedMessages.push(linkRes.message)
        linkedCount += linkRes.linkedCount
      }
      const linkedMessage = linkedMessages.length > 0 ? linkedMessages.join(' ') : undefined
      const refreshed = await bridge.actor(actor.id)
      onClose()
      onSaved(refreshed, linkedMessage, linkedCount)
    } catch (reason) {
      const msg = (reason as Error).message
      setLocalError(msg)
      onError(msg)
    } finally {
      setSavingEdit(false)
    }
  }

  const ageLabel = formatAgeLabel(editBirthDate)
  const sources = actor?.fieldSources

  return (
    <>
      <Dialog
        open={open}
        onClose={handleCloseAttempt}
        fullWidth
        maxWidth="lg"
        slotProps={{
          paper: {
            sx: {
              maxWidth: 1120,
              width: { xs: 'calc(100% - 16px)', sm: 'calc(100% - 32px)' },
              maxHeight: '90vh',
            },
          },
        }}
      >
        <DialogTitle sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 1.5, py: 1.5 }}>
          <Stack direction="row" spacing={1.25} sx={{ alignItems: 'center', minWidth: 0, flexWrap: 'wrap' }}>
            <Typography variant="h6" noWrap sx={{ fontWeight: 750 }}>
              编辑演员资料{actor ? ` · ${actor.name}` : ''}
            </Typography>
            <Chip
              size="small"
              color={dirtyFields.length > 0 ? 'primary' : 'default'}
              variant={dirtyFields.length > 0 ? 'filled' : 'outlined'}
              label={dirtyFields.length > 0 ? `${dirtyFields.length} 项未保存更改` : '无未保存更改'}
            />
          </Stack>
          <IconButton size="small" aria-label="关闭编辑弹窗" disabled={savingEdit} onClick={handleCloseAttempt}>
            <CloseRoundedIcon fontSize="small"/>
          </IconButton>
        </DialogTitle>

        <DialogContent dividers sx={{ p: { xs: 1.75, sm: 2.5 } }}>
          {localError && <Alert severity="error" onClose={() => setLocalError('')} sx={{ mb: 2 }}>{localError}</Alert>}

          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', md: '264px minmax(0, 1fr)' }, gap: 2.5, alignItems: 'start' }}>
            {/* Left Column: Portrait Card + Avatar Actions + Category & Link */}
            <Stack spacing={2}>
              <Paper variant="outlined" sx={{ p: 2, borderRadius: 2.5 }}>
                <Stack spacing={1.5} sx={{ alignItems: 'center' }}>
                  <ResourceAvatar
                    key={avatarVersion}
                    variant="rounded"
                    src={avatarUrl}
                    alt={actor?.name || ''}
                    sx={{
                      width: 152,
                      height: 194,
                      borderRadius: 2.5,
                      bgcolor: 'action.selected',
                      color: 'text.secondary',
                      border: 1,
                      borderColor: 'divider',
                      fontSize: 44,
                      fontWeight: 800,
                    }}
                  >
                    {(editName || actor?.name || '?').slice(0, 1)}
                  </ResourceAvatar>
                  {actor?.avatarFetchReason && (
                    <Typography variant="caption" color="text.secondary" sx={{ textAlign: 'center', lineHeight: 1.45 }}>
                      {actor.avatarFetchReason}
                    </Typography>
                  )}
                  <Stack spacing={0.85} sx={{ width: '100%' }}>
                    <Button fullWidth size="small" variant="outlined" startIcon={<AddAPhotoRoundedIcon/>} disabled={uploadingAvatar || !actor} onClick={() => void onUploadAvatar()}>
                      {uploadingAvatar ? '上传中…' : '上传本地图片…'}
                    </Button>
                    <Button fullWidth size="small" variant="outlined" startIcon={<CollectionsRoundedIcon/>} disabled={uploadingAvatar || !actor} onClick={() => void onOpenCoverPicker()}>
                      从关联作品选封面
                    </Button>
                    <Button fullWidth size="small" variant="outlined" startIcon={<RefreshRoundedIcon/>} disabled={uploadingAvatar || completing || !actor} onClick={() => void onRefreshAvatar()}>
                      重新联网拉取头像
                    </Button>
                  </Stack>
                </Stack>
              </Paper>

              <Paper variant="outlined" sx={{ p: 2, borderRadius: 2.5 }}>
                <Stack spacing={1.25}>
                  <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>
                    分类与影片关联
                  </Typography>
                  <TextField
                    select
                    size="small"
                    fullWidth
                    label="所属演员分类"
                    value={editCategoryId}
                    onChange={(e) => setEditCategoryId(e.target.value)}
                    disabled={categories.length === 0}
                  >
                    {!actor?.categoryId && <MenuItem value="">保持当前默认来源</MenuItem>}
                    {categories.map((cat) => (
                      <MenuItem key={cat.id} value={String(cat.id)}>
                        {cat.name}
                      </MenuItem>
                    ))}
                  </TextField>
                  <FormControlLabel
                    control={<Checkbox size="small" checked={autoLinkMatched} onChange={(e) => setAutoLinkMatched(e.target.checked)}/>}
                    label={<Typography variant="caption" color="text.secondary">保存后自动扫描并关联库内匹配影片</Typography>}
                    sx={{ m: 0 }}
                  />
                  <Button fullWidth size="small" variant="outlined" startIcon={<LinkRoundedIcon/>} disabled={linkingMatched || !actor} onClick={() => void onScanMatched()}>
                    {linkingMatched ? '扫描关联中…' : '立即扫描关联影片'}
                  </Button>
                </Stack>
              </Paper>
            </Stack>

            {/* Right Column: Sectioned Full Profile Form */}
            <Stack spacing={2}>
              {/* Section 1: Basic Identity */}
              <Paper variant="outlined" sx={{ p: 2, borderRadius: 2.5 }}>
                <Stack spacing={1.75}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                    <Typography variant="subtitle2" sx={{ fontWeight: 750 }}>1. 基础身份</Typography>
                    <Typography variant="caption" color="text.secondary">仅实际改动的非空字段会锁定；清空即自动解锁</Typography>
                  </Stack>

                  <TextField
                    autoFocus
                    fullWidth
                    size="small"
                    required
                    label="演员姓名"
                    value={editName}
                    onChange={(e) => setEditName(e.target.value)}
                  />

                  <Stack spacing={0.75}>
                    <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                      <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>
                        {`别名 / 曾用名${editAliases.length > 0 ? ` (${editAliases.length})` : ''}`}
                      </Typography>
                      <FieldLockBadge field="Alias" isEmpty={editAliases.length === 0} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                    </Stack>
                    <Paper variant="outlined" sx={{ p: 1, borderRadius: 2 }}>
                      {editAliases.length > 0 && (
                        <Box sx={editAliasesExpanded ? { maxHeight: 220, overflowY: 'auto', mb: 0.75, pr: 0.5 } : { mb: 0.75 }}>
                          <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                            {(editAliasesExpanded || editAliases.length <= EDIT_ALIAS_COLLAPSE_LIMIT ? editAliases : editAliases.slice(0, EDIT_ALIAS_COLLAPSE_LIMIT)).map((tag, index) => (
                              <Tooltip key={`${tag}-${index}`} title={tag} enterDelay={300}>
                                <Chip
                                  size="small"
                                  label={tag}
                                  onDelete={() => removeAliasAt(index)}
                                  sx={{
                                    maxWidth: 240,
                                    '& .MuiChip-label': {
                                      overflow: 'hidden',
                                      textOverflow: 'ellipsis',
                                      whiteSpace: 'nowrap',
                                    },
                                  }}
                                />
                              </Tooltip>
                            ))}
                            {editAliases.length > EDIT_ALIAS_COLLAPSE_LIMIT && (
                              <Tooltip title={editAliasesExpanded ? '收起别名列表' : `展开全部 ${editAliases.length} 个别名`}>
                                <Chip
                                  clickable
                                  size="small"
                                  color="primary"
                                  variant="outlined"
                                  icon={editAliasesExpanded ? <ExpandLessRoundedIcon sx={{ fontSize: 16 }}/> : <ExpandMoreRoundedIcon sx={{ fontSize: 16 }}/>}
                                  label={editAliasesExpanded ? '收起' : `+${editAliases.length - EDIT_ALIAS_COLLAPSE_LIMIT} 展开全部`}
                                  onClick={() => setEditAliasesExpanded(value => !value)}
                                  sx={{ fontWeight: 700 }}
                                />
                              </Tooltip>
                            )}
                          </Stack>
                        </Box>
                      )}
                      <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
                        <TextField
                          variant="standard"
                          size="small"
                          placeholder="输入别名按 Enter 添加…"
                          value={aliasDraft}
                          onChange={(e) => setAliasDraft(e.target.value)}
                          onKeyDown={(e) => {
                            if (e.key === 'Enter') {
                              e.preventDefault()
                              addAliasFromDraft()
                            }
                          }}
                          slotProps={{ input: { disableUnderline: true } }}
                          sx={{ flex: '1 1 160px', minWidth: 140, px: 0.5 }}
                        />
                        {aliasDraft.trim() && (
                          <Button size="small" variant="outlined" onClick={addAliasFromDraft}>添加</Button>
                        )}
                      </Stack>
                    </Paper>
                  </Stack>

                  <Stack spacing={0.75}>
                    <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                      <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>性别</Typography>
                      <FieldLockBadge field="Gender" isEmpty={!editGender} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                    </Stack>
                    <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(4, minmax(0, 1fr))', gap: 1 }}>
                      {[
                        { value: '', label: '未设置' },
                        { value: '2', label: '女' },
                        { value: '1', label: '男' },
                        { value: '0', label: '未知' },
                      ].map((opt) => (
                        <Button
                          key={opt.label}
                          size="small"
                          variant={editGender === opt.value ? 'contained' : 'outlined'}
                          color={editGender === opt.value ? 'primary' : 'inherit'}
                          onClick={() => {
                            setEditGender(opt.value)
                            markEditedField('Gender', !opt.value)
                          }}
                        >
                          {opt.label}
                        </Button>
                      ))}
                    </Box>
                  </Stack>
                </Stack>
              </Paper>

              {/* Section 2: Personal Archive (All Extended Fields) */}
              <Paper variant="outlined" sx={{ p: 2, borderRadius: 2.5 }}>
                <Stack spacing={1.75}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                    <Typography variant="subtitle2" sx={{ fontWeight: 750 }}>2. 个人档案与身材参数</Typography>
                    <Typography variant="caption" color="text.secondary">点击字段右上角锁徽章可单独锁定或解锁</Typography>
                  </Stack>

                  <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: 'repeat(2, minmax(0, 1fr))' }, gap: 1.75 }}>
                    <Stack spacing={0.75}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>出生日期</Typography>
                        <FieldLockBadge field="BirthDate" isEmpty={!editBirthDate.trim()} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      </Stack>
                      <TextField
                        size="small"
                        type="date"
                        value={editBirthDate.slice(0, 10)}
                        onChange={(e) => {
                          setEditBirthDate(e.target.value)
                          markEditedField('BirthDate', !e.target.value.trim())
                        }}
                        helperText={ageLabel ? `当前约 ${ageLabel}` : '可选，支持手动清空'}
                      />
                    </Stack>

                    <Stack spacing={0.75}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>出道日期</Typography>
                        <FieldLockBadge field="DebutDate" isEmpty={!editDebutDate.trim()} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      </Stack>
                      <TextField
                        size="small"
                        placeholder="如 2021-06-10 或 2021-06"
                        value={editDebutDate}
                        onChange={(e) => {
                          setEditDebutDate(e.target.value)
                          markEditedField('DebutDate', !e.target.value.trim())
                        }}
                        helperText="支持 YYYY、YYYY-MM 或 YYYY-MM-DD"
                      />
                    </Stack>

                    <Stack spacing={0.75}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>身高 (cm)</Typography>
                        <FieldLockBadge field="HeightCm" isEmpty={!editHeightCm.trim()} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      </Stack>
                      <TextField
                        size="small"
                        type="number"
                        placeholder="例如 157"
                        value={editHeightCm}
                        onChange={(e) => {
                          setEditHeightCm(e.target.value)
                          markEditedField('HeightCm', !e.target.value.trim())
                        }}
                        slotProps={{ htmlInput: { min: 100, max: 250 } }}
                      />
                    </Stack>

                    <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(2, minmax(0, 1fr))', gap: 1.25 }}>
                      <Stack spacing={0.75}>
                        <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                          <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>罩杯</Typography>
                          <FieldLockBadge field="Cup" isEmpty={!editCup} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                        </Stack>
                        <TextField
                          select
                          size="small"
                          value={editCup}
                          onChange={(e) => {
                            setEditCup(e.target.value)
                            markEditedField('Cup', !e.target.value)
                          }}
                        >
                          {CUP_OPTIONS.map((cup) => (
                            <MenuItem key={cup || 'empty'} value={cup}>{cup ? `${cup} 罩杯` : '未设置'}</MenuItem>
                          ))}
                        </TextField>
                      </Stack>

                      <Stack spacing={0.75}>
                        <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                          <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>血型</Typography>
                          <FieldLockBadge field="BloodType" isEmpty={!editBloodType} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                        </Stack>
                        <TextField
                          select
                          size="small"
                          value={editBloodType}
                          onChange={(e) => {
                            setEditBloodType(e.target.value)
                            markEditedField('BloodType', !e.target.value)
                          }}
                        >
                          {BLOOD_OPTIONS.map((blood) => (
                            <MenuItem key={blood || 'empty'} value={blood}>{blood ? `${blood}型` : '未设置'}</MenuItem>
                          ))}
                        </TextField>
                      </Stack>
                    </Box>

                    {/* Three Measurements B / W / H */}
                    <Stack spacing={0.75} sx={{ gridColumn: { sm: '1 / -1' } }}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>三围 (cm)</Typography>
                        <FieldLockBadge field="Measurements" isEmpty={!composedMeasurements} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      </Stack>
                      <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(3, minmax(0, 1fr))', gap: 1.25 }}>
                        <TextField
                          size="small"
                          type="number"
                          placeholder="胸围"
                          value={editBust}
                          onChange={(e) => {
                            setEditBust(e.target.value)
                            markEditedField('Measurements', !(e.target.value.trim() || editWaist.trim() || editHip.trim()))
                          }}
                          slotProps={{
                            htmlInput: { min: 40, max: 200 },
                            input: { startAdornment: <InputAdornment position="start"><Typography variant="caption" color="primary" sx={{ fontWeight: 800 }}>B</Typography></InputAdornment> },
                          }}
                        />
                        <TextField
                          size="small"
                          type="number"
                          placeholder="腰围"
                          value={editWaist}
                          onChange={(e) => {
                            setEditWaist(e.target.value)
                            markEditedField('Measurements', !(editBust.trim() || e.target.value.trim() || editHip.trim()))
                          }}
                          slotProps={{
                            htmlInput: { min: 40, max: 200 },
                            input: { startAdornment: <InputAdornment position="start"><Typography variant="caption" color="primary" sx={{ fontWeight: 800 }}>W</Typography></InputAdornment> },
                          }}
                        />
                        <TextField
                          size="small"
                          type="number"
                          placeholder="臀围"
                          value={editHip}
                          onChange={(e) => {
                            setEditHip(e.target.value)
                            markEditedField('Measurements', !(editBust.trim() || editWaist.trim() || e.target.value.trim()))
                          }}
                          slotProps={{
                            htmlInput: { min: 40, max: 200 },
                            input: { startAdornment: <InputAdornment position="start"><Typography variant="caption" color="primary" sx={{ fontWeight: 800 }}>H</Typography></InputAdornment> },
                          }}
                        />
                      </Box>
                      <Typography variant="caption" color="text.secondary">
                        {composedMeasurements ? `将保存为：${composedMeasurements}` : '三项留空时不显示三围标签'}
                      </Typography>
                    </Stack>

                    <Stack spacing={0.75}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>出生地</Typography>
                        <FieldLockBadge field="BirthPlace" isEmpty={!editBirthPlace.trim()} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      </Stack>
                      <TextField
                        size="small"
                        placeholder="如 日本・兵庫県"
                        value={editBirthPlace}
                        onChange={(e) => {
                          setEditBirthPlace(e.target.value)
                          markEditedField('BirthPlace', !e.target.value.trim())
                        }}
                      />
                    </Stack>

                    <Stack spacing={0.75}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>活动时期</Typography>
                        <FieldLockBadge field="ActivityPeriod" isEmpty={!editActivityPeriod.trim()} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      </Stack>
                      <TextField
                        size="small"
                        placeholder="如 2021–至今"
                        value={editActivityPeriod}
                        onChange={(e) => {
                          setEditActivityPeriod(e.target.value)
                          markEditedField('ActivityPeriod', !e.target.value.trim())
                        }}
                      />
                    </Stack>

                    <Stack spacing={0.75} sx={{ gridColumn: { sm: '1 / -1' } }}>
                      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between' }}>
                        <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700 }}>来源主页链接</Typography>
                        <FieldLockBadge field="SourceUrl" isEmpty={!editSourceUrl.trim()} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      </Stack>
                      <TextField
                        size="small"
                        placeholder="https://..."
                        value={editSourceUrl}
                        onChange={(e) => {
                          setEditSourceUrl(e.target.value)
                          markEditedField('SourceUrl', !e.target.value.trim())
                        }}
                        slotProps={{
                          input: {
                            endAdornment: isSafeHttpUrl(editSourceUrl) ? (
                              <InputAdornment position="end">
                                <IconButton
                                  size="small"
                                  component="a"
                                  href={editSourceUrl.trim()}
                                  target="_blank"
                                  rel="noopener noreferrer"
                                  aria-label="打开来源主页"
                                >
                                  <OpenInNewRoundedIcon fontSize="small"/>
                                </IconButton>
                              </InputAdornment>
                            ) : undefined,
                          },
                        }}
                      />
                    </Stack>
                  </Box>
                </Stack>
              </Paper>

              {/* Section 3: Biography */}
              <Paper variant="outlined" sx={{ p: 2, borderRadius: 2.5 }}>
                <Stack spacing={1.25}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
                    <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                      <Typography variant="subtitle2" sx={{ fontWeight: 750 }}>3. 演员简介</Typography>
                      <Typography variant="caption" color="text.secondary">{editDescription.length} 字</Typography>
                    </Stack>
                    <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                      <FieldLockBadge field="Description" isEmpty={!editDescription.trim()} sources={sources} lockOverrides={lockOverrides} onToggle={toggleLockOverride}/>
                      <Button
                        size="small"
                        variant="outlined"
                        disabled={!editDescription.trim()}
                        onClick={() => setEditDescription(v => v.replace(/\r\n/g, '\n').replace(/\n{3,}/g, '\n\n').trim())}
                      >
                        清理多余空行
                      </Button>
                    </Stack>
                  </Stack>
                  <TextField
                    fullWidth
                    multiline
                    minRows={5}
                    placeholder="输入或粘贴演员简介…"
                    value={editDescription}
                    onChange={(e) => {
                      setEditDescription(e.target.value)
                      markEditedField('Description', !e.target.value.trim())
                    }}
                  />
                </Stack>
              </Paper>

              {/* Section 4: Bind Library Folders */}
              <Paper variant="outlined" sx={{ p: 2, borderRadius: 2.5 }}>
                <Stack spacing={1.25}>
                  <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center' }}>
                    <FolderOutlinedIcon fontSize="small" color="primary" />
                    <Typography variant="subtitle2" sx={{ fontWeight: 750 }}>4. 指定媒体库内文件夹（可选）</Typography>
                  </Stack>
                  <Alert severity="info" sx={{ py: 0.25 }}>
                    仅支持选择<strong>已添加媒体库内</strong>的文件夹；保存后将自动把所选文件夹及其子目录下的影片关联为该演员（不会解除已关联的影片）。
                  </Alert>
                  <Autocomplete<LibraryFolderOption, true, false, false>
                    multiple
                    size="small"
                    loading={foldersLoading}
                    options={libraryFolders}
                    value={selectedFolders}
                    onChange={(_, value) => setSelectedFolders(value)}
                    isOptionEqualToValue={(a, b) => a.folderPath === b.folderPath && a.libraryId === b.libraryId}
                    getOptionLabel={(option) => `${option.displayPath}（${option.movieCount} 部）`}
                    noOptionsText={foldersLoading ? '正在读取媒体库文件夹…' : '未找到已扫描的媒体库文件夹'}
                    renderInput={(params) => (
                      <TextField
                        {...params}
                        label="选择媒体库内文件夹"
                        placeholder="搜索媒体库名或文件夹名…"
                      />
                    )}
                    renderOption={(props, option) => (
                      <li {...props} key={`${option.libraryId}:${option.folderPath}`}>
                        <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', width: '100%', gap: 1, minWidth: 0 }}>
                          <Typography variant="body2" noWrap title={option.folderPath}>{option.displayPath}</Typography>
                          <Chip size="small" label={`${option.movieCount} 部`} sx={{ flexShrink: 0 }} />
                        </Box>
                      </li>
                    )}
                  />
                </Stack>
              </Paper>
            </Stack>
          </Box>
        </DialogContent>

        <DialogActions sx={{ px: 2.5, py: 1.5, justifyContent: 'space-between', flexWrap: 'wrap', gap: 1 }}>
          <Typography variant="caption" color="text.secondary">
            {dirtyFields.length > 0 ? `已修改 ${dirtyFields.length} 项：${dirtyFields.join('、')}` : '提示：空白字段不会锁定，联网补全可自动补充'}
          </Typography>
          <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap' }}>
            {dirtyFields.length > 0 && actor && (
              <Button startIcon={<RestoreRoundedIcon/>} disabled={savingEdit} onClick={() => populateFromActor(actor)}>
                还原
              </Button>
            )}
            <Button onClick={handleCloseAttempt} disabled={savingEdit}>取消</Button>
            <Button variant="contained" disabled={!editName.trim() || savingEdit} onClick={() => void saveEdit()}>
              {savingEdit ? '保存中…' : '保存资料'}
            </Button>
          </Stack>
        </DialogActions>
      </Dialog>

      <Dialog open={leaveConfirmOpen} onClose={() => setLeaveConfirmOpen(false)} maxWidth="xs" fullWidth>
        <DialogTitle>有未保存的编辑内容</DialogTitle>
        <DialogContent>
          <Typography variant="body2" color="text.secondary">
            当前还有 {dirtyFields.length} 项修改未保存（{dirtyFields.join('、')}），确认放弃改动并关闭吗？
          </Typography>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setLeaveConfirmOpen(false)}>继续编辑</Button>
          <Button color="error" variant="contained" onClick={() => { setLeaveConfirmOpen(false); onClose() }}>放弃改动并关闭</Button>
        </DialogActions>
      </Dialog>
    </>
  )
}

export default function ActorDetailPage() {
  const { id } = useParams()
  const navigate = useNavigate()
  const [searchParams, setSearchParams] = useSearchParams()
  const actorId = Number(id || 0)
  const validActorId = Number.isFinite(actorId) && actorId > 0
  const [actor, setActor] = useState<ActorDetail>()
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [completing, setCompleting] = useState(false)
  const [activeCompleteTaskId, setActiveCompleteTaskId] = useState<number | null>(null)
  const [recalibrating, setRecalibrating] = useState(false)
  const [activeRecalibrateTaskId, setActiveRecalibrateTaskId] = useState<number | null>(null)
  const [aiCompleting, setAiCompleting] = useState(false)
  const [completionMessage, setCompletionMessage] = useState('')
  const [completionTone, setCompletionTone] = useState<'info' | 'warning' | 'error'>('info')
  const [hasActionableConflict, setHasActionableConflict] = useState(false)
  const [avatarVersion, setAvatarVersion] = useState(0)
  const [candidateDialog, setCandidateDialog] = useState<ActorProfileCandidate[]>()
  const [editOpen, setEditOpen] = useState(false)
  const [mergeOpen, setMergeOpen] = useState(false)
  const [mergeQuery, setMergeQuery] = useState('')
  const [mergeResults, setMergeResults] = useState<EntityCard[]>([])
  const [mergeSearching, setMergeSearching] = useState(false)
  const [mergeTarget, setMergeTarget] = useState<EntityCard | null>(null)
  const [mergePrimaryName, setMergePrimaryName] = useState('')
  const [mergingActor, setMergingActor] = useState(false)
  const [mergeError, setMergeError] = useState('')
  const [unlinkingMovies, setUnlinkingMovies] = useState(false)
  const [deletePreview, setDeletePreview] = useState<{ token: string; count: number; name: string } | null>(null)
  const [deleteUnlinkChecked, setDeleteUnlinkChecked] = useState(false)
  const [deleteError, setDeleteError] = useState('')
  const [deletePending, setDeletePending] = useState(false)
  const setNotice = useCallback((msg: string) => { if (msg) showToast({ message: msg, severity: 'info' }) }, [])
  const [linkingMatched, setLinkingMatched] = useState(false)
  const [uploadingAvatar, setUploadingAvatar] = useState(false)
  const [coverPickerOpen, setCoverPickerOpen] = useState(false)
  const [coverPickerLoading, setCoverPickerLoading] = useState(false)
  const [coverCandidates, setCoverCandidates] = useState<MediaItem[]>([])
  const [selectedCoverMovie, setSelectedCoverMovie] = useState<MediaItem>()
  const [pendingAvatarUpload, setPendingAvatarUpload] = useState<PendingActorAvatarSelection>()
  const { isMobile } = useMobileLayout()
  const [moreMenuAnchor, setMoreMenuAnchor] = useState<HTMLElement | null>(null)
  const [avatarMenuAnchor, setAvatarMenuAnchor] = useState<HTMLElement | null>(null)
  const [aliasesExpanded, setAliasesExpanded] = useState(false)
  const [bioExpanded, setBioExpanded] = useState(false)
  const [bioOverflowing, setBioOverflowing] = useState(false)
  const bioRef = useRef<HTMLDivElement | null>(null)
  const [wallReloadSignal, setWallReloadSignal] = useState(0)
  const loadSeq = useRef(0)
  const deletedRef = useRef(false)
  const clearSelectionRef = useRef<() => void>(() => undefined)

  useEffect(() => {
    setSelectedCoverMovie(undefined)
  }, [coverPickerOpen])

  useEffect(() => {
    const previewUrl = pendingAvatarUpload?.previewUrl
    return () => {
      if (previewUrl) URL.revokeObjectURL(previewUrl)
    }
  }, [pendingAvatarUpload?.previewUrl])

  useEffect(() => {
    if (!mergeOpen) return
    let cancelled = false
    const timer = window.setTimeout(() => {
      setMergeSearching(true)
      bridge.entities('actors', mergeQuery.trim(), 'count', 20, 0)
        .then((page) => {
          if (cancelled) return
          setMergeResults(page.items.filter((item) => item.id !== actorId))
        })
        .catch((reason: Error) => {
          if (!cancelled) setMergeError(reason.message)
        })
        .finally(() => {
          if (!cancelled) setMergeSearching(false)
        })
    }, mergeQuery.trim() ? 220 : 0)
    return () => {
      cancelled = true
      window.clearTimeout(timer)
    }
  }, [actorId, mergeOpen, mergeQuery])

  useEffect(() => {
    if (editOpen || mergeOpen || Boolean(candidateDialog) || coverPickerOpen || Boolean(pendingAvatarUpload) || Boolean(deletePreview) || Boolean(deleteError)) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey || event.key !== 'Escape') return
      if (document.querySelector('.MuiModal-root, .MuiPopover-root')) return
      const target = event.target
      if (target instanceof HTMLElement && (target.isContentEditable || /^(input|textarea|select)$/.test(target.tagName.toLowerCase()))) return
      event.preventDefault()
      navigate(-1)
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [candidateDialog, coverPickerOpen, deleteError, deletePreview, editOpen, mergeOpen, navigate, pendingAvatarUpload])

  const copyActorName = (value: string) => {
    if (!value) return
    void copyTextToClipboard(value).then((copied) => {
      setNotice(copied ? '已复制演员姓名' : '复制失败，请手动选中复制。')
    })
  }

  useEffect(() => {
    setEditOpen(false)
    setMergeOpen(false)
    setMergeQuery('')
    setMergeResults([])
    setMergeTarget(null)
    setMergePrimaryName('')
    setMergeError('')
    deletedRef.current = false
    setUnlinkingMovies(false)
    setDeletePreview(null)
    setDeleteUnlinkChecked(false)
    setDeleteError('')
    setDeletePending(false)
    setAliasesExpanded(false)
    setBioExpanded(false)
    setBioOverflowing(false)
    setCandidateDialog(undefined)
    setCoverPickerOpen(false)
    setPendingAvatarUpload(undefined)
    setMoreMenuAnchor(null)
    setAvatarMenuAnchor(null)
    setHasActionableConflict(false)
    setActiveCompleteTaskId(null)
    setCompleting(false)
    setActiveRecalibrateTaskId(null)
    setRecalibrating(false)
    if (!validActorId) {
      setError('演员不存在。')
      setLoading(false)
      return
    }
    const seq = ++loadSeq.current
    setLoading(true)
    setError('')
    bridge.actor(actorId)
      .then((value) => { if (seq === loadSeq.current) setActor(value) })
      .catch((reason: Error) => { if (seq === loadSeq.current) setError(reason.message) })
      .finally(() => { if (seq === loadSeq.current) setLoading(false) })
    return () => { loadSeq.current += 1 }
  }, [actorId, validActorId])

  useEffect(() => {
    if (!actor || actor.id !== actorId || searchParams.get('edit') !== '1') return
    setEditOpen(true)
    const next = new URLSearchParams(searchParams)
    next.delete('edit')
    setSearchParams(next, { replace: true })
  }, [actor, actorId, searchParams, setSearchParams])

  useLayoutEffect(() => {
    const el = bioRef.current
    if (!el) {
      setBioOverflowing(false)
      return
    }
    const checkOverflow = () => {
      if (bioExpanded) {
        setBioOverflowing(true)
        return
      }
      setBioOverflowing(el.scrollHeight > el.clientHeight + 2)
    }
    checkOverflow()
    if (typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(checkOverflow)
    observer.observe(el)
    return () => observer.disconnect()
  }, [actor?.description, bioExpanded, isMobile])

  const aliases = useMemo(() => (actor ? splitAliases(actor.name, actor.alias) : []), [actor])
  const aliasCollapseLimit = isMobile ? 4 : 6
  const hasHiddenAliases = aliases.length > aliasCollapseLimit
  const visibleAliases = aliasesExpanded || !hasHiddenAliases ? aliases : aliases.slice(0, aliasCollapseLimit)
  const hiddenAliasCount = aliases.length - visibleAliases.length

  const attributes = useMemo(() => {
    if (!actor) return []
    const birthRaw = actor.birthDate?.slice(0, 10) || ''
    const ageLabel = formatAgeLabel(birthRaw)
    const birthValue = birthRaw ? (ageLabel ? `${birthRaw} (${ageLabel})` : birthRaw) : ''
    const all = [
      { label: '生日', value: birthValue, icon: <CakeRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(birthRaw) },
      { label: '身高', value: actor.heightCm ? `${actor.heightCm} cm` : '', icon: <FitnessCenterRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(actor.heightCm) },
      { label: '罩杯', value: actor.cup?.trim() || '', icon: <LocalOfferRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(actor.cup?.trim()) },
      { label: '三围', value: actor.measurements?.trim() || '', icon: <StraightenRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(actor.measurements?.trim()) },
      { label: '血型', value: actor.bloodType?.trim() ? `${actor.bloodType.trim()}型` : '', icon: <BloodtypeRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(actor.bloodType?.trim()) },
      { label: '出道', value: actor.debutDate?.trim() || '', icon: <EventAvailableRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(actor.debutDate?.trim()) },
      { label: '出生地', value: actor.birthPlace?.trim() || '', icon: <PlaceRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(actor.birthPlace?.trim()) },
      { label: '性别', value: genderText(actor.gender), icon: <BadgeRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: actor.gender === 1 || actor.gender === 2 },
      { label: '活动时期', value: actor.activityPeriod?.trim() || '', icon: <BadgeRoundedIcon sx={{ fontSize: 16 }}/>, hasValue: Boolean(actor.activityPeriod?.trim()) },
    ]
    return all.filter(item => item.hasValue)
  }, [actor])

  const movieWallDefaults = useMemo(() => ({ actorId: validActorId ? actorId : 0 }), [actorId, validActorId])

  const refreshActorAndWall = useCallback(() => {
    if (deletedRef.current) return
    setWallReloadSignal(value => value + 1)
    if (!validActorId) return
    const seq = ++loadSeq.current
    bridge.actor(actorId)
      .then(value => { if (seq === loadSeq.current && !deletedRef.current) setActor(value) })
      .catch(() => undefined)
  }, [actorId, validActorId])

  useEffect(() => {
    const onDeletionChanged = (event: Event) => {
      const detail = (event as CustomEvent<{ success?: number; failed?: number }>).detail
      if ((detail?.success ?? 0) > 0) refreshActorAndWall()
    }
    const onDataChanged = (event: Event) => {
      const path = (event as CustomEvent<{ path?: string }>).detail?.path ?? ''
      if (isUserStateOrPlaybackPath(path)) return
      refreshActorAndWall()
    }
    window.addEventListener(LMM_DELETION_CHANGED_EVENT, onDeletionChanged)
    window.addEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    return () => {
      window.removeEventListener(LMM_DELETION_CHANGED_EVENT, onDeletionChanged)
      window.removeEventListener(LMM_DATA_CHANGED_EVENT, onDataChanged)
    }
  }, [refreshActorAndWall])

  const unlinkMoviesFromActor = useCallback(async (movieIds: number[], fromBatch = false) => {
    if (!actor || !movieIds.length || unlinkingMovies) return
    const confirmed = await appConfirm({
      title: '确认移出关联影片',
      message: movieIds.length === 1
        ? `确定将这 1 部影片从演员「${actor.name}」的关联中移出吗？仅解除数据库中的演员关联，绝不会删除或修改任何影片文件。`
        : `确定将已选的 ${movieIds.length} 部影片从演员「${actor.name}」的关联中移出吗？仅解除数据库中的演员关联，绝不会删除或修改任何影片文件。`,
      confirmText: '移出此演员',
    })
    if (!confirmed) return
    setUnlinkingMovies(true)
    try {
      const result = await bridge.unlinkActorMovies(actor.id, movieIds)
      showToast({ message: result.message || `已从「${actor.name}」移出 ${result.unlinkedCount} 部影片关联。`, severity: 'success' })
      if (fromBatch) clearSelectionRef.current()
      refreshActorAndWall()
    } catch (reason) {
      showToast({ message: (reason as Error).message || '移出关联影片失败。', severity: 'error' })
    } finally {
      setUnlinkingMovies(false)
    }
  }, [actor, refreshActorAndWall, unlinkingMovies])

  const controls = useMovieWallBatchControls({
    resetKey: validActorId ? `actor:${actorId}` : 'actor:invalid',
    onNotice: (message) => { if (message) setNotice(message) },
    onBatchUpdated: refreshActorAndWall,
    enableEditEscape: true,
    hasBlockingModal: Boolean(editOpen) || mergeOpen || Boolean(candidateDialog) || coverPickerOpen || Boolean(pendingAvatarUpload) || Boolean(deletePreview) || Boolean(deleteError),
    extraBatchActions: (_context, selectedIds) => (
      <Button
        size="small"
        variant="outlined"
        color="warning"
        startIcon={<LinkOffRoundedIcon fontSize="small"/>}
        disabled={selectedIds.length === 0 || unlinkingMovies || !actor}
        onClick={() => { void unlinkMoviesFromActor(selectedIds, true) }}
      >
        {unlinkingMovies ? '移出中…' : '移出此演员'}
      </Button>
    ),
  })
  clearSelectionRef.current = controls.clearSelection
  const { selected } = controls

  if (!validActorId || (!loading && (error || !actor))) {
    return <Alert severity="error" action={<Stack direction="row" spacing={.75}>
      {validActorId && <Button color="inherit" size="small" onClick={() => {
        const seq = ++loadSeq.current
        setLoading(true); setError('')
        bridge.actor(actorId)
          .then((value) => { if (seq === loadSeq.current) setActor(value) })
          .catch((reason: Error) => { if (seq === loadSeq.current) setError(reason.message) })
          .finally(() => setLoading(false))
      }}>重试</Button>}
      <Button color="inherit" size="small" onClick={() => navigate(-1)}>返回</Button>
    </Stack>}>{error || '演员不存在。'}</Alert>
  }

  const avatarUrl = actorAvatarUrl(actorId)
  const isCustomActor = actor?.source === 'User'

  const uploadAvatar = async () => {
    if (!actor || uploadingAvatar) return
    setCompletionMessage('')
    setHasActionableConflict(false)
    try {
      const picked = await pickActorAvatarForCrop()
      if (!picked) return
      setPendingAvatarUpload(picked)
    } catch (reason) {
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
    }
  }

  const confirmUploadedAvatar = async (crop: NormalizedCropRect) => {
    if (!actor || !pendingAvatarUpload || uploadingAvatar) return
    setUploadingAvatar(true)
    setCompletionMessage('')
    setHasActionableConflict(false)
    try {
      const result = await commitActorAvatarSelection(actor.id, pendingAvatarUpload, crop)
      if (!result) return
      setPendingAvatarUpload(undefined)
      setAvatarVersion(value => value + 1)
      setCompletionTone('info')
      setCompletionMessage(result.message)
      setNotice('头像已更新')
    } catch (reason) {
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
    } finally {
      setUploadingAvatar(false)
    }
  }

  const openCoverAvatarPicker = async () => {
    if (!actor) return
    setCoverPickerOpen(true)
    setSelectedCoverMovie(undefined)
    setCoverPickerLoading(true)
    setCoverCandidates([])
    try {
      const page = await bridge.advancedSearch({
        query: '',
        actorId: actor.id,
        sort: 'newest',
        limit: 48,
        offset: 0,
      })
      const withCovers = page.items.filter(item => Boolean(item.coverUrl))
      if (withCovers.length > 0) void prefetchMovieImageTickets(withCovers.map(item => item.dataId))
      setCoverCandidates(withCovers)
    } catch (reason) {
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
      setCoverPickerOpen(false)
    } finally {
      setCoverPickerLoading(false)
    }
  }

  const pickMovieCoverAsAvatar = async (movie: MediaItem, crop?: NormalizedCropRect) => {
    if (!actor || uploadingAvatar) return
    setUploadingAvatar(true)
    try {
      const result = await bridge.setActorAvatarFromMovie(actor.id, movie.dataId, crop)
      invalidateActorAvatar(actor.id)
      setAvatarVersion(value => value + 1)
      setCoverPickerOpen(false)
      setSelectedCoverMovie(undefined)
      setHasActionableConflict(false)
      setCompletionTone('info')
      setCompletionMessage(result.message)
      setNotice('已将所选作品封面设为头像')
    } catch (reason) {
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
    } finally {
      setUploadingAvatar(false)
    }
  }

  const scanAndLinkMatched = async () => {
    if (!actor || linkingMatched) return
    setLinkingMatched(true)
    setCompletionMessage('')
    setHasActionableConflict(false)
    setCompletionTone('info')
    try {
      const result = await bridge.linkActorMatchedMovies(actor.id)
      setCompletionTone('info')
      setCompletionMessage(result.message)
      if (result.linkedCount > 0) setWallReloadSignal(value => value + 1)
    } catch (reason) {
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
    } finally {
      setLinkingMatched(false)
    }
  }

  const applyCandidate = async (candidate: ActorProfileCandidate) => {
    if (!actor) return
    setCandidateDialog(undefined)
    setCompleting(true)
    setHasActionableConflict(false)
    try {
      const result = await bridge.applyActorProfile(actor.id, candidate)
      invalidateImageResource({ type: 'actor', id: actor.id, path: `/api/actors/${actor.id}/image?variant=thumbnail` })
      invalidateActorAvatar(actor.id)
      setAvatarVersion(value => value + 1)
      const updatedLabels = translateFieldList(result.updatedFields)
      const conflictLabels = translateFieldList(result.conflicts)
      let message: string
      if (updatedLabels.length > 0 && conflictLabels.length > 0) {
        message = localizeMetadataText(`已补充：${updatedLabels.join('、')}；以下已有字段检测到来源值不同（已保留原值）：${conflictLabels.join('、')}。`)
        setHasActionableConflict(true)
      } else if (updatedLabels.length > 0) {
        message = localizeMetadataText(`已补充：${updatedLabels.join('、')}`)
      } else if (conflictLabels.length > 0) {
        message = `已有资料受到保护，检测到来源值不同：${conflictLabels.join('、')}。`
        setHasActionableConflict(true)
      } else {
        message = '没有需要补充的字段。'
      }
      setCompletionTone('info')
      setCompletionMessage(message)
      try { setActor(await bridge.actor(actor.id)) }
      catch { setCompletionTone('warning'); setCompletionMessage(`${message} 资料刷新失败，请重新打开页面核对。`) }
    } catch (reason) {
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
    } finally {
      setCompleting(false)
    }
  }

  useEffect(() => {
    if (!activeCompleteTaskId || !validActorId) return
    let stopped = false
    let timer: number | undefined
    const controller = new AbortController()
    const terminal = new Set(['Completed', 'CompletedWithErrors', 'CompletedWithWarnings', 'Failed', 'Cancelled'])

    const poll = async () => {
      try {
        const task = await bridge.task(activeCompleteTaskId, controller.signal)
        if (stopped) return
        if (terminal.has(task.status)) {
          setActiveCompleteTaskId(null)
          setCompleting(false)
          invalidateImageResource({ type: 'actor', id: actorId, path: `/api/actors/${actorId}/image?variant=thumbnail` })
          invalidateActorAvatar(actorId)
          setAvatarVersion(value => value + 1)
          const summary = task.resultSummary || task.errorMessage || '演员资料补全任务已结束。'
          const severity = task.status === 'Failed' ? 'error' : task.status === 'Completed' ? 'info' : 'warning'
          setCompletionTone(severity)
          setCompletionMessage(summary)
          showToast({ message: summary, severity: task.status === 'Completed' ? 'success' : severity })
          try { setActor(await bridge.actor(actorId)) } catch { }
          return
        }
      } catch {
        // Keep polling on transient read errors while background task runs.
      }
      if (!stopped) timer = window.setTimeout(() => { void poll() }, 1500)
    }
    timer = window.setTimeout(() => { void poll() }, 900)
    return () => {
      stopped = true
      controller.abort()
      if (timer !== undefined) window.clearTimeout(timer)
    }
  }, [activeCompleteTaskId, actorId, validActorId])

  useEffect(() => {
    if (!activeRecalibrateTaskId || !validActorId) return
    let stopped = false
    let timer: number | undefined
    const controller = new AbortController()
    const terminal = new Set(['Completed', 'CompletedWithErrors', 'CompletedWithWarnings', 'Failed', 'Cancelled'])

    const poll = async () => {
      try {
        const task = await bridge.task(activeRecalibrateTaskId, controller.signal)
        if (stopped) return
        if (terminal.has(task.status)) {
          setActiveRecalibrateTaskId(null)
          setRecalibrating(false)
          const summary = task.resultSummary || task.errorMessage || '按番号校正关联影片任务已结束。'
          const severity = task.status === 'Failed' ? 'error' : task.status === 'Completed' ? 'info' : 'warning'
          setCompletionTone(severity)
          setCompletionMessage(summary)
          showToast({ message: summary, severity: task.status === 'Completed' ? 'success' : severity })
          refreshActorAndWall()
          return
        }
      } catch {
        // Keep polling while background task runs.
      }
      if (!stopped) timer = window.setTimeout(() => { void poll() }, 1500)
    }
    timer = window.setTimeout(() => { void poll() }, 1000)
    return () => {
      stopped = true
      controller.abort()
      if (timer !== undefined) window.clearTimeout(timer)
    }
  }, [activeRecalibrateTaskId, refreshActorAndWall, validActorId])

  const completeProfile = async () => {
    if (!actor || completing) return
    setCompleting(true)
    setCompletionMessage('')
    setHasActionableConflict(false)
    setCompletionTone('info')
    try {
      const launched = await bridge.completeSingleActorProfile(actor.id)
      setActiveCompleteTaskId(launched.taskId)
      const msg = launched.message || `已将「${actor.name}」加入任务中心，正在后台补全资料与头像。`
      setCompletionTone('info')
      setCompletionMessage(msg)
      showToast({ message: msg, severity: 'info' })
    } catch (reason) {
      setCompleting(false)
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
    }
  }

  const recalibrateActorMovies = async () => {
    if (!actor || recalibrating) return
    const confirmed = await appConfirm({
      title: '按番号校正该演员关联影片',
      message: `将按番号向已配置的 Amane / MetaTube / JavBus 重新核对「${actor.name}」名下所有未锁定标准库有番号影片的演员名单（如历史上因串并错绑他人的影片将自动移回真实演员）。绝不修改标题、封面、评分、NFO 或任何磁盘文件。`,
      confirmText: '开始后台校正',
    })
    if (!confirmed) return
    setRecalibrating(true)
    setCompletionMessage('')
    setHasActionableConflict(false)
    try {
      const launched = await bridge.startActorMovieRecalibration([actor.id], false)
      setActiveRecalibrateTaskId(launched.id)
      const msg = launched.alreadyRunning
        ? '已有按番号校正任务正在后台执行，请在任务中心查看进度。'
        : (launched.summary || `已提交「${actor.name}」的关联影片校正任务，正在后台核对。`)
      setCompletionTone('info')
      setCompletionMessage(msg)
      showToast({ message: msg, severity: 'info' })
    } catch (reason) {
      setRecalibrating(false)
      const msg = (reason as Error).message || '提交按番号校正任务失败。'
      setCompletionTone('warning')
      setCompletionMessage(msg)
      showToast({ message: msg, severity: 'warning' })
    }
  }

  const completeProfileWithAi = async () => {
    if (!actor || aiCompleting || completing) return
    setAiCompleting(true)
    setCompletionMessage('')
    setHasActionableConflict(false)
    setCompletionTone('info')
    try {
      const result = await bridge.aiCompleteActorProfile(actor.id)
      if (!result.success) {
        setCompletionTone('warning')
        setCompletionMessage(result.message || 'AI 未能补全演员简介或别名。')
        showToast({ message: result.message || 'AI 未能补全演员简介或别名。', severity: 'warning' })
        return
      }
      if (result.changed) {
        try { setActor(await bridge.actor(actor.id)) } catch { }
      }
      setCompletionTone('info')
      setCompletionMessage(result.message)
      showToast({ message: result.message, severity: result.changed ? 'success' : 'info' })
    } catch (reason) {
      const msg = reason instanceof Error ? reason.message : 'AI 补全演员资料失败。'
      setCompletionTone('error')
      setCompletionMessage(msg)
      showToast({ message: msg, severity: 'error' })
    } finally {
      setAiCompleting(false)
    }
  }

  const refreshAvatar = async () => {
    if (!actor || uploadingAvatar || completing) return
    setUploadingAvatar(true)
    setCompletionMessage('')
    setHasActionableConflict(false)
    try {
      const result = await bridge.refreshActorAvatar(actor.id)
      if (result.downloaded) {
        invalidateImageResource({ type: 'actor', id: actor.id, path: `/api/actors/${actor.id}/image?variant=thumbnail` })
        invalidateActorAvatar(actor.id)
        setAvatarVersion(value => value + 1)
        setCompletionTone('info')
      } else {
        setCompletionTone(result.avatarFetchStatus === 'TransientFailure' ? 'error' : 'warning')
      }
      setCompletionMessage(result.message)
      try { setActor(await bridge.actor(actor.id)) } catch { }
    } catch (reason) {
      setCompletionTone('error')
      setCompletionMessage((reason as Error).message)
    } finally {
      setUploadingAvatar(false)
    }
  }

  const portraitWidth = isMobile ? 84 : 136
  const portraitHeight = isMobile ? 108 : 172

  const toggleActorFavorite = () => {
    if (!actor || uploadingAvatar) return
    const nextFavorite = !actor.isFavorite
    setActor(current => current ? { ...current, isFavorite: nextFavorite } : current)
    bridge.setEntityFavorite('actor', actor.id, nextFavorite)
      .then((result) => setNotice(result.message))
      .catch((reason: Error) => {
        setActor(current => current ? { ...current, isFavorite: !nextFavorite } : current)
        setNotice(reason.message)
      })
  }

  const requestDeleteCurrentActor = async () => {
    if (!actor || deletePending) return
    setDeleteError('')
    setDeleteUnlinkChecked(false)
    try {
      const preview = await bridge.previewDeleteActor(actor.id)
      setDeletePreview({ token: preview.confirmationToken, count: preview.affectedMovies, name: actor.name })
    } catch (reason) {
      setDeleteError((reason as Error).message || '无法获取删除预览。')
    }
  }

  const confirmDeleteCurrentActor = async () => {
    if (!actor || !deletePreview || deletePending) return
    const unlinkMovies = deletePreview.count > 0 && deleteUnlinkChecked
    if (deletePreview.count > 0 && !unlinkMovies) return
    setDeletePending(true)
    try {
      deletedRef.current = true
      const result = await bridge.deleteActor(actor.id, deletePreview.token, unlinkMovies)
      invalidateActorAvatar(actor.id)
      setDeletePreview(null)
      setDeleteUnlinkChecked(false)
      showToast({ message: result.message || `已删除演员「${deletePreview.name}」。`, severity: 'success' })
      navigate('/actors', { replace: true })
    } catch (reason) {
      deletedRef.current = false
      setDeletePreview(null)
      setDeleteError((reason as Error).message || '删除演员失败。')
    } finally {
      setDeletePending(false)
    }
  }

  return <Stack spacing={isMobile ? 1.25 : 2}>
    {/* Converged Top Action Bar */}
    <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center', minWidth: 0 }}>
        <Tooltip title="返回 (Esc)">
          <Button
            size={isMobile ? 'small' : 'medium'}
            variant="outlined"
            startIcon={<ArrowBackRoundedIcon/>}
            onClick={() => navigate(-1)}
          >
            返回
          </Button>
        </Tooltip>
        {!isMobile && actor && (
          <Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', color: 'text.secondary', minWidth: 0 }}>
            <MuiLink component="button" underline="hover" variant="body2" color="text.secondary" onClick={() => navigate('/actors')}>
              演员库
            </MuiLink>
            <Typography variant="body2" color="text.secondary">/</Typography>
            <Typography variant="body2" noWrap sx={{ fontWeight: 700, color: 'text.primary', maxWidth: 260 }}>
              {actor.name}
            </Typography>
          </Stack>
        )}
      </Stack>

      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
        {actor && (isMobile ? (
          <Tooltip title={actor.isFavorite ? '取消收藏演员' : '收藏演员'}>
            <IconButton
              size="small"
              aria-label={actor.isFavorite ? '取消收藏演员' : '收藏演员'}
              onClick={toggleActorFavorite}
              sx={{
                border: 1,
                borderColor: actor.isFavorite ? 'warning.main' : 'divider',
                color: actor.isFavorite ? 'warning.main' : 'text.secondary',
                borderRadius: 2,
              }}
            >
              {actor.isFavorite ? <StarRoundedIcon fontSize="small"/> : <StarBorderRoundedIcon fontSize="small"/>}
            </IconButton>
          </Tooltip>
        ) : (
          <Button
            variant={actor.isFavorite ? 'contained' : 'outlined'}
            color={actor.isFavorite ? 'warning' : 'inherit'}
            startIcon={actor.isFavorite ? <StarRoundedIcon/> : <StarBorderRoundedIcon/>}
            onClick={toggleActorFavorite}
          >
            {actor.isFavorite ? '已收藏' : '收藏'}
          </Button>
        ))}
        {isCustomActor ? (
          <Button
            size={isMobile ? 'small' : 'medium'}
            variant="contained"
            startIcon={<AddAPhotoRoundedIcon/>}
            disabled={uploadingAvatar || !actor}
            onClick={() => void uploadAvatar()}
          >
            {uploadingAvatar ? '上传中…' : '上传头像'}
          </Button>
        ) : (
          <Button
            size={isMobile ? 'small' : 'medium'}
            variant="contained"
            startIcon={<AutoFixHighRoundedIcon/>}
            disabled={completing || aiCompleting || !actor}
            onClick={() => void completeProfile()}
          >
            {completing ? '后台补全中…' : '补全缺失资料与头像'}
          </Button>
        )}
        <Button
          size={isMobile ? 'small' : 'medium'}
          variant="outlined"
          startIcon={aiCompleting ? <CircularProgress size={14}/> : <AutoAwesomeRoundedIcon/>}
          disabled={aiCompleting || completing || !actor}
          onClick={() => void completeProfileWithAi()}
        >
          {aiCompleting ? 'AI 补全中…' : 'AI 补全简介/别名'}
        </Button>
        {!isMobile && (
          <Button
            variant="outlined"
            startIcon={<CollectionsRoundedIcon/>}
            disabled={uploadingAvatar || !actor}
            onClick={() => void openCoverAvatarPicker()}
          >
            从关联作品选封面
          </Button>
        )}
        {!isMobile && (
          <Button
            variant="outlined"
            startIcon={<EditRoundedIcon/>}
            disabled={!actor}
            onClick={() => setEditOpen(true)}
          >
            编辑资料
          </Button>
        )}
        <Tooltip title="更多操作">
          <IconButton
            size={isMobile ? 'small' : 'medium'}
            aria-label="演员更多操作"
            onClick={(event) => setMoreMenuAnchor(event.currentTarget)}
            sx={{ border: 1, borderColor: 'divider', borderRadius: 2 }}
          >
            <MoreVertRoundedIcon fontSize="small"/>
          </IconButton>
        </Tooltip>
      </Stack>
    </Stack>

    <Menu anchorEl={moreMenuAnchor} open={Boolean(moreMenuAnchor)} onClose={() => setMoreMenuAnchor(null)}>
      {isMobile && (
        <MenuItem disabled={!actor} onClick={() => { setMoreMenuAnchor(null); setEditOpen(true) }}>
          <ListItemIcon sx={{ minWidth: 32 }}><EditRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary="编辑资料"/>
        </MenuItem>
      )}
      {isCustomActor && (
        <MenuItem disabled={completing || !actor} onClick={() => { setMoreMenuAnchor(null); void completeProfile() }}>
          <ListItemIcon sx={{ minWidth: 32 }}><AutoFixHighRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary={completing ? '正在检查来源…' : '联网补全日系资料'}/>
        </MenuItem>
      )}
      {!isCustomActor && (
        <MenuItem disabled={uploadingAvatar || !actor} onClick={() => { setMoreMenuAnchor(null); void uploadAvatar() }}>
          <ListItemIcon sx={{ minWidth: 32 }}><AddAPhotoRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary={uploadingAvatar ? '上传中…' : '上传头像'}/>
        </MenuItem>
      )}
      {isMobile && (
        <MenuItem disabled={uploadingAvatar || !actor} onClick={() => { setMoreMenuAnchor(null); void openCoverAvatarPicker() }}>
          <ListItemIcon sx={{ minWidth: 32 }}><CollectionsRoundedIcon fontSize="small"/></ListItemIcon>
          <ListItemText primary="从作品选头像"/>
        </MenuItem>
      )}
      <MenuItem disabled={uploadingAvatar || completing || !actor} onClick={() => { setMoreMenuAnchor(null); void refreshAvatar() }}>
        <ListItemIcon sx={{ minWidth: 32 }}><RefreshRoundedIcon fontSize="small"/></ListItemIcon>
        <ListItemText primary="重新拉取头像"/>
      </MenuItem>
      <Divider/>
      <MenuItem disabled={linkingMatched || !actor} onClick={() => { setMoreMenuAnchor(null); void scanAndLinkMatched() }}>
        <ListItemIcon sx={{ minWidth: 32 }}><LinkRoundedIcon fontSize="small"/></ListItemIcon>
        <ListItemText primary={linkingMatched ? '扫描关联中…' : '扫描关联匹配影片'}/>
      </MenuItem>
      <MenuItem disabled={recalibrating || !actor} onClick={() => { setMoreMenuAnchor(null); void recalibrateActorMovies() }}>
        <ListItemIcon sx={{ minWidth: 32 }}><RestoreRoundedIcon fontSize="small"/></ListItemIcon>
        <ListItemText primary={recalibrating ? '按番号校正中…' : '按番号校正关联影片'}/>
      </MenuItem>
      <MenuItem
        disabled={!actor || mergingActor}
        onClick={() => {
          setMoreMenuAnchor(null)
          setMergeQuery('')
          setMergeTarget(null)
          setMergePrimaryName('')
          setMergeError('')
          setMergeOpen(true)
        }}
      >
        <ListItemIcon sx={{ minWidth: 32 }}><CallMergeRoundedIcon fontSize="small"/></ListItemIcon>
        <ListItemText primary="合并到其他演员…"/>
      </MenuItem>
      <Divider/>
      <MenuItem
        disabled={!actor || deletePending}
        onClick={() => { setMoreMenuAnchor(null); void requestDeleteCurrentActor() }}
        sx={{ color: 'error.main' }}
      >
        <ListItemIcon sx={{ minWidth: 32, color: 'error.main' }}><DeleteOutlineRoundedIcon fontSize="small"/></ListItemIcon>
        <ListItemText primary="删除演员…"/>
      </MenuItem>
    </Menu>

    {completionMessage && (
      <Alert
        severity={completionTone}
        onClose={() => { setCompletionMessage(''); setHasActionableConflict(false) }}
        action={hasActionableConflict && actor ? (
          <Button color="inherit" size="small" onClick={() => setEditOpen(true)}>
            编辑核对
          </Button>
        ) : (activeCompleteTaskId || activeRecalibrateTaskId) ? (
          <Button color="inherit" size="small" onClick={() => navigate('/tasks')}>
            查看任务中心
          </Button>
        ) : undefined}
      >
        {completionMessage}
      </Alert>
    )}

    {/* Compact Portrait Hero Card */}
    <Paper variant="outlined" sx={isMobile ? { p: 1.5, borderRadius: 2.5, position: 'relative', overflow: 'hidden' } : { p: 2.5, borderRadius: 3, position: 'relative', overflow: 'hidden' }}>
      {!isMobile && actor && (
        <Box aria-hidden="true" sx={{ position: 'absolute', inset: 0, pointerEvents: 'none', zIndex: 0, overflow: 'hidden' }}>
          <Box sx={{ position: 'absolute', inset: -24, filter: 'blur(42px) saturate(140%)', transform: 'scale(1.12)', opacity: (theme) => theme.palette.mode === 'dark' ? 0.18 : 0.08 }}>
            <SmartImage src={avatarUrl} alt="" eager fit="cover" bgcolor="transparent"/>
          </Box>
          <Box sx={(theme) => ({
            position: 'absolute',
            inset: 0,
            background: theme.palette.mode === 'dark'
              ? 'linear-gradient(180deg, rgba(19,24,35,.6) 0%, #131823 85%)'
              : 'linear-gradient(180deg, rgba(255,255,255,.7) 0%, #ffffff 85%)',
          })}/>
        </Box>
      )}

      <Box sx={{ position: 'relative', zIndex: 1 }}>
        {actor ? (
          <Box sx={{
            display: 'grid',
            gridTemplateColumns: isMobile ? `${portraitWidth}px minmax(0, 1fr)` : { xs: '1fr', md: `${portraitWidth}px minmax(0, 1fr)` },
            gap: isMobile ? 1.5 : 2.5,
            alignItems: 'start',
          }}>
            {/* Portrait Vertical Card Avatar with Camera Menu */}
            <Box sx={{ position: 'relative', width: portraitWidth, height: portraitHeight, mx: isMobile ? 0 : { xs: 'auto', md: 0 } }}>
              <ResourceAvatar
                key={avatarVersion}
                variant="rounded"
                src={avatarUrl}
                alt={actor.name}
                onClick={(event) => setAvatarMenuAnchor(event.currentTarget)}
                sx={{
                  width: portraitWidth,
                  height: portraitHeight,
                  borderRadius: isMobile ? 2 : 2.5,
                  bgcolor: 'action.selected',
                  color: 'text.secondary',
                  border: 1,
                  borderColor: 'divider',
                  boxShadow: (theme) => theme.palette.mode === 'dark' ? '0 10px 26px rgba(0,0,0,.35)' : '0 6px 20px rgba(15,23,42,.1)',
                  fontSize: isMobile ? 28 : 42,
                  fontWeight: 800,
                  cursor: uploadingAvatar ? 'progress' : 'pointer',
                }}
              >
                {actor.name.slice(0, 1)}
              </ResourceAvatar>
              <Tooltip title="更换头像">
                <IconButton
                  size="small"
                  aria-label="更换头像"
                  disabled={uploadingAvatar}
                  onClick={(event) => setAvatarMenuAnchor(event.currentTarget)}
                  sx={{
                    position: 'absolute',
                    right: -6,
                    bottom: -6,
                    bgcolor: 'background.paper',
                    border: 1,
                    borderColor: 'divider',
                    boxShadow: 2,
                    '&:hover': { bgcolor: 'background.paper', borderColor: 'primary.main', color: 'primary.main' },
                  }}
                >
                  <AddAPhotoRoundedIcon sx={{ fontSize: 16 }}/>
                </IconButton>
              </Tooltip>
              <Menu anchorEl={avatarMenuAnchor} open={Boolean(avatarMenuAnchor)} onClose={() => setAvatarMenuAnchor(null)}>
                <MenuItem disabled={uploadingAvatar} onClick={() => { setAvatarMenuAnchor(null); void uploadAvatar() }}>
                  <ListItemIcon sx={{ minWidth: 32 }}><AddAPhotoRoundedIcon fontSize="small"/></ListItemIcon>
                  <ListItemText primary="上传本地图片…"/>
                </MenuItem>
                <MenuItem disabled={uploadingAvatar} onClick={() => { setAvatarMenuAnchor(null); void openCoverAvatarPicker() }}>
                  <ListItemIcon sx={{ minWidth: 32 }}><CollectionsRoundedIcon fontSize="small"/></ListItemIcon>
                  <ListItemText primary="从关联作品选封面"/>
                </MenuItem>
                <MenuItem disabled={uploadingAvatar || completing} onClick={() => { setAvatarMenuAnchor(null); void refreshAvatar() }}>
                  <ListItemIcon sx={{ minWidth: 32 }}><RefreshRoundedIcon fontSize="small"/></ListItemIcon>
                  <ListItemText primary="重新联网拉取"/>
                </MenuItem>
              </Menu>
            </Box>

            {/* Right Identity + Dense Attributes + Overflow-Aware Bio */}
            <Stack spacing={1.25} sx={{ minWidth: 0 }}>
              {/* Name + Copy + SourceUrl + Status */}
              <Stack direction="row" spacing={0.75} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                <Typography variant={isMobile ? 'h6' : 'h5'} sx={{ fontWeight: 850, overflowWrap: 'anywhere' }}>
                  {actor.name}
                </Typography>
                <Tooltip title="复制姓名">
                  <IconButton size="small" aria-label="复制姓名" onClick={() => copyActorName(actor.name)} sx={{ color: 'text.secondary' }}>
                    <ContentCopyRoundedIcon sx={{ fontSize: 16 }}/>
                  </IconButton>
                </Tooltip>
                {isSafeHttpUrl(actor.sourceUrl) && (
                  <Button
                    size="small"
                    variant="outlined"
                    component="a"
                    href={actor.sourceUrl!.trim()}
                    target="_blank"
                    rel="noopener noreferrer"
                    endIcon={<OpenInNewRoundedIcon sx={{ fontSize: '14px !important' }}/>}
                    sx={{ py: 0.25, px: 1, minHeight: 26, fontSize: '0.75rem' }}
                  >
                    来源页
                  </Button>
                )}
                {actor.avatarFetchStatus === 'NoSource' && <StatusBadge tone="neutral" label="无可用头像源（批量已跳过）"/>}
                {actor.avatarFetchStatus === 'InvalidPlaceholder' && <StatusBadge tone="warning" label="已拦截占位图（批量已跳过）"/>}
              </Stack>

              {/* Capped + Expandable Alias Chips */}
              {aliases.length > 0 && (
                <Box sx={aliasesExpanded ? { maxHeight: 220, overflowY: 'auto', pr: 0.5 } : undefined}>
                  <Stack direction="row" spacing={0.6} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                    <Typography variant="caption" color="text.secondary" sx={{ fontWeight: 700, flexShrink: 0 }}>
                      别名
                    </Typography>
                    {visibleAliases.map((alias) => (
                      <Tooltip key={alias} title={alias} enterDelay={300}>
                        <Chip
                          size="small"
                          variant="outlined"
                          label={alias}
                          sx={{
                            color: 'text.secondary',
                            maxWidth: isMobile ? 160 : 220,
                            '& .MuiChip-label': {
                              overflow: 'hidden',
                              textOverflow: 'ellipsis',
                              whiteSpace: 'nowrap',
                            },
                          }}
                        />
                      </Tooltip>
                    ))}
                    {hasHiddenAliases && (
                      <Tooltip title={aliasesExpanded ? '收起别名列表' : `展开全部 ${aliases.length} 个别名`}>
                        <Chip
                          clickable
                          size="small"
                          color="primary"
                          variant="outlined"
                          icon={aliasesExpanded ? <ExpandLessRoundedIcon sx={{ fontSize: 16 }}/> : <ExpandMoreRoundedIcon sx={{ fontSize: 16 }}/>}
                          label={aliasesExpanded ? '收起' : `+${hiddenAliasCount} 展开`}
                          onClick={() => setAliasesExpanded(value => !value)}
                          sx={{ fontWeight: 700 }}
                        />
                      </Tooltip>
                    )}
                  </Stack>
                </Box>
              )}

              {actor.avatarFetchReason && (actor.avatarFetchStatus === 'NoSource' || actor.avatarFetchStatus === 'InvalidPlaceholder') && (
                <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                  {actor.avatarFetchReason}
                </Typography>
              )}

              {/* Structured Attribute Pills */}
              {attributes.length > 0 ? (
                <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.85 }}>
                  {attributes.map((item) => (
                    <Paper
                      key={item.label}
                      variant="outlined"
                      sx={{
                        px: 1.15,
                        py: 0.6,
                        borderRadius: 1.75,
                        display: 'inline-flex',
                        alignItems: 'center',
                        gap: 0.75,
                        maxWidth: '100%',
                        bgcolor: 'action.hover',
                      }}
                    >
                      <Box sx={{ color: 'primary.main', display: 'inline-flex', alignItems: 'center', flexShrink: 0 }}>{item.icon}</Box>
                      <Typography variant="caption" color="text.secondary" sx={{ flexShrink: 0 }}>{item.label}</Typography>
                      <Tooltip title={item.value} enterDelay={300}>
                        <Typography noWrap variant="body2" sx={{ fontWeight: 700, fontSize: '0.8rem', maxWidth: isMobile ? 180 : 240 }}>
                          {item.value}
                        </Typography>
                      </Tooltip>
                    </Paper>
                  ))}
                </Box>
              ) : !actor.description?.trim() ? (
                <Paper variant="outlined" sx={{ px: 1.5, py: 1, borderRadius: 2, borderStyle: 'dashed', display: 'flex', flexWrap: 'wrap', alignItems: 'center', justifyContent: 'space-between', gap: 1 }}>
                  <Typography variant="body2" color="text.secondary">
                    暂无出生日期、身高、三围或简介等档案资料。
                  </Typography>
                  <Stack direction="row" spacing={1}>
                    {!isCustomActor && (
                      <Button size="small" variant="contained" disabled={completing} onClick={() => void completeProfile()}>
                        立即联网补全
                      </Button>
                    )}
                    <Button size="small" variant="outlined" onClick={() => setEditOpen(true)}>
                      手动填写
                    </Button>
                  </Stack>
                </Paper>
              ) : null}

              {/* 3-Line Fixed-Height Bio with Overflow-Only Expand */}
              {actor.description?.trim() && (
                <Box sx={{ maxWidth: 780 }}>
                  <Typography
                    ref={bioRef}
                    variant="body2"
                    color="text.secondary"
                    sx={{
                      lineHeight: 1.65,
                      whiteSpace: 'pre-wrap',
                      overflowWrap: 'anywhere',
                      ...(bioExpanded ? {} : {
                        display: '-webkit-box',
                        WebkitLineClamp: 3,
                        WebkitBoxOrient: 'vertical',
                        overflow: 'hidden',
                      }),
                    }}
                  >
                    {actor.description}
                  </Typography>
                  {bioOverflowing && (
                    <Button
                      size="small"
                      variant="text"
                      endIcon={bioExpanded ? <ExpandLessRoundedIcon fontSize="small"/> : <ExpandMoreRoundedIcon fontSize="small"/>}
                      onClick={() => setBioExpanded(value => !value)}
                      sx={{ mt: 0.25, px: 0.5, py: 0, minHeight: 24, fontSize: '0.78rem', fontWeight: 700 }}
                    >
                      {bioExpanded ? '收起' : '展开'}
                    </Button>
                  )}
                </Box>
              )}
            </Stack>
          </Box>
        ) : (
          <Box sx={{ minHeight: isMobile ? 96 : 160, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
        )}
      </Box>
    </Paper>

    <MovieWall
      key={actorId}
      title="该演员所有影片"
      description={(total) => `共 ${total} 部影片`}
      stateKey={`lmm.actor.${actorId}.movies`}
      defaults={movieWallDefaults}
      defaultLabel={actor ? <StatusBadge tone="info" label={`演员：${actor.name}`}/> : undefined}
      emptyTitle="暂无关联影片"
      emptyDescription="当前没有关联到该演员的影片，可点击右上角更多菜单中的“扫描关联匹配影片”自动从库内匹配。"
      reloadSignal={wallReloadSignal}
      selectable={controls.editMode}
      selectedIds={selected}
      onSelect={controls.handleSelectMovie}
      onContextMenu={controls.openContextMenu}
      onOpenItem={controls.handleOpenMovie}
      primaryActions={controls.buildPrimaryActions}
      batchBar={controls.renderBatchBar}
    />
    <MovieWallContextOverlay
      controls={controls}
      showSingleRename
      extraSingleMenu={(item) => [
        <MenuItem
          key="unlink-from-actor"
          disabled={unlinkingMovies || !actor}
          onClick={() => {
            controls.closeContextMenu()
            void unlinkMoviesFromActor([item.dataId], false)
          }}
        >
          移出此演员
        </MenuItem>,
      ]}
      extraBatchMenuAfterRename={[
        <MenuItem
          key="batch-unlink-from-actor"
          disabled={unlinkingMovies || !actor || selected.length === 0}
          onClick={() => {
            controls.closeContextMenu()
            void unlinkMoviesFromActor([...selected], true)
          }}
        >
          移出此演员 ({selected.length})
        </MenuItem>,
      ]}
    />

    <Dialog open={Boolean(candidateDialog)} onClose={() => setCandidateDialog(undefined)} fullWidth maxWidth="sm">
      <DialogTitle>选择演员资料候选</DialogTitle>
      <DialogContent dividers>
        <Typography variant="body2" color="text.secondary" sx={{ mb: 1 }}>检测到多个匹配候选，点击要应用的候选资料：</Typography>
        <List disablePadding>
          {(candidateDialog ?? []).map((candidate, index) => (
            <ListItemButton key={`${candidate.source}-${candidate.matchedName}-${index}`} onClick={() => void applyCandidate(candidate)} sx={{ borderRadius: 1, mb: .5, border: 1, borderColor: 'divider' }}>
              <ListItemText
                primary={`${candidate.matchedName} · ${candidate.source}`}
                secondary={[
                  candidate.profile.aliases?.length && `别名：${candidate.profile.aliases.slice(0, 5).join(' / ')}${candidate.profile.aliases.length > 5 ? ` 等 ${candidate.profile.aliases.length} 个` : ''}`,
                  candidate.profile.birthDate && `生日：${candidate.profile.birthDate.slice(0, 10)}`,
                  candidate.profile.heightCm && `身高：${candidate.profile.heightCm}cm`,
                  candidate.profile.cup && `罩杯：${candidate.profile.cup}`,
                  candidate.profile.measurements && `三围：${candidate.profile.measurements}`,
                  candidate.profile.bloodType && `血型：${candidate.profile.bloodType}型`,
                  candidate.profile.debutDate && `出道：${candidate.profile.debutDate}`,
                ].filter(Boolean).join(' · ') || '点击应用该来源资料'}
              />
            </ListItemButton>
          ))}
        </List>
      </DialogContent>
      <DialogActions sx={{ flexWrap: 'wrap', gap: 1 }}><Button onClick={() => setCandidateDialog(undefined)}>取消</Button></DialogActions>
    </Dialog>

    <Dialog open={coverPickerOpen} onClose={() => { if (!uploadingAvatar) { setCoverPickerOpen(false); setSelectedCoverMovie(undefined) } }} fullWidth maxWidth="md">
      <DialogTitle>{selectedCoverMovie ? '调整头像裁切区域' : '从关联作品封面选用头像'}</DialogTitle>
      <DialogContent dividers>
        {selectedCoverMovie ? (
          <ActorAvatarCropper
            imageUrl={selectedCoverMovie.coverUrl || ''}
            title={selectedCoverMovie.title || selectedCoverMovie.code || `#${selectedCoverMovie.dataId}`}
            busy={uploadingAvatar}
            onBack={() => setSelectedCoverMovie(undefined)}
            onConfirm={(crop) => void pickMovieCoverAsAvatar(selectedCoverMovie, crop)}
          />
        ) : coverPickerLoading ? (
          <Box sx={{ minHeight: 160, display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
        ) : coverCandidates.length === 0 ? (
          <Alert severity="info">该演员关联的影片暂无可用封面或截图，请直接点击“上传本地图片”选择图片。</Alert>
        ) : (
          <Box sx={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(150px, 1fr))', gap: 1.25 }}>
            {coverCandidates.map((item) => (
              <Card key={item.dataId} variant="outlined">
                <CardActionArea disabled={uploadingAvatar} onClick={() => setSelectedCoverMovie(item)}>
                  <Box sx={{ width: '100%', aspectRatio: '3 / 4', overflow: 'hidden', bgcolor: 'action.hover' }}>
                    <SmartImage src={item.coverUrl} alt={item.title || item.code} fit="cover" position="center 18%"/>
                  </Box>
                  <CardContent sx={{ p: 1, '&:last-child': { pb: 1 } }}>
                    <Typography noWrap variant="caption" sx={{ fontWeight: 700, display: 'block' }} title={item.title || item.code}>
                      {item.title || item.code || `#${item.dataId}`}
                    </Typography>
                  </CardContent>
                </CardActionArea>
              </Card>
            ))}
          </Box>
        )}
      </DialogContent>
      {!selectedCoverMovie && <DialogActions sx={{ flexWrap: 'wrap', gap: 1 }}><Button disabled={uploadingAvatar} onClick={() => { setCoverPickerOpen(false); setSelectedCoverMovie(undefined) }}>关闭</Button></DialogActions>}
    </Dialog>

    <Dialog open={Boolean(pendingAvatarUpload)} onClose={() => { if (!uploadingAvatar) setPendingAvatarUpload(undefined) }} fullWidth maxWidth="md">
      <DialogTitle>调整头像裁切区域</DialogTitle>
      <DialogContent dividers>
        {pendingAvatarUpload && (
          <ActorAvatarCropper
            imageUrl={pendingAvatarUpload.previewUrl}
            title={pendingAvatarUpload.fileName}
            busy={uploadingAvatar}
            onBack={() => void uploadAvatar()}
            onConfirm={(crop) => void confirmUploadedAvatar(crop)}
          />
        )}
      </DialogContent>
    </Dialog>

    <ActorEditDialog
      actor={actor}
      open={editOpen}
      avatarUrl={avatarUrl}
      avatarVersion={avatarVersion}
      uploadingAvatar={uploadingAvatar}
      completing={completing}
      linkingMatched={linkingMatched}
      onUploadAvatar={uploadAvatar}
      onOpenCoverPicker={openCoverAvatarPicker}
      onRefreshAvatar={refreshAvatar}
      onScanMatched={scanAndLinkMatched}
      onClose={() => setEditOpen(false)}
      onSaved={(updated, linkedMessage, linkedCount) => {
        setActor(updated)
        setHasActionableConflict(false)
        setCompletionTone('info')
        setCompletionMessage(linkedMessage ? `演员资料已保存；${linkedMessage}` : '演员资料已保存。')
        if ((linkedCount ?? 0) > 0) setWallReloadSignal(value => value + 1)
      }}
      onError={(message) => { setCompletionTone('error'); setCompletionMessage(message) }}
    />

    <Dialog
      open={mergeOpen}
      onClose={() => { if (!mergingActor) setMergeOpen(false) }}
      fullWidth
      maxWidth="sm"
    >
      <DialogTitle>合并演员「{actor?.name}」</DialogTitle>
      <DialogContent dividers>
        <Stack spacing={2}>
          <Alert severity="info">
            将当前演员与目标演员合并为同一档案：关联影片、别名、档案字段、头像与收藏都会自动合并去重，不删任何影片文件。
          </Alert>
          {mergeError && <Alert severity="error" onClose={() => setMergeError('')}>{mergeError}</Alert>}
          <TextField
            autoFocus
            fullWidth
            size="small"
            label="搜索要合并的目标演员（支持姓名或别名）"
            placeholder="输入目标演员姓名或别名…"
            value={mergeQuery}
            onChange={(event) => setMergeQuery(event.target.value)}
            slotProps={{
              input: {
                endAdornment: mergeSearching ? (
                  <InputAdornment position="end"><CircularProgress size={16}/></InputAdornment>
                ) : undefined,
              },
            }}
          />
          <Paper variant="outlined" sx={{ maxHeight: 240, overflow: 'auto', borderRadius: 2 }}>
            {mergeResults.length === 0 ? (
              <Box sx={{ p: 2, textAlign: 'center' }}>
                <Typography variant="body2" color="text.secondary">
                  {mergeSearching ? '搜索中…' : '未找到其他匹配演员'}
                </Typography>
              </Box>
            ) : (
              <List dense disablePadding>
                {mergeResults.map((candidate) => {
                  const selected = mergeTarget?.id === candidate.id
                  return (
                    <ListItemButton
                      key={candidate.id}
                      selected={selected}
                      onClick={() => {
                        setMergeTarget(candidate)
                        setMergePrimaryName(candidate.name)
                        setMergeError('')
                      }}
                    >
                      <ListItemIcon sx={{ minWidth: 42 }}>
                        <ResourceAvatar
                          src={candidate.imageUrl || actorAvatarUrl(candidate.id)}
                          alt={candidate.name}
                          sx={{ width: 32, height: 32 }}
                        >
                          {candidate.name.slice(0, 1)}
                        </ResourceAvatar>
                      </ListItemIcon>
                      <ListItemText
                        primary={candidate.name}
                        secondary={`${candidate.movieCount} 部影片`}
                      />
                    </ListItemButton>
                  )
                })}
              </List>
            )}
          </Paper>
          {mergeTarget && actor && (
            <Stack spacing={1}>
              <TextField
                fullWidth
                size="small"
                label="合并后保留的主名称"
                value={mergePrimaryName}
                onChange={(event) => setMergePrimaryName(event.target.value)}
                helperText="另一方的名称会自动写入别名，后续同步与查重均可识别。"
              />
              <Stack direction="row" spacing={1} sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
                <Typography variant="caption" color="text.secondary">快捷选用：</Typography>
                <Chip
                  size="small"
                  label={`保留目标名：${mergeTarget.name}`}
                  color={mergePrimaryName.trim() === mergeTarget.name ? 'primary' : 'default'}
                  onClick={() => setMergePrimaryName(mergeTarget.name)}
                />
                <Chip
                  size="small"
                  label={`保留当前名：${actor.name}`}
                  color={mergePrimaryName.trim() === actor.name ? 'primary' : 'default'}
                  onClick={() => setMergePrimaryName(actor.name)}
                />
              </Stack>
            </Stack>
          )}
        </Stack>
      </DialogContent>
      <DialogActions sx={{ px: 2.5, py: 1.5 }}>
        <Button disabled={mergingActor} onClick={() => setMergeOpen(false)}>取消</Button>
        <Button
          variant="contained"
          disabled={!actor || !mergeTarget || !mergePrimaryName.trim() || mergingActor}
          onClick={async () => {
            if (!actor || !mergeTarget || !mergePrimaryName.trim()) return
            setMergingActor(true)
            setMergeError('')
            try {
              const result = await bridge.mergeActors([actor.id, mergeTarget.id], mergePrimaryName.trim())
              invalidateActorAvatar(actor.id)
              invalidateActorAvatar(mergeTarget.id)
              invalidateActorAvatar(result.targetId)
              setMergeOpen(false)
              showToast({ message: result.message || '已合并演员档案。', severity: 'success' })
              if (result.targetId === actor.id) {
                const refreshed = await bridge.actor(actor.id)
                setActor(refreshed)
                setAvatarVersion((v) => v + 1)
                setWallReloadSignal((v) => v + 1)
              } else {
                navigate(`/actors/${result.targetId}`, { replace: true })
              }
            } catch (reason) {
              setMergeError(reason instanceof Error ? reason.message : '合并演员失败。')
            } finally {
              setMergingActor(false)
            }
          }}
        >
          {mergingActor ? '合并中…' : '确认合并'}
        </Button>
      </DialogActions>
    </Dialog>

    <Dialog
      open={Boolean(deletePreview || deleteError)}
      onClose={() => { if (!deletePending) { setDeletePreview(null); setDeleteError('') } }}
      fullWidth
      maxWidth="xs"
    >
      <DialogTitle>{deleteError ? '无法删除演员' : '删除演员'}</DialogTitle>
      <DialogContent dividers>
        <DialogContentText>
          {deletePending
            ? '正在处理，请稍候…'
            : deleteError || (deletePreview && deletePreview.count > 0
              ? `演员「${deletePreview.name}」当前关联 ${deletePreview.count} 部影片。如需删除该演员卡，请勾选下方确认解除关联（仅删除演员卡与关联关系，绝不删除或修改任何影片文件）。`
              : `确定删除演员「${deletePreview?.name ?? ''}」吗？当前没有关联影片，仅删除演员档案与缓存头像，不影响任何影片文件。`)}
        </DialogContentText>
        {!deletePending && !deleteError && deletePreview && deletePreview.count > 0 && (
          <FormControlLabel
            sx={{ mt: 1.5, alignItems: 'flex-start' }}
            control={<Checkbox size="small" checked={deleteUnlinkChecked} onChange={(e) => setDeleteUnlinkChecked(e.target.checked)} sx={{ pt: 0.25 }}/>}
            label={<Typography variant="body2">解除全部影片关联并删除（仅删演员卡与关联，绝不动影片文件）</Typography>}
          />
        )}
      </DialogContent>
      <DialogActions>
        {deleteError ? (
          <Button onClick={() => setDeleteError('')}>关闭</Button>
        ) : (
          <>
            <Button disabled={deletePending} onClick={() => setDeletePreview(null)}>取消</Button>
            <Button
              color="error"
              variant="contained"
              disabled={deletePending || Boolean(deletePreview && deletePreview.count > 0 && !deleteUnlinkChecked)}
              onClick={() => void confirmDeleteCurrentActor()}
            >
              {deletePending ? '删除中…' : (deletePreview && deletePreview.count > 0 ? '解除关联并删除' : '确认删除')}
            </Button>
          </>
        )}
      </DialogActions>
    </Dialog>
  </Stack>
}
