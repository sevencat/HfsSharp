import { createRouter, createWebHashHistory } from 'vue-router'
import DashboardView from './views/DashboardView.vue'
import VfsView from './views/VfsView.vue'
import AccountsView from './views/AccountsView.vue'
import OptionsView from './views/OptionsView.vue'
import LogsMonitorView from './views/LogsMonitorView.vue'
import NetworkCertView from './views/NetworkCertView.vue'
import LanguageView from './views/LanguageView.vue'
import CustomHtmlView from './views/CustomHtmlView.vue'
import ConfigFileView from './views/ConfigFileView.vue'
import PluginsView from './views/PluginsView.vue'
import { hasAdminAccess, refreshSession } from './session'

// 单文件页面部署后没有 SPA 回退路由，必须使用 hash 模式。
const router = createRouter({
  history: createWebHashHistory(),
  routes: [
    { path: '/', redirect: '/dashboard', meta: { requiresAdmin: true } },
    { path: '/dashboard', component: DashboardView, meta: { requiresAdmin: true } },
    { path: '/vfs', component: VfsView, meta: { requiresAdmin: true } },
    { path: '/accounts', component: AccountsView, meta: { requiresAdmin: true } },
    { path: '/options', component: OptionsView, meta: { requiresAdmin: true } },
    { path: '/logs', component: LogsMonitorView, meta: { requiresAdmin: true } },
    { path: '/network', component: NetworkCertView, meta: { requiresAdmin: true } },
    { path: '/language', component: LanguageView, meta: { requiresAdmin: true } },
    { path: '/html', component: CustomHtmlView, meta: { requiresAdmin: true } },
    { path: '/config', component: ConfigFileView, meta: { requiresAdmin: true } },
    { path: '/plugins', component: PluginsView, meta: { requiresAdmin: true } },
    { path: '/:pathMatch(.*)*', redirect: '/dashboard' },
  ],
})

router.beforeEach(async to => {
  if (to.meta.requiresAdmin !== true)
    return true
  await refreshSession()
  return hasAdminAccess() ? true : false
})

export default router
