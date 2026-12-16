import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded'
import LanguageRoundedIcon from '@mui/icons-material/LanguageRounded'
import LockRoundedIcon from '@mui/icons-material/LockRounded'
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded'
import { Alert, Box, Button, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle, FormControl, InputLabel, MenuItem, Paper, Select, Stack, Switch, TextField, Typography } from '@mui/material'
import { useEffect, useState } from 'react'
import { accessLock, ACCESS_LOCK_CHANGED_EVENT, type AccessLockStatus } from '@/services/accessLock'
import { bridge } from '@/services/bridge'
import type { DirectWebAccessStatus } from '@/types/media'
import { copyTextToClipboard } from '@/utils/clipboard'

const presets = [
  '你最喜欢的一部电影是？',
  '你第一只宠物的名字是？',
  '你最喜欢的城市是？',
  '你小学班主任的名字是？',
  '你最喜欢的一本书是？',
  '你第一次旅行的目的地是？',
]
const custom = '自定义密保问题…'

export function AccessLockSettingsSection() {
  const [status, setStatus] = useState<AccessLockStatus>()
  const [loading, setLoading] = useState(true)
  const [loadError, setLoadError] = useState('')
  const [open, setOpen] = useState(false)
  const [currentPassword, setCurrentPassword] = useState('')
  const [password, setPassword] = useState('')
  const [confirmPassword, setConfirmPassword] = useState('')
  const [questionChoice, setQuestionChoice] = useState(presets[0])
  const [customQuestion, setCustomQuestion] = useState('')
  const [answer, setAnswer] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  const [directWeb, setDirectWeb] = useState<DirectWebAccessStatus>()
  const [directWebBusy, setDirectWebBusy] = useState(false)
  const [directWebError, setDirectWebError] = useState('')
  const [directWebNotice, setDirectWebNotice] = useState('')

  const refresh = async () => {
    setLoading(true)
    setLoadError('')
    try {
      setStatus(await accessLock.status())
    } catch (reason) {
      setStatus(undefined)
      setLoadError(reason instanceof Error ? reason.message : '无法读取访问密码锁状态。')
    } finally {
      setLoading(false)
    }
    bridge.directWebAccessStatus()
      .then((res) => { setDirectWeb(res); setDirectWebError('') })
      .catch(() => { /* optional fnOS-only capability */ })
  }
  useEffect(() => { void refresh() }, [])

  const toggleDirectWeb = async (nextEnabled: boolean) => {
    if (directWebBusy) return
    setDirectWebBusy(true)
    setDirectWebError('')
    setDirectWebNotice('')
    try {
      const updated = await bridge.setDirectWebAccess(nextEnabled)
      setDirectWeb(updated)
      setDirectWebNotice(updated.message ?? (nextEnabled ? '独立网页直连已开启。' : '独立网页直连已关闭。'))
    } catch (reason) {
      setDirectWebError(reason instanceof Error ? reason.message : '更新独立网页直连开关失败。')
    } finally {
      setDirectWebBusy(false)
    }
  }

  const directWebUrl = directWeb?.port
    ? `http://${window.location.hostname || '127.0.0.1'}:${directWeb.port}`
    : ''

  const copyDirectWebUrl = async () => {
    if (!directWebUrl) return
    const copied = await copyTextToClipboard(directWebUrl)
    setDirectWebNotice(copied ? `已复制直连地址：${directWebUrl}` : `当前浏览器限制自动复制，请手动复制：${directWebUrl}`)
  }

  const save = async () => {
    setBusy(true); setError(''); setNotice('')
    const question = questionChoice === custom ? customQuestion.trim() : questionChoice
    try {
      await accessLock.configure(password, confirmPassword, question, answer, status?.enabled ? currentPassword : undefined)
      setOpen(false); setNotice(status?.enabled ? '访问密码与密保已更新。' : '访问密码锁已开启。')
      await refresh()
      window.dispatchEvent(new Event(ACCESS_LOCK_CHANGED_EVENT))
    } catch (reason) { setError(reason instanceof Error ? reason.message : '保存失败。') }
    finally { setBusy(false) }
  }
  const disable = async () => {
    if (!currentPassword) { setError('请先输入当前访问密码。'); return }
    setBusy(true); setError('')
    try {
      await accessLock.disable(currentPassword)
      setOpen(false); setNotice('访问密码锁已关闭。')
      await refresh()
      window.dispatchEvent(new Event(ACCESS_LOCK_CHANGED_EVENT))
    } catch (reason) { setError(reason instanceof Error ? reason.message : '关闭失败。') }
    finally { setBusy(false) }
  }

  return <Stack spacing={2}>
  <Paper variant="outlined" sx={{ p: { xs: 1.75, sm: 2.25 }, borderRadius: 2.5 }}>
    <Stack spacing={1.5}>
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.2} sx={{ alignItems: { xs: 'flex-start', sm: 'center' }, justifyContent: 'space-between', flexWrap: 'wrap' }}>
        <Stack direction="row" spacing={1.2} sx={{ alignItems: 'center', minWidth: 0 }}>
          <LockRoundedIcon color={status?.enabled ? 'primary' : 'disabled'}/>
          <div>
            <Typography variant="subtitle1" sx={{ fontWeight: 800 }}>访问密码锁</Typography>
            <Typography variant="body2" color="text.secondary">
              {loading ? '正在检查访问密码锁状态…' : status?.enabled ? '已开启；打开应用需要输入访问密码。' : '默认关闭；开启后桌面端、NAS 和网页端都需要密码解锁。'}
            </Typography>
          </div>
        </Stack>
        <Stack direction="row" spacing={1} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', flexShrink: 0 }}>
          {loading ? <CircularProgress size={20}/> : <>
            <Button variant={status?.enabled ? 'outlined' : 'contained'} disabled={Boolean(loadError)} onClick={() => { setOpen(true); setError(''); setCurrentPassword(''); setPassword(''); setConfirmPassword(''); setAnswer('') }}>{status?.enabled ? '修改密码或密保' : '开启密码锁'}</Button>
            {status?.enabled && <Button color="error" variant="text" onClick={() => { setOpen(true); setError(''); setCurrentPassword('') }}>关闭密码锁</Button>}
          </>}
        </Stack>
      </Stack>
      {loadError && <Alert severity="error" action={<Button color="inherit" size="small" onClick={() => void refresh()}>重试</Button>}>{loadError}</Alert>}
      {notice && <Alert severity="success">{notice}</Alert>}
      <Typography variant="caption" color="text.secondary">忘记密码与密保时，可删除数据目录中的 access-lock.json，或设置环境变量 LMM_RESET_ACCESS_LOCK=1 后重启服务。</Typography>

      <Dialog open={open} onClose={busy ? undefined : () => setOpen(false)} fullWidth maxWidth="sm">
        <DialogTitle>{status?.enabled ? '修改访问密码锁' : '开启访问密码锁'}</DialogTitle>
        <DialogContent>
          <Stack spacing={1.5} sx={{ pt: 0.5 }}>
            {status?.enabled && <TextField type="password" label="当前访问密码" value={currentPassword} onChange={event => setCurrentPassword(event.target.value)} autoFocus/>}
            <TextField type="password" label="访问密码" value={password} onChange={event => setPassword(event.target.value)}/>
            <TextField type="password" label="确认密码" value={confirmPassword} onChange={event => setConfirmPassword(event.target.value)}/>
            <FormControl>
              <InputLabel>密保问题</InputLabel>
              <Select label="密保问题" value={questionChoice} onChange={event => setQuestionChoice(event.target.value)}>
                {presets.map(item => <MenuItem key={item} value={item}>{item}</MenuItem>)}
                <MenuItem value={custom}>{custom}</MenuItem>
              </Select>
            </FormControl>
            {questionChoice === custom && <TextField label="自定义密保问题" value={customQuestion} onChange={event => setCustomQuestion(event.target.value)}/>}
            <TextField label="密保答案" value={answer} onChange={event => setAnswer(event.target.value)}/>
            {error && <Alert severity="error">{error}</Alert>}
          </Stack>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setOpen(false)} disabled={busy}>取消</Button>
          {status?.enabled && <Button color="error" onClick={() => void disable()} disabled={busy}>关闭密码锁</Button>}
          <Button variant="contained" onClick={() => void save()} disabled={busy}>{busy ? '保存中…' : '保存'}</Button>
        </DialogActions>
      </Dialog>
    </Stack>
  </Paper>

  {directWeb?.available && (
    <Paper variant="outlined" sx={{ p: { xs: 1.75, sm: 2.25 }, borderRadius: 2.5 }}>
      <Stack spacing={1.5}>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1.2} sx={{ alignItems: { xs: 'flex-start', sm: 'center' }, justifyContent: 'space-between', flexWrap: 'wrap' }}>
          <Stack direction="row" spacing={1.2} sx={{ alignItems: 'center', minWidth: 0 }}>
            <LanguageRoundedIcon color={directWeb.enabled ? 'primary' : 'disabled'}/>
            <div>
              <Typography variant="subtitle1" sx={{ fontWeight: 800 }}>独立网页直连访问</Typography>
              <Typography variant="body2" color="text.secondary">
                {directWeb.enabled
                  ? `已开启（端口 ${directWeb.port}）；可在局域网浏览器直接访问，无需经过飞牛桌面入口。`
                  : `默认关闭；开启后可通过局域网浏览器直接访问（专属端口 ${directWeb.port}），无需重启容器即时生效。`}
              </Typography>
            </div>
          </Stack>
          <Switch
            checked={directWeb.enabled}
            disabled={directWebBusy}
            onChange={(_, checked) => void toggleDirectWeb(checked)}
            slotProps={{ input: { 'aria-label': '开启独立网页直连访问' } }}
          />
        </Stack>

        {!status?.enabled && (
          <Alert severity="warning">
            建议先开启上方「访问密码锁」，再开启独立网页直连，避免局域网内他人免密访问。
          </Alert>
        )}

        {directWeb.enabled && directWebUrl && (
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, flexWrap: 'wrap', p: 1.25, borderRadius: 2, bgcolor: 'action.hover' }}>
            <Typography variant="body2" sx={{ fontFamily: 'monospace', fontWeight: 700, flex: 1, minWidth: 180 }}>
              {directWebUrl}
            </Typography>
            <Button size="small" variant="outlined" startIcon={<ContentCopyRoundedIcon fontSize="small"/>} onClick={() => void copyDirectWebUrl()}>
              复制地址
            </Button>
            <Button size="small" variant="contained" startIcon={<OpenInNewRoundedIcon fontSize="small"/>} onClick={() => window.open(directWebUrl, '_blank', 'noopener,noreferrer')}>
              新标签打开
            </Button>
          </Box>
        )}

        {directWebError && <Alert severity="error">{directWebError}</Alert>}
        {directWebNotice && <Alert severity="success">{directWebNotice}</Alert>}
      </Stack>
    </Paper>
  )}
  </Stack>
}
