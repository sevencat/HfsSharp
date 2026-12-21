// 构建后处理：把两个单文件页面 gzip 后写入后端 WebUI 目录，随仓库入库，
// 日常 dotnet build/publish 不再依赖 Node。
import { gzipSync } from 'node:zlib'
import { mkdirSync, readFileSync, writeFileSync, existsSync, rmSync, statSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const here = dirname(fileURLToPath(import.meta.url))
const projectRoot = resolve(here, '..')
const repoRoot = resolve(projectRoot, '..')
const targetDir = resolve(repoRoot, 'src/HfsSharp/WebUI')

const pages = [
  { source: resolve(projectRoot, 'dist/admin/admin/index.html'), name: 'admin.index.html' },
  { source: resolve(projectRoot, 'dist/frontend/frontend/index.html'), name: 'frontend.index.html' },
]

const kb = (bytes) => `${(bytes / 1024).toFixed(1)} KB`

mkdirSync(targetDir, { recursive: true })

for (const page of pages) {
  let html
  try {
    html = readFileSync(page.source)
  } catch {
    console.error(`[postbuild] 找不到构建产物：${page.source}`)
    process.exit(1)
  }

  const target = resolve(targetDir, `${page.name}.gz`)
  const plain = resolve(targetDir, page.name)
  if (existsSync(plain)) rmSync(plain)
  const gzip = gzipSync(html, { level: 9 })
  writeFileSync(target, gzip)

  console.log(`[postbuild] ${page.name.padEnd(20)} ${kb(html.length)} -> gzip ${kb(statSync(target).size)}`)
}

console.log(`[postbuild] 输出目录 ${targetDir}`)
