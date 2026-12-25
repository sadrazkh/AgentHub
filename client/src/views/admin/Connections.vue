<script setup>
import { computed, reactive, ref } from 'vue'
import { api, useLoad } from '../../lib/api'
import { dateTimeFull, faNum, relative } from '../../lib/format'
import { PROVIDER } from '../../lib/labels'
import { confirmAsk, useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import LoadState from '../../components/LoadState.vue'
import Spinner from '../../components/Spinner.vue'
import ConnectionForm from './ConnectionForm.vue'
const load = useLoad(async () => {
  const [items, groups] = await Promise.all([api.get('connections'), api.get('groups')])
  return { items, groups }
})
load.reload()
const list = computed(() => [...(load.data?.items ?? [])].sort((a, b) => a.provider - b.provider || a.priority - b.priority || a.id - b.id))
const form = ref(null)
const tests = reactive({})
const { busy, run } = useAction()
const cooling = (c) => c.cooldownUntilUtc && new Date(c.cooldownUntilUtc) > Date.now()
async function test(c) {
  tests[c.id] = { busy: true }
  try { tests[c.id] = await api.post(`connections/${c.id}/test`, undefined, { timeout: 60000 }) } catch (e) { tests[c.id] = { ok: false, message: e.message } }
  load.reload()
}
async function toggle(c) {
  const { name, provider, baseUrl, priority, modelPatterns, modelMap, groupId, priceMultiplier } = c
  if (await run(c.id, () => api.put(`connections/${c.id}`, { name, provider, baseUrl, priority, modelPatterns, modelMap, groupId, priceMultiplier, enabled: !c.enabled }), c.enabled ? 'اتصال خاموش شد.' : 'اتصال روشن شد.')) load.reload()
}
async function remove(c) {
  if (await confirmAsk({ title: `حذف ${c.name}`, text: 'کلید این اتصال پاک می‌شود و برگشت ندارد. سابقهٔ مصرفش می‌ماند. اگر موقتی است، خاموشش کنید.', action: 'حذف کن' }) && (await run(c.id, () => api.del(`connections/${c.id}`), 'اتصال حذف شد.'))) load.reload()
}
</script>
<template>
  <div class="stack">
    <div class="page-head"><div><h1>اتصال‌های API</h1><p>کلیدهایی که سازمان خریده است. کاربران هیچ‌وقت خود کلید را نمی‌بینند. اگر یکی خطا بدهد، هاب خودش سراغ اتصال بعدی با همان قالب می‌رود.</p></div><button class="btn primary" type="button" :disabled="!load.data" @click="form = {}"><Icon name="plus" :size="17" />اتصال تازه</button></div>
    <section class="panel"><LoadState :load="load" :empty="!list.length" empty-text="هنوز اتصالی ندارید. اولین کلید API را اضافه کنید تا کارمندها بتوانند شروع کنند.">
      <ul class="lines"><li v-for="c in list" :key="c.id" class="conn" :class="{ off: !c.enabled }">
        <div class="stack-sm main">
          <div class="row"><h2>{{ c.name }}</h2><span class="tag"><bdi>{{ PROVIDER[c.provider] }}</bdi></span><span v-if="!c.enabled" class="tag">خاموش</span><span v-else-if="cooling(c)" class="tag warn" :title="dateTimeFull(c.cooldownUntilUtc)">کنار گذاشته شده، برگشت {{ relative(c.cooldownUntilUtc) }}</span><span v-else class="tag good dot">آماده</span></div>
          <p class="mono url">{{ c.baseUrl }}</p>
          <dl class="facts"><div><dt>کلید</dt><dd class="mono">{{ c.keyHint }}</dd></div><div><dt>اولویت</dt><dd>{{ faNum(c.priority) }}</dd></div><div><dt>مدل‌ها</dt><dd class="mono">{{ c.modelPatterns }}</dd></div><div><dt>برای</dt><dd>{{ c.groupId ? load.data.groups.find((g) => g.id === c.groupId)?.name ?? 'گروه حذف‌شده' : 'همه' }}</dd></div><div v-if="c.priceMultiplier !== 1"><dt>ضریب قیمت</dt><dd class="num">×{{ c.priceMultiplier }}</dd></div><div v-if="Object.keys(c.modelMap ?? {}).length"><dt>تبدیل نام</dt><dd>{{ faNum(Object.keys(c.modelMap).length) }} مدل</dd></div></dl>
          <p v-if="c.lastError" class="small lasterr"><Icon name="warn" :size="15" /><span><bdi dir="auto">{{ c.lastError }}</bdi> <span class="muted" :title="dateTimeFull(c.lastErrorUtc)">({{ relative(c.lastErrorUtc) }})</span></span></p>
          <p v-if="tests[c.id] && !tests[c.id].busy" class="note" :class="tests[c.id].ok ? '' : 'bad'" role="status"><Icon :name="tests[c.id].ok ? 'check' : 'warn'" /><span><bdi dir="auto">{{ tests[c.id].message }}</bdi><template v-if="tests[c.id].latencyMs != null"> ({{ faNum(tests[c.id].latencyMs) }} میلی‌ثانیه)</template></span></p>
        </div>
        <div class="row acts"><button class="btn sm" type="button" :disabled="tests[c.id]?.busy" title="فقط فهرست مدل‌ها را می‌خواند و هزینه ندارد" @click="test(c)"><Spinner v-if="tests[c.id]?.busy" />امتحان اتصال</button><button class="btn quiet sm" type="button" @click="form = { conn: c }">ویرایش</button><button class="btn quiet sm" type="button" :disabled="busy !== null" @click="toggle(c)">{{ c.enabled ? 'خاموش کن' : 'روشن کن' }}</button><button class="btn quiet sm icon danger" type="button" title="حذف" :aria-label="`حذف ${c.name}`" :disabled="busy !== null" @click="remove(c)"><Icon name="trash" :size="16" /></button></div>
      </li></ul>
    </LoadState></section>
    <ConnectionForm v-if="form" :conn="form.conn" :groups="load.data.groups" @close="form = null" @saved="form = null; load.reload()" />
  </div>
</template>
<style scoped>
.conn { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: flex-start; gap: 12px 24px; padding-block: 16px; } .main { flex: 1 1 420px; min-width: 0; } .off h2, .off .url { color: var(--ink-3); }
.url { color: var(--ink-2); text-align: right; overflow-wrap: anywhere; }
.facts { display: flex; flex-wrap: wrap; gap: 4px 26px; font-size: 13.5px; } .facts div { display: flex; gap: 7px; min-width: 0; } .facts dt { color: var(--ink-3); } .facts dd { overflow-wrap: anywhere; }
.lasterr { display: flex; gap: 7px; } .lasterr svg { color: var(--warn); margin-top: 4px; }
</style>
