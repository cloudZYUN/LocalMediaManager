import { invoke } from '@tauri-apps/api/core'
import { clientCapabilities } from '@/services/clientPlatform'
import type { DesktopLogSnapshot, LocalDockerScraperLogs, LocalDockerScrapersStatus, ScraperPortCheckResult } from '@/types/settings'

function requireDesktop() {
  if (!clientCapabilities().isDesktop) throw new Error('当前操作仅适用于 Windows Desktop。')
}

function requireLocalDockerScraperControl() {
  if (!clientCapabilities().canManageLocalDockerScrapers) {
    throw new Error('仅 Windows 桌面端本机模式支持本机 Docker 同步服务一键部署。')
  }
}

export const desktopPlatform = {
  openDirectory: async (path: string) => { requireDesktop(); return invoke<string>('open_directory_local', { path }) },
  revealFile: async (path: string) => { requireDesktop(); return invoke<string>('reveal_file_local', { path }) },
  openUrl: async (url: string) => { requireDesktop(); return invoke<string>('open_url_local', { url }) },
  launchDownloadedInstaller: async (path: string) => {
    requireDesktop()
    if (clientCapabilities().isRemoteServer) throw new Error('远程连接 NAS 模式不支持自动运行本机安装包。')
    return invoke<string>('launch_downloaded_installer', { path })
  },
  openAmaneWeb: async (url: string, token: string) => { requireDesktop(); return invoke<string>('open_amane_web_window', { url, token }) },
  chooseArchiveFile: async () => {
    requireLocalDockerScraperControl()
    return invoke<string | null>('choose_file', { fileKind: 'archive', defaultDirectory: null })
  },
  getLocalDockerScrapersStatus: async () => {
    requireLocalDockerScraperControl()
    return invoke<LocalDockerScrapersStatus>('get_local_docker_scrapers_status')
  },
  launchDockerDesktop: async () => {
    requireLocalDockerScraperControl()
    return invoke<string>('launch_docker_desktop')
  },
  deployLocalDockerScrapers: async (
    proxyUrl?: string,
    pullLatest = false,
    ports?: { amanePort?: number; metaTubePort?: number; javinizerPort?: number },
  ) => {
    requireLocalDockerScraperControl()
    return invoke<LocalDockerScrapersStatus>('deploy_local_docker_scrapers', {
      proxyUrl: proxyUrl ?? '',
      pullLatest,
      amanePort: ports?.amanePort,
      metaTubePort: ports?.metaTubePort,
      javinizerPort: ports?.javinizerPort,
    })
  },
  checkLocalScraperPorts: async (amanePort: number, metaTubePort: number, javinizerPort: number) => {
    requireLocalDockerScraperControl()
    return invoke<ScraperPortCheckResult>('check_local_scraper_ports', { amanePort, metaTubePort, javinizerPort })
  },
  getLocalDockerScraperLogs: async (service: 'amane' | 'metatube' | 'javinizer' | string, tail = 50) => {
    requireLocalDockerScraperControl()
    return invoke<LocalDockerScraperLogs>('get_local_docker_scraper_logs', { service, tail })
  },
  controlLocalDockerScrapers: async (action: 'start' | 'stop' | 'restart' | 'remove') => {
    requireLocalDockerScraperControl()
    return invoke<LocalDockerScrapersStatus>('control_local_docker_scrapers', { action })
  },
  loadLocalDockerScraperArchive: async (tarPath: string) => {
    requireLocalDockerScraperControl()
    return invoke<LocalDockerScrapersStatus>('load_local_docker_scraper_archive', { tarPath })
  },
  collectDesktopLogSnapshot: async (): Promise<DesktopLogSnapshot | undefined> => {
    if (!clientCapabilities().isDesktop) return undefined
    try {
      return await invoke<DesktopLogSnapshot>('collect_desktop_log_snapshot')
    } catch {
      return undefined
    }
  },
}
