export type NoticeSeverity = 'success' | 'info' | 'warning' | 'error'

const ERROR_NOTICE_PATTERN = /保存失败|触发失败|恢复失败|删除失败|格式无效|校验失败|崩溃/
const WARNING_NOTICE_PATTERN = /超时|不可用|未授权|暂不支持|请从\s*fnOS|无法|失败|错误|无效|未完成|被拒绝|异常|冲突|尚未配置|未配置|未开启|未启用|验证未通过|未通过|未自动写入|未同步|缺少内网代理白名单|警告/

export function classifyNoticeSeverity(
  message: string,
  defaultSeverity: 'success' | 'info' = 'success',
): NoticeSeverity {
  const trimmed = message.trim()
  if (!trimmed) return defaultSeverity
  if (ERROR_NOTICE_PATTERN.test(trimmed)) return 'error'
  if (WARNING_NOTICE_PATTERN.test(trimmed)) return 'warning'
  return defaultSeverity
}
