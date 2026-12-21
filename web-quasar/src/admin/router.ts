import { createRouter, createWebHashHistory } from 'vue-router'
import DashboardView from './views/DashboardView.vue'
import PluginsView from './views/PluginsView.vue'
import { hasAdminAccess, refreshSession } from './session'

// 单文件页面部署后没有 SPA 回退路由，必须使用 hash 模式。
const router = createRouter({
  history: createWebHashHistory(),
  routes: [
    { path: '/', redirect: '/dashboard', meta: { requiresAdmin: true } },
    { path: '/dashboard', component: DashboardView, meta: { requiresAdmin: true } },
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
