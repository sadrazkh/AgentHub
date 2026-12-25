<script setup>
import { ref } from 'vue'
import { api, useLoad } from '../../lib/api'
import { dateTime, dateTimeFull } from '../../lib/format'
import { eventText } from '../../lib/labels'
import { useAction } from '../../lib/ui'
import LoadState from '../../components/LoadState.vue'
import Spinner from '../../components/Spinner.vue'
const TAKE = 50
const more = ref(false)
const load = useLoad(async () => {
  const [rows, users] = await Promise.all([api.get('audit', { take: TAKE }), api.get('users')])
  more.value = rows.length === TAKE
  return { rows, users }
})
load.reload()
const { busy, run } = useAction()
const next = () => run('more', async () => {
  const rows = await api.get('audit', { take: TAKE, before: load.data.rows.at(-1).id })
  load.data.rows.push(...rows)
  more.value = rows.length === TAKE
})
const actor = (r) => (r.actorUserId == null ? 'سیستم' : load.data.users.find((u) => u.id === r.actorUserId)?.displayName ?? r.actorUsername ?? 'کاربر حذف‌شده')
</script>
<template>
  <div class="stack"><div class="page-head"><div><h1>رویدادها</h1><p>چه کسی چه چیزی را در پنل عوض کرده است. متن گفت‌وگوها با مدل‌ها هیچ‌وقت ثبت نمی‌شود.</p></div></div>
    <section class="panel"><LoadState :load="load" :rows="8" :empty="!load.data?.rows.length" empty-text="هنوز رویدادی ثبت نشده است.">
      <div class="table-box" tabindex="0" role="region" aria-label="رویدادها"><table><thead><tr><th>زمان</th><th>چه کسی</th><th>کار</th><th>جزئیات</th><th>IP</th></tr></thead>
        <tbody><tr v-for="r in load.data.rows" :key="r.id"><td class="nowrap" :title="dateTimeFull(r.atUtc)">{{ dateTime(r.atUtc) }}</td><td class="nowrap">{{ actor(r) }}</td><td class="nowrap" :title="r.action">{{ eventText(r.action) }}</td><td><bdi dir="auto">{{ r.detail }}</bdi></td><td><bdi class="mono muted">{{ r.ip ?? '–' }}</bdi></td></tr></tbody></table></div>
      <div v-if="more" class="panel-foot"><button class="btn" type="button" :disabled="!!busy" @click="next"><Spinner v-if="busy" />قدیمی‌ترها</button></div>
    </LoadState></section></div>
</template>
<style scoped>table { min-width: 760px; }</style>
