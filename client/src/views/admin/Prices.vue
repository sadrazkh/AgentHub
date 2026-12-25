<script setup>
import { computed, ref, watch } from 'vue'
import { api, useLoad } from '../../lib/api'
import { faNum, monthStart, rangeQuery, ymdOf } from '../../lib/format'
import { PROVIDER } from '../../lib/labels'
import { priceFor } from '../../lib/limits'
import { confirmAsk, useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import LoadState from '../../components/LoadState.vue'
import Modal from '../../components/Modal.vue'
import NumInput from '../../components/NumInput.vue'
const load = useLoad(() => api.get('prices'))
const seen = useLoad(() => api.get('usage', rangeQuery(monthStart(), ymdOf())))
load.reload(); seen.reload()
const FIELDS = [{ k: 'inputPerM', t: 'ورودی' }, { k: 'outputPerM', t: 'خروجی' }, { k: 'cacheReadPerM', t: 'خواندن کش' }, { k: 'cacheWritePerM', t: 'نوشتن کش (۵ دقیقه)' }, { k: 'cacheWrite1hPerM', t: 'نوشتن کش (۱ ساعت)' }]
const list = computed(() => [...(load.data ?? [])].sort((a, b) => a.confirmed - b.confirmed || a.provider - b.provider || a.modelPattern.localeCompare(b.modelPattern)))
const open = computed(() => list.value.filter((p) => !p.confirmed).length)
const missing = computed(() => {
  const m = new Map()
  for (const r of seen.data?.byModel ?? []) if (load.data && !priceFor(load.data, r.provider, r.model)) m.set(r.provider + r.model, r)
  return [...m.values()]
})
const form = ref(null)
const start = (p = {}) => { form.value = { provider: 1, modelPattern: '', inputPerM: null, outputPerM: null, cacheReadPerM: null, cacheWritePerM: null, cacheWrite1hPerM: null, confirmed: true, ...p } }
const errors = ref({})
watch(form, () => { errors.value = {} }, { deep: true })
function check() {
  const e = {}
  if (!form.value.modelPattern) e.pat = 'نام مدل یا الگو را بنویسید.'
  for (const x of FIELDS) if (form.value[x.k] == null) e[x.k] = 'عدد را بنویسید؛ اگر ندارد صفر بگذارید.'
  errors.value = e
  const first = Object.keys(e)[0]
  if (first) document.getElementById('p-' + first)?.focus()
  return !first
}
const { busy, run } = useAction()
async function save() {
  if (!check()) return
  const { id, ...body } = form.value
  if (await run('save', () => (id ? api.put(`prices/${id}`, form.value) : api.post('prices', body)), 'قیمت ذخیره شد.')) { form.value = null; load.reload() }
}
async function confirm(p) { if (await run(p.id, () => api.put(`prices/${p.id}`, { ...p, confirmed: true }), 'قیمت تأیید شد.')) load.reload() }
async function remove(p) {
  if (await confirmAsk({ title: 'حذف قیمت', text: `اگر \u2066${p.modelPattern}\u2069 قیمت نداشته باشد، هزینه‌اش شمرده نمی‌شود و سقف‌های دلاری جلویش را می‌گیرند.`, action: 'حذف کن' }) && (await run(p.id, () => api.del(`prices/${p.id}`), 'حذف شد.'))) load.reload()
}
const money = (v) => '$' + (+v).toFixed(Math.max(2, (String(+v).split('.')[1] ?? '').length))
</script>
<template>
  <div class="stack">
    <div class="page-head"><div><h1>قیمت مدل‌ها</h1><p>دلار برای هر یک میلیون توکن. هزینه و سقف دلاری از روی همین جدول حساب می‌شود، پس با صفحهٔ قیمت سرویس‌دهنده مقایسه‌اش کنید. اگر چند الگو جور باشد، بلندترین الگو حساب است.</p></div><button class="btn primary" type="button" @click="start()"><Icon name="plus" :size="17" />قیمت تازه</button></div>
    <div v-if="missing.length" class="note warn"><Icon name="warn" /><div class="stack-sm"><span>این مدل‌ها در این ماه استفاده شده‌اند ولی قیمت ندارند:</span><span class="row"><button v-for="m in missing" :key="m.provider + m.model" class="btn sm" type="button" @click="start({ provider: m.provider, modelPattern: m.model })"><span class="mono">{{ m.model }}</span>ثبت قیمت</button></span></div></div>
    <p v-if="open" class="note"><Icon name="info" /><span>{{ faNum(open) }} قیمت پیش‌فرض هنوز تأیید نشده است. درستی‌اش را ببینید و «تأیید» را بزنید.</span></p>
    <section class="panel"><LoadState :load="load" :rows="8" :empty="!list.length" empty-text="هنوز قیمتی ثبت نشده است؛ هزینه‌ها صفر حساب می‌شوند و سقف دلاری جلوی مدل بی‌قیمت را می‌گیرد.">
      <div class="table-box" tabindex="0" role="region" aria-label="جدول قیمت‌ها"><table>
        <thead><tr><th>مدل</th><th v-for="x in FIELDS" :key="x.k" class="n">{{ x.t }}</th><th>وضعیت</th><th><span class="sr">کارها</span></th></tr></thead>
        <tbody><tr v-for="p in list" :key="p.id"><th scope="row"><bdi class="mono">{{ p.modelPattern }}</bdi><br /><span class="muted small">{{ PROVIDER[p.provider] }}</span></th><td v-for="x in FIELDS" :key="x.k" class="n num">{{ money(p[x.k]) }}</td>
          <td><span v-if="p.confirmed" class="muted">تأیید شده</span><span v-else class="tag warn">تأیید نشده</span></td>
          <td><div class="row acts"><button v-if="!p.confirmed" class="btn sm" type="button" :disabled="busy !== null" @click="confirm(p)">تأیید</button><button class="btn quiet sm icon" type="button" title="ویرایش" :aria-label="`ویرایش ${p.modelPattern}`" @click="start(p)"><Icon name="edit" :size="15" /></button><button class="btn quiet sm icon danger" type="button" title="حذف" :aria-label="`حذف ${p.modelPattern}`" @click="remove(p)"><Icon name="trash" :size="15" /></button></div></td></tr></tbody></table></div>
    </LoadState></section>
    <Modal v-if="form" :title="form.id ? 'ویرایش قیمت' : 'قیمت تازه'" @close="form = null">
      <form id="p-form" class="stack" @submit.prevent="save"><div class="form-grid"><div class="field"><label for="p-prov">سرویس</label><select id="p-prov" v-model="form.provider" class="select"><option v-for="(t, id) in PROVIDER" :key="id" :value="+id">{{ t }}</option></select></div><div class="field"><label for="p-pat">مدل یا الگو</label><input id="p-pat" v-model.trim="form.modelPattern" class="input mono ltr" autocomplete="off" spellcheck="false" placeholder="claude-opus-*" :aria-invalid="!!errors.pat" /><p v-if="errors.pat" class="err">{{ errors.pat }}</p></div></div>
        <fieldset><legend>دلار برای هر یک میلیون توکن</legend><div class="form-grid"><div v-for="x in FIELDS" :key="x.k" class="field"><label :for="'p-' + x.k">{{ x.t }}</label><NumInput :id="'p-' + x.k" v-model="form[x.k]" :aria-invalid="!!errors[x.k]" /><p v-if="errors[x.k]" class="err">{{ errors[x.k] }}</p></div></div></fieldset>
        <label class="check"><input v-model="form.confirmed" type="checkbox" /><span><strong>با صفحهٔ قیمت سرویس‌دهنده تطبیق داده‌ام</strong></span></label></form>
      <template #actions><button class="btn primary" type="submit" form="p-form" :disabled="!!busy">ذخیرهٔ قیمت</button><button class="btn quiet" type="button" @click="form = null">انصراف</button></template>
    </Modal>
  </div>
</template>
<style scoped>table { min-width: 720px; } thead th { white-space: normal; } tbody th { white-space: nowrap; } .acts { flex-wrap: nowrap; justify-content: flex-end; gap: 2px; }</style>
