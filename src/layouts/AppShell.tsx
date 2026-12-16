import SearchRoundedIcon from '@mui/icons-material/SearchRounded'
import LockRoundedIcon from '@mui/icons-material/LockRounded'
import CloseRoundedIcon from '@mui/icons-material/CloseRounded'
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded'
import FeedbackOutlinedIcon from '@mui/icons-material/FeedbackOutlined'
import { Alert, Badge, BottomNavigation, BottomNavigationAction, Box, Button, Chip, Dialog, DialogActions, DialogContent, DialogTitle, Divider, Drawer, IconButton, InputAdornment, List, ListItemButton, ListItemIcon, ListItemText, Menu, MenuItem, OutlinedInput, Paper, Stack, Typography, useMediaQuery } from '@mui/material'
import { alpha } from '@mui/material/styles'
import { FormEvent, ReactNode, useEffect, useRef, useState } from 'react'
import { Outlet, useLocation, useNavigate } from 'react-router'
import { BackToTopFab } from '@/components/BackToTopFab'
import { BrandMark } from '@/components/BrandMark'
import { FloatingCinemaPlayer, type PlayerWindowRect } from '@/components/FloatingCinemaPlayer'
import { NavActorsIcon, NavAiIcon, NavFavoritesIcon, NavHistoryIcon, NavHomeIcon, NavLibrariesIcon, NavMoreIcon, NavMoviesIcon, NavSettingsIcon, NavTagsIcon, NavTasksIcon } from '@/components/NavIcons'
import { buildInfo } from '@/buildInfo'
import { bridge, LMM_DATA_CHANGED_EVENT } from '@/services/bridge'
import { clearActivePlayback, playMovie, resolvePlaybackUrl, type WebPlaybackLaunchDetail } from '@/services/desktopPlayback'
import { launchExternalWebPlayer, type ExternalWebPlayerKind } from '@/services/externalPlayerLinks'
import { attachMediaSource } from '@/services/hlsPlayer'
import { tryOpenInFnosNativePlayer } from '@/services/fnosHostPlayback'
import { DEFAULT_RELEASES_URL, dismissUpdateDialogForVersion, getCachedUpdateCheckResult, LMM_UPDATE_CHECK_EVENT, openExternalUrl, openFeedbackPage, runStartupUpdateCheckOnce, shouldShowUpdateDialog, snoozeUpdateDialogForSession } from '@/services/updateCheck'
import { DesktopOneClickUpdateButton, DesktopUpdateProgressPanel, useDesktopOneClickUpdate } from '@/components/DesktopUpdateAction'
import type { BridgeHealth, VideoSubtitleTrack } from '@/types/media'
import type { PlaybackSettings, UpdateCheckResult } from '@/types/settings'
import { clientCapabilities } from '@/services/clientPlatform'
import { confirmExitIfTasksRunning, runAutoBackupIfDue } from '@/services/desktopShutdown'
import { preloadRoute } from '@/app/router'
import { copyTextToClipboard } from '@/utils/clipboard'
import { ensureVisiblePathMappings } from '@/services/visiblePath'
import { warmupFnosHostBridge } from '@/services/pathPicker'
import { GlobalToastHost } from '@/services/toast'
import { accessLock, ACCESS_LOCK_CHANGED_EVENT } from '@/services/accessLock'

const defaultPlaybackSettings: PlaybackSettings = { playerPath: '', useSystemDefault: true, rememberPosition: true, rememberSize: true, defaultMode: 'floating', seekForwardSeconds: 30, seekBackwardSeconds: 5, rememberProgress: true, playbackRate: 1, autoPlayNext: false, rememberVolume: true, defaultMuted: false, volume: 1, windowX: 0, windowY: 0, windowWidth: 960, windowHeight: 540 }
function clampPlayerRect(rect: PlayerWindowRect) { const minWidth=Math.min(360,Math.max(240,window.innerWidth-16));const minHeight=Math.min(240,Math.max(180,window.innerHeight-16));const width=Math.min(Math.max(rect.width,minWidth),Math.max(minWidth,window.innerWidth-16));const height=Math.min(Math.max(rect.height,minHeight),Math.max(minHeight,window.innerHeight-16));return {x:Math.min(Math.max(8,rect.x),Math.max(8,window.innerWidth-width-8)),y:Math.min(Math.max(8,rect.y),Math.max(8,window.innerHeight-height-8)),width,height} }

type NavItem = readonly [string,string,ReactNode]
const primary:NavItem[]=[['首页','/',<NavHomeIcon/>],['影片墙','/media',<NavMoviesIcon/>],['媒体库','/libraries',<NavLibrariesIcon/>],['演员','/actors',<NavActorsIcon/>],['标签','/tags',<NavTagsIcon/>],['收藏','/favorites',<NavFavoritesIcon/>],['最近播放','/history',<NavHistoryIcon/>]]
const visibleUtility:NavItem[]=[['AI 智能助手','/ai-providers',<NavAiIcon/>],['任务中心','/tasks',<NavTasksIcon/>],['设置','/settings',<NavSettingsIcon/>]]

export default function AppShell(){
  const isMobile=useMediaQuery('(max-width:899.95px), (pointer: coarse) and (max-height:540px), (orientation: landscape) and (max-height:500px) and (max-width:1024px)');const isMobileLandscape=useMediaQuery('(orientation: landscape) and (max-height:540px) and (max-width:1024px)');const[mobileDrawerOpen,setMobileDrawerOpen]=useState(false)
  const navigate=useNavigate();const{pathname,search:locationSearch}=useLocation();const routeKey=pathname+locationSearch;const[search,setSearch]=useState('');const[bridgeOnline,setBridgeOnline]=useState<boolean>();const[health,setHealth]=useState<BridgeHealth>()
  const [activeTaskCount, setActiveTaskCount] = useState(0)
  const [updateNotice, setUpdateNotice] = useState<UpdateCheckResult | undefined>(() => getCachedUpdateCheckResult())
  const [updateDialogOpen, setUpdateDialogOpen] = useState(false)
  const desktopUpdate = useDesktopOneClickUpdate(updateNotice)
  const [webPlayback, setWebPlayback] = useState<WebPlaybackLaunchDetail>()
  const [mobileExternalMenuAnchor, setMobileExternalMenuAnchor] = useState<HTMLElement | null>(null)
  const [mobileCompatMode, setMobileCompatMode] = useState(false)
  const [mobileCompatDeinterlace, setMobileCompatDeinterlace] = useState(false)
  const [mobileReloadNonce, setMobileReloadNonce] = useState(0)
  const [mobileSubtitles, setMobileSubtitles] = useState<VideoSubtitleTrack[]>([])
  const [webPlaybackRecorded, setWebPlaybackRecorded] = useState(false)
  const playerInitializedRef = useRef(false)
  const mobileAutoFallbackRef = useRef(false)
  const mobilePendingRestoreRef = useRef<number | null>(null)
  const [playerError, setPlayerError] = useState('')
  const [playbackSettings, setPlaybackSettings] = useState<PlaybackSettings>(defaultPlaybackSettings)
  const [playbackSettingsLoaded, setPlaybackSettingsLoaded] = useState(false)
  const playbackSettingsRef = useRef(playbackSettings)
  const [playerRect, setPlayerRect] = useState<PlayerWindowRect>({ x: 40, y: 40, width: 960, height: 540 })
  const [playerPinned, setPlayerPinned] = useState(true)
  const [resumePosition, setResumePosition] = useState(0)
  const playerRef = useRef<HTMLDivElement|null>(null)
  const videoRef = useRef<HTMLVideoElement|null>(null)
  const saveRectTimer = useRef<number | undefined>(undefined)
  const saveVolumeTimer = useRef<number | undefined>(undefined)
  const playbackPosition = useRef(0)
  const lastPositionSave = useRef(0)
  const startupUpdateTimerRef = useRef<number | undefined>(undefined)
  const mobileFullscreenAttemptedRef = useRef(false)
  const searchRef=useRef<HTMLInputElement|null>(null);const shortcutsEnabled=useRef(true);const minimizedAtStartup=useRef(false);const closeBehavior=useRef<'exit'|'minimizeToTray'>('exit');const pathRef=useRef(pathname);const quittingRef=useRef(false)
  useEffect(()=>{
    let active=true
    let consecutiveFailures=0
    let timer:number|undefined
    const isHidden=()=>document.visibilityState==='hidden'
    const check=async()=>{
      if(isHidden()){
        return
      }
      try {
        const value=await bridge.health()
        if(!active)return
        consecutiveFailures=0
        setHealth(current => current && current.version === value.version && (current.devTag ?? null) === (value.devTag ?? null) && current.status === value.status && current.writeEnabled === value.writeEnabled && current.databaseAvailable === value.databaseAvailable ? current : value)
        setBridgeOnline(current => current === true ? current : true)
      } catch {
        if(!active)return
        consecutiveFailures+=1
        if(consecutiveFailures>=3)setBridgeOnline(current => current === false ? current : false)
      } finally {
        if(active && !isHidden())timer=window.setTimeout(check,consecutiveFailures>0?1500:20000)
      }
    }
    const onVisibility=()=>{
      if(document.visibilityState==='hidden'){ if(timer!==undefined){window.clearTimeout(timer);timer=undefined}; return }
      if(timer!==undefined){window.clearTimeout(timer);timer=undefined}
      void check()
    }
    document.addEventListener('visibilitychange',onVisibility)
    void check()
    void ensureVisiblePathMappings()
    warmupFnosHostBridge()
    return()=>{active=false;document.removeEventListener('visibilitychange',onVisibility);if(timer!==undefined)window.clearTimeout(timer)}
  },[])
  useEffect(()=>{
    if(bridgeOnline!==true){
      if(bridgeOnline===false)setActiveTaskCount(0)
      return
    }
    let active=true
    let timer:number|undefined
    let debounceTimer:number|undefined
    let controller:AbortController|undefined
    const isHidden=()=>document.visibilityState==='hidden'
    const isTaskMutationPath=(path:string)=>['/tasks','/sync','/scan','/generate','/organizer','/delete','/backfill','/orphan-resources','/metadata-completion','/metadata-repair','/sidecar-import','/duplicates'].some(fragment=>path.includes(fragment))
    const check=async()=>{
      if(isHidden())return
      controller?.abort()
      const currentController=new AbortController()
      controller=currentController
      let nextDelay=15000
      try{
        const page=await bridge.tasksPage(1,0,'active','',currentController.signal)
        if(!active||currentController.signal.aborted)return
        const count=Math.max(0,Number(page.total||0))
        setActiveTaskCount(current=>current===count?current:count)
        nextDelay=count>0?4000:15000
      }catch{
        if(!active||currentController.signal.aborted)return
        nextDelay=15000
      }finally{
        if(active&&!isHidden()){
          if(timer!==undefined)window.clearTimeout(timer)
          timer=window.setTimeout(()=>{void check()},nextDelay)
        }
      }
    }
    const scheduleImmediate=()=>{
      if(debounceTimer!==undefined)window.clearTimeout(debounceTimer)
      debounceTimer=window.setTimeout(()=>{
        debounceTimer=undefined
        if(timer!==undefined){window.clearTimeout(timer);timer=undefined}
        void check()
      },120)
    }
    const onVisibility=()=>{
      if(document.visibilityState==='hidden'){
        if(debounceTimer!==undefined){window.clearTimeout(debounceTimer);debounceTimer=undefined}
        if(timer!==undefined){window.clearTimeout(timer);timer=undefined}
        controller?.abort()
        return
      }
      scheduleImmediate()
    }
    const onDataChanged=(event:Event)=>{
      const path=(event as CustomEvent<{path?:string}>).detail?.path??''
      if(path&&isTaskMutationPath(path))scheduleImmediate()
    }
    document.addEventListener('visibilitychange',onVisibility)
    window.addEventListener(LMM_DATA_CHANGED_EVENT,onDataChanged)
    void check()
    return()=>{
      active=false
      controller?.abort()
      document.removeEventListener('visibilitychange',onVisibility)
      window.removeEventListener(LMM_DATA_CHANGED_EVENT,onDataChanged)
      if(debounceTimer!==undefined)window.clearTimeout(debounceTimer)
      if(timer!==undefined)window.clearTimeout(timer)
    }
  },[bridgeOnline])
  useEffect(()=>{
    let active=true
    bridge.allSettings().then(settings=>{
      if(!active)return
      shortcutsEnabled.current=settings.system?.globalShortcutsEnabled??true
      closeBehavior.current=settings.system?.closeBehavior??'exit'
      if(settings.playback){
        playbackSettingsRef.current=settings.playback
        setPlaybackSettings(settings.playback)
        setPlaybackSettingsLoaded(true)
      }
      if(settings.system?.autoCheckUpdates && startupUpdateTimerRef.current===undefined){
        startupUpdateTimerRef.current=window.setTimeout(()=>{
          void runStartupUpdateCheckOnce().then(result=>{
            if(active && shouldShowUpdateDialog(result))setUpdateDialogOpen(true)
          })
        }, 4000)
      }
      if(clientCapabilities().isDesktop&&settings.system?.startMinimizedToTray&&!minimizedAtStartup.current){
        minimizedAtStartup.current=true
        void import('@/services/desktopWindow').then(m=>m.hideDesktopWindow()).catch(()=>undefined)
      }
    }).catch(()=>{
      if(active)setPlaybackSettingsLoaded(true)
    })
    const onUpdateResult=(event:Event)=>{
      const detail=(event as CustomEvent<UpdateCheckResult>).detail
      if(active&&detail)setUpdateNotice(detail)
    }
    window.addEventListener(LMM_UPDATE_CHECK_EVENT,onUpdateResult)
    return()=>{active=false;window.removeEventListener(LMM_UPDATE_CHECK_EVENT,onUpdateResult);if(startupUpdateTimerRef.current!==undefined){window.clearTimeout(startupUpdateTimerRef.current);startupUpdateTimerRef.current=undefined}}
  },[])
  useEffect(()=>{
    if(!clientCapabilities().isDesktop)return
    let disposed=false
    let unlistenClose:(()=>void)|undefined
    let unlistenTray:(()=>void)|undefined
    void import('@/services/desktopWindow').then(({ cancelDesktopExitWatchdog, closeDesktopApp, hideDesktopWindow, onDesktopCloseRequested, onDesktopTrayQuit })=>{
      if(disposed)return
      const quit=async()=>{
        if(quittingRef.current)return
        quittingRef.current=true
        if(!(await confirmExitIfTasksRunning())){
          void cancelDesktopExitWatchdog()
          quittingRef.current=false
          return
        }
        try{
          await runAutoBackupIfDue()
          await closeDesktopApp()
        }catch{
          quittingRef.current=false
        }
      }
      onDesktopCloseRequested(async event=>{if(pathRef.current.startsWith('/settings'))return;event.preventDefault();if(closeBehavior.current==='minimizeToTray'){void hideDesktopWindow();return}await quit()}).then(value=>{if(disposed)value();else unlistenClose=value}).catch(()=>undefined)
      onDesktopTrayQuit(()=>{void quit()}).then(value=>{if(disposed)value();else unlistenTray=value}).catch(()=>undefined)
    }).catch(()=>undefined)
    return()=>{disposed=true;unlistenClose?.();unlistenTray?.()}
  },[])
  useEffect(()=>{
    const onAllSettings=(event:Event)=>{
      const detail=(event as CustomEvent<{system?:{globalShortcutsEnabled?:boolean;closeBehavior?:'exit'|'minimizeToTray'};playback?:PlaybackSettings}>)?.detail
      if(detail?.system){
        shortcutsEnabled.current=detail.system.globalShortcutsEnabled??true
        closeBehavior.current=detail.system.closeBehavior??'exit'
      }
      if(detail?.playback){
        playbackSettingsRef.current=detail.playback
        setPlaybackSettings(detail.playback)
        setPlaybackSettingsLoaded(true)
      }
    }
    window.addEventListener('lmm:settings-updated',onAllSettings)
    return()=>window.removeEventListener('lmm:settings-updated',onAllSettings)
  },[])
  useEffect(()=>{
    const applySettings=(settings:PlaybackSettings)=>{playbackSettingsRef.current=settings;setPlaybackSettings(settings);setPlaybackSettingsLoaded(true)}
    const onSettings=(event:Event)=>applySettings((event as CustomEvent<PlaybackSettings>).detail)
    const onPlayback=(event:Event)=>{
      const detail=(event as CustomEvent<WebPlaybackLaunchDetail>).detail
      const initialPosition = detail.isMultiFile ? 0 : (detail.lastPositionSeconds ?? 0)
      playbackPosition.current=initialPosition;lastPositionSave.current=0;setResumePosition(initialPosition);setPlayerError('');mobileFullscreenAttemptedRef.current=false;mobileAutoFallbackRef.current=false;mobilePendingRestoreRef.current=null;setMobileExternalMenuAnchor(null);setMobileCompatMode(false);setMobileCompatDeinterlace(false);setMobileReloadNonce(0)
      if (!detail.isMultiFile && detail.lastPositionSeconds === undefined) {
        void bridge.movie(detail.movieId).then(movie=>{
          const videoFiles = (movie.mediaFiles ?? []).filter(file => file.existsState !== 'Missing')
          const multiFile = videoFiles.length > 1
          const position = multiFile ? 0 : (movie.lastPositionSeconds??0)
          playbackPosition.current=position;setResumePosition(position)
        }).catch(()=>undefined)
      }
      setWebPlayback(detail);setWebPlaybackRecorded(false)
    }
    window.addEventListener('lmm:playback-settings-updated',onSettings)
    window.addEventListener('lmm:web-playback',onPlayback)
    return()=>{window.removeEventListener('lmm:playback-settings-updated',onSettings);window.removeEventListener('lmm:web-playback',onPlayback)}
  },[])
  useEffect(()=>{if(!webPlayback||!playbackSettingsLoaded){if(!webPlayback)playerInitializedRef.current=false;return}if(playerInitializedRef.current)return;playerInitializedRef.current=true;const settings=playbackSettings;const width=settings.rememberSize&&settings.windowWidth>=360?settings.windowWidth:960;const height=settings.rememberSize&&settings.windowHeight>=240?settings.windowHeight:Math.round(width/(16/9));const savedPosition=settings.rememberPosition&&(settings.windowX!==0||settings.windowY!==0);const x=savedPosition?settings.windowX:Math.max(16,(window.innerWidth-width)/2);const y=savedPosition?settings.windowY:Math.max(16,(window.innerHeight-height)/2);setPlayerRect(clampPlayerRect({x,y,width,height}))},[webPlayback,playbackSettingsLoaded])
  useEffect(()=>{if(!isMobile||!webPlayback){setMobileSubtitles([]);return}const controller=new AbortController();const local=bridge.videoSubtitles(webPlayback.movieId,webPlayback.mediaFileId,controller.signal).then(res=>res?.items??[]).catch(()=>[]);const cloud=webPlayback.sourceType==='RemoteCloud'?bridge.cloudSubtitles(webPlayback.movieId,webPlayback.mediaFileId,controller.signal).then(res=>res?.items??[]).catch(()=>[]):Promise.resolve([]);void Promise.all([local,cloud]).then(([a,b])=>setMobileSubtitles([...a,...b])).catch(()=>setMobileSubtitles([]));return()=>controller.abort()},[isMobile,webPlayback?.movieId,webPlayback?.mediaFileId,webPlayback?.sourceType])
  useEffect(()=>()=>{if(saveRectTimer.current!==undefined)window.clearTimeout(saveRectTimer.current);if(saveVolumeTimer.current!==undefined)window.clearTimeout(saveVolumeTimer.current)},[])
  useEffect(()=>{const video=videoRef.current;const hlsOn=Boolean(webPlayback&&((mobileCompatMode&&webPlayback.transcodeHlsUrl)||(!mobileCompatMode&&webPlayback.hlsUrl&&webPlayback.playbackMode&&webPlayback.playbackMode!=='direct')));if(!isMobile||!webPlayback||!video||hlsOn||mobileCompatMode)return;if(webPlayback.isMultiFile||!playbackSettings.rememberProgress||resumePosition<=0)return;const restore=()=>{if(video.duration>0)video.currentTime=Math.min(resumePosition,Math.max(0,video.duration-1))};if(video.readyState>=1)restore();else{video.addEventListener('loadedmetadata',restore,{once:true});return()=>video.removeEventListener('loadedmetadata',restore)}},[isMobile,webPlayback?.url,webPlayback?.isMultiFile,webPlayback?.hlsUrl,webPlayback?.playbackMode,webPlayback?.transcodeHlsUrl,mobileCompatMode,resumePosition,playbackSettings.rememberProgress])
  const persistPlayerRect=(rect:PlayerWindowRect)=>{
    const prev = playbackSettingsRef.current
    const changed = Math.round(prev.windowX) !== Math.round(rect.x) || Math.round(prev.windowY) !== Math.round(rect.y) || Math.round(prev.windowWidth) !== Math.round(rect.width) || Math.round(prev.windowHeight) !== Math.round(rect.height)
    setPlayerRect(current => Math.round(current.x) === Math.round(rect.x) && Math.round(current.y) === Math.round(rect.y) && Math.round(current.width) === Math.round(rect.width) && Math.round(current.height) === Math.round(rect.height) ? current : rect)
    if (!changed) return
    if(saveRectTimer.current!==undefined)window.clearTimeout(saveRectTimer.current)
    saveRectTimer.current=window.setTimeout(()=>{const next={...playbackSettingsRef.current,windowX:Math.round(rect.x),windowY:Math.round(rect.y),windowWidth:Math.round(rect.width),windowHeight:Math.round(rect.height)};playbackSettingsRef.current=next;setPlaybackSettings(next);void bridge.savePlaybackSettings(next).then(saved=>{playbackSettingsRef.current=saved;setPlaybackSettings(saved)}).catch(()=>undefined)},450)
  }
  const recordWebPlayback=()=>{if(!webPlayback||webPlaybackRecorded)return;setWebPlaybackRecorded(true);void bridge.recordPlayback(webPlayback.movieId,{mediaFileId:webPlayback.mediaFileId,startedAt:new Date().toISOString(),endedAt:new Date().toISOString(),playerName:clientCapabilities().isDesktop?'desktop-builtin-video':'html5-web-video'})}
  const savePositionSeconds=(seconds:number)=>{if(!webPlayback||webPlayback.isMultiFile||!playbackSettingsRef.current.rememberProgress||!Number.isFinite(seconds))return;playbackPosition.current=Math.floor(seconds);void bridge.savePlaybackPosition(webPlayback.movieId,playbackPosition.current).catch(()=>undefined)}
  const saveCurrentPosition=()=>{const video=videoRef.current;if(video&&Number.isFinite(video.currentTime)){savePositionSeconds(video.currentTime);return}if(playbackPosition.current>0)savePositionSeconds(playbackPosition.current)}
  const closePlayback=(ended=false)=>{if(ended){if(webPlayback&&!webPlayback.isMultiFile&&playbackSettingsRef.current.rememberProgress){playbackPosition.current=0;void bridge.savePlaybackPosition(webPlayback.movieId,0).catch(()=>undefined)}}else{saveCurrentPosition()}if(videoRef.current){videoRef.current.pause();videoRef.current.removeAttribute('src');videoRef.current.load()}if(document.fullscreenElement)void document.exitFullscreen().catch(()=>undefined);clearActivePlayback();setMobileExternalMenuAnchor(null);setWebPlayback(undefined)}
  const playQueueOffset=(offset:number)=>{
    if(!webPlayback?.queue?.length)return
    const nextIdx=(webPlayback.queueIndex??0)+offset
    const target=webPlayback.queue[nextIdx]
    if(!target)return
    void playMovie(target.movieId,webPlayback.filters,target.mediaFileId,{
      code:target.displayName,
      queue:webPlayback.queue,
      queueIndex:nextIdx,
    }).catch((reason:Error)=>setPlayerError(reason.message))
  }
  const handleWebPlaybackEnded=()=>{
    if(!webPlayback){closePlayback(true);return}
    if(!webPlayback.isMultiFile&&playbackSettingsRef.current.rememberProgress){
      playbackPosition.current=0
      void bridge.savePlaybackPosition(webPlayback.movieId,0).catch(()=>undefined)
    }
    if(!isMobile&&playbackSettingsRef.current.autoPlayNext){
      const queue=webPlayback.queue
      const nextIdx=(webPlayback.queueIndex??0)+1
      if(queue&&nextIdx<queue.length){
        playQueueOffset(1)
        return
      }
      if(!webPlayback.isMultiFile){
        void bridge.neighbors(webPlayback.movieId,webPlayback.filters).then(res=>{
          if(res.nextId){
            return playMovie(res.nextId,webPlayback.filters)
          }
          closePlayback(true)
        }).catch(()=>closePlayback(true))
        return
      }
    }
    closePlayback(true)
  }
  useEffect(()=>{if(!webPlayback)return;const onPageHide=()=>saveCurrentPosition();window.addEventListener('pagehide',onPageHide);return()=>window.removeEventListener('pagehide',onPageHide)},[webPlayback])
  useEffect(()=>{if(webPlayback&&!playerPinned&&routeKey!==pathRef.current)closePlayback();pathRef.current=routeKey},[routeKey,playerPinned,webPlayback])
  const savePlaybackPreference=(next: PlaybackSettings)=>{playbackSettingsRef.current=next;setPlaybackSettings(next);void bridge.savePlaybackSettings(next).catch((reason: Error)=>setPlayerError(`播放器设置保存失败：${reason.message}`))}
  const onVideoVolumeChange=()=>{const video=videoRef.current;if(!video||!playbackSettingsRef.current.rememberVolume)return;const volume=video.volume;if(saveVolumeTimer.current!==undefined)window.clearTimeout(saveVolumeTimer.current);saveVolumeTimer.current=window.setTimeout(()=>{const next={...playbackSettingsRef.current,volume};if(next.volume!==playbackSettingsRef.current.volume)savePlaybackPreference(next)},350)}
  useEffect(()=>{if(videoRef.current)videoRef.current.playbackRate=playbackSettings.playbackRate},[playbackSettings.playbackRate])
  useEffect(()=>{const handle=(event:KeyboardEvent)=>{
    if(!shortcutsEnabled.current||event.defaultPrevented)return
    if(event.key==='/'&&!event.ctrlKey&&!event.altKey&&!event.metaKey&&!event.shiftKey){
      if(isShortcutBlocked(event))return
      event.preventDefault();searchRef.current?.focus();searchRef.current?.select()
      return
    }
    if(!event.ctrlKey)return
    const key=event.key.toLowerCase()
    if(key!=='k'&&!(key==='f'&&!pathRef.current.startsWith('/settings')&&!pathRef.current.startsWith('/tasks')&&!pathRef.current.startsWith('/data-center')&&!pathRef.current.startsWith('/smart-organization')))return
    if(isShortcutBlocked(event))return
    event.preventDefault();searchRef.current?.focus();searchRef.current?.select()
  };window.addEventListener('keydown',handle);return()=>window.removeEventListener('keydown',handle)},[])
  useEffect(()=>{setMobileDrawerOpen(false)},[routeKey])
  const submit=(event:FormEvent)=>{event.preventDefault();const value=search.trim();if(value){setMobileDrawerOpen(false);navigate(`/search?q=${encodeURIComponent(value)}`)}}
  const nav=(items:NavItem[])=>items.map(([label,path,icon])=>{const targetPath=path.split('?')[0];return <ListItemButton key={path} selected={targetPath==='/'?pathname===targetPath:pathname.startsWith(targetPath)} onMouseEnter={()=>preloadRoute(path)} onFocus={()=>preloadRoute(path)} onClick={()=>{setMobileDrawerOpen(false);navigate(path)}} sx={(theme)=>{const dark=theme.palette.mode==='dark';return{position:'relative',borderRadius:2.25,mb:.45,py:.82,px:1.25,'&:hover':{transform:'translateX(2px)'},'&.Mui-selected':{bgcolor:alpha(theme.palette.primary.main,dark?0.18:0.11),color:'primary.main','& .MuiListItemText-primary':{fontWeight:750},'&::before':{content:'""',position:'absolute',left:-4,top:7,bottom:7,width:3.5,borderRadius:99,bgcolor:'primary.main',boxShadow:dark?`0 0 10px ${alpha(theme.palette.primary.main,0.65)}`:'none'}},'&.Mui-selected:hover':{bgcolor:alpha(theme.palette.primary.main,dark?0.24:0.16)},'@media (prefers-reduced-motion: reduce)':{transition:'none','&:hover':{transform:'none'}}}}}><ListItemIcon sx={{minWidth:34}}>{icon}</ListItemIcon><ListItemText primary={label}/>{targetPath==='/tasks'&&activeTaskCount>0&&<Box component="span" aria-label={`进行中任务 ${activeTaskCount} 项`} title={`任务中心：${activeTaskCount} 项任务进行中`} sx={(theme)=>({ml:.75,px:.75,minWidth:20,height:18,borderRadius:99,display:'inline-flex',alignItems:'center',justifyContent:'center',fontSize:'0.7rem',fontWeight:700,fontVariantNumeric:'tabular-nums',lineHeight:1,flexShrink:0,bgcolor:alpha(theme.palette.primary.main,theme.palette.mode==='dark'?0.24:0.14),color:'primary.main'})}>{activeTaskCount>999?'999+':activeTaskCount}</Box>}</ListItemButton>})
  const searchInput=(placeholder:string,attachRef=true)=><Box component="form" onSubmit={submit} sx={{flex:1,minWidth:0}}><OutlinedInput inputRef={attachRef?searchRef:undefined} size="small" fullWidth value={search} onChange={(event)=>setSearch(event.target.value)} onKeyDown={(event)=>{if(event.key==='Escape'){event.preventDefault();if(search)setSearch('');else searchRef.current?.blur()}}} placeholder={placeholder} inputProps={{'aria-label':'全局搜索'}}
    startAdornment={<InputAdornment position="start"><SearchRoundedIcon fontSize="small"/></InputAdornment>}
    endAdornment={search ? <InputAdornment position="end"><IconButton size="small" edge="end" aria-label="清空搜索" onClick={()=>{setSearch('');searchRef.current?.focus()}}><CloseRoundedIcon sx={{fontSize:16}}/></IconButton></InputAdornment> : undefined}/></Box>
  const [accessLockEnabled, setAccessLockEnabled] = useState(false)
  useEffect(() => {
    const refresh = () => accessLock.status().then(value => setAccessLockEnabled(value.enabled)).catch(() => setAccessLockEnabled(false))
    void refresh()
    window.addEventListener(ACCESS_LOCK_CHANGED_EVENT, refresh)
    return () => window.removeEventListener(ACCESS_LOCK_CHANGED_EVENT, refresh)
  }, [])
  const lockNow = () => {
    void accessLock.lock().finally(() => window.dispatchEvent(new Event(ACCESS_LOCK_CHANGED_EVENT)))
  }
  const sidebarContent=<>
    <Box sx={{px:1.5,py:1.75,display:'flex',alignItems:'center',gap:1}}><Box sx={{flex:1,minWidth:0}}><BrandMark/></Box>{accessLockEnabled && <IconButton size="small" title="立即锁定" aria-label="立即锁定" onClick={lockNow}><LockRoundedIcon fontSize="small"/></IconButton>}</Box><Divider/>
    <Box sx={{px:1.25,pt:1.25}}>{searchInput('全局搜索 ( / )',!isMobile)}</Box>
    <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}><List sx={{px:1.1,py:1}}>{nav(primary)}</List><Divider sx={{mx:1.25}}/><List sx={{px:1.1,py:1}}>{nav(visibleUtility)}</List></Box>
    <Box><Divider/><Box sx={{px:2,py:1.25}}>
      <Box sx={{display:'grid',gridTemplateColumns:'max-content minmax(0,1fr)',columnGap:0.75,rowGap:0.25,alignItems:'baseline'}}>
        <Typography variant="caption" title={buildInfo.revision} sx={{fontWeight:600,color:bridgeOnline===false?'error.main':'text.secondary'}}>LMM</Typography>
        <Box sx={{display:'flex',alignItems:'center',justifyContent:'space-between',gap:0.5,minWidth:0}}>
          <Typography variant="caption" title={`${buildInfo.version}${buildInfo.devTag ? ` ${buildInfo.devTag}` : ''} · ${buildInfo.revision}`} sx={{fontWeight:600,fontVariantNumeric:'tabular-nums',overflowWrap:'anywhere',color:bridgeOnline===false?'error.main':'text.secondary'}}>{buildInfo.version}{buildInfo.devTag ? ` ${buildInfo.devTag}` : ''}</Typography>
          <Button
            size="small"
            color="inherit"
            onClick={() => openFeedbackPage({ template: 'choose', version: buildInfo.version, isMobile })}
            sx={{ minWidth: 'auto', flexShrink: 0, px: 0.5, py: 0, fontSize: '0.7rem', lineHeight: 1.5, color: 'text.secondary', '&:hover': { color: 'primary.main' } }}
            startIcon={<FeedbackOutlinedIcon sx={{ fontSize: '13px !important' }}/>}
          >
            反馈
          </Button>
        </Box>
        {bridgeOnline===false ? (
          <Typography variant="caption" title="服务暂时无响应" sx={{gridColumn:'1 / -1',fontWeight:600,color:'error.main'}}>服务无响应</Typography>
        ) : (
          <>
            <Typography variant="caption" title={`服务 ${health?.version ?? 'unknown'}${health?.devTag ? ` ${health.devTag}` : ''} 已连接`} sx={{display:'flex',justifyContent:'space-between',fontWeight:600,color:'success.main'}}><span>服</span><span>务</span></Typography>
            <Typography variant="caption" title={`服务 ${health?.version ?? 'unknown'}${health?.devTag ? ` ${health.devTag}` : ''} 已连接`} sx={{fontWeight:600,fontVariantNumeric:'tabular-nums',overflowWrap:'anywhere',color:'success.main'}}>{health?.version ?? 'unknown'}{health?.devTag ? ` ${health.devTag}` : ''}</Typography>
          </>
        )}
      </Box>
      {updateNotice?.status==='update-available'&&updateNotice.latestVersion&&<Chip size="small" color="warning" variant="outlined" label={`发现新版本 v${updateNotice.latestVersion}`} onClick={()=>{setMobileDrawerOpen(false);setUpdateDialogOpen(true)}} sx={{mt:.75,maxWidth:'100%',height:22,fontSize:'0.7rem',cursor:'pointer'}}/>}
    </Box></Box>
  </>
  const activeBottomTab = pathname === '/' ? '/' : (pathname.startsWith('/media') || pathname.startsWith('/movies/')) ? '/media' : pathname.startsWith('/actors') ? '/actors' : pathname.startsWith('/favorites') ? '/favorites' : 'more'
  const enterMobileFullscreen = () => {
    const video = videoRef.current as (HTMLVideoElement & { webkitEnterFullscreen?: () => void }) | null
    if (video?.webkitEnterFullscreen) {
      try { video.webkitEnterFullscreen(); return } catch { /* fallback below */ }
    }
    if (document.fullscreenElement) { void document.exitFullscreen().catch(()=>undefined); return }
    const target = video ?? playerRef.current
    if (target?.requestFullscreen) {
      void target.requestFullscreen().catch(() => undefined)
    }
  }
  const openMobileExternal = (kind: 'fnos' | ExternalWebPlayerKind | 'copy') => {
    setMobileExternalMenuAnchor(null)
    if (!webPlayback) return
    if (kind === 'fnos') {
      if (webPlayback.fnosHostPath) {
        void tryOpenInFnosNativePlayer(webPlayback.fnosHostPath).then(ok => {
          if (ok) closePlayback()
          else setPlayerError('未能直接唤起飞牛自带播放器，请尝试用浏览器新窗口或 VLC/Infuse 打开。')
        })
      }
      return
    }
    if (kind === 'copy') {
      void copyTextToClipboard(webPlayback.url)
      return
    }
    launchExternalWebPlayer(kind, webPlayback.url)
  }
  const formatVideoError = (video: HTMLVideoElement | null) => {
    if (webPlayback?.extension?.trim().toLowerCase().replace(/^\./, '') === 'iso') {
      return activeMobileHls
        ? 'ISO 服务端拆流转码播放中断，请点击重试或点击右上角「外部打开」使用 PotPlayer、VLC 播放。'
        : (webPlayback.repairReason || '当前 ISO 光盘镜像无法自动拆流；请点击右上角「外部打开」使用 PotPlayer、VLC 等外部播放器播放。')
    }
    const code = video?.error?.code
    if (code === 1) return '视频加载被中止，请点击重试。'
    if (code === 2) return '网络或连接中断，请检查网络后点击重试。'
    if (code === 3) return '视频解码失败：移动端浏览器可能不支持该编码（如 HEVC/AC3）。可点击右上角「外部打开」用原生窗口或 VLC/Infuse 播放。'
    if (code === 4) return '当前浏览器不支持此视频格式（例如部分 MKV/AVI/ISO 文件），请点击右上角「外部打开」调用外部播放器或复制直链。'
    return '视频播放中断。请点击重试或使用「外部打开」切换到系统/外部播放器。'
  }
  const inlineAttrs = isMobile ? {} : ({ playsInline: true, 'webkit-playsinline': 'true', 'x5-playsinline': 'true' } as Record<string, unknown>)
  const activeMobileHls = Boolean(webPlayback && (
    (mobileCompatMode && webPlayback.transcodeHlsUrl)
    || (!mobileCompatMode && webPlayback.hlsUrl && webPlayback.playbackMode && webPlayback.playbackMode !== 'direct')
  ))
  const activeMobileSrc = webPlayback
    ? (mobileCompatMode
      ? (webPlayback.transcodeHlsUrl
        ? (mobileCompatDeinterlace
          ? `${webPlayback.transcodeHlsUrl}${webPlayback.transcodeHlsUrl.includes('?') ? '&' : '?'}deinterlace=1`
          : webPlayback.transcodeHlsUrl)
        : `${webPlayback.url}${webPlayback.url.includes('?') ? '&' : '?'}compat=1`)
      : (webPlayback.hlsUrl && webPlayback.playbackMode && webPlayback.playbackMode !== 'direct'
        ? webPlayback.hlsUrl
        : webPlayback.url))
    : ''
  const playerErrorActions = webPlayback ? (
    <Box sx={{ display: 'flex', gap: .5, flexWrap: 'wrap' }}>
      <Button color="inherit" size="small" onClick={()=>{setPlayerError('');if(activeMobileHls){mobilePendingRestoreRef.current=videoRef.current?.currentTime||playbackPosition.current;setMobileReloadNonce(n=>n+1)}else if(videoRef.current){videoRef.current.load();void videoRef.current.play().catch(()=>undefined)}}}>重试</Button>
      <Button color="inherit" size="small" onClick={()=>launchExternalWebPlayer('native',webPlayback.url)}>新窗口</Button>
      <Button color="inherit" size="small" onClick={()=>{void copyTextToClipboard(webPlayback.url)}}>复制链接</Button>
    </Box>
  ) : undefined
  useEffect(()=>{
    const video=videoRef.current
    if(!isMobile||!webPlayback||!playbackSettingsLoaded||!video||!activeMobileSrc)return
    const startPos=mobilePendingRestoreRef.current!==null
      ? mobilePendingRestoreRef.current
      : (!webPlayback.isMultiFile&&playbackSettingsRef.current.rememberProgress&&resumePosition>0?resumePosition:undefined)
    mobilePendingRestoreRef.current=null
    const detach=attachMediaSource(video,{
      src:activeMobileSrc,
      isHls:activeMobileHls,
      startPosition:activeMobileHls?startPos:undefined,
      onReady:()=>{
        video.playbackRate=playbackSettingsRef.current.playbackRate
        video.volume=playbackSettingsRef.current.rememberVolume?playbackSettingsRef.current.volume:1
        video.muted=playbackSettingsRef.current.defaultMuted
        void video.play().catch(()=>undefined)
      },
      onFatalError:(message)=>{
        if(!mobileCompatMode&&activeMobileHls&&webPlayback.playbackMode!=='hls-transcode'&&!mobileAutoFallbackRef.current&&webPlayback.transcodeHlsUrl){
          mobileAutoFallbackRef.current=true
          mobilePendingRestoreRef.current=video.currentTime||playbackPosition.current
          setPlayerError('')
          setMobileCompatDeinterlace(false)
          setMobileCompatMode(true)
          return
        }
        setPlayerError(message)
      },
    })
    return()=>detach()
  },[isMobile,webPlayback?.url,playbackSettingsLoaded,activeMobileSrc,activeMobileHls,resumePosition,mobileCompatMode,mobileReloadNonce])
  const videoElement = webPlayback && playbackSettingsLoaded ? (
    <video ref={videoRef} key={webPlayback.url} preload={mobileCompatMode ? 'auto' : 'metadata'} controls autoPlay {...inlineAttrs} onPlay={recordWebPlayback} onPause={saveCurrentPosition} onCanPlay={event=>{if(mobileCompatMode&&event.currentTarget.paused)void event.currentTarget.play().catch(()=>undefined)}} onVolumeChange={onVideoVolumeChange} onError={event=>{setPlayerError(formatVideoError(event.currentTarget))}} onEnded={handleWebPlaybackEnded} onTimeUpdate={()=>{const video=videoRef.current;if(!video)return;playbackPosition.current=Math.floor(video.currentTime);if(Date.now()-lastPositionSave.current>10000){lastPositionSave.current=Date.now();saveCurrentPosition()}}} onLoadedMetadata={event=>{const video=event.currentTarget;video.playbackRate=playbackSettings.playbackRate;video.volume=playbackSettings.rememberVolume?playbackSettings.volume:1;video.muted=playbackSettings.defaultMuted;if(!activeMobileHls&&!mobileCompatMode&&!webPlayback.isMultiFile&&playbackSettings.rememberProgress&&resumePosition>0&&video.duration>0)video.currentTime=Math.min(resumePosition,Math.max(0,video.duration-1));if(isMobile&&!mobileFullscreenAttemptedRef.current){mobileFullscreenAttemptedRef.current=true;window.setTimeout(()=>enterMobileFullscreen(),50)}}} style={{width:'100%',minHeight:0,flex:1,background:'#000',objectFit:'contain'}}>
      {mobileSubtitles.map((track, idx) => {
        const subSrc = resolvePlaybackUrl(track.url)
        return subSrc ? <track key={`${track.index}:${subSrc}`} kind="subtitles" label={track.label} srcLang={track.language} src={subSrc} default={idx === 0} /> : null
      })}
    </video>
  ) : null

  const closeUpdateDialogLater = () => {
    snoozeUpdateDialogForSession(updateNotice?.latestVersion)
    setUpdateDialogOpen(false)
  }
  const ignoreCurrentUpdateVersion = () => {
    dismissUpdateDialogForVersion(updateNotice?.latestVersion)
    setUpdateDialogOpen(false)
  }
  const openUpdateAboutPage = () => {
    snoozeUpdateDialogForSession(updateNotice?.latestVersion)
    setUpdateDialogOpen(false)
    navigate('/settings?section=about')
  }
  const openUpdateReleasePage = () => {
    snoozeUpdateDialogForSession(updateNotice?.latestVersion)
    setUpdateDialogOpen(false)
    openExternalUrl(updateNotice?.releaseUrl || DEFAULT_RELEASES_URL)
  }

  return <Box onContextMenu={(event) => {
    const target = event.target
    if (target instanceof HTMLElement && (target.isContentEditable || target.closest('input, textarea, [contenteditable="true"]'))) return
    if (window.getSelection()?.toString()) return
    event.preventDefault()
  }} sx={isMobile
    ? {height:'100dvh',minHeight:0,maxWidth:'100vw',display:'flex',flexDirection:'column',overflow:'hidden'}
    : {height:'100%',minHeight:'100vh',display:'grid',gridTemplateColumns:'220px minmax(0,1fr)',overflow:'hidden'}}>
    {!isMobile ? (
      <Paper square elevation={0} sx={{borderRight:1,borderColor:'divider',bgcolor:theme=>theme.palette.mode==='dark'?'#0d111a':'#fafbfd',display:'flex',flexDirection:'column',minHeight:'100vh',height:'100%'}}>
        {sidebarContent}
      </Paper>
    ) : (
      <Drawer anchor="left" open={mobileDrawerOpen} onClose={()=>setMobileDrawerOpen(false)} slotProps={{paper:{sx:{width:272,maxWidth:'82vw',pt:'env(safe-area-inset-top)',pl:'env(safe-area-inset-left)',display:'flex',flexDirection:'column'}}}}>
        {sidebarContent}
      </Drawer>
    )}
    <Box component="main" sx={isMobile
      ? {flex:1,minHeight:0,overflowY:'auto',overflowX:'hidden',WebkitOverflowScrolling:'touch',pl:'max(8px, env(safe-area-inset-left))',pr:'max(8px, env(safe-area-inset-right))',pt:isMobileLandscape?'calc(6px + env(safe-area-inset-top))':'calc(8px + env(safe-area-inset-top))',pb:isMobileLandscape?'calc(48px + env(safe-area-inset-bottom))':'calc(58px + env(safe-area-inset-bottom))',minWidth:0,bgcolor:pathname.startsWith('/settings')?'background.paper':undefined}
      : {overflowY:'auto',scrollbarGutter:'stable',p:{xs:1.75,lg:2.25,xl:3},minWidth:0,bgcolor:pathname.startsWith('/settings')?'background.paper':undefined,backgroundImage:(theme)=>pathname.startsWith('/settings')?'none':(theme.palette.mode==='dark'?'radial-gradient(ellipse 80% 45% at 50% -10%, rgba(46,134,255,.07), transparent)':'radial-gradient(ellipse 80% 45% at 50% -10%, rgba(0,122,255,.045), transparent)')}}>
      <GlobalToastHost/>
      {bridgeOnline===false&&<Alert severity="error" sx={{mb:2}}>服务已停止响应。请稍后重试；未完成的持久任务会在下次连接后恢复为可重试状态。</Alert>}
      <Box key={pathname} className="lmm-motion-page" sx={{minWidth:0,animation:'lmmPageEnter .16s ease-out','@media (prefers-reduced-motion: reduce)':{animation:'none'}}}>
        <Outlet/>
      </Box>
    </Box>
    <BackToTopFab
      pathname={pathname}
      isMobile={isMobile}
      isMobileLandscape={isMobileLandscape}
      hidden={Boolean(isMobile && webPlayback && playbackSettingsLoaded)}
    />
    {isMobile && <Paper square elevation={6} sx={{flexShrink:0,borderTop:1,borderColor:'divider',bgcolor:theme=>theme.palette.mode==='dark'?'rgba(13,17,26,.88)':'rgba(255,255,255,.9)',backdropFilter:'blur(16px)',WebkitBackdropFilter:'blur(16px)',pl:'env(safe-area-inset-left)',pr:'env(safe-area-inset-right)',pb:'env(safe-area-inset-bottom)',zIndex:theme=>theme.zIndex.appBar}}>
      <BottomNavigation showLabels value={activeBottomTab} onChange={(_,next)=>{if(next==='more'){setMobileDrawerOpen(true);return}navigate(String(next))}} sx={{height:isMobileLandscape?42:50,bgcolor:'transparent','& .MuiBottomNavigationAction-root':{minWidth:0,px:.25,py:.4,transition:'transform .15s ease'},'& .Mui-selected svg':{transform:'scale(1.08)'},'& svg':{transition:'transform .16s ease'}}}>
        <BottomNavigationAction label="首页" value="/" icon={<NavHomeIcon size={isMobileLandscape?18:20}/>}/>
        <BottomNavigationAction label="影片墙" value="/media" icon={<NavMoviesIcon size={isMobileLandscape?18:20}/>}/>
        <BottomNavigationAction label="演员" value="/actors" icon={<NavActorsIcon size={isMobileLandscape?18:20}/>}/>
        <BottomNavigationAction label="收藏" value="/favorites" icon={<NavFavoritesIcon size={isMobileLandscape?18:20}/>}/>
        <BottomNavigationAction label="更多" value="more" icon={<Badge variant="dot" color="primary" invisible={activeTaskCount<=0}><NavMoreIcon size={isMobileLandscape?18:20}/></Badge>}/>
      </BottomNavigation>
    </Paper>}
    {webPlayback&&playbackSettingsLoaded&&(isMobile ? (
      <Box ref={playerRef} sx={{position:'fixed',inset:0,width:'100vw',height:'100dvh',zIndex:1700,display:'flex',flexDirection:'column',bgcolor:'#0a0c10',color:'white',pt:'env(safe-area-inset-top)',pb:'env(safe-area-inset-bottom)',pl:'env(safe-area-inset-left)',pr:'env(safe-area-inset-right)'}}>
        <Box sx={{minHeight:isMobileLandscape?40:46,px:1,display:'flex',alignItems:'center',gap:.5,borderBottom:'1px solid rgba(255,255,255,.12)'}}>
          <Typography variant="subtitle2" noWrap sx={{flex:1,minWidth:0,fontWeight:750}}>{webPlayback.displayName}</Typography>
          <Button size="small" color={mobileCompatMode ? 'primary' : 'inherit'} variant={mobileCompatMode ? 'contained' : 'text'} onClick={() => { mobilePendingRestoreRef.current = videoRef.current?.currentTime ?? playbackPosition.current; setPlayerError(''); const nextCompat = !mobileCompatMode; setMobileCompatDeinterlace(nextCompat); setMobileCompatMode(nextCompat) }} sx={{whiteSpace:'nowrap',flexShrink:0}}>{mobileCompatMode ? '防抖·开' : '防抖'}</Button>
          <Button size="small" color="inherit" startIcon={<OpenInNewRoundedIcon fontSize="small"/>} onClick={event=>setMobileExternalMenuAnchor(event.currentTarget)} sx={{whiteSpace:'nowrap',flexShrink:0}}>外部打开</Button>
          <IconButton size="small" color="inherit" aria-label="关闭播放器" onClick={()=>closePlayback()}><CloseRoundedIcon/></IconButton>
        </Box>
        {playerError&&<Alert severity="warning" action={playerErrorActions} onClose={()=>setPlayerError('')}>{playerError}</Alert>}
        {videoElement}
        <Menu anchorEl={mobileExternalMenuAnchor} open={Boolean(mobileExternalMenuAnchor)} onClose={()=>setMobileExternalMenuAnchor(null)} sx={{zIndex:1800}}>
          {webPlayback.fnosHostPath && <MenuItem onClick={()=>openMobileExternal('fnos')}>用飞牛自带播放器打开</MenuItem>}
          <MenuItem onClick={()=>openMobileExternal('native')}>浏览器原生新窗口打开</MenuItem>
          <MenuItem onClick={()=>openMobileExternal('vlc')}>VLC 播放器打开</MenuItem>
          <MenuItem onClick={()=>openMobileExternal('nplayer')}>nPlayer 打开</MenuItem>
          <MenuItem onClick={()=>openMobileExternal('infuse')}>Infuse 打开</MenuItem>
          <MenuItem onClick={()=>openMobileExternal('copy')}>复制视频直链</MenuItem>
        </Menu>
      </Box>
    ) : (
      <FloatingCinemaPlayer
        playback={webPlayback}
        playbackSettings={playbackSettings}
        initialRect={playerRect}
        resumePosition={resumePosition}
        pinned={playerPinned}
        playerError={playerError}
        onPlayerError={setPlayerError}
        onTogglePin={() => {
          const next = !playerPinned
          setPlayerPinned(next)
          return next
        }}
        onOpenSettings={() => {
          closePlayback()
          navigate('/settings?section=playback')
        }}
        onClose={() => closePlayback()}
        onPersistRect={persistPlayerRect}
        onSavePreference={savePlaybackPreference}
        onPlayQueueOffset={playQueueOffset}
        onPlaybackStarted={recordWebPlayback}
        onSavePosition={savePositionSeconds}
        onEnded={handleWebPlaybackEnded}
      />
    ))}
    <Dialog
      open={Boolean(updateDialogOpen && updateNotice?.status === 'update-available' && updateNotice.latestVersion)}
      onClose={closeUpdateDialogLater}
      fullWidth
      maxWidth="sm"
    >
      <DialogTitle sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 1, flexWrap: 'wrap' }}>
        <Typography variant="h6" component="span" sx={{ fontWeight: 700 }}>发现新版本</Typography>
        {updateNotice?.latestVersion && <Chip size="small" color="warning" variant="outlined" label={`v${updateNotice.latestVersion}`} />}
      </DialogTitle>
      <DialogContent dividers>
        <Stack spacing={1.5}>
          <Typography variant="body2">
            当前版本：<strong>v{updateNotice?.currentVersion}</strong> → 最新版本：<strong>v{updateNotice?.latestVersion}</strong>
          </Typography>
          {updateNotice?.releaseNotes?.trim() ? (
            <Box
              sx={{
                p: 1.5,
                borderRadius: 1.5,
                border: 1,
                borderColor: 'divider',
                bgcolor: theme => theme.palette.mode === 'dark' ? 'rgba(255,255,255,0.03)' : 'rgba(15,23,42,0.03)',
                maxHeight: 240,
                overflowY: 'auto',
                whiteSpace: 'pre-wrap',
                wordBreak: 'break-word',
                fontSize: '0.84rem',
                lineHeight: 1.6,
              }}
            >
              {updateNotice.releaseNotes.trim()}
            </Box>
          ) : (
            <Typography variant="body2" color="text.secondary">
              检测到新的正式版本已发布，可前往 GitHub 发布页查看完整变更并下载更新。
            </Typography>
          )}
          <DesktopUpdateProgressPanel
            status={desktopUpdate.status}
            launching={desktopUpdate.launching}
            error={desktopUpdate.error}
            onCancel={() => void desktopUpdate.cancel()}
          />
          <Typography variant="caption" sx={{ color: 'text.secondary' }}>
            {desktopUpdate.supported
              ? '点击「一键更新」将走当前网络代理下载官方安装包、核对 SHA-256，通过后自动启动安装程序并退出软件。'
              : '当前仅跳转到官方发布页面，不会在后台静默下载或强制覆盖安装。'}
          </Typography>
        </Stack>
      </DialogContent>
      <DialogActions sx={{ px: 2.5, py: 1.5, flexWrap: 'wrap', gap: 1 }}>
        <Button color="inherit" disabled={desktopUpdate.busy} onClick={ignoreCurrentUpdateVersion} sx={{ mr: { xs: 0, sm: 'auto' } }}>忽略此版本</Button>
        <Button color="inherit" disabled={desktopUpdate.busy} onClick={closeUpdateDialogLater}>稍后提醒</Button>
        <Button variant="outlined" disabled={desktopUpdate.busy} onClick={openUpdateAboutPage}>查看详情</Button>
        {desktopUpdate.supported ? (
          <>
            <Button variant="outlined" endIcon={<OpenInNewRoundedIcon fontSize="small" />} onClick={openUpdateReleasePage}>发布页</Button>
            <DesktopOneClickUpdateButton busy={desktopUpdate.busy} launching={desktopUpdate.launching} size="medium" onClick={() => void desktopUpdate.start()}/>
          </>
        ) : (
          <Button variant="contained" endIcon={<OpenInNewRoundedIcon fontSize="small" />} onClick={openUpdateReleasePage}>前往下载</Button>
        )}
      </DialogActions>
    </Dialog>
  </Box>
}

function isShortcutBlocked(event: KeyboardEvent) {
  if (document.querySelector('.MuiModal-root, .MuiPopover-root')) return true
  const target = event.target
  if (!(target instanceof HTMLElement)) return false
  if (target.isContentEditable) return true
  const tag = target.tagName.toLowerCase()
  return tag === 'input' || tag === 'textarea' || tag === 'select' || Boolean(target.closest('[contenteditable="true"], input, textarea, select'))
}
