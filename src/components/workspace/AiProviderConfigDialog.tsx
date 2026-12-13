import AutoAwesomeRoundedIcon from '@mui/icons-material/AutoAwesomeRounded'
import VisibilityOffRoundedIcon from '@mui/icons-material/VisibilityOffRounded'
import VisibilityRoundedIcon from '@mui/icons-material/VisibilityRounded'
import {
  Alert,
  Autocomplete,
  Box,
  Button,
  Chip,
  Dialog,
  DialogActions,
  DialogContent,
  DialogTitle,
  Divider,
  FormControlLabel,
  IconButton,
  InputAdornment,
  MenuItem,
  Stack,
  Switch,
  TextField,
  Tooltip,
  Typography,
  type SwitchProps,
} from '@mui/material'
import { useEffect, useMemo, useState } from 'react'
import { appConfirm } from '@/components/AppConfirmDialog'
import { StatusBadge } from '@/components/workspace/StatusBadges'
import { bridge } from '@/services/bridge'
import { showToast } from '@/services/toast'
import {
  DEFAULT_AI_PROVIDER_SETTINGS,
  type AiProtocolMode,
  type AiProviderSettings,
  type AiReasoningEffortMode,
  type ProviderConnectionResult,
  type UnifiedSettings,
} from '@/types/settings'

const switchSx: SwitchProps['sx'] = {
  width: 45,
  height: 27,
  p: 0.5,
  '& .MuiSwitch-switchBase': {
    p: 0.5,
    '&.Mui-checked': {
      transform: 'translateX(18px)',
      color: '#fff',
      '& + .MuiSwitch-track': { backgroundColor: 'primary.main', opacity: 1 },
    },
  },
  '& .MuiSwitch-thumb': { width: 19, height: 19, boxShadow: 1 },
  '& .MuiSwitch-track': { borderRadius: 13.5, backgroundColor: 'grey.400', opacity: 1 },
}

function normalizeAiDraft(value?: AiProviderSettings): AiProviderSettings {
  return {
    ...DEFAULT_AI_PROVIDER_SETTINGS,
    ...(value ?? {}),
    apiKeyUpdateRequested: false,
  }
}

export function AiProviderConfigDialog({
  open,
  initialSettings,
  onClose,
  onSaved,
}: {
  open: boolean
  initialSettings?: AiProviderSettings
  onClose: () => void
  onSaved: (merged: UnifiedSettings) => void
}) {
  const [original, setOriginal] = useState<AiProviderSettings>(() => normalizeAiDraft(initialSettings))
  const [draft, setDraft] = useState<AiProviderSettings>(() => normalizeAiDraft(initialSettings))
  const [showAiKey, setShowAiKey] = useState(false)
  const [aiModels, setAiModels] = useState<string[]>([])
  const [aiModelsLoading, setAiModelsLoading] = useState(false)
  const [aiModelsMessage, setAiModelsMessage] = useState('')
  const [testing, setTesting] = useState(false)
  const [testResult, setTestResult] = useState<ProviderConnectionResult>()
  const [saving, setSaving] = useState(false)

  useEffect(() => {
    if (!open) return
    const next = normalizeAiDraft(initialSettings)
    setOriginal(next)
    setDraft(next)
    setShowAiKey(false)
    setTestResult(undefined)
    setAiModelsMessage('')
  }, [initialSettings, open])

  const isDirty = useMemo(
    () => JSON.stringify(original) !== JSON.stringify(draft),
    [draft, original],
  )

  const aiReady = Boolean(draft.baseUrl.trim() && draft.apiKey.trim() && draft.model.trim())
  const aiKeyHasInvalidChars = /[^\x21-\x7E]/.test(draft.apiKey.trim())

  const handleClose = async () => {
    if (saving) return
    if (isDirty) {
      const confirmed = await appConfirm({
        title: '放弃未保存的 AI 配置？',
        message: '当前有未保存的 AI 接口或开关修改，关闭将还原到上次保存的配置。',
        confirmText: '放弃修改',
        cancelText: '继续编辑',
        tone: 'warning',
      })
      if (!confirmed) return
      setDraft(original)
    }
    onClose()
  }

  const runTest = async () => {
    if (testing) return
    setTesting(true)
    try {
      const result = await bridge.testAiProvider(draft)
      setTestResult(result)
      showToast({
        message: `${result.message}（${result.elapsedMilliseconds} ms）`,
        severity: result.success ? 'success' : 'warning',
      })
    } catch (reason) {
      const message = reason instanceof Error ? reason.message : '测试 AI 连接失败。'
      setTestResult({ success: false, provider: 'AI', message, elapsedMilliseconds: 0 })
      showToast({ message, severity: 'warning' })
    } finally {
      setTesting(false)
    }
  }

  const fetchAiModels = async () => {
    setAiModelsLoading(true)
    setAiModelsMessage('')
    try {
      const res = await bridge.listAiModels(draft)
      setAiModels(res.models)
      setAiModelsMessage(res.message)
      showToast({ message: res.message, severity: res.success ? 'success' : 'warning' })
    } catch (reason) {
      const msg = reason instanceof Error ? reason.message : '拉取模型列表失败。'
      setAiModelsMessage(msg)
      showToast({ message: msg, severity: 'warning' })
    } finally {
      setAiModelsLoading(false)
    }
  }

  const handleSave = async () => {
    if (saving) return
    if (aiKeyHasInvalidChars) {
      showToast({ message: 'AI API Key 含中文、全角或空白字符，请先修正后再保存。', severity: 'warning' })
      return
    }
    setSaving(true)
    try {
      const fresh = await bridge.allSettings(true)
      const merged: UnifiedSettings = { ...fresh, aiProvider: draft }
      await bridge.saveAllSettings(merged, false)
      const persisted = await bridge.allSettings(true).catch(() => merged)
      window.dispatchEvent(new CustomEvent('lmm:settings-updated', { detail: persisted }))
      showToast({ message: 'AI 服务配置已保存。', severity: 'success' })
      onSaved(persisted)
      onClose()
    } catch (reason) {
      showToast({ message: reason instanceof Error ? reason.message : '保存 AI 配置失败。', severity: 'error' })
    } finally {
      setSaving(false)
    }
  }

  return (
    <Dialog open={open} onClose={() => void handleClose()} fullWidth maxWidth="md">
      <DialogTitle>
        <Stack direction="row" spacing={1.25} sx={{ alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap' }}>
          <Stack direction="row" spacing={1} sx={{ alignItems: 'center', flexWrap: 'wrap' }}>
            <Typography variant="h6" sx={{ fontWeight: 800 }}>AI 智能增强配置（OpenAI 兼容 / Grok）</Typography>
            <StatusBadge
              label={draft.enabled ? (aiReady ? '已配置' : '未配置完整') : '未启用'}
              tone={draft.enabled ? (aiReady ? 'success' : 'warning') : 'neutral'}
            />
          </Stack>
          <FormControlLabel
            sx={{ m: 0 }}
            control={
              <Switch
                sx={switchSx}
                checked={draft.enabled}
                onChange={(_, enabled) => setDraft(prev => ({ ...prev, enabled }))}
              />
            }
            label={<Typography variant="body2" sx={{ fontWeight: 700 }}>{draft.enabled ? '已开启' : '已关闭'}</Typography>}
          />
        </Stack>
      </DialogTitle>
      <DialogContent dividers>
        <Stack spacing={1.75}>
          <Alert severity="info">
            支持 xAI Grok、OpenAI 兼容中转站及本地网关。启用后按下方开关接管对应环节；任一请求超时、拒绝或解析失败均自动静默回退现有流程，且不会覆盖手工编辑或锁定图片。
          </Alert>

          <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center', justifyContent: 'space-between' }}>
            <Stack direction="row" spacing={0.75} useFlexGap sx={{ flexWrap: 'wrap', alignItems: 'center' }}>
              <Button
                size="small"
                variant="outlined"
                startIcon={<AutoAwesomeRoundedIcon/>}
                onClick={() => setDraft(prev => ({
                  ...prev,
                  baseUrl: DEFAULT_AI_PROVIDER_SETTINGS.baseUrl,
                  model: DEFAULT_AI_PROVIDER_SETTINGS.model,
                  protocolMode: DEFAULT_AI_PROVIDER_SETTINGS.protocolMode,
                  enableWebSearch: true,
                }))}
              >
                xAI Grok
              </Button>
              <Button
                size="small"
                variant="outlined"
                onClick={() => setDraft(prev => ({
                  ...prev,
                  baseUrl: 'https://api.openai.com/v1',
                  model: 'gpt-4o-mini',
                  protocolMode: 'chat_completions',
                }))}
              >
                OpenAI
              </Button>
              <Button
                size="small"
                variant="outlined"
                onClick={() => setDraft(prev => ({
                  ...prev,
                  baseUrl: 'https://api.deepseek.com/v1',
                  model: 'deepseek-chat',
                  protocolMode: 'chat_completions',
                  enableWebSearch: false,
                }))}
              >
                DeepSeek
              </Button>
              <Button
                size="small"
                variant="outlined"
                onClick={() => setDraft(prev => ({
                  ...prev,
                  baseUrl: 'https://openrouter.ai/api/v1',
                  model: 'openai/gpt-4o-mini',
                  protocolMode: 'chat_completions',
                }))}
              >
                OpenRouter
              </Button>
              <Button
                size="small"
                variant="contained"
                color="secondary"
                disabled={testing}
                onClick={() => void runTest()}
              >
                {testing ? '测试中…' : '测试连接'}
              </Button>
            </Stack>
            <Typography variant="caption" color="text.secondary">
              填入预设不会清空已填 API Key。
            </Typography>
          </Stack>

          {testResult && (
            <Alert severity={testResult.success ? 'success' : 'warning'}>
              {`${testResult.message}（${testResult.elapsedMilliseconds} ms）`}
            </Alert>
          )}

          <TextField
            size="small"
            fullWidth
            label="Base URL"
            placeholder="https://api.x.ai/v1"
            helperText="支持官方地址或 OpenAI 兼容中转站，带或不带 /v1 均可自动识别。"
            value={draft.baseUrl}
            onChange={event => setDraft(prev => ({ ...prev, baseUrl: event.target.value }))}
          />

          <TextField
            size="small"
            fullWidth
            label="AI API Key"
            type={showAiKey ? 'text' : 'password'}
            autoComplete="new-password"
            error={aiKeyHasInvalidChars}
            helperText={aiKeyHasInvalidChars
              ? '检测到 API Key 含中文、全角或空白字符，请检查是否误粘贴了其他内容。'
              : '仅保存在本地配置库，日志与错误提示均会自动脱敏。'}
            value={draft.apiKey}
            onChange={event => setDraft(prev => ({ ...prev, apiKey: event.target.value, apiKeyUpdateRequested: true }))}
            slotProps={{
              input: {
                endAdornment: (
                  <InputAdornment position="end">
                    <Tooltip title={showAiKey ? '隐藏 API Key' : '查看明文'}>
                      <IconButton
                        size="small"
                        aria-label="显示或隐藏 AI API Key"
                        onClick={() => setShowAiKey(value => !value)}
                      >
                        {showAiKey ? <VisibilityOffRoundedIcon fontSize="small"/> : <VisibilityRoundedIcon fontSize="small"/>}
                      </IconButton>
                    </Tooltip>
                  </InputAdornment>
                ),
              },
            }}
          />

          {draft.apiKey && (
            <Button
              size="small"
              variant="text"
              color="warning"
              sx={{ alignSelf: 'flex-start' }}
              onClick={() => setDraft(prev => ({ ...prev, apiKey: '', apiKeyUpdateRequested: true }))}
            >
              清除已保存密钥
            </Button>
          )}

          <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1.35fr 1fr 0.65fr' }, gap: 1.5, alignItems: 'start' }}>
            <Stack direction="row" spacing={0.75} sx={{ alignItems: 'flex-start' }}>
              <Autocomplete
                freeSolo
                size="small"
                sx={{ flex: 1, minWidth: 0 }}
                options={aiModels}
                value={draft.model}
                onChange={(_, next) => setDraft(prev => ({ ...prev, model: (next ?? '').trim() }))}
                onInputChange={(_, next) => setDraft(prev => ({ ...prev, model: next }))}
                renderInput={(params) => (
                  <TextField
                    {...params}
                    label="模型名称"
                    placeholder="grok-4"
                    helperText="可手动输入任意模型 ID，或点右侧「拉取模型」选择。"
                  />
                )}
              />
              <Button
                size="small"
                variant="outlined"
                disabled={aiModelsLoading}
                onClick={() => void fetchAiModels()}
                sx={{ height: 40, whiteSpace: 'nowrap', flexShrink: 0 }}
              >
                {aiModelsLoading ? '拉取中…' : '拉取模型'}
              </Button>
            </Stack>
            <TextField
              select
              size="small"
              label="协议模式"
              value={draft.protocolMode}
              onChange={event => setDraft(prev => ({ ...prev, protocolMode: event.target.value as AiProtocolMode }))}
              helperText="中转站通常兼容 Chat Completions。"
            >
              <MenuItem value="chat_completions">Chat Completions（推荐）</MenuItem>
              <MenuItem value="responses">Responses API</MenuItem>
            </TextField>
            <TextField
              select
              size="small"
              label="思考程度"
              value={draft.reasoningEffort ?? 'auto'}
              onChange={event => setDraft(prev => ({ ...prev, reasoningEffort: event.target.value as AiReasoningEffortMode }))}
              helperText="智能分级：去噪/翻译用低推理秒出，普通补全用中，深度补全与识图用高。"
            >
              <MenuItem value="auto">智能按任务分级（推荐）</MenuItem>
              <MenuItem value="low">始终低推理（最快、最省 Token）</MenuItem>
              <MenuItem value="medium">始终中等推理</MenuItem>
              <MenuItem value="high">始终深度推理（最慢、耗时较多）</MenuItem>
              <MenuItem value="default">不覆盖（使用模型默认）</MenuItem>
            </TextField>
            <TextField
              size="small"
              type="number"
              label="超时（秒）"
              helperText="联网推理模型建议 120–180 秒（10–300）"
              value={draft.timeoutSeconds}
              slotProps={{ htmlInput: { min: 10, max: 300 } }}
              onChange={event => {
                const raw = Number.parseInt(event.target.value, 10)
                setDraft(prev => ({ ...prev, timeoutSeconds: Number.isFinite(raw) ? Math.min(300, Math.max(10, raw)) : 60 }))
              }}
            />
          </Box>

          {aiModelsMessage && (
            <Stack spacing={0.75}>
              <Typography variant="caption" color="text.secondary">{aiModelsMessage}</Typography>
              {aiModels.length > 0 && (
                <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5 }}>
                  {aiModels.slice(0, 24).map(modelName => (
                    <Chip
                      key={modelName}
                      size="small"
                      clickable
                      label={modelName}
                      color={draft.model === modelName ? 'primary' : 'default'}
                      variant={draft.model === modelName ? 'filled' : 'outlined'}
                      onClick={() => setDraft(prev => ({ ...prev, model: modelName }))}
                    />
                  ))}
                </Box>
              )}
            </Stack>
          )}

          <Divider/>

          <Stack spacing={0.5}>
            <Typography variant="body2" sx={{ fontWeight: 700 }}>网络与隐私</Typography>
            <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' }, gap: 0.75 }}>
              <FormControlLabel
                control={<Switch sx={switchSx} checked={draft.enableWebSearch} onChange={(_, checked) => setDraft(prev => ({ ...prev, enableWebSearch: checked }))}/>}
                label="启用联网搜索（不支持时自动降级普通请求）"
              />
              <FormControlLabel
                control={<Switch sx={switchSx} checked={draft.useProxy} onChange={(_, checked) => setDraft(prev => ({ ...prev, useProxy: checked }))}/>}
                label="跟随「设置 → 插件中心 → 来源网络」代理"
              />
            </Box>
            <FormControlLabel
              control={<Switch sx={switchSx} checked={draft.allowVisionLookup} onChange={(_, checked) => setDraft(prev => ({ ...prev, allowVisionLookup: checked }))}/>}
              label="允许视觉查番号（仅手动勾选 1–3 张本地截图发送给 AI，默认关闭）"
            />
          </Stack>

          <Divider/>

          <Stack spacing={0.5}>
            <Typography variant="body2" sx={{ fontWeight: 700 }}>AI 接管范围（失败/超时自动回退现有方案）</Typography>
            <Box sx={{ display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' }, gap: 0.75 }}>
              <FormControlLabel
                control={<Switch sx={switchSx} checked={draft.preferForWebEnrich} onChange={(_, checked) => setDraft(prev => ({ ...prev, preferForWebEnrich: checked }))}/>}
                label="批量补全在公开检索未补齐时启用 AI 深度补全"
              />
              <FormControlLabel
                control={<Switch sx={switchSx} checked={draft.preferForRenameShortening} onChange={(_, checked) => setDraft(prev => ({ ...prev, preferForRenameShortening: checked }))}/>}
                label="整理重命名优先 AI 缩短过长文件名（仅无番号/短视频）"
              />
              <FormControlLabel
                control={<Switch sx={switchSx} checked={draft.preferForNumberGuess} onChange={(_, checked) => setDraft(prev => ({ ...prev, preferForNumberGuess: checked }))}/>}
                label="A4 番号提取正则低置信度时 AI 兜底"
              />
              <FormControlLabel
                control={<Switch sx={switchSx} checked={draft.preferForActorProfile} onChange={(_, checked) => setDraft(prev => ({ ...prev, preferForActorProfile: checked }))}/>}
                label="B1 演员资料补全优先 AI（回退网页源）"
              />
              <FormControlLabel
                control={<Switch sx={switchSx} checked={draft.preferForCandidateMatch} onChange={(_, checked) => setDraft(prev => ({ ...prev, preferForCandidateMatch: checked }))}/>}
                label="B2 多源候选重名/撞车时 AI 智能消歧"
              />
            </Box>
            <Typography variant="caption" color="text.secondary">
              说明：影片详情「AI 补全」「AI 识图查番号」、演员「AI 马甲去重」「AI 识别去噪」及影片墙「AI 自然语言搜索」均为手动点击触发，不会后台自动跑批。
            </Typography>
          </Stack>
        </Stack>
      </DialogContent>
      <DialogActions sx={{ px: 2.5, py: 1.25 }}>
        <Button disabled={saving} onClick={() => void handleClose()}>取消</Button>
        <Button variant="contained" disabled={saving || aiKeyHasInvalidChars} onClick={() => void handleSave()}>
          {saving ? '保存中…' : '保存配置'}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
