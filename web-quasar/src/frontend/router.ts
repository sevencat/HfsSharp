import { createRouter, createWebHashHistory } from 'vue-router'
import BrowseView from './views/BrowseView.vue'

// 单文件页面部署后没有 SPA 回退路由，必须使用 hash 模式。
export default createRouter({
  history: createWebHashHistory(),
  routes: [
    { path: '/', name: 'browse-root', component: BrowseView },
    { path: '/:pathMatch(.*)*', name: 'browse', component: BrowseView },
  ],
})
