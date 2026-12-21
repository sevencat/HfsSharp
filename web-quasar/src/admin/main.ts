import { bootstrap } from '../shared/bootstrap'
import router from './router'

bootstrap(router, {
  title: 'HFS 管理后台',
  subtitle: '单文件构建骨架',
  authGuard: true,
  groups: ['dashboard', 'plugins'],
  nav: [
    { path: '/dashboard', label: '总览', labelKey: 'dashboard', group: 'dashboard', icon: 'home' },
    { path: '/plugins', label: '插件', labelKey: 'plugins', group: 'plugins', icon: 'puzzle' },
  ],
})
