import { lazy, Suspense, useEffect, useState, type ComponentType } from 'react'
import { Box, Button, CircularProgress, Paper, Stack, Typography } from '@mui/material'
import { Navigate, createHashRouter, useNavigate } from 'react-router'
import AppShell from '@/layouts/AppShell'
import HomePage from '@/pages/HomePage'
const MediaPage = deferred(() => import('@/pages/MediaPage'))
const SettingsPage = deferred(() => import('@/pages/SettingsPage'))
const LibrariesPage = deferred(() => import('@/pages/LibrariesPage'))
const MovieDetailPage = deferred(() => import('@/pages/MovieDetailPage'))
const SearchPage = deferred(() => import('@/pages/SearchPage'))
const TasksPage = deferred(() => import('@/pages/TasksPage'))
const EntityPage = deferred(() => import('@/pages/EntityPage'))
const CustomActorsPage = deferred(() => import('@/pages/CustomActorsPage'))
const ActorDetailPage = deferred(() => import('@/pages/ActorDetailPage'))
const TagCategoriesPage = deferred(() => import('@/pages/TagCategoriesPage'))
const CollectionPage = deferred(() => import('@/pages/CollectionPage'))
const DataCenterPage = deferred(() => import('@/pages/DataCenterPage'))
const AiProvidersPage = deferred(() => import('@/pages/AiProvidersPage'))
const SmartOrganizationPage = deferred(() => import('@/pages/SmartOrganizationPage'))
const OrganizerPage = deferred(() => import('@/pages/OrganizerPage'))
const FolderCollectionPage = deferred(() => import('@/pages/FolderCollectionPage'))

// Keep route chunks lazy for startup, but warm the next page while a user
// hovers or focuses navigation. React.lazy reuses the same module promise.
const routePreloaders: Record<string, () => Promise<unknown>> = {
  '/media': () => import('@/pages/MediaPage'),
  '/folder-collection': () => import('@/pages/FolderCollectionPage'),
  '/settings': () => import('@/pages/SettingsPage'),
  '/libraries': () => import('@/pages/LibrariesPage'),
  '/movies': () => import('@/pages/MovieDetailPage'),
  '/search': () => import('@/pages/SearchPage'),
  '/tasks': () => import('@/pages/TasksPage'),
  '/actors': () => import('@/pages/EntityPage'),
  '/tags': () => import('@/pages/TagCategoriesPage'),
  '/favorites': () => import('@/pages/CollectionPage'),
  '/history': () => import('@/pages/CollectionPage'),
  '/data-center': () => import('@/pages/DataCenterPage'),
  '/smart-organization': () => import('@/pages/SmartOrganizationPage'),
  '/orphan-resources': () => import('@/pages/SmartOrganizationPage'),
  '/organizer': () => import('@/pages/OrganizerPage'),
  '/ai-providers': () => import('@/pages/AiProvidersPage'),
}

const preloadedRoutes = new Set<string>()
export function preloadRoute(path: string) {
  const route = `/${path.split('?')[0].split('/').filter(Boolean)[0] || ''}`
  const loader = routePreloaders[route]
  if (!loader || preloadedRoutes.has(route)) return
  preloadedRoutes.add(route)
  void loader().catch(() => { preloadedRoutes.delete(route) })
}

function DelayedRouteFallback() {
  const [visible, setVisible] = useState(false)
  useEffect(() => {
    const timer = window.setTimeout(() => setVisible(true), 150)
    return () => window.clearTimeout(timer)
  }, [])
  return visible
    ? <Box sx={{ display: 'grid', placeItems: 'center', minHeight: 160 }}><CircularProgress size={28}/></Box>
    : <Box sx={{ minHeight: 160 }}/>
}

function deferred<P extends object>(load: () => Promise<{ default: ComponentType<P> }>) {
  const Page = lazy(load)
  return (props: P) => <Suspense fallback={<DelayedRouteFallback/>}><Page {...props}/></Suspense>
}

function NotFoundRoute() {
  const navigate = useNavigate()
  return (
    <Box sx={{ display: 'grid', placeItems: 'center', minHeight: '55vh', p: 2 }}>
      <Paper variant="outlined" sx={{ p: 3, maxWidth: 420, width: '100%', borderRadius: 2.5, textAlign: 'center' }}>
        <Stack spacing={1.5} sx={{ alignItems: 'center' }}>
          <Typography variant="h6" sx={{ fontWeight: 800 }}>页面不存在</Typography>
          <Typography variant="body2" color="text.secondary">
            当前访问的地址未匹配到任何功能页面，可能是旧链接或路径拼写有误。
          </Typography>
          <Stack direction="row" spacing={1}>
            <Button variant="contained" onClick={() => navigate('/', { replace: true })}>返回首页</Button>
            <Button variant="outlined" onClick={() => navigate('/smart-organization', { replace: true })}>数据问题处理</Button>
          </Stack>
        </Stack>
      </Paper>
    </Box>
  )
}

export const router = createHashRouter([{ path: '/', Component: AppShell, children: [
  { index: true, Component: HomePage },
  { path: 'media', Component: MediaPage },
  { path: 'folder-collection/:libraryId', Component: FolderCollectionPage },
  { path: 'movies/:id', Component: MovieDetailPage },
  { path: 'search', Component: SearchPage },
  { path: 'libraries', Component: LibrariesPage },
  { path: 'tags', Component: TagCategoriesPage },
  { path: 'tags/custom', element: <EntityPage key="tags" type="tags" /> },
  { path: 'tags/movie-tags', element: <EntityPage key="movie-tags" type="movie-tags" /> },
  { path: 'tags/genres', element: <EntityPage key="genres" type="genres" /> },
  { path: 'tags/directors', element: <EntityPage key="directors" type="directors" /> },
  { path: 'tags/series', element: <EntityPage key="series" type="series" /> },
  { path: 'tags/studios', element: <EntityPage key="studios" type="studios" /> },
  { path: 'actors', element: <EntityPage key="actors" type="actors" /> },
  { path: 'actors/custom', Component: CustomActorsPage },
  { path: 'actors/:id', Component: ActorDetailPage },
  { path: 'favorites', element: <CollectionPage key="favorites" kind="favorites" /> },
  { path: 'history', element: <CollectionPage key="history" kind="history" /> },
  { path: 'data-center', Component: DataCenterPage },
  { path: 'orphan-resources', element: <Navigate to="/smart-organization?category=orphans" replace /> },
  { path: 'smart-organization', Component: SmartOrganizationPage },
  { path: 'metadata', element: <Navigate to="/data-center?tab=overview" replace /> },
  { path: 'diagnostics', element: <Navigate to="/data-center?tab=diagnostics" replace /> },
  { path: 'organizer', Component: OrganizerPage },
  { path: 'duplicates', element: <Navigate to="/data-center?tab=duplicates" replace /> },
  { path: 'maintenance', element: <Navigate to="/data-center?tab=diagnostics" replace /> },
  { path: 'tasks', Component: TasksPage },
  { path: 'plugins', element: <Navigate to="/settings" replace /> },
  { path: 'ai-providers', Component: AiProvidersPage },
  { path: 'settings', Component: SettingsPage },
  { path: '*', Component: NotFoundRoute },
]}])
