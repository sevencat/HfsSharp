import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import { quasar, transformAssetUrls } from '@quasar/vite-plugin'
import { viteSingleFile } from 'vite-plugin-singlefile'
import { fileURLToPath } from 'node:url'

/** 开发时代理到的 Kestrel 后端地址 */
const backend = process.env.HFS_BACKEND ?? 'http://127.0.0.1:8080'

/** 每次只构建一个入口：Rollup 的 inlineDynamicImports 不支持多入口。 */
const entryName = process.env.HFS_UI_ENTRY === 'frontend' ? 'frontend' : 'admin'

function entry(name: string): string {
  return fileURLToPath(new URL(`./${name}/index.html`, import.meta.url))
}

function outDir(name: string): string {
  return fileURLToPath(new URL(`./dist/${name}`, import.meta.url))
}

export default defineConfig({
  // 单文件产物用相对引用，避免部署到子路径时资源 404
  base: './',
  plugins: [vue({ template: { transformAssetUrls } }), quasar(), viteSingleFile()],
  build: {
    outDir: outDir(entryName),
    target: 'es2020',
    cssCodeSplit: false,
    // 图片/字体一律内联，保证每个入口只产出一个自包含 html
    assetsInlineLimit: Infinity,
    chunkSizeWarningLimit: 8192,
    rollupOptions: {
      input: { index: entry(entryName) },
      output: { inlineDynamicImports: true },
    },
  },
  server: {
    port: 5175,
    strictPort: true,
    proxy: {
      '/~/api': { target: backend, changeOrigin: false },
      // 其余路径代理到后端，但跳过 Vite 自身的模块与两个入口页面
      '/': {
        target: backend,
        changeOrigin: false,
        bypass(req) {
          const url = req.url ?? ''
          if (
            url === '/' ||
            url.startsWith('/@') ||
            url.startsWith('/src/') ||
            url.startsWith('/admin/') ||
            url.startsWith('/frontend/') ||
            url.startsWith('/favicon')
          ) {
            return url
          }
          return undefined
        },
      },
    },
  },
})
