<script setup>
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api, useLoad } from '../../lib/api'
import { faNum, rangeQuery, usd } from '../../lib/format'
import { DEVICE_KIND, MODE, PROVIDER } from '../../lib/labels'
import { useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import Spinner from '../../components/Spinner.vue'
import Tabs from '../../components/Tabs.vue'
import LoadState from '../../components/LoadState.vue'
import RangePicker, { makeRange } from '../../components/RangePicker.vue'
import DailyChart from '../../components/DailyChart.vue'
import UsageTable from '../../components/UsageTable.vue'

const route = useRoute()
const router = useRouter()
const KEYS = ['userId', 'groupId', 'provider', 'model', 'deviceId', 'mode']
const q = route.query
const range = ref(makeRange(q.range ?? 'month', q.from, q.to))
const f = ref(Object.fromEntries(KEYS.map((k) => [k, q[k] ?? ''])))
const tab = ref(q.tab ?? 'user')
const filters = computed(() => ({ ...rangeQuery(range.value.from, range.value.to), ...f.value }))
const report = useLoad(() => api.get('usage', filters.value))
const lists = useLoad(async () => {
  const [users, groups, devices] = await Promise.all([api.get('users'), api.get('groups'), api.get('devices')])
  return { users, groups, devices }
})
lists.reload()
report.reload()
watch(filters, report.reload)
// The address holds the whole view, so a report can be bookmarked or sent.
watch([range, f, tab], () => {
  const custom = range.value.preset === 'custom' ? { from: range.value.from, to: range.value.to } : {}
  const query = { range: range.value.preset, ...custom, ...Object.fromEntries(KEYS.filter((k) => f.value[k] !== '').map((k) => [k, f.value[k]])), ...(tab.value === 'user' ? {} : { tab: tab.value }) }
  router.replace({ query })
}, { deep: true })

const seen = ref(new Map())
watch(() => report.data, (d) => { const m = new Map(seen.value); for (const r of d?.byModel ?? []) m.set(r.model, r.provider); seen.value = m })
const models = computed(() => {
  const s = new Set([...seen.value].filter(([, p]) => !f.value.provider || p === +f.value.provider).map(([m]) => m))
  if (f.value.model) s.add(f.value.model)
  return [...s].sort()
})
const devices = computed(() => (lists.data?.devices ?? []).filter((d) => !f.value.userId || d.userId === +f.value.userId))
watch(() => f.value.userId, () => { if (f.value.deviceId && !devices.value.some((d) => d.id === +f.value.deviceId)) f.value.deviceId = '' })
const active = computed(() => KEYS.filter((k) => f.value[k] !== '').length)
const clear = () => { f.value = Object.fromEntries(KEYS.map((k) => [k, ''])) }

const modelKey = (r) => `${r.provider}|${r.model}|${r.mode ?? ''}`
const asModel = (r) => ({ key: modelKey(r), title: r.model, code: true, provider: r.provider, mode: r.mode, row: r })
const groups = computed(() => {
  const d = report.data
  if (!d) return []
  if (tab.value === 'model') return d.byModel.map(asModel)
  if (tab.value === 'device') return d.byDevice.map((r) => ({ key: String(r.deviceId), title: r.deviceName ?? 'دستگاه حذف‌شده', sub: r.username, row: r }))
  if (tab.value === 'connection') return d.byConnection.map((r) => ({ key: `${r.connectionId ?? 'own'}`, title: r.connectionId == null ? MODE[2] : r.connectionName ?? 'اتصال حذف‌شده', provider: r.connectionId == null ? null : r.provider, row: r }))
  return d.byUser.map((r) => ({
    key: String(r.userId), title: r.displayName || r.username || 'کاربر حذف‌شده', sub: r.username, to: `/admin/users/${r.userId}`, row: r,
    items: d.byUserModel.filter((x) => x.userId === r.userId).map((x) => ({ ...asModel(x), key: r.userId + '|' + modelKey(x) })),
  }))
})
const TABS = [{ id: 'user', label: 'به تفکیک کاربر' }, { id: 'model', label: 'به تفکیک مدل' }, { id: 'device', label: 'به تفکیک دستگاه' }, { id: 'connection', label: 'به تفکیک اتصال' }]
const HEAD = { user: 'کاربر و مدل', model: 'مدل', device: 'دستگاه', connection: 'اتصال' }

const { busy, run } = useAction()
const exportCsv = () => run('csv', async () => {
  const blob = await api.get('usage/export.csv', filters.value, { raw: true, timeout: 120000 })
  const a = document.createElement('a')
  a.href = URL.createObjectURL(blob)
  a.download = `agenthub-usage_${range.value.from}_${range.value.to}.csv`
  a.click()
  setTimeout(() => URL.revokeObjectURL(a.href), 60000)
})
</script>
<template>
  <div class="stack">
    <div class="page-head"><div><h1>گزارش مصرف</h1></div><button class="btn" type="button" :disabled="!!busy" @click="exportCsv"><Spinner v-if="busy" /><Icon v-else name="download" :size="17" />خروجی CSV</button></div>

    <section class="panel panel-body stack-sm" aria-label="بازه و فیلترها">
      <RangePicker v-model="range" />
      <div class="filters">
        <label><span>کاربر</span><select v-model="f.userId" class="select"><option value="">همه</option><option v-for="u in lists.data?.users" :key="u.id" :value="String(u.id)">{{ u.displayName }} ({{ u.username }})</option></select></label>
        <label><span>گروه</span><select v-model="f.groupId" class="select"><option value="">همه</option><option v-for="g in lists.data?.groups" :key="g.id" :value="String(g.id)">{{ g.name }}</option></select></label>
        <label><span>سرویس</span><select v-model="f.provider" class="select"><option value="">همه</option><option v-for="(t, id) in PROVIDER" :key="id" :value="id">{{ t }}</option></select></label>
        <label><span>مدل</span><select v-model="f.model" class="select" :class="{ mono: f.model }"><option value="">همه</option><option v-for="m in models" :key="m" :value="m">{{ m }}</option></select></label>
        <label><span>دستگاه</span><select v-model="f.deviceId" class="select"><option value="">همه</option><option v-for="d in devices" :key="d.id" :value="String(d.id)">{{ d.kind === 1 ? `${DEVICE_KIND[1]} ${d.username}` : `${d.name} (${d.username})` }}</option></select></label>
        <label><span>روش</span><select v-model="f.mode" class="select"><option value="">هر دو</option><option v-for="(t, id) in MODE" :key="id" :value="id">{{ t }}</option></select></label>
        <button v-if="active" class="btn quiet" type="button" @click="clear"><Icon name="x" :size="15" />پاک کردن {{ faNum(active) }} فیلتر</button>
      </div>
      <p v-if="lists.error" class="err">فهرست کاربران و گروه‌ها برای فیلتر خوانده نشد. <button class="btn quiet sm" type="button" @click="lists.reload()">دوباره</button></p>
    </section>

    <section class="panel">
      <div class="panel-head tabshead"><Tabs v-model="tab" :items="TABS" label="تفکیک گزارش" /></div>
      <LoadState :load="report" :rows="8" :empty="!report.data?.totals?.requests" :empty-text="active ? 'با این فیلترها چیزی پیدا نشد.' : 'در این بازه درخواستی ثبت نشده است.'">
        <template #empty><button v-if="active" class="btn" type="button" @click="clear">پاک کردن فیلترها</button></template>
        <div :class="{ stale: report.loading }">
          <p v-if="report.data.totals.unpricedRequests" class="note warn callout"><Icon name="warn" /><span>{{ faNum(report.data.totals.unpricedRequests) }} درخواست روی مدلی بوده که قیمتش ثبت نشده، پس هزینهٔ واقعی از <bdi>{{ usd(report.data.totals.costUsd) }}</bdi> بیشتر است. <RouterLink to="/admin/prices">ثبت قیمت مدل‌ها</RouterLink></span></p>
          <UsageTable :key="tab" :groups="groups" :totals="report.data.totals" :head="HEAD[tab]" :caption="'مصرف ' + TABS.find((t) => t.id === tab).label" :open-all="tab === 'user' && groups.length === 1" />
          <p class="hint foot">«هزینهٔ API» پولی است که سازمان می‌پردازد. «معادل اشتراک» فقط برآورد است: همان مصرف با قیمت فهرستی API چقدر می‌شد. این دو هیچ‌وقت با هم جمع نمی‌شوند. جمع توکن شامل کش هم هست.</p>
        </div>
      </LoadState>
    </section>

    <section class="panel">
      <div class="panel-head"><h2>روز به روز</h2></div>
      <LoadState :load="report" :rows="5"><div class="panel-body" :class="{ stale: report.loading }"><DailyChart :rows="report.data.daily" :from="range.from" :to="range.to" /></div></LoadState>
    </section>
  </div>
</template>
<style scoped>
.filters { display: grid; grid-template-columns: repeat(auto-fill, minmax(min(100%, 150px), 1fr)); gap: 10px; align-items: end; }
.filters label { display: grid; gap: 3px; min-width: 0; } .filters span { font-size: 12.8px; color: var(--ink-3); }
.tabshead { padding-block: 0; }
.callout { margin: 14px 18px; } .foot { padding: 12px 18px; max-width: 100ch; }
@media (max-width: 640px) { .filters { grid-template-columns: 1fr 1fr; } }
</style>
