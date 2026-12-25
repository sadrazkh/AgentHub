<script setup>
import { computed, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api, statesByUser, useLoad } from '../../lib/api'
import { faNum, faPercent, monthStart, rangeQuery, relative, ymdOf } from '../../lib/format'
import { amountText, ratioOf, ruleSentence } from '../../lib/limits'
import { confirmAsk, useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import LoadState from '../../components/LoadState.vue'
import Meter from '../../components/Meter.vue'
import LimitForm from './LimitForm.vue'
const route = useRoute()
const router = useRouter()
const load = useLoad(async () => {
  const [rules, users, groups, devices, prices] = await Promise.all(['limits', 'users', 'groups', 'devices', 'prices'].map((p) => api.get(p)))
  return { rules, users, groups, devices, prices }
})
const states = useLoad(() => statesByUser(load.data.users.filter((u) => u.isActive)))
const seen = useLoad(() => api.get('usage', rangeQuery(monthStart(), ymdOf())))
const form = ref(null)
async function reload() { await load.reload(); if (load.data) states.reload() }
reload().then(() => {
  const { new: kind, id } = route.query
  if (kind && load.data) {
    form.value = { rule: { scope: kind === 'group' ? 1 : 2, scopeId: +id } }
    router.replace({ query: {} })
  }
})
seen.reload()

const known = computed(() => {
  const m = new Map()
  for (const r of seen.data?.byModel ?? []) m.set(r.provider + r.model, { name: r.model, provider: r.provider })
  for (const p of load.data?.prices ?? []) m.set(p.provider + p.modelPattern, { name: p.modelPattern, provider: p.provider })
  return [...m.values()].filter((k) => k.name !== '*').sort((a, b) => a.provider - b.provider || a.name.localeCompare(b.name))
})
function whoOf(r) {
  const d = load.data
  if (r.scope === 1) return `هر عضو «${d.groups.find((g) => g.id === r.scopeId)?.name ?? 'گروه حذف‌شده'}»`
  if (r.scope === 2) return d.users.find((u) => u.id === r.scopeId)?.displayName ?? 'کاربر حذف‌شده'
  if (r.scope === 3) {
    const v = d.devices.find((x) => x.id === r.scopeId)
    return v ? `${v.kind === 1 ? 'فضای کاری' : `دستگاه «${v.name}»`} ${d.users.find((u) => u.id === v.userId)?.displayName ?? v.username}` : 'دستگاه حذف‌شده'
  }
  return 'هر کاربر'
}
const useOf = (r) =>
  (states.data ?? []).flatMap(({ user, states: list }) => list.filter((s) => s.ruleId === r.id).map((s) => ({ user, s }))).sort((a, b) => ratioOf(b.s) - ratioOf(a.s))
const rows = computed(() => (load.data?.rules ?? []).map((r) => ({ r, who: whoOf(r), use: useOf(r) })).sort((a, b) => b.r.enabled - a.r.enabled || a.r.scope - b.r.scope || a.r.id - b.r.id))
const open = ref(new Set())
const flip = (id) => { const s = new Set(open.value); if (!s.delete(id)) s.add(id); open.value = s }
const { busy, run } = useAction()
async function toggle(r) { if (await run(r.id, () => api.put(`limits/${r.id}`, { ...r, enabled: !r.enabled }), r.enabled ? 'سقف خاموش شد.' : 'سقف روشن شد.')) reload() }
async function remove(r, who) {
  if (await confirmAsk({ title: 'حذف سقف', text: ruleSentence(r, who), action: 'حذف کن' }) && (await run(r.id, () => api.del(`limits/${r.id}`), 'سقف حذف شد.'))) reload()
}
</script>
<template>
  <div class="stack">
    <div class="page-head"><div><h1>سقف‌ها</h1><p>هر درخواست باید در همهٔ سقف‌هایی که به آن می‌خورد جا داشته باشد. سقف «هر کاربر» و گروه برای هر نفر جدا شمرده می‌شود. درخواستی که در حال اجراست تا آخر می‌رود و بعدی رد می‌شود.</p></div><button class="btn primary" type="button" :disabled="!load.data" @click="form = {}"><Icon name="plus" :size="17" />سقف تازه</button></div>
    <section class="panel"><LoadState :load="load" :empty="!rows.length" empty-text="هنوز سقفی نگذاشته‌اید و مصرف همه آزاد است. یک شروع خوب: هر کاربر در هر روز حداکثر ۲۰ دلار از همهٔ مدل‌ها.">
      <ul class="lines"><li v-for="{ r, who, use } in rows" :key="r.id" class="rule" :class="{ off: !r.enabled }">
        <div class="stack-sm"><p class="text"><strong>{{ ruleSentence(r, who) }}</strong></p>
          <div class="row"><span v-if="+r.amount === 0" class="tag bad"><Icon name="lock" :size="13" />بسته</span><span v-if="!r.enabled" class="tag">خاموش، اعمال نمی‌شود</span><span v-if="r.note" class="muted small">{{ r.note }}</span></div>
          <div class="row acts"><button class="btn quiet sm" type="button" @click="form = { rule: r }"><Icon name="edit" :size="15" />ویرایش</button><button class="btn quiet sm" type="button" :disabled="busy !== null" @click="toggle(r)">{{ r.enabled ? 'خاموش کن' : 'روشن کن' }}</button><button class="btn quiet sm danger" type="button" :disabled="busy !== null" @click="remove(r, who)"><Icon name="trash" :size="15" />حذف</button></div></div>
        <div v-if="r.enabled && +r.amount > 0" class="use">
          <p v-if="states.error" class="err">{{ states.error.message }}</p><p v-else-if="!states.data" class="muted small">در حال خواندن مصرف…</p><p v-else-if="!use.length" class="muted small">الان کسی شامل این سقف نیست.</p>
          <ul v-else class="people"><li v-for="x in open.has(r.id) ? use : use.slice(0, 3)" :key="x.user.id"><RouterLink :to="`/admin/users/${x.user.id}`">{{ x.user.displayName }}</RouterLink><Meter thin :value="x.s.used" :max="x.s.amount" :label="x.user.displayName" /><span class="small nowrap" :title="`شروع دوباره ${relative(x.s.resetsAtUtc)}`">{{ amountText(r.metric, x.s.used) }} <span class="muted">({{ faPercent(ratioOf(x.s)) }})</span></span></li></ul>
          <button v-if="use.length > 3" class="btn quiet sm" type="button" :aria-expanded="open.has(r.id)" @click="flip(r.id)">{{ open.has(r.id) ? 'فقط سه نفر اول' : `${faNum(use.length - 3)} نفر دیگر` }}</button>
        </div>
      </li></ul>
    </LoadState></section>
    <LimitForm v-if="form" :rule="form.rule" :lists="load.data" :known="known" :who-of="whoOf" @close="form = null" @saved="form = null; reload()" />
  </div>
</template>
<style scoped>
.rule { display: grid; gap: 14px 32px; grid-template-columns: minmax(0, 1fr); padding-block: 16px; }
@media (min-width: 900px) { .rule { grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); } }
.text strong { font-weight: 600; font-size: 15.5px; } .off .text { color: var(--ink-3); } .acts { margin-inline-start: -10px; gap: 2px; }
.use { display: grid; gap: 6px; align-content: start; justify-items: start; }
.people { display: grid; gap: 8px; width: 100%; } .people li { display: grid; grid-template-columns: minmax(80px, 1fr) minmax(60px, 1.3fr) minmax(118px, auto); align-items: center; gap: 12px; } .people a { color: var(--ink); text-decoration: none; font-size: 14px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; } .people a:hover { text-decoration: underline; }
</style>
