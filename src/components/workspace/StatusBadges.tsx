import { Chip, Tooltip } from '@mui/material'

export type StatusTone = 'success' | 'warning' | 'error' | 'info' | 'neutral'

const color = (tone: StatusTone) => tone === 'neutral' ? 'default' : tone

export function StatusBadge({ label, tone = 'neutral', title }: { label: string; tone?: StatusTone; title?: string }) {
  const chip = <Chip size="small" variant="outlined" color={color(tone)} label={label}/>
  return title ? <Tooltip title={title}>{chip}</Tooltip> : chip
}

export function TaskStatusBadge({ status }: { status: string }) {
  const tone: StatusTone = status === 'Completed' ? 'success' : ['CompletedWithErrors', 'CompletedWithWarnings', 'NoResult', 'Blocked', 'Cancelling'].includes(status) ? 'warning' : status === 'Failed' ? 'error' : status === 'Cancelled' ? 'neutral' : 'info'
  const labels: Record<string, string> = {
    Pending: '等待中',
    Preparing: '准备中',
    FetchingMetadata: '获取元数据',
    DownloadingImages: '下载图片',
    WritingMetadata: '写入元数据',
    WritingNfo: '写入 NFO',
    Retrying: '等待重试',
    Running: '进行中',
    PreviewReady: '预检待确认',
    Paused: '已暂停',
    Cancelling: '正在取消',
    Completed: '已完成',
    CompletedWithErrors: '部分错误',
    CompletedWithWarnings: '部分完成',
    NoResult: '无结果',
    Blocked: '被阻断',
    Failed: '失败',
    Cancelled: '已取消',
    Info: '信息',
    Warning: '警告',
    Error: '错误',
    Debug: '调试',
  }
  return <StatusBadge label={labels[status] ?? status} tone={tone}/>
}
