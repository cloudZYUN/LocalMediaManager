import LockRoundedIcon from '@mui/icons-material/LockRounded'
import { Alert, Box, Button, Checkbox, CircularProgress, FormControlLabel, Paper, Stack, TextField, Typography } from '@mui/material'
import { useEffect, useState } from 'react'
import { accessLock, type AccessLockStatus } from '@/services/accessLock'

export function AccessLockGate({ children }: { children: React.ReactNode }) {
  const [status, setStatus] = useState<AccessLockStatus>()
  const [error, setError] = useState('')
  const [reloadKey, setReloadKey] = useState(0)
  useEffect(() => {
    let active = true
    let retryTimer: number | undefined
    const refresh = (attempt = 0) => {
      setError('')
      accessLock.status().then(value => { if (active) setStatus(value) })
        .catch(reason => {
          if (!active) return
          if (attempt < 4) {
            retryTimer = window.setTimeout(() => refresh(attempt + 1), 600 * (attempt + 1))
          } else {
            setError(reason instanceof Error ? reason.message : '无法读取访问密码锁状态。')
          }
        })
    }
    void refresh()
    const onChanged = () => void refresh()
    window.addEventListener('lmm:access-lock-changed', onChanged)
    return () => { active = false; if (retryTimer !== undefined) window.clearTimeout(retryTimer); window.removeEventListener('lmm:access-lock-changed', onChanged) }
  }, [reloadKey])
  if (error) return <Box sx={{ minHeight: '100vh', display: 'grid', placeItems: 'center', p: 3 }}><Stack spacing={1.5} sx={{ alignItems: 'center' }}><Alert severity="error">{error}</Alert><Button variant="contained" onClick={() => { setStatus(undefined); setError(''); setReloadKey(value => value + 1) }}>重试</Button></Stack></Box>
  if (!status) return <Box sx={{ minHeight: '100vh', display: 'grid', placeItems: 'center' }}><CircularProgress size={28}/></Box>
  if (!status.enabled || !status.locked) return <>{children}</>
  return <AccessLockScreen status={status} onUnlocked={() => { setStatus({ ...status, locked: false }); window.dispatchEvent(new Event('lmm:access-lock-changed')) }}/>
}

function AccessLockScreen({ status, onUnlocked }: { status: AccessLockStatus; onUnlocked: () => void }) {
  const [password, setPassword] = useState('')
  const [remember, setRemember] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [forgot, setForgot] = useState(false)
  const [answer, setAnswer] = useState('')
  const [newPassword, setNewPassword] = useState('')
  const [confirmPassword, setConfirmPassword] = useState('')

  const unlock = async () => {
    if (!password) { setError('请输入访问密码。'); return }
    setBusy(true); setError('')
    try { await accessLock.unlock(password, remember); onUnlocked() }
    catch (reason) { setError(reason instanceof Error ? reason.message : '解锁失败。') }
    finally { setBusy(false) }
  }
  const reset = async () => {
    setBusy(true); setError('')
    try { await accessLock.reset(answer, newPassword, confirmPassword); onUnlocked() }
    catch (reason) { setError(reason instanceof Error ? reason.message : '重置失败。') }
    finally { setBusy(false) }
  }

  return <Box sx={{ minHeight: '100vh', display: 'grid', placeItems: 'center', bgcolor: 'background.default', p: 2 }}>
    <Paper elevation={0} sx={{ width: '100%', maxWidth: 390, p: { xs: 2.5, sm: 3.5 }, border: 1, borderColor: 'divider', borderRadius: 3 }}>
      <Stack spacing={2}>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.2 }}>
          <LockRoundedIcon color="primary"/>
          <Box><Typography variant="h6" sx={{ fontWeight: 800 }}>本地媒体管理器</Typography><Typography variant="caption" color="text.secondary">访问已锁定</Typography></Box>
        </Box>
        {!forgot ? <>
          <TextField autoFocus fullWidth type="password" label="访问密码" value={password} onChange={event => setPassword(event.target.value)} onKeyDown={event => { if (event.key === 'Enter') void unlock() }} disabled={busy}/>
          <FormControlLabel control={<Checkbox checked={remember} onChange={event => setRemember(event.target.checked)}/>} label="在此设备记住 30 天"/>
          {error && <Alert severity="error">{error}</Alert>}
          {status.retryAfterSeconds ? <Typography variant="caption" color="error.main">请等待 {status.retryAfterSeconds} 秒后重试。</Typography> : null}
          <Button variant="contained" size="large" onClick={() => void unlock()} disabled={busy}>{busy ? '解锁中…' : '解锁'}</Button>
          <Button sx={{ alignSelf: 'center' }} onClick={() => { setForgot(true); setError('') }}>忘记密码？</Button>
        </> : <>
          <Typography variant="body2" color="text.secondary">密保问题：{status.securityQuestion || '未设置'}</Typography>
          <TextField fullWidth label="密保答案" value={answer} onChange={event => setAnswer(event.target.value)} disabled={busy}/>
          <TextField fullWidth type="password" label="新访问密码" value={newPassword} onChange={event => setNewPassword(event.target.value)} disabled={busy}/>
          <TextField fullWidth type="password" label="确认新密码" value={confirmPassword} onChange={event => setConfirmPassword(event.target.value)} disabled={busy}/>
          {error && <Alert severity="error">{error}</Alert>}
          <Button variant="contained" onClick={() => void reset()} disabled={busy}>{busy ? '重置中…' : '重置密码并解锁'}</Button>
          <Button sx={{ alignSelf: 'center' }} onClick={() => { setForgot(false); setError('') }}>返回密码解锁</Button>
        </>}
      </Stack>
    </Paper>
  </Box>
}
