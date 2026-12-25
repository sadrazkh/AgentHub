<script setup>
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import Icon from './components/Icon.vue'
import NavList from './components/NavList.vue'
import Toasts from './components/Toasts.vue'
import ConfirmDialog from './components/ConfirmDialog.vue'
import { api } from './lib/api'
import { clearSession, isAdmin, session } from './lib/session'
import { toast, toggleTheme } from './lib/ui'

const route = useRoute()
const router = useRouter()
const bare = computed(() => route.meta.bare || !session.me)
const side = computed(() => isAdmin() && !session.me.mustChangePassword)
const drawer = ref()
watch(() => route.fullPath, () => drawer.value?.close())

async function logout() {
  try { await api.post('auth/logout') } catch (e) { if (e.status !== 401) return toast(e.message, 'bad') }
  clearSession()
  router.replace('/login')
}
</script>
<template>
  <!-- Right after signing out the route is still the old page, which cannot be drawn without a user. -->
  <main v-if="bare" id="main" tabindex="-1"><RouterView v-if="route.meta.bare" /></main>
  <div v-else class="shell" :class="{ side }">
    <a class="skip" href="#main">رفتن به محتوای اصلی</a>
    <aside v-if="side" class="aside">
      <RouterLink to="/admin" class="brand"><img src="/favicon.svg" alt="" width="28" height="28" /><span class="ltr">AgentHub</span></RouterLink>
      <NavList />
    </aside>
    <div class="page">
      <header class="top">
        <button v-if="side" class="btn quiet icon menu" type="button" aria-label="باز کردن منو" @click="drawer.showModal()"><Icon name="menu" :size="21" /></button>
        <RouterLink to="/" class="brand" :class="{ only: side }"><img src="/favicon.svg" alt="" width="28" height="28" /><span class="ltr">AgentHub</span></RouterLink>
        <span class="grow"></span>
        <RouterLink v-if="side && session.me.hasWorkspace" to="/" class="btn quiet mine">فضای من</RouterLink>
        <RouterLink v-if="!session.me.mustChangePassword" to="/password" class="who" title="تغییر رمز"><b>{{ session.me.displayName || session.me.username }}</b><bdi class="mono muted">{{ session.me.username }}</bdi></RouterLink>
        <button class="btn quiet icon" type="button" aria-label="تغییر پوستهٔ روشن و تیره" title="روشن / تیره" @click="toggleTheme"><Icon name="moon" /></button>
        <button class="btn quiet icon" type="button" aria-label="خروج" title="خروج" @click="logout"><Icon name="logout" /></button>
      </header>
      <main id="main" tabindex="-1"><RouterView v-slot="{ Component }"><component :is="Component" :key="route.path" /></RouterView></main>
    </div>
    <dialog v-if="side" ref="drawer" class="drawer" aria-label="منو" @click="$event.target === drawer && drawer.close()">
      <div class="inner">
        <div class="row between"><b class="ltr">AgentHub</b><button class="btn quiet icon" type="button" aria-label="بستن منو" @click="drawer.close()"><Icon name="x" /></button></div>
        <NavList />
      </div>
    </dialog>
  </div>
  <ConfirmDialog />
  <Toasts />
</template>
<style scoped>
.shell { min-height: 100dvh; }
.skip { position: absolute; inset-inline-start: 12px; top: -60px; z-index: 30; background: var(--accent); color: var(--on-accent); padding: 8px 14px; border-radius: 8px; }
.skip:focus { top: 10px; }
.brand { display: inline-flex; align-items: center; gap: 9px; color: var(--ink); text-decoration: none; font-weight: 750; font-size: 16.5px; }
.top { position: sticky; top: 0; z-index: 10; display: flex; align-items: center; gap: 4px; padding: 8px clamp(12px, 2.4vw, 32px); background: var(--bg); border-bottom: 1px solid var(--line); min-height: 58px; }
.who { display: grid; line-height: 1.35; text-decoration: none; color: var(--ink); font-size: 13.5px; padding: 3px 10px; border-radius: 8px; text-align: end; }
.who:hover { background: var(--hover); }
.who b { font-weight: 650; }
main { outline: none; }
.page > main { padding: 22px clamp(12px, 2.4vw, 32px) 56px; max-width: 1480px; margin-inline: auto; }
.aside { display: none; }
@media (min-width: 1000px) {
  .shell.side { display: grid; grid-template-columns: 224px minmax(0, 1fr); }
  .aside { display: grid; align-content: start; gap: 18px; position: sticky; top: 0; height: 100dvh; overflow-y: auto; padding: 14px 12px; border-inline-end: 1px solid var(--line); }
  .aside .brand { padding: 2px 10px; }
  .menu, .mine, .top .brand.only { display: none; }
}
@media (max-width: 480px) { .mine { display: none; } .top .brand span { display: none; } }
.drawer { margin: 0; margin-inline-start: 0; inset: 0 0 0 auto; height: 100dvh; max-height: none; width: min(300px, 84vw); border: 0; padding: 0; background: var(--surface); color: var(--ink); }
.drawer[open] { animation: slide .2s ease-out; }
.drawer::backdrop { background: var(--scrim); }
.inner { padding: 12px; display: grid; gap: 12px; min-height: 100%; align-content: start; }
.inner b { font-size: 16.5px; font-weight: 750; padding-inline-start: 10px; }
@keyframes slide { from { transform: translateX(100%); } }
</style>
