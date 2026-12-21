import { createApp } from 'vue'
import { Quasar, Dialog, Notify } from 'quasar'
import type { QuasarPluginOptions } from 'quasar'
import mdiIconSet from 'quasar/icon-set/svg-mdi-v7.js'
import type { Router } from 'vue-router'
import 'quasar/src/css/index.sass'
import './styles/app.scss'
import AppShell from './AppShell.vue'
import { getBootstrap } from './api'
import { customIcons, iconMapFn } from './icons'
import type { ShellOptions } from './types'

const FAVICON =
  "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'%3E" +
  "%3Crect width='32' height='32' rx='6' fill='%231976d2'/%3E" +
  "%3Cpath d='M8 9h16v3H8zm0 5h16v3H8zm0 5h10v3H8z' fill='white'/%3E%3C/svg%3E"

/** Boots a single-file entry point with the shared Quasar shell and hash router. */
export function bootstrap(router: Router, options: ShellOptions): void {
  if (!document.querySelector("link[rel~='icon']")) {
    const icon = document.createElement('link')
    icon.rel = 'icon'
    icon.href = getBootstrap()?.favicon || FAVICON
    document.head.appendChild(icon)
  }

  const app = createApp(AppShell)
  app.provide('hfsShell', options)
  app.use(Quasar, {
    plugins: { Notify, Dialog },
    iconSet: { ...mdiIconSet, ...customIcons },
    config: {
      iconMapFn,
      notify: { position: 'top-right', timeout: 3200 },
    } as QuasarPluginOptions['config'],
  })
  app.use(router)
  app.mount('#app')
}
