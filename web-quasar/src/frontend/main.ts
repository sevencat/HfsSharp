import { bootstrap } from '../shared/bootstrap'
import { getBootstrap } from '../shared/api'
import router from './router'
import { initBrowserSession } from './session'
import { initBrowserPreferences } from './preferences'
import { initFrontendNotifications } from './notifications'

const data = getBootstrap()
initBrowserPreferences()
initBrowserSession()

bootstrap(router, {
  title: data?.title || 'HFS 文件浏览器',
  subtitle: data?.version ? `HFS ${data.version}` : '',
  authGuard: false,
  nav: [{ path: '/', label: '文件', labelKey: 'files', icon: 'folder' }],
})
initFrontendNotifications()
