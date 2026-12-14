import { alpha, createTheme, type PaletteMode } from '@mui/material/styles'

export function createLmmTheme(mode: PaletteMode) {
  const dark = mode === 'dark'
  const mobileMq = '@media (max-width: 899.95px), (orientation: landscape) and (max-height: 540px) and (max-width: 1024px)'
  const primaryMain = dark ? '#2E86FF' : '#007AFF'
  const surfaceBorder = dark ? 'rgba(255,255,255,.085)' : 'rgba(15,23,42,.085)'
  return createTheme({
    palette: {
      mode,
      primary: { main: primaryMain },
      secondary: { main: dark ? '#FF9F0A' : '#F59E0B' },
      success: { main: dark ? '#30D158' : '#06943D' },
      error: { main: dark ? '#FF453A' : '#FF3B30' },
      divider: dark ? 'rgba(255,255,255,.08)' : 'rgba(15,23,42,.08)',
      background: {
        default: dark ? '#090c12' : '#eff2f8',
        paper: dark ? '#131823' : '#ffffff',
      },
    },
    shape: { borderRadius: 12 },
    typography: {
      fontFamily:
        '-apple-system, BlinkMacSystemFont, "Microsoft YaHei UI", "Microsoft YaHei", Roboto, sans-serif',
      h4: { [mobileMq]: { fontSize: '1.3rem', lineHeight: 1.25 } },
      h5: { [mobileMq]: { fontSize: '1.08rem', lineHeight: 1.3, fontWeight: 750 } },
      h6: { [mobileMq]: { fontSize: '0.96rem', lineHeight: 1.3, fontWeight: 700 } },
      subtitle1: { [mobileMq]: { fontSize: '0.9rem', lineHeight: 1.35 } },
      subtitle2: { [mobileMq]: { fontSize: '0.82rem', lineHeight: 1.35 } },
      body1: { [mobileMq]: { fontSize: '0.875rem', lineHeight: 1.45 } },
      body2: { [mobileMq]: { fontSize: '0.8rem', lineHeight: 1.45 } },
      caption: { [mobileMq]: { fontSize: '0.7rem', lineHeight: 1.35 } },
      button: { textTransform: 'none', fontWeight: 600, [mobileMq]: { fontSize: '0.8rem' } },
    },
    components: {
      MuiCssBaseline: {
        styleOverrides: {
          '::-webkit-scrollbar': { width: 10, height: 10 },
          '::-webkit-scrollbar-track': {
            backgroundColor: dark ? 'rgba(255,255,255,.06)' : 'rgba(15,23,42,.06)',
          },
          '::-webkit-scrollbar-thumb': {
            backgroundColor: dark ? 'rgba(148,163,184,.50)' : 'rgba(71,85,105,.48)',
            borderRadius: 999,
            border: '2px solid transparent',
            backgroundClip: 'content-box',
            minHeight: 36,
          },
          '::-webkit-scrollbar-thumb:hover': {
            backgroundColor: dark ? 'rgba(203,213,225,.74)' : 'rgba(51,65,85,.72)',
          },
          '::-webkit-scrollbar-thumb:active': {
            backgroundColor: dark ? 'rgba(226,232,240,.90)' : 'rgba(30,41,59,.88)',
          },
        },
      },
      MuiButton: {
        defaultProps: { disableElevation: true },
        styleOverrides: {
          root: {
            borderRadius: 10,
            transition: 'transform .15s cubic-bezier(.2,.8,.2,1), scale .15s cubic-bezier(.2,.8,.2,1), box-shadow .2s ease, background-color .18s ease, border-color .18s ease',
            '&:active:not(:disabled)': { scale: '0.97' },
            '&.MuiButton-containedPrimary': {
              boxShadow: dark ? `0 4px 14px ${alpha(primaryMain, 0.28)}` : `0 4px 12px ${alpha(primaryMain, 0.22)}`,
              '&:hover': {
                boxShadow: dark ? `0 6px 20px ${alpha(primaryMain, 0.42)}` : `0 6px 18px ${alpha(primaryMain, 0.3)}`,
              },
            },
            '@media (prefers-reduced-motion: reduce)': { transition: 'none', '&:active:not(:disabled)': { scale: 'none' } },
            [mobileMq]: { padding: '4px 10px', minHeight: 32 },
          },
          sizeSmall: { [mobileMq]: { padding: '3px 8px', minHeight: 28, fontSize: '0.78rem' } },
        },
      },
      MuiIconButton: {
        styleOverrides: {
          root: {
            transition: 'transform .14s cubic-bezier(.2,.8,.2,1), scale .14s cubic-bezier(.2,.8,.2,1), background-color .18s ease, color .18s ease',
            '&:active:not(:disabled)': { scale: '0.92' },
            '@media (prefers-reduced-motion: reduce)': { transition: 'none', '&:active:not(:disabled)': { scale: 'none' } },
          },
        },
      },
      MuiPaper: {
        styleOverrides: {
          root: {
            backgroundImage: 'none',
            transition: 'border-color .2s ease, box-shadow .2s ease',
          },
          outlined: {
            borderColor: surfaceBorder,
            boxShadow: dark ? '0 4px 18px rgba(0,0,0,.22)' : '0 2px 10px rgba(15,23,42,.04)',
          },
        },
      },
      MuiCard: {
        styleOverrides: {
          root: {
            border: `1px solid ${surfaceBorder}`,
            boxShadow: dark ? '0 6px 22px rgba(0,0,0,.3)' : '0 3px 14px rgba(15,23,42,.05)',
          },
        },
      },
      MuiCardContent: {
        styleOverrides: {
          root: { [mobileMq]: { padding: 10, '&:last-child': { paddingBottom: 10 } } },
        },
      },
      MuiOutlinedInput: {
        styleOverrides: {
          root: {
            borderRadius: 10,
            backgroundColor: dark ? 'rgba(255,255,255,.035)' : 'rgba(15,23,42,.025)',
            transition: 'box-shadow .18s ease, border-color .18s ease, background-color .18s ease',
            '&:hover .MuiOutlinedInput-notchedOutline': {
              borderColor: dark ? 'rgba(255,255,255,.24)' : 'rgba(15,23,42,.24)',
            },
            '&.Mui-focused': {
              backgroundColor: dark ? 'rgba(255,255,255,.05)' : '#ffffff',
              boxShadow: `0 0 0 3px ${alpha(primaryMain, dark ? 0.22 : 0.14)}`,
            },
          },
          notchedOutline: {
            borderColor: surfaceBorder,
            transition: 'border-color .18s ease',
          },
        },
      },
      MuiChip: {
        styleOverrides: {
          root: {
            transition: 'background-color .18s ease, border-color .18s ease',
          },
          sizeSmall: { [mobileMq]: { height: 22, fontSize: '0.7rem' } },
        },
      },
      MuiDialog: {
        styleOverrides: {
          paper: {
            borderRadius: 16,
            border: `1px solid ${surfaceBorder}`,
            boxShadow: dark ? '0 24px 64px rgba(0,0,0,.62)' : '0 20px 50px rgba(15,23,42,.18)',
          },
        },
      },
      MuiBackdrop: {
        styleOverrides: {
          root: {
            backdropFilter: 'blur(5px)',
            WebkitBackdropFilter: 'blur(5px)',
          },
        },
      },
      MuiMenu: {
        styleOverrides: {
          paper: {
            borderRadius: 12,
            border: `1px solid ${surfaceBorder}`,
            backgroundColor: dark ? 'rgba(20,25,36,.92)' : 'rgba(255,255,255,.94)',
            backdropFilter: 'blur(14px)',
            WebkitBackdropFilter: 'blur(14px)',
            boxShadow: dark ? '0 14px 36px rgba(0,0,0,.5)' : '0 12px 30px rgba(15,23,42,.14)',
          },
        },
      },
      MuiMenuItem: {
        styleOverrides: {
          root: {
            borderRadius: 8,
            margin: '2px 6px',
            transition: 'background-color .14s ease',
          },
        },
      },
      MuiLinearProgress: {
        styleOverrides: {
          root: { borderRadius: 999 },
          bar: { borderRadius: 999 },
        },
      },
      MuiListItemButton: {
        styleOverrides: {
          root: {
            transition: 'background-color .16s ease, color .16s ease, transform .15s ease',
          },
        },
      },
      MuiTooltip: {
        styleOverrides: {
          tooltip: {
            borderRadius: 8,
            fontSize: '0.75rem',
            padding: '5px 10px',
            boxShadow: '0 6px 18px rgba(0,0,0,.28)',
          },
        },
      },
      MuiToggleButton: {
        styleOverrides: {
          sizeSmall: { [mobileMq]: { padding: '3px 8px', fontSize: '0.76rem' } },
        },
      },
      MuiDialogTitle: {
        styleOverrides: {
          root: { [mobileMq]: { padding: '12px 16px', fontSize: '1rem' } },
        },
      },
      MuiDialogContent: {
        styleOverrides: {
          root: { [mobileMq]: { padding: '12px 16px' } },
        },
      },
      MuiDialogActions: {
        styleOverrides: {
          root: { [mobileMq]: { padding: '8px 16px' } },
        },
      },
      MuiAlert: {
        styleOverrides: {
          root: { borderRadius: 10, [mobileMq]: { padding: '4px 10px', fontSize: '0.78rem' } },
        },
      },
      MuiBottomNavigationAction: {
        styleOverrides: {
          label: { [mobileMq]: { fontSize: '0.68rem', '&.Mui-selected': { fontSize: '0.7rem' } } },
        },
      },
      MuiSnackbar: {
        defaultProps: {
          anchorOrigin: { vertical: 'top', horizontal: 'center' },
        },
      },
    },
  })
}

