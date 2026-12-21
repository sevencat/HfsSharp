// 分别构建 admin/frontend 两个单入口，再统一做 gzip 后处理。
// Rollup 的 inlineDynamicImports 要求单入口，因此不能一次 vite build 传两个 input。
import { spawnSync } from 'node:child_process'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = dirname(fileURLToPath(import.meta.url))
const root = resolve(here, '..')
const vite = resolve(root, 'node_modules/vite/bin/vite.js')
const postbuild = resolve(here, 'postbuild.mjs')

for (const entry of ['admin', 'frontend']) {
  console.log(`==> vite build ${entry}`)
  const result = spawnSync(process.execPath, [vite, 'build'], {
    cwd: root,
    env: { ...process.env, HFS_UI_ENTRY: entry },
    stdio: 'inherit',
  })
  if (result.status !== 0)
    process.exit(result.status ?? 1)
}

const result = spawnSync(process.execPath, [postbuild], { cwd: root, stdio: 'inherit' })
if (result.status !== 0)
  process.exit(result.status ?? 1)
