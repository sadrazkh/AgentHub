<script setup>
// The form reads as one sentence: who, which model, how, per which window, how much.
import { computed, ref, watch } from 'vue'
import { api } from '../../lib/api'
import { METRIC, MODE, PROVIDER, WINDOW } from '../../lib/labels'
import { priceFor, ruleSentence } from '../../lib/limits'
import { globMatch, isGlob } from '../../lib/models'
import { useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import Modal from '../../components/Modal.vue'
import ModelPattern from '../../components/ModelPattern.vue'
import NumInput from '../../components/NumInput.vue'
import Spinner from '../../components/Spinner.vue'
const props = defineProps({ rule: Object, lists: Object, known: Array, whoOf: Function })
const emit = defineEmits(['close', 'saved'])
const f = ref({ scope: 0, scopeId: null, provider: null, modelPattern: '*', mode: null, metric: 1, window: 2, amount: null, enabled: true, note: '', ...props.rule })
const block = ref(props.rule?.id != null && f.value.amount === 0)
const error = ref('')
const targets = computed(() => {
  if (f.value.scope === 1) return props.lists.groups.map((g) => ({ id: g.id, t: g.name }))
  if (f.value.scope === 2) return props.lists.users.map((u) => ({ id: u.id, t: `${u.displayName} (${u.username})` }))
  if (f.value.scope === 3) return props.lists.devices.map((d) => ({ id: d.id, t: `${d.kind === 1 ? 'فضای کاری' : d.name} (${d.username})` }))
  return []
})
watch(() => f.value.scope, () => { f.value.scopeId = null })
const body = computed(() => ({ ...f.value, amount: block.value ? 0 : f.value.amount, modelPattern: f.value.modelPattern || '*', note: f.value.note?.trim() || null }))
const ready = computed(() => (f.value.scope === 0 || f.value.scopeId != null) && (block.value || f.value.amount > 0))
const sentence = computed(() => (ready.value ? ruleSentence(body.value, props.whoOf(body.value)) : ''))
// A dollar rule cannot be checked on a model without a price, so the hub refuses that model outright.
const unpriced = computed(() => {
  if (block.value || f.value.metric !== 1) return []
  return props.known.filter((k) => !isGlob(k.name) && (!f.value.provider || k.provider === f.value.provider) && globMatch(f.value.modelPattern || '*', k.name) && !priceFor(props.lists.prices, k.provider, k.name))
})
watch([f, block], () => { error.value = '' }, { deep: true })
const { busy, run } = useAction()
async function save() {
  error.value = ''
  if (f.value.scope !== 0 && f.value.scopeId == null) error.value = 'مشخص کنید سقف برای کیست.'
  else if (!block.value && f.value.amount == null) error.value = 'مقدار سقف را بنویسید.'
  else if (!block.value && f.value.amount === 0) error.value = 'مقدار صفر یعنی مدل بسته شود. اگر همین را می‌خواهید، «کاملاً بسته باشد» را بزنید.'
  if (error.value) return
  if (await run('save', () => (props.rule?.id ? api.put(`limits/${props.rule.id}`, body.value) : api.post('limits', body.value)), 'سقف ذخیره شد و از درخواست بعدی اعمال می‌شود.')) emit('saved')
}
</script>
<template>
  <Modal wide :title="rule?.id ? 'ویرایش سقف' : 'سقف تازه'" @close="emit('close')">
    <form id="limit-form" class="stack" novalidate @submit.prevent="save">
      <div class="sentence">
        <label><span>برای</span><select v-model="f.scope" class="select"><option :value="0">هر کاربر</option><option :value="1">هر عضو گروه</option><option :value="2">یک کاربر</option><option :value="3">یک دستگاه</option></select></label>
        <label v-if="f.scope" class="wide"><span>{{ { 1: 'کدام گروه', 2: 'کدام کاربر', 3: 'کدام دستگاه' }[f.scope] }}</span><select v-model="f.scopeId" class="select"><option :value="null" disabled>انتخاب کنید</option><option v-for="t in targets" :key="t.id" :value="t.id">{{ t.t }}</option></select></label>
        <label><span>در</span><select v-model="f.window" class="select" :disabled="block"><option v-for="(t, id) in WINDOW" :key="id" :value="+id">{{ t }}</option></select></label>
        <label class="amount"><span>حداکثر</span><NumInput v-model="f.amount" :disabled="block" :int="f.metric !== 1" /></label>
        <label><span>واحد</span><select v-model="f.metric" class="select" :disabled="block"><option v-for="(t, id) in METRIC" :key="id" :value="+id">{{ t }}</option></select></label>
      </div>
      <p class="note result" aria-live="polite"><Icon name="limit" /><strong v-if="sentence">{{ sentence }}</strong><span v-else>جمله را کامل کنید تا سقف همین‌جا نوشته شود.</span></p>
      <fieldset class="stack-sm"><legend>از کدام مدل</legend>
        <div class="row"><div class="seg" role="group" aria-label="سرویس"><button type="button" :aria-pressed="f.provider == null" @click="f.provider = null">هر سرویس</button><button v-for="(t, id) in PROVIDER" :key="id" type="button" :aria-pressed="f.provider === +id" @click="f.provider = +id">{{ t }}</button></div></div>
        <ModelPattern id="lf-model" v-model="f.modelPattern" aria-label="الگوی مدل" :known="known" :provider="f.provider" />
      </fieldset>
      <label class="check"><input v-model="block" type="checkbox" /><span><strong>کاملاً بسته باشد</strong><span class="hint"><br />به‌جای سقف، استفاده از این مدل را ممنوع می‌کند.</span></span></label>
      <div class="form-grid">
        <div class="field"><label for="lf-mode">با کدام روش</label><select id="lf-mode" v-model="f.mode" class="select"><option :value="null">هر دو روش</option><option v-for="(t, id) in MODE" :key="id" :value="+id">فقط {{ t }}</option></select></div>
        <div class="field"><label for="lf-note">یادداشت (اختیاری)</label><input id="lf-note" v-model="f.note" class="input" autocomplete="off" /></div>
      </div>
      <p v-if="f.metric === 1 && !block && f.mode !== 1" class="hint">برای اشتراک شخصی، «دلار» معادل قیمت فهرستی همان مصرف است، نه پول واقعی.</p>
      <p v-if="f.metric === 2 && !block" class="hint">توکن یعنی جمع ورودی، خروجی، خواندن کش و نوشتن کش. خواندن کش معمولاً بیشترین سهم را دارد، پس سقف توکن را بزرگ‌تر از آنچه به نظر می‌رسد بگیرید.</p>
      <p v-if="unpriced.length" class="note warn"><Icon name="warn" /><span>قیمت <bdi class="mono">{{ unpriced.map((k) => k.name).join(', ') }}</bdi> ثبت نشده. تا وقتی قیمت ندارد، هاب با سقف دلاری جلوی همهٔ درخواست‌هایش را می‌گیرد.</span></p>
      <p v-if="error" class="note bad" role="alert"><Icon name="warn" />{{ error }}</p>
    </form>
    <template #actions><button class="btn primary" type="submit" form="limit-form" :disabled="!!busy"><Spinner v-if="busy" />ذخیرهٔ سقف</button><button class="btn quiet" type="button" @click="emit('close')">انصراف</button></template>
  </Modal>
</template>
<style scoped>
.sentence { display: flex; flex-wrap: wrap; gap: 10px; align-items: end; }
.sentence label { display: grid; gap: 4px; flex: 1 1 118px; min-width: 0; font-weight: 600; font-size: 13.5px; } .sentence .select, .sentence :deep(.input) { font-weight: 400; font-size: 15px; }
.sentence .wide { flex: 2 1 200px; }
.result { background: var(--accent-soft); color: var(--ink); } .result strong { font-weight: 600; }
</style>
