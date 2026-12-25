<script setup>
import { computed, ref } from 'vue'
import { api } from '../../lib/api'
import { PROVIDER } from '../../lib/labels'
import { useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import Modal from '../../components/Modal.vue'
import NumInput from '../../components/NumInput.vue'
import Spinner from '../../components/Spinner.vue'
const props = defineProps({ conn: Object, groups: Array })
const emit = defineEmits(['close', 'saved'])
const PRESETS = [
  { t: 'Anthropic', name: 'Anthropic', provider: 1, baseUrl: 'https://api.anthropic.com', modelPatterns: 'claude-*' },
  { t: 'OpenAI', name: 'OpenAI', provider: 2, baseUrl: 'https://api.openai.com', modelPatterns: '*' },
  { t: 'Gemini', name: 'Gemini', provider: 3, baseUrl: 'https://generativelanguage.googleapis.com', modelPatterns: 'gemini-*' },
  { t: 'OpenRouter', name: 'OpenRouter', provider: 1, baseUrl: 'https://openrouter.ai/api', modelPatterns: '*' },
  { t: 'سرویس دیگر', name: '', provider: 1, baseUrl: '', modelPatterns: '*' },
]
const c = props.conn
const f = ref({ name: '', provider: 1, baseUrl: '', priority: 100, enabled: true, modelPatterns: '*', groupId: null, priceMultiplier: 1, ...(c && Object.fromEntries(['name', 'provider', 'baseUrl', 'priority', 'enabled', 'modelPatterns', 'groupId', 'priceMultiplier'].map((k) => [k, c[k]]))) })
const map = ref(Object.entries(c?.modelMap ?? {}).map(([from, to]) => ({ from, to })))
const apiKey = ref('')
const errors = ref({})
const preset = ref(null)
const usePreset = (p) => { preset.value = p.t; const { t, ...rest } = p; Object.assign(f.value, rest) }
const v1 = computed(() => /\/v1(beta)?\/?$/.test(f.value.baseUrl))
const { busy, run } = useAction()
async function save() {
  const e = {}
  const v = f.value
  if (!v.name.trim()) e.name = 'یک نام بگذارید.'
  try { if (!/^https?:$/.test(new URL(v.baseUrl).protocol)) throw 0 } catch { e.baseUrl = 'نشانی کامل بنویسید، مثلاً https://api.example.com' }
  if (!c && !apiKey.value.trim()) e.apiKey = 'کلید API را وارد کنید.'
  // The hub refuses to send a stored key to a new address.
  else if (c && !e.baseUrl && !apiKey.value.trim() && new URL(v.baseUrl).origin !== new URL(c.baseUrl).origin) e.apiKey = 'نشانی سرویس عوض شده؛ کلید API را هم دوباره وارد کنید.'
  if (!(v.priceMultiplier >= 0) || v.priceMultiplier == null) e.priceMultiplier = 'یک عدد بنویسید؛ ۱ یعنی قیمت فهرستی.'
  if (v.priority == null) e.priority = 'یک عدد بنویسید.'
  if (map.value.some((m) => !m.from.trim() !== !m.to.trim())) e.map = 'هر ردیف باید هر دو طرف را داشته باشد.'
  errors.value = e
  const first = Object.keys(e)[0]
  if (first) return document.getElementById('cf-' + first)?.focus()
  const body = { ...v, name: v.name.trim(), baseUrl: v.baseUrl.trim().replace(/\/+$/, ''), modelPatterns: v.modelPatterns.trim() || '*', modelMap: Object.fromEntries(map.value.filter((m) => m.from.trim()).map((m) => [m.from.trim(), m.to.trim()])) }
  if (apiKey.value.trim()) body.apiKey = apiKey.value.trim()
  if (await run('save', () => (c ? api.put(`connections/${c.id}`, body) : api.post('connections', body)), 'اتصال ذخیره شد.')) emit('saved')
}
</script>
<template>
  <Modal wide :title="c ? `ویرایش ${c.name}` : 'اتصال تازه'" @close="emit('close')">
    <form id="c-form" class="stack" novalidate autocomplete="off" @submit.prevent="save">
      <div v-if="!c" class="stack-sm"><span class="field-label">شروع از</span><div class="row"><button v-for="p in PRESETS" :key="p.t" type="button" class="btn sm" :class="{ chosen: preset === p.t }" :aria-pressed="preset === p.t" @click="usePreset(p)">{{ p.t }}</button></div><p class="hint">فقط فرم را پر می‌کند؛ همه چیز بعدش قابل تغییر است.</p></div>
      <div class="form-grid">
        <div class="field"><label for="cf-name">نام</label><input id="cf-name" v-model="f.name" class="input" :aria-invalid="!!errors.name" /><p v-if="errors.name" class="err">{{ errors.name }}</p></div>
        <div class="field"><label for="cf-provider">قالب API</label><select id="cf-provider" v-model="f.provider" class="select"><option v-for="(t, id) in PROVIDER" :key="id" :value="+id">{{ t }}</option></select><p class="hint">Claude Code قالب Anthropic می‌خواهد، Codex قالب OpenAI و Antigravity قالب Gemini.</p></div>
      </div>
      <div class="field"><label for="cf-baseUrl">نشانی سرویس</label><input id="cf-baseUrl" v-model.trim="f.baseUrl" class="input mono ltr" inputmode="url" spellcheck="false" placeholder="https://" :aria-invalid="!!errors.baseUrl" /><p v-if="errors.baseUrl" class="err">{{ errors.baseUrl }}</p><p v-else-if="v1" class="err"><bdi class="mono">/v1</bdi> آخر نشانی را بردارید؛ هاب خودش اضافه می‌کند.</p><p v-else class="hint">بدون <bdi class="mono">/v1</bdi> در آخر.</p></div>
      <div class="field"><label for="cf-apiKey">کلید API</label><input id="cf-apiKey" v-model="apiKey" class="input mono ltr" type="password" autocomplete="new-password" spellcheck="false" :placeholder="c ? c.keyHint : ''" :aria-invalid="!!errors.apiKey" /><p v-if="errors.apiKey" class="err">{{ errors.apiKey }}</p><p v-else class="hint">{{ c ? 'خالی بگذارید تا کلید فعلی بماند. ' : '' }}رمز شده نگه داشته می‌شود و دیگر هیچ‌جا نشان داده نمی‌شود.</p></div>
      <div class="field"><label for="cf-patterns">مدل‌هایی که این سرویس دارد</label><input id="cf-patterns" v-model="f.modelPatterns" class="input mono ltr" spellcheck="false" placeholder="*" /><p class="hint">با ویرگول جدا کنید؛ <bdi class="mono">*</bdi> یعنی همه. مثال: <bdi class="mono">claude-opus-*, claude-sonnet-*</bdi></p></div>
      <div class="form-grid">
        <div class="field"><label for="cf-priority">اولویت</label><NumInput id="cf-priority" v-model="f.priority" int /><p v-if="errors.priority" class="err">{{ errors.priority }}</p><p v-else class="hint">عدد کمتر زودتر امتحان می‌شود؛ مساوی‌ها بار را تقسیم می‌کنند.</p></div>
        <div class="field"><label for="cf-priceMultiplier">ضریب قیمت</label><NumInput id="cf-priceMultiplier" v-model="f.priceMultiplier" /><p v-if="errors.priceMultiplier" class="err">{{ errors.priceMultiplier }}</p><p v-else class="hint">۱ یعنی قیمت فهرستی؛ ۰٫۸ یعنی ۲۰٪ ارزان‌تر.</p></div>
        <div class="field"><label for="cf-group">برای چه کسانی</label><select id="cf-group" v-model="f.groupId" class="select"><option :value="null">همه</option><option v-for="g in groups" :key="g.id" :value="g.id">فقط {{ g.name }}</option></select></div>
      </div>
      <fieldset class="stack-sm"><legend>تبدیل نام مدل</legend><p class="hint">اگر این سرویس مدل را با نام دیگری می‌شناسد، اینجا بنویسید. بقیه با همان نام فرستاده می‌شوند.</p>
        <div v-for="(m, i) in map" :key="i" class="map" dir="ltr"><input :id="i === 0 ? 'cf-map' : undefined" v-model="m.from" class="input mono ltr" spellcheck="false" placeholder="claude-sonnet-5-6" aria-label="نامی که کاربر می‌خواهد" /><Icon name="end" :size="16" /><input v-model="m.to" class="input mono ltr" spellcheck="false" placeholder="anthropic/claude-sonnet-5.6" aria-label="نامی که فرستاده می‌شود" /><button class="btn quiet icon danger" type="button" aria-label="حذف ردیف" @click="map.splice(i, 1)"><Icon name="x" :size="16" /></button></div>
        <p v-if="errors.map" class="err">{{ errors.map }}</p><div><button class="btn sm" type="button" @click="map.push({ from: '', to: '' })"><Icon name="plus" :size="15" />ردیف تازه</button></div></fieldset>
      <label class="check"><input v-model="f.enabled" type="checkbox" /><span><strong>روشن باشد</strong></span></label>
    </form>
    <template #actions><button class="btn primary" type="submit" form="c-form" :disabled="!!busy"><Spinner v-if="busy" />ذخیرهٔ اتصال</button><button class="btn quiet" type="button" @click="emit('close')">انصراف</button></template>
  </Modal>
</template>
<style scoped>
.map { display: grid; grid-template-columns: minmax(0, 1fr) auto minmax(0, 1fr) auto; gap: 8px; align-items: center; }
@media (max-width: 640px) {
  .map { grid-template-columns: minmax(0, 1fr) auto; gap: 6px 4px; padding-bottom: 10px; border-bottom: 1px solid var(--line); }
  .map > svg { display: none; } .map > .input { grid-column: 1; } .map > .btn { grid-area: 1 / 2 / 3 / 3; }
}
.chosen { border-color: var(--accent); background: var(--accent-soft); color: var(--accent-ink); }
</style>
