import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import test from 'node:test'

const repoRoot = path.resolve(import.meta.dirname, '..')
const read = (rel: string) => fs.readFileSync(path.join(repoRoot, rel), 'utf8')

test('fnOS nginx 47832 direct-web listener rewrites /app/localmediamanager/ assets and preserves fail-closed 403 guard', () => {
  const conf = read('fnos/app/docker/nginx.conf.template')
  const directIdx = conf.indexOf('listen 47832;')
  assert.ok(directIdx > 0, 'listen 47832 server block must exist')
  const directBlock = conf.slice(directIdx)

  assert.match(directBlock, /if \(!-f \/run\/localmediamanager\/direct-web-enabled\)/, 'must keep fail-closed flag check')
  assert.match(directBlock, /location = \/app\/localmediamanager \{[\s\S]*?return 301 \/;/, 'bare prefix should redirect to root')
  assert.match(
    directBlock,
    /location ~\* \^\/app\/localmediamanager\/assets\/.+\{[\s\S]*?rewrite \^\/app\/localmediamanager\/\(\.\*\)\$ \/\$1 last;/,
    'hashed assets under /app/localmediamanager/assets/ must rewrite to /assets/'
  )
  assert.match(
    directBlock,
    /location = \/app\/localmediamanager\/webview-bootstrap\.js \{[\s\S]*?rewrite \^\/app\/localmediamanager\/\(\.\*\)\$ \/\$1 last;/,
    'webview-bootstrap.js under /app/localmediamanager/ must rewrite to root'
  )
  assert.match(
    directBlock,
    /location \/app\/localmediamanager\/ \{[\s\S]*?rewrite \^\/app\/localmediamanager\/\(\.\*\)\$ \/\$1 last;/,
    'general /app/localmediamanager/ paths must rewrite to root'
  )
})

test('Direct web copy URL button uses shared copyTextToClipboard fallback for HTTP LAN / fnOS iframe', () => {
  const section = read('src/components/AccessLockSettingsSection.tsx')
  assert.match(section, /import\s+\{\s*copyTextToClipboard\s*\}\s+from\s+'@\/utils\/clipboard'/)
  assert.match(section, /await\s+copyTextToClipboard\(directWebUrl\)/)
  assert.doesNotMatch(section, /navigator\.clipboard\.writeText/)
})

test('ActorDetailPage edit dialog includes library folder binding selector and saves via linkActorFolders', () => {
  const page = read('src/pages/ActorDetailPage.tsx')
  assert.match(page, /bridge\.actorLibraryFolders\('',\s*400\)/)
  assert.match(page, /bridge\.linkActorFolders\(actor\.id,\s*folderBindings\)/)
  assert.match(page, /指定媒体库内文件夹（可选）/)
  assert.match(page, /if \(selectedFolders\.length > 0\) changed\.push\('指定文件夹'\)/)
})
