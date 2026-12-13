export const GITHUB_REPO_ISSUES_BASE = 'https://github.com/xiaoxuan19911030-commits/LocalMediaManager/issues/new'
export const GITHUB_ISSUES_CHOOSE_URL = `${GITHUB_REPO_ISSUES_BASE}/choose`

export type FeedbackTemplateKind = 'choose' | 'bug_report.yml' | 'install_deploy.yml' | 'feature_request.yml'

export interface FeedbackUrlOptions {
  template?: FeedbackTemplateKind
  version?: string
  isDesktop?: boolean
  isRemoteServer?: boolean
  fnosManaged?: boolean
  isMobile?: boolean
}

export function detectFeedbackPlatformLabel(options?: Pick<FeedbackUrlOptions, 'isDesktop' | 'isRemoteServer' | 'fnosManaged' | 'isMobile'>): string {
  if (options?.isDesktop) {
    return options.isRemoteServer ? 'Windows 桌面端（远程连接 NAS）' : 'Windows 桌面端（本地模式）'
  }
  if (options?.fnosManaged) return '飞牛 fnOS（FPK 应用安装）'
  if (options?.isMobile) return '手机 / 网页浏览器'
  return '通用 Docker / NAS（群晖 / 威联通 / 极空间 / Linux）'
}

export function buildFeedbackUrl(options?: FeedbackUrlOptions): string {
  const template = options?.template ?? 'choose'
  if (template === 'choose') return GITHUB_ISSUES_CHOOSE_URL
  const params: Array<[string, string]> = [['template', template]]
  const version = options?.version?.trim()
  if (version) params.push(['version', version])
  if (template === 'bug_report.yml') {
    params.push(['platform', detectFeedbackPlatformLabel(options)])
  }
  const query = params
    .map(([key, value]) => `${encodeURIComponent(key)}=${encodeURIComponent(value)}`)
    .join('&')
  return `${GITHUB_REPO_ISSUES_BASE}?${query}`
}
