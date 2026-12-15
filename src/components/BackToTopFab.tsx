import KeyboardArrowUpRoundedIcon from '@mui/icons-material/KeyboardArrowUpRounded'
import { Fab, Fade, Tooltip } from '@mui/material'
import { alpha } from '@mui/material/styles'
import { useEffect, useState } from 'react'
import { isBackToTopRoute, shouldShowBackToTop } from '@/utils/backToTop'
import { getMainScrollContainer, getMainScrollTop, scrollMainTo } from '@/utils/mainScroll'

export interface ScrollTopFabProps {
  visible: boolean
  isMobile?: boolean
  isMobileLandscape?: boolean
  onClick?: () => void
}

export function ScrollTopFab({ visible, isMobile = false, isMobileLandscape = false, onClick }: ScrollTopFabProps) {
  const handleClick = () => {
    if (onClick) {
      onClick()
      return
    }
    const reduceMotion = typeof window !== 'undefined'
      && typeof window.matchMedia === 'function'
      && window.matchMedia('(prefers-reduced-motion: reduce)').matches
    scrollMainTo(0, reduceMotion ? 'auto' : 'smooth')
  }

  return (
    <Fade in={visible} unmountOnExit>
      <Tooltip title="返回顶部" placement="left">
        <Fab
          size="medium"
          aria-label="返回顶部"
          onClick={handleClick}
          sx={(theme) => ({
            position: 'fixed',
            right: isMobile ? 'max(16px, env(safe-area-inset-right))' : 24,
            bottom: isMobile
              ? `calc(${isMobileLandscape ? 54 : 64}px + env(safe-area-inset-bottom))`
              : 24,
            zIndex: theme.zIndex.appBar - 1,
            bgcolor: alpha(theme.palette.background.paper, 0.92),
            color: 'text.primary',
            border: 1,
            borderColor: 'divider',
            backdropFilter: 'blur(8px)',
            WebkitBackdropFilter: 'blur(8px)',
            boxShadow: 4,
            '&:hover': {
              bgcolor: 'background.paper',
              borderColor: 'primary.main',
              color: 'primary.main',
            },
          })}
        >
          <KeyboardArrowUpRoundedIcon/>
        </Fab>
      </Tooltip>
    </Fade>
  )
}

export interface BackToTopFabProps {
  pathname: string
  isMobile: boolean
  isMobileLandscape: boolean
  hidden?: boolean
}

export function BackToTopFab({ pathname, isMobile, isMobileLandscape, hidden = false }: BackToTopFabProps) {
  const allowedRoute = isBackToTopRoute(pathname)
  const [visible, setVisible] = useState(false)

  useEffect(() => {
    if (!allowedRoute || hidden) {
      setVisible(false)
      return
    }

    const update = () => {
      setVisible(shouldShowBackToTop(pathname, getMainScrollTop()))
    }
    update()

    const main = getMainScrollContainer()
    main?.addEventListener('scroll', update, { passive: true })
    window.addEventListener('scroll', update, { passive: true })
    return () => {
      main?.removeEventListener('scroll', update)
      window.removeEventListener('scroll', update)
    }
  }, [allowedRoute, hidden, pathname])

  return <ScrollTopFab visible={visible && !hidden} isMobile={isMobile} isMobileLandscape={isMobileLandscape}/>
}
