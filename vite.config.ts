import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'
import { execSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { fileURLToPath, URL } from 'node:url'

const projectVersion = readFileSync(new URL('./VERSION', import.meta.url), 'utf8').trim()
const gitCommit = () => {
  if (process.env.RELEASE_GIT_SHA) return process.env.RELEASE_GIT_SHA
  try {
    return execSync('git rev-parse HEAD', { stdio: ['ignore', 'pipe', 'ignore'] }).toString().trim() || 'unknown'
  } catch {
    return 'unknown'
  }
}

export default defineConfig({
  base: process.env.VITE_LMM_WEB_BASE || '/',
  plugins: [react(), {
    name: 'lmm-static-diagnostic-assets',
    transformIndexHtml(html) {
      return html
    },
    generateBundle(_options, bundle) {
      const revision = gitCommit()
      const version = projectVersion || 'unknown'
      const probe = `<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>LMM Static Probe</title><style>body{margin:20px;background:#111827;color:#f9fafb;font:700 18px/1.5 system-ui,sans-serif}.ok{border:2px solid #22c55e;border-radius:8px;padding:16px;display:inline-block}</style></head><body><div class="ok">LMM STATIC PROBE OK<br><span style="font-size:13px;font-weight:500">Version: ${version}<br>Revision: ${revision}</span></div></body></html>`
      this.emitFile({ type: 'asset', fileName: 'diagnostic-static.html', source: probe })
    },
  }],
  define: {
    'import.meta.env.VITE_LMM_VERSION': JSON.stringify(projectVersion || 'unknown'),
    'import.meta.env.VITE_LMM_DEV_TAG': JSON.stringify((process.env.VITE_LMM_DEV_TAG || process.env.DEV_BUILD_TAG || '').trim()),
    'import.meta.env.VITE_LMM_COMMIT': JSON.stringify(gitCommit()),
    'import.meta.env.VITE_LMM_REVISION': JSON.stringify(gitCommit()),
    'import.meta.env.VITE_LMM_BUILD_TIME': JSON.stringify(new Date().toLocaleString()),
  },
  resolve: {
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
  },
  build: {
    rolldownOptions: {
      output: {
        codeSplitting: {
          groups: [
            { name: 'vendor-react', test: /node_modules[\\/](?:react|react-dom|scheduler)[\\/]/, priority: 30 },
            { name: 'vendor-router', test: /node_modules[\\/](?:react-router)[\\/]/, priority: 25 },
            { name: 'vendor-mui', test: /node_modules[\\/](?:@mui[\\/](?:material|system|utils)|@emotion[\\/])/, priority: 20 },
            { name: 'bridge', test: /[\\/]src[\\/]services[\\/]bridge(?:Response|RequestPolicy)?\.ts$/, priority: 15 },
          ],
        },
      },
    },
  },
  server: {
    port: Number(process.env.LMM_PREVIEW_PORT || 1420),
    strictPort: true,
    watch: process.env.LMM_PREVIEW_POLLING === '1'
      ? {
          usePolling: true,
          interval: 2000,
          ignored: ['**/node_modules/**', '**/.git/**', '**/dist/**', '**/.codex-temp/**', '**/backend/**'],
        }
      : undefined,
    proxy: {
      '/api': { target: process.env.LMM_PREVIEW_BRIDGE || 'http://127.0.0.1:47831', changeOrigin: false, headers: { 'X-LMM-Session': process.env.VITE_LMM_BRIDGE_TOKEN || 'codex-local-preview' } },
      '/health': { target: process.env.LMM_PREVIEW_BRIDGE || 'http://127.0.0.1:47831', changeOrigin: false },
    },
  },
  clearScreen: false,
})

