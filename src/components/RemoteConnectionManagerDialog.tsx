import ArrowBackRoundedIcon from '@mui/icons-material/ArrowBackRounded'
import FolderRoundedIcon from '@mui/icons-material/FolderRounded'
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded'
import VisibilityOffRoundedIcon from '@mui/icons-material/VisibilityOffRounded'
import VisibilityRoundedIcon from '@mui/icons-material/VisibilityRounded'
import { Alert, Box, Button, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle, FormControl, IconButton, InputAdornment, InputLabel, LinearProgress, List, ListItemButton, ListItemIcon, ListItemText, MenuItem, Select, Stack, TextField, Tooltip, Typography } from '@mui/material'
import { useEffect, useMemo, useState } from 'react'
import { appConfirm } from '@/components/AppConfirmDialog'
import { HelpTip } from '@/components/HelpTip'
import { bridge } from '@/services/bridge'
import { normalizeRemoteProtocol, remoteProtocolLabel, type RemoteConnection, type RemoteConnectionCommand, type RemoteDirectoryEntry } from '@/types/remoteStorage'

const blankForm = (): RemoteConnectionCommand => ({ name: '', protocol: 'openlist', baseUrl: '', username: '', password: '', token: '', rootPath: '/', enabled: true })
const normalizeUrl = (value: string) => {
  let url = value.trim()
  if (!/^https?:\/\//i.test(url)) url = `http://${url}`
  return url.replace(/\/+$/, '')
}
const shortenPath = (value: string, max = 46) => value.length <= max ? value : `…${value.slice(-(max - 1))}`
const VIDEO_EXTENSION = /\.(mp4|mkv|m4v|avi|webm|mov|ts|m2ts|wmv|flv|rmvb|mpg|mpeg|vob|iso)$/i

type DialogMode = 'browse' | 'edit'

export function RemoteConnectionManagerDialog({ open, initialId, initialPath, initialMode = 'browse', networkPolicy, onClose, onSelect, onConnectionsChanged }: {
  open: boolean
  initialId?: number
  initialPath?: string
  initialMode?: 'browse' | 'edit' | 'manage'
  networkPolicy?: 'direct' | 'proxy'
  onClose: () => void
  onSelect: (connection: RemoteConnection, path: string) => void
  onConnectionsChanged?: () => void
}) {
  const [connections, setConnections] = useState<RemoteConnection[]>([])
  const [selectedId, setSelectedId] = useState<number>()
  const [mode, setMode] = useState<DialogMode>('browse')
  const [form, setForm] = useState<RemoteConnectionCommand>(blankForm)
  const [credential, setCredential] = useState('')
  const [showCredential, setShowCredential] = useState(false)
  const [editingId, setEditingId] = useState<number>()
  const [path, setPath] = useState('/')
  const [entries, setEntries] = useState<RemoteDirectoryEntry[]>([])
  const [browsePage, setBrowsePage] = useState(1)
  const [browseTotal, setBrowseTotal] = useState(0)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')

  const browse = async (id: number, nextPath: string, refresh = false, forceRefresh = false, pageNumber = 1, append = false) => {
    setBusy(true); setError('')
    try {
      const page = await bridge.browseRemoteConnection(id, nextPath, refresh, forceRefresh, networkPolicy, pageNumber, 200)
      setPath(page.path || nextPath)
      setBrowsePage(page.page || pageNumber)
      setBrowseTotal(page.total ?? page.entries.length)
      setEntries(prev => {
        if (!append) return page.entries
        const seen = new Set(prev.map(item => item.path))
        return [...prev, ...page.entries.filter(item => !seen.has(item.path))]
      })
    } catch (reason) { setError(reason instanceof Error ? reason.message : '读取远程目录失败。') }
    finally { setBusy(false) }
  }
  const selectConnection = async (item: RemoteConnection, nextPath?: string) => {
    setSelectedId(item.id)
    setEditingId(item.id)
    setForm({ name: item.name, protocol: normalizeRemoteProtocol(item.protocol), baseUrl: item.baseUrl, username: item.username, password: '', token: '', rootPath: item.rootPath || '/', enabled: item.enabled })
    setCredential('')
    setShowCredential(false)
    setEntries([])
    setError('')
    setNotice('')
    const targetPath = nextPath?.trim() || item.rootPath || '/'
    setPath(targetPath)
    await browse(item.id, targetPath)
  }
  const resetForFirstConnection = () => {
    setConnections([])
    setSelectedId(undefined)
    setEditingId(undefined)
    setForm(blankForm())
    setCredential('')
    setShowCredential(false)
    setEntries([])
    setPath('/')
    setMode('edit')
  }
  const beginEdit = (item?: RemoteConnection) => {
    setMode('edit')
    setError('')
    setNotice('')
    setShowCredential(false)
    setCredential('')
    if (item) {
      setSelectedId(item.id)
      setEditingId(item.id)
      setForm({ name: item.name, protocol: normalizeRemoteProtocol(item.protocol), baseUrl: item.baseUrl, username: item.username, password: '', token: '', rootPath: item.rootPath || '/', enabled: item.enabled })
      setPath(item.rootPath || '/')
      return
    }
    setSelectedId(undefined)
    setEditingId(undefined)
    setForm(blankForm())
    setEntries([])
    setPath('/')
  }
  const load = async () => {
    setBusy(true); setError(''); setNotice('')
    try {
      const list = await bridge.remoteConnections()
      setConnections(list)
      if (!list.length) { resetForFirstConnection(); return }
      const target = list.find(item => item.id === initialId) ?? list.find(item => item.id === selectedId) ?? list[0]
      if (initialMode === 'edit' || initialMode === 'manage') {
        beginEdit(initialId == null ? undefined : (list.find(item => item.id === initialId) ?? target))
        return
      }
      setMode('browse')
      await selectConnection(target, initialPath)
    } catch (reason) { setError(reason instanceof Error ? reason.message : '读取远程连接失败。') }
    finally { setBusy(false) }
  }
  useEffect(() => { if (open) void load() }, [open, initialId, initialPath, initialMode])

  const backToBrowse = () => {
    setMode('browse')
    setError('')
    setNotice('')
    const target = connections.find(item => item.id === selectedId) ?? connections[0]
    if (target) void selectConnection(target)
  }
  const buildCommand = (): RemoteConnectionCommand => {
    const command: RemoteConnectionCommand = {
      ...form,
      protocol: normalizeRemoteProtocol(form.protocol),
      baseUrl: normalizeUrl(form.baseUrl),
      username: form.username?.trim() ?? '',
      rootPath: (form.rootPath ?? '').trim() || '/',
      networkPolicy: networkPolicy ?? 'direct',
    }
    delete command.password
    delete command.token
    const value = credential.trim()
    if (value) {
      if (normalizeRemoteProtocol(form.protocol) === 'webdav' || command.username?.trim()) command.password = value
      else command.token = value
    }
    return command
  }
  const save = async () => {
    setBusy(true); setError(''); setNotice('')
    try {
      const command = buildCommand()
      const saved = editingId ? await bridge.updateRemoteConnection(editingId, command) : await bridge.createRemoteConnection(command)
      onConnectionsChanged?.()
      const list = await bridge.remoteConnections()
      setConnections(list)
      const target = list.find(item => item.id === saved.id) ?? saved
      setMode('browse')
      setSelectedId(target.id)
      setEditingId(target.id)
      setForm({ name: target.name, protocol: normalizeRemoteProtocol(target.protocol), baseUrl: target.baseUrl, username: target.username, password: '', token: '', rootPath: target.rootPath || '/', enabled: target.enabled })
      setCredential('')
      setShowCredential(false)
      setEntries([])
      const targetPath = target.rootPath || '/'
      setPath(targetPath)
      setNotice('远程连接已保存，正在尝试打开其根目录…')
      try {
        const page = await bridge.browseRemoteConnection(target.id, targetPath, false, false, networkPolicy, 1, 200)
        setPath(page.path || targetPath)
        setBrowsePage(page.page || 1)
        setBrowseTotal(page.total ?? page.entries.length)
        setEntries(page.entries)
        setNotice('远程连接已保存，目录已加载。')
      } catch (browseErr) {
        setNotice('远程连接已保存，但暂时无法打开根目录；请检查账密或服务地址后点击「编辑连接」。')
        setError(browseErr instanceof Error ? browseErr.message : '读取远程目录失败。')
      }
    } catch (reason) { setError(reason instanceof Error ? reason.message : '保存远程连接失败。') }
    finally { setBusy(false) }
  }
  const test = async () => {
    const persistedId = mode === 'browse' ? selectedId : editingId
    if (!persistedId && !form.baseUrl.trim()) return
    setBusy(true); setError(''); setNotice('')
    try {
      const command = buildCommand()
      const result = mode === 'browse' && persistedId
        ? await bridge.testRemoteConnection(persistedId, networkPolicy)
        : await bridge.testRemoteConnectionDraft({ ...command, connectionId: editingId })
      if (result.success === true) {
        const rawMessage = result.message || '连接测试成功'
        const latency = Number.isFinite(result.elapsedMilliseconds) && !/\bms\b/i.test(rawMessage)
          ? ` · ${result.elapsedMilliseconds}ms`
          : ''
        setNotice(`${rawMessage}${latency}`)
      }
      else setError(result.message || '远程连接测试失败。')
    } catch (reason) { setError(reason instanceof Error ? reason.message : '连接测试失败。') }
    finally { setBusy(false) }
  }
  const remove = async () => {
    if (!editingId) return
    const target = connections.find(item => item.id === editingId)
    const confirmed = await appConfirm({
      title: '删除远程连接',
      message: `确定删除远程连接“${target?.name ?? `连接 #${editingId}`}”？仅移除本软件中的连接配置，网盘上的原始文件不会受到影响。`,
      confirmText: '删除连接',
      tone: 'error',
    })
    if (!confirmed) return
    setBusy(true); setError(''); setNotice('')
    try {
      await bridge.deleteRemoteConnection(editingId)
      onConnectionsChanged?.()
      const list = await bridge.remoteConnections()
      setConnections(list)
      setCredential('')
      setSelectedId(undefined)
      setEditingId(undefined)
      if (list.length) {
        setMode('browse')
        await selectConnection(list[0])
        setNotice('远程连接已删除。')
      } else {
        setNotice('远程连接已删除。')
        setForm(blankForm())
        setEntries([])
        setPath('/')
        setMode('edit')
      }
    } catch (reason) { setError(reason instanceof Error ? reason.message : '删除远程连接失败。') }
    finally { setBusy(false) }
  }

  const selected = connections.find(item => item.id === selectedId)
  const protocol = normalizeRemoteProtocol(form.protocol)
  const counts = useMemo(() => ({
    dirs: entries.filter(item => item.isDirectory).length,
    videos: entries.filter(item => !item.isDirectory && VIDEO_EXTENSION.test(item.name) && item.size > 0).length,
  }), [entries])
  const breadcrumbSegments = useMemo(() => {
    const segments = [{ label: '/', path: '/' }]
    let current = ''
    for (const part of path.split('/').filter(Boolean)) {
      current += `/${part}`
      segments.push({ label: part, path: current })
    }
    return segments
  }, [path])
  const correction = form.baseUrl.trim() && protocol === 'openlist' && /\/dav\/?$/i.test(form.baseUrl)
    ? 'OpenList 地址通常不需要 /dav，是否去掉？'
    : form.baseUrl.trim() && protocol === 'webdav' && !/\/dav\/?$/i.test(form.baseUrl) ? 'WebDAV 地址通常以 /dav 结尾，是否补齐？' : ''

  return <Dialog open={open} onClose={busy ? undefined : onClose} fullWidth maxWidth="md">
    <DialogTitle sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
      {mode === 'browse' ? '远程网盘连接 · 选择目录' : '远程网盘连接 · 新建 / 编辑'}
      <HelpTip
        heading="连接前先确认"
        ariaLabel="远程网盘连接帮助"
        title={`此处连接已部署的 OpenList（原 AList）或 WebDAV 服务，不能直接填写 115 等网盘官网账号；若已在系统或飞牛挂载成本地目录，新建媒体库时直接选「网盘挂载」即可。

服务器地址：OpenList 填网页根地址，例如 http://NAS局域网IP:5244，不要加 /dav；WebDAV 填含 /dav 的完整地址；NAS / Docker 部署请填局域网 IP，勿填 127.0.0.1。

账号与凭据：OpenList 推荐留空用户名，直接粘贴后台「设置 → 其他 → 令牌（Token）」；也可填写用户名 + 登录密码。

根目录：填 / 浏览全部挂载盘，或填指定路径，例如 /115。`}
      />
    </DialogTitle>
    <DialogContent>
      <Stack spacing={1.5} sx={{ pt: 0.5 }}>
        {mode === 'browse' ? <>
          <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} useFlexGap sx={{ alignItems: { sm: 'center' }, flexWrap: 'wrap' }}>
            <FormControl size="small" sx={{ minWidth: 240, flex: 1 }} disabled={!connections.length || busy}>
              <InputLabel>已保存连接</InputLabel>
              <Select label="已保存连接" value={selectedId ?? ''} onChange={event => { const item = connections.find(entry => entry.id === Number(event.target.value)); if (item) void selectConnection(item) }}>
                {connections.map(item => <MenuItem key={item.id} value={item.id}>{`${item.name} · ${remoteProtocolLabel(item.protocol)}`}</MenuItem>)}
              </Select>
            </FormControl>
            <Button size="small" variant="outlined" disabled={!selected || busy} onClick={() => selected && beginEdit(selected)}>编辑连接</Button>
            <Button size="small" variant="text" disabled={busy} onClick={() => beginEdit()}>新建连接</Button>
            <Button size="small" variant="outlined" disabled={!selectedId || busy} onClick={() => void test()}>测试连接</Button>
          </Stack>
          {selected && <Typography variant="caption" color="text.secondary" sx={{ wordBreak: 'break-all' }}>
            {`${selected.baseUrl} · ${selected.hasCredential ? '已保存凭据' : '无凭据'}`}
          </Typography>}
          {notice && <Alert severity="success">{notice}</Alert>}
          {error && <Alert severity="error">{error}</Alert>}
          <Box sx={{ border: 1, borderColor: 'divider', borderRadius: 1, overflow: 'hidden' }}>
            <Stack direction={{ xs: 'column', sm: 'row' }} spacing={0.75} sx={{ px: 1, py: 0.75, alignItems: { sm: 'center' }, justifyContent: 'space-between', bgcolor: 'action.hover' }}>
              <Stack direction="row" spacing={0.25} useFlexGap sx={{ alignItems: 'center', flexWrap: 'wrap', minWidth: 0 }}>
                {breadcrumbSegments.map((segment, index) => <Stack key={segment.path} direction="row" spacing={0.25} sx={{ alignItems: 'center', minWidth: 0 }}>
                  {index > 0 && <Typography variant="caption" color="text.disabled" aria-hidden="true">›</Typography>}
                  <Button
                    size="small"
                    color="inherit"
                    disabled={!selectedId || busy}
                    onClick={() => { if (selectedId) void browse(selectedId, segment.path) }}
                    sx={{ minWidth: 0, px: 0.5, py: 0.1, fontWeight: 650, textTransform: 'none' }}
                  >
                    <Typography variant="caption" sx={{ fontWeight: 700 }}>{segment.label}</Typography>
                  </Button>
                </Stack>)}
              </Stack>
              <Stack direction="row" spacing={0.5} sx={{ alignItems: 'center', flexShrink: 0 }}>
                <Button size="small" disabled={busy || path === '/' || !selectedId} onClick={() => { if (selectedId) { const parent = path.replace(/\/[^/]+\/?$/, '') || '/'; void browse(selectedId, parent) } }}>上一级</Button>
                <Tooltip title="强制从网盘刷新，绕过 OpenList 目录缓存">
                  <span>
                    <Button size="small" startIcon={<RefreshRoundedIcon/>} disabled={!selectedId || busy} onClick={() => { if (selectedId) void browse(selectedId, path, true, true) }}>刷新</Button>
                  </span>
                </Tooltip>
              </Stack>
            </Stack>
            {busy && <LinearProgress/>}
            <List dense disablePadding sx={{ maxHeight: 280, overflow: 'auto' }}>
              {entries.filter(item => item.isDirectory).map(item => <ListItemButton key={item.path} disabled={busy} onClick={() => { if (selectedId) void browse(selectedId, item.path) }}>
                <ListItemIcon sx={{ minWidth: 34 }}><FolderRoundedIcon fontSize="small" color="primary"/></ListItemIcon>
                <ListItemText primary={item.name}/>
              </ListItemButton>)}
            </List>
            {counts.dirs === 0 && <Typography variant="body2" color="text.secondary" sx={{ px: 1.5, py: 2, textAlign: 'center' }}>当前目录没有子目录</Typography>}
            <Stack direction="row" spacing={1} sx={{ alignItems: 'center', justifyContent: 'space-between', px: 1.25, py: 0.75, borderTop: 1, borderColor: 'divider' }}>
              <Typography variant="caption" color="text.secondary">
                已加载 {entries.length}{browseTotal > entries.length ? ` / ${browseTotal}` : ''} 项（{counts.dirs} 个子目录 · {counts.videos} 个视频）
              </Typography>
              {selectedId && entries.length < browseTotal && (
                <Button size="small" disabled={busy} onClick={() => void browse(selectedId, path, false, false, browsePage + 1, true)}>
                  加载更多
                </Button>
              )}
            </Stack>
          </Box>
        </> : <>
          {connections.length > 0 && <Box><Button size="small" startIcon={<ArrowBackRoundedIcon/>} onClick={backToBrowse} disabled={busy}>返回选择目录</Button></Box>}
          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' }, gap: 1.2 }}>
            <TextField size="small" label="连接名称" value={form.name} onChange={event => setForm(current => ({ ...current, name: event.target.value }))}/>
            <TextField size="small" select label="协议" value={protocol} onChange={event => setForm(current => ({ ...current, protocol: event.target.value }))}>
              <MenuItem value="openlist">{`${remoteProtocolLabel('openlist')}（网盘推荐）`}</MenuItem>
              <MenuItem value="webdav">{`${remoteProtocolLabel('webdav')}（通用远程 / NAS）`}</MenuItem>
            </TextField>
            <TextField size="small" label="服务器地址" placeholder={protocol === 'webdav' ? 'http://192.168.1.10:19798/dav' : 'http://192.168.1.10:5244'} value={form.baseUrl} onChange={event => setForm(current => ({ ...current, baseUrl: event.target.value }))}/>
            <TextField size="small" label={protocol === 'webdav' ? '用户名' : '用户名（可选）'} value={form.username} onChange={event => setForm(current => ({ ...current, username: event.target.value }))}/>
            <TextField
              size="small"
              type={showCredential ? 'text' : 'password'}
              label={protocol === 'webdav' ? (editingId ? '密码（留空不覆盖）' : '密码') : (editingId ? 'Token / 密码（留空不覆盖）' : 'Token / 密码')}
              placeholder={protocol === 'webdav' ? 'WebDAV 登录密码' : '用户名留空填 Token；有用户名填登录密码'}
              value={credential}
              onChange={event => setCredential(event.target.value)}
              slotProps={{ input: { endAdornment: <InputAdornment position="end"><IconButton size="small" aria-label={showCredential ? '隐藏凭据' : '显示凭据'} onClick={() => setShowCredential(value => !value)}>{showCredential ? <VisibilityOffRoundedIcon fontSize="small"/> : <VisibilityRoundedIcon fontSize="small"/>}</IconButton></InputAdornment> } }}
            />
            <TextField size="small" label="默认根目录" placeholder="/115 或 /" value={form.rootPath ?? '/'} onChange={event => setForm(current => ({ ...current, rootPath: event.target.value }))} helperText="新建媒体库时默认从该目录开始浏览，具体子目录在媒体库外层选择"/>
          </Box>
          {correction && <Alert severity="warning" action={<Button color="inherit" size="small" onClick={() => setForm(current => ({ ...current, baseUrl: normalizeRemoteProtocol(current.protocol) === 'openlist' ? current.baseUrl.replace(/\/dav\/?$/i, '') : `${normalizeUrl(current.baseUrl)}/dav` }))}>一键纠正</Button>}>{correction}</Alert>}
          {notice && <Alert severity="success">{notice}</Alert>}
          {error && <Alert severity="error">{error}</Alert>}
        </>}
      </Stack>
    </DialogContent>
    <DialogActions sx={{ flexWrap: 'wrap', gap: 1, px: 3, pb: 2 }}>
      {mode === 'edit' && editingId && <Button color="error" disabled={busy} onClick={() => void remove()}>删除连接</Button>}
      <Box sx={{ flex: 1 }}/>
      {mode === 'browse' ? <>
        <Button onClick={onClose} disabled={busy}>取消</Button>
        <Button
          variant="contained"
          disabled={busy || !selectedId || !selected}
          onClick={() => { if (selected) onSelect(selected, path) }}
          sx={{ maxWidth: '100%' }}
        >
          {`选择当前目录（${shortenPath(path)}）`}
        </Button>
      </> : <>
        <Button onClick={connections.length > 0 ? backToBrowse : onClose} disabled={busy}>{connections.length > 0 ? '返回' : '取消'}</Button>
        <Button variant="outlined" onClick={() => void test()} disabled={busy || !form.baseUrl.trim()}>测试连接</Button>
        <Button variant="contained" onClick={() => void save()} disabled={busy || !form.name.trim() || !form.baseUrl.trim()}>{busy ? <CircularProgress size={16}/> : '保存连接'}</Button>
      </>}
    </DialogActions>
  </Dialog>
}
