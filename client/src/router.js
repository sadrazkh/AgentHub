import { createRouter, createWebHistory } from 'vue-router'
import { hooks } from './lib/api'
import { clearSession, isAdmin, loadMe, session } from './lib/session'

const admin = (path, title, view) => ({ path: '/admin' + path, component: view, meta: { title, admin: true } })

export const router = createRouter({
  history: createWebHistory('/'),
  scrollBehavior: (to, from, saved) => saved ?? (to.path === from.path ? undefined : { top: 0 }),
  routes: [
    { path: '/login', component: () => import('./views/Login.vue'), meta: { title: 'ورود', bare: true, open: true } },
    { path: '/password', component: () => import('./views/Password.vue'), meta: { title: 'تغییر رمز' } },
    { path: '/open', component: () => import('./views/Open.vue'), meta: { title: 'فضای کاری', bare: true } },
    { path: '/', component: () => import('./views/Home.vue'), meta: { title: 'فضای من' } },
    admin('', 'نمای کلی', () => import('./views/admin/Dashboard.vue')),
    admin('/usage', 'گزارش مصرف', () => import('./views/admin/Usage.vue')),
    admin('/users', 'کاربران', () => import('./views/admin/Users.vue')),
    admin('/users/:id(\\d+)', 'کاربر', () => import('./views/admin/UserDetail.vue')),
    admin('/groups', 'گروه‌ها', () => import('./views/admin/Groups.vue')),
    admin('/limits', 'سقف‌ها', () => import('./views/admin/Limits.vue')),
    admin('/devices', 'دستگاه‌ها و کلیدها', () => import('./views/admin/Devices.vue')),
    admin('/connections', 'اتصال‌های API', () => import('./views/admin/Connections.vue')),
    admin('/prices', 'قیمت مدل‌ها', () => import('./views/admin/Prices.vue')),
    admin('/settings', 'تنظیمات', () => import('./views/admin/Settings.vue')),
    admin('/audit', 'رویدادها', () => import('./views/admin/Audit.vue')),
    { path: '/:rest(.*)*', component: () => import('./views/NotFound.vue'), meta: { title: 'پیدا نشد' } },
  ],
})

router.beforeEach(async (to) => {
  if (!session.checked) {
    try { await loadMe() } catch { return to.meta.open ? true : { path: '/login', query: { next: to.fullPath } } }
  }
  const me = session.me
  if (!me) return to.meta.open ? true : { path: '/login', query: to.fullPath === '/' ? {} : { next: to.fullPath } }
  if (me.mustChangePassword) return to.path === '/password' ? true : '/password'
  if (to.meta.open) return landing()
  if (to.meta.admin && !isAdmin()) return '/'
  return true
})
router.afterEach((to, from) => {
  document.title = `${to.meta.title} · AgentHub`
  if (from.matched.length && to.path !== from.path) requestAnimationFrame(() => document.getElementById('main')?.focus({ preventScroll: true }))
})

export const landing = () => (isAdmin() ? '/admin' : '/')

hooks.onUnauthorized = () => {
  if (!session.me) return
  clearSession()
  const here = router.currentRoute.value
  router.replace({ path: '/login', query: { next: here.fullPath, ended: 1 } })
}
hooks.onPasswordRequired = () => {
  if (session.me) session.me.mustChangePassword = true
  router.replace('/password')
}
