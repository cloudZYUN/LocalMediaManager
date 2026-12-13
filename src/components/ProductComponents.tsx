import InboxRoundedIcon from '@mui/icons-material/InboxRounded'
import { Box, Card, CardContent, LinearProgress, Paper, Stack, Typography } from '@mui/material'
import { alpha, type Theme } from '@mui/material/styles'
import type { ReactNode } from 'react'

function statBadgeBg(theme: Theme, tone: string): string {
  const key = tone.split('.')[0]
  const paletteColor = key === 'primary' || key === 'secondary' || key === 'success' || key === 'error' || key === 'warning' || key === 'info'
    ? theme.palette[key].main
    : theme.palette.primary.main
  return alpha(paletteColor, theme.palette.mode === 'dark' ? 0.16 : 0.1)
}

export function StatCard({ label, value, icon, tone = 'primary.main', dense = false }: { label: string; value: ReactNode; icon: ReactNode; tone?: string; dense?: boolean }) {
  if (dense) {
    return <Card sx={{ transition: 'transform .2s cubic-bezier(.2,.8,.2,1), border-color .2s ease, box-shadow .2s ease', '&:hover': { transform: 'translateY(-2px)', borderColor: tone } }}><CardContent sx={{ display: 'flex', flexDirection: { xs: 'column', md: 'row' }, alignItems: 'center', justifyContent: { xs: 'center', md: 'flex-start' }, gap: { xs: 0.2, md: 1.5 }, p: { xs: '6px 4px', md: 2 }, '&:last-child': { pb: { xs: '6px', md: 2 } }, textAlign: { xs: 'center', md: 'left' } }}>
      <Box sx={{ display: { xs: 'none', md: 'grid' }, width: 42, height: 42, flex: '0 0 auto', borderRadius: 2.5, placeItems: 'center', bgcolor: (theme) => statBadgeBg(theme, tone), color: tone }}>{icon}</Box>
      <Box sx={{ minWidth: 0, width: { xs: '100%', md: 'auto' } }}>
        <Typography variant="h5" noWrap sx={{ fontWeight: { xs: 800, md: 850 }, fontVariantNumeric: 'tabular-nums', lineHeight: 1.15, fontSize: { xs: '0.98rem', md: '1.5rem' }, color: { xs: tone, md: 'text.primary' } }}>{value}</Typography>
        <Typography variant="body2" color="text.secondary" noWrap sx={{ fontSize: { xs: '0.66rem', md: '.875rem' } }}>{label}</Typography>
      </Box>
    </CardContent></Card>
  }
  return <Card sx={{ height: '100%', containerType: 'inline-size', transition: 'transform .22s cubic-bezier(.2,.8,.2,1), border-color .2s ease, box-shadow .22s ease', '&:hover': { transform: 'translateY(-3px)', borderColor: tone, boxShadow: (theme) => `0 12px 28px ${alpha(theme.palette.common.black, theme.palette.mode === 'dark' ? .36 : .09)}` } }}><CardContent sx={{ display: 'flex', alignItems: 'center', gap: { xs: 1, md: 1.25 }, p: { xs: 1, md: 1.5 }, '&:last-child': { pb: { xs: 1, md: 1.5 } }, '@container (max-width: 172px)': { flexDirection: 'column', alignItems: 'flex-start', gap: 0.65, p: 1.15, '&:last-child': { pb: 1.15 }, '& [data-stat-icon]': { width: 30, height: 30, borderRadius: 1.75 }, '& [data-stat-value]': { fontSize: '1.18rem' }, '& [data-stat-label]': { fontSize: '0.76rem' } } }}>
    <Box data-stat-icon="" sx={{ width: { xs: 30, md: 38 }, height: { xs: 30, md: 38 }, flex: '0 0 auto', borderRadius: 2.25, display: 'grid', placeItems: 'center', bgcolor: (theme) => statBadgeBg(theme, tone), color: tone }}>{icon}</Box>
    <Box sx={{ minWidth: 0, width: '100%' }}><Typography data-stat-value="" variant="h5" noWrap sx={{ fontWeight: { xs: 750, md: 850 }, fontVariantNumeric: 'tabular-nums', lineHeight: 1.1, fontSize: { xs: '1.08rem', md: '1.35rem' } }}>{value}</Typography><Typography data-stat-label="" variant="body2" color="text.secondary" noWrap title={label} sx={{ fontSize: { xs: '.72rem', md: '.8125rem' } }}>{label}</Typography></Box>
  </CardContent></Card>
}

export function SectionTitle({ title, titleExtra, description, action, noBottomMargin = false }: { title: string; titleExtra?: ReactNode; description?: string; action?: ReactNode; noBottomMargin?: boolean }) {
  return <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: noBottomMargin ? 'center' : 'flex-start', flexWrap: { xs: 'wrap', sm: 'nowrap' }, gap: { xs: 1, md: 2 }, mb: noBottomMargin ? 0 : { xs: 0.75, md: 1.5 } }}>
    <Box sx={{ minWidth: 0, flex: '1 1 auto' }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.75, flexWrap: 'wrap' }}>
        <Typography variant="h6" sx={{ fontWeight: { xs: 750, md: 800 }, fontSize: { xs: '0.94rem', md: '1.25rem' } }}>{title}</Typography>
        {titleExtra}
      </Box>
      {description && <Typography variant="body2" color="text.secondary" sx={{ maxWidth: 680, fontSize: { xs: '0.74rem', md: '0.875rem' } }}>{description}</Typography>}
    </Box>
    {action && <Box sx={{ flexShrink: 0, display: 'flex', alignItems: 'center', gap: 1, '& .MuiButton-root': { whiteSpace: 'nowrap' } }}>{action}</Box>}
  </Box>
}

export function EmptyState({ title, description }: { title: string; description: string }) {
  return <Card><CardContent sx={{ minHeight: 220, display: 'grid', placeItems: 'center', textAlign: 'center' }}><Box>
    <InboxRoundedIcon sx={{ fontSize: 44, color: 'text.disabled', opacity: 0.75 }}/><Typography sx={{ mt: 1, fontWeight: 750 }}>{title}</Typography><Typography variant="body2" color="text.secondary" sx={{ mt: 0.5 }}>{description}</Typography>
  </Box></CardContent></Card>
}

export function SurfaceSection({ title, titleExtra, description, action, children }: { title: string; titleExtra?: ReactNode; description?: string; action?: ReactNode; children?: ReactNode }) {
  const hasChildren = Boolean(children)
  return <Paper variant="outlined" sx={{ p: { xs: 1.1, md: 2, xl: 2.5 }, borderRadius: { xs: 2.25, md: 3 } }}>
    <SectionTitle title={title} titleExtra={titleExtra} description={description} action={action} noBottomMargin={!hasChildren}/>{children}
  </Paper>
}

export function HealthMeter({ label, value, detail, tone = 'primary', action, detailColor }: { label: string; value: number; detail: string; tone?: 'primary' | 'success' | 'warning' | 'error' | 'neutral'; action?: ReactNode; detailColor?: string }) {
  return <Box><Box sx={{ display: 'flex', justifyContent: 'space-between', gap: 2, mb: .75, flexWrap: 'wrap', alignItems: 'center' }}><Typography variant="body2" sx={{ fontWeight: 700 }}>{label}</Typography><Stack direction="row" spacing={0.75} sx={{ alignItems: 'center', minWidth: 0 }}><Typography variant="body2" color={detailColor ?? 'text.secondary'} sx={{ fontVariantNumeric: 'tabular-nums', fontWeight: detailColor ? 700 : undefined }}>{detail}</Typography>{action}</Stack></Box>
    <LinearProgress
      color={tone === 'neutral' ? 'inherit' : tone}
      variant="determinate"
      value={Math.max(0, Math.min(100, value))}
      sx={{
        height: 8,
        borderRadius: 999,
        ...(tone === 'neutral' ? { color: 'text.disabled', bgcolor: 'action.hover' } : {}),
      }}
    /></Box>
}
