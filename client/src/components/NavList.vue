<script setup>
import { computed } from 'vue'
import { useRoute } from 'vue-router'
import { session } from '../lib/session'
import Icon from './Icon.vue'
const route = useRoute()
const groups = computed(() => [
  [
    { to: '/admin', icon: 'home', t: 'نمای کلی', exact: true },
    { to: '/admin/usage', icon: 'chart', t: 'گزارش مصرف' },
    { to: '/admin/limits', icon: 'limit', t: 'سقف‌ها' },
  ],
  [
    { to: '/admin/users', icon: 'users', t: 'کاربران' },
    { to: '/admin/groups', icon: 'group', t: 'گروه‌ها' },
    { to: '/admin/devices', icon: 'device', t: 'دستگاه‌ها و کلیدها' },
  ],
  [
    { to: '/admin/connections', icon: 'plug', t: 'اتصال‌های API' },
    { to: '/admin/prices', icon: 'price', t: 'قیمت مدل‌ها' },
    { to: '/admin/settings', icon: 'settings', t: 'تنظیمات' },
    { to: '/admin/audit', icon: 'audit', t: 'رویدادها' },
  ],
  ...(session.me?.hasWorkspace ? [[{ to: '/', icon: 'open', t: 'فضای من', exact: true }]] : []),
])
const on = (i) => (i.exact ? route.path === i.to : route.path.startsWith(i.to))
</script>
<template>
  <nav aria-label="منوی اصلی">
    <ul v-for="(g, i) in groups" :key="i">
      <li v-for="l in g" :key="l.to"><RouterLink :to="l.to" :class="{ on: on(l) }" :aria-current="on(l) ? 'page' : undefined"><Icon :name="l.icon" />{{ l.t }}</RouterLink></li>
    </ul>
  </nav>
</template>
<style scoped>
ul + ul { margin-top: 10px; padding-top: 10px; border-top: 1px solid var(--line); }
ul { display: grid; gap: 2px; }
a { display: flex; align-items: center; gap: 10px; min-height: 40px; padding: 4px 10px; border-radius: 8px; color: var(--ink-2); text-decoration: none; font-weight: 550; font-size: 14.3px; }
a:hover { background: var(--hover); color: var(--ink); }
a.on { background: var(--accent-soft); color: var(--accent-ink); font-weight: 650; }
</style>
