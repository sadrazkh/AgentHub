<script setup>
import { computed, ref } from 'vue'
import { useRouter } from 'vue-router'
import { api, useLoad } from '../../lib/api'
import { faNum, monthStart, rangeQuery, relative, dateTimeFull, ymdOf } from '../../lib/format'
import { ROLE, isUp } from '../../lib/labels'
import { useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import LoadState from '../../components/LoadState.vue'
import Measured from '../../components/Measured.vue'
import Spinner from '../../components/Spinner.vue'
import StateTag from '../../components/StateTag.vue'
import TokenNum from '../../components/TokenNum.vue'
import Usd from '../../components/Usd.vue'
import UserForm from './UserForm.vue'
const router = useRouter()
const load = useLoad(async () => {
  const [users, groups] = await Promise.all([api.get('users'), api.get('groups')])
  return { users, groups }
})
const usage = useLoad(() => api.get('usage', rangeQuery(monthStart(), ymdOf())))
load.reload()
usage.reload()
const search = ref('')
const form = ref(null)
const groupName = (id) => load.data.groups.find((g) => g.id === id)?.name
const rowOf = (id) => usage.data?.byUser.find((r) => r.userId === id)
const list = computed(() => {
  const q = search.value.trim().toLowerCase()
  return (load.data?.users ?? []).filter((u) => !q || u.username.includes(q) || u.displayName.toLowerCase().includes(q)).sort((a, b) => b.isActive - a.isActive || a.displayName.localeCompare(b.displayName, 'fa'))
})
const { busy, run } = useAction()
async function power(u, on) {
  if (await run(u.id, () => api.post(`users/${u.id}/workspace/${on ? 'start' : 'stop'}`, undefined, { timeout: 120000 }), on ? 'فضای کاری روشن شد.' : 'فضای کاری خاموش شد.')) load.reload()
}
function saved(id) {
  const isNew = !form.value.user
  form.value = null
  if (isNew && id) router.push(`/admin/users/${id}`)
  else load.reload()
}
</script>
<template>
  <div class="stack">
    <div class="page-head"><h1>کاربران</h1><button class="btn primary" type="button" :disabled="!load.data" @click="form = {}"><Icon name="plus" :size="17" />کاربر تازه</button></div>
    <section class="panel">
      <div class="panel-head"><input v-model="search" type="search" class="input find" placeholder="جست‌وجوی نام یا نام کاربری" aria-label="جست‌وجوی کاربر" /><span v-if="load.data" class="muted small">{{ faNum(load.data.users.length) }} کاربر</span></div>
      <LoadState :load="load" :empty="!list.length" :empty-text="search ? 'کسی با این نام پیدا نشد.' : 'هنوز کاربری نساخته‌اید.'">
        <div class="table-box" tabindex="0" role="region" aria-label="فهرست کاربران">
          <table>
            <thead><tr><th>کاربر</th><th>گروه</th><th>فضای کاری</th><th class="n">توکن این ماه</th><th class="n">هزینهٔ API این ماه</th><th>آخرین ورود</th><th><span class="sr">کارها</span></th></tr></thead>
            <tbody>
              <tr v-for="u in list" :key="u.id" :class="{ off: !u.isActive }">
                <th scope="row"><RouterLink :to="`/admin/users/${u.id}`" class="name">{{ u.displayName }}</RouterLink><div class="row tight"><bdi class="mono muted">{{ u.username }}</bdi><span v-if="u.role === 1" class="tag accent">{{ ROLE[1] }}</span><span v-if="!u.isActive" class="tag">غیرفعال</span></div></th>
                <td>{{ groupName(u.groupId) ?? '–' }}</td>
                <td><div v-if="u.workspace?.enabled" class="row nowrap flat"><StateTag :state="u.workspace.state" />
                  <button v-if="isUp(u.workspace.state)" class="btn quiet sm icon" type="button" :disabled="busy !== null" :aria-label="`خاموش کردن فضای ${u.displayName}`" title="خاموش کن" @click="power(u, false)"><Spinner v-if="busy === u.id" /><Icon v-else name="stop" :size="15" /></button>
                  <button v-else class="btn quiet sm icon" type="button" :disabled="busy !== null || !u.isActive" :aria-label="`روشن کردن فضای ${u.displayName}`" title="روشن کن" @click="power(u, true)"><Spinner v-if="busy === u.id" /><Icon v-else name="play" :size="15" /></button></div>
                  <span v-else class="muted">{{ u.workspace ? 'بسته' : 'ندارد' }}</span>
                  <div v-if="u.workspace && (u.workspace.diskUsedMb != null || u.workspace.state !== 'missing')" class="small">دیسک <Measured :v="u.workspace.diskUsedMb" /></div></td>
                <td class="n"><TokenNum v-if="usage.data" :n="rowOf(u.id)?.totalTokens ?? 0" /><span v-else class="muted">…</span></td>
                <td class="n"><Usd v-if="usage.data" dash :v="rowOf(u.id)?.costUsd ?? 0" /><span v-else class="muted">…</span></td>
                <td class="nowrap" :title="dateTimeFull(u.lastLoginUtc)">{{ relative(u.lastLoginUtc) }}</td>
                <td class="end"><button class="btn quiet sm icon" type="button" title="ویرایش" :aria-label="`ویرایش ${u.displayName}`" @click="form = { user: u }"><Icon name="edit" :size="15" /></button></td>
              </tr>
            </tbody>
          </table>
        </div>
      </LoadState>
    </section>
    <UserForm v-if="form" :user="form.user" :groups="load.data.groups" @close="form = null" @saved="saved" />
  </div>
</template>
<style scoped>
table { min-width: 720px; } .name { white-space: nowrap; } .find { max-width: 300px; } .name { font-weight: 650; color: var(--ink); text-decoration: none; } .name:hover { color: var(--accent-ink); text-decoration: underline; }
.tight { gap: 6px; } .flat { flex-wrap: nowrap; } .off .name { color: var(--ink-3); }
</style>
