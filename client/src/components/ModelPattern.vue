<script setup>
// Free glob, the models and families the hub knows, and what the pattern covers right now.
import { computed } from 'vue'
import { faNum } from '../lib/format'
import { PROVIDER } from '../lib/labels'
import { coverage, families, globMatch, isGlob } from '../lib/models'
import Icon from './Icon.vue'
defineOptions({ inheritAttrs: false })
const model = defineModel({ type: String })
const props = defineProps({ known: Array, provider: [Number, null] })
const list = computed(() => props.known.filter((k) => !props.provider || k.provider === props.provider))
const models = computed(() => list.value.filter((k) => !isGlob(k.name)))
const groups = computed(() => families(list.value))
const now = computed(() => coverage(model.value, models.value))
const all = computed(() => !model.value || /^\*+$/.test(model.value))
const names = (ks, max = 6) => ks.slice(0, max).map((k) => k.name).join(', ') + (ks.length > max ? ', …' : '')
</script>
<template>
  <div class="stack-sm">
    <input v-bind="$attrs" v-model.trim="model" class="input mono ltr" autocomplete="off" autocapitalize="off" spellcheck="false" placeholder="*" />
    <div class="covers" aria-live="polite">
      <p v-if="all">همهٔ مدل‌ها{{ provider ? `ی ${PROVIDER[provider]}` : '' }}، حتی آن‌هایی که بعداً می‌آیند.</p>
      <p v-else-if="now.hits.length">الان {{ faNum(now.hits.length) }} مدل را می‌گیرد: <bdi class="mono">{{ names(now.hits) }}</bdi></p>
      <p v-else class="none">با هیچ مدلی که هاب می‌شناسد جور نیست. اگر نام را درست نوشته‌اید، از اولین استفاده حساب می‌شود.</p>
      <p v-if="now.wider" class="note"><Icon name="info" /><span><template v-if="now.missed.length">نسخه‌های دیگر را نمی‌گیرد: <bdi class="mono">{{ names(now.missed, 4) }}</bdi>. </template><template v-else>نسخه‌های بعدی این مدل را نمی‌گیرد. </template>برای همهٔ نسخه‌ها <button type="button" class="use mono" dir="ltr" @click="model = now.wider">{{ now.wider }}</button> را بزنید.</span></p>
    </div>
    <div class="chips" role="group" aria-label="مدل‌ها و الگوهای آماده">
      <span class="cap">همهٔ نسخه‌ها</span>
      <button type="button" :aria-pressed="all" @click="model = '*'">همهٔ مدل‌ها</button>
      <button v-for="k in groups" :key="k.provider + k.name" type="button" class="mono" dir="ltr" :aria-pressed="model === k.name" @click="model = k.name">{{ k.name }}</button>
      <template v-if="models.length">
        <span class="cap">فقط یک نسخه</span>
        <button v-for="k in models" :key="k.provider + k.name" type="button" class="mono" dir="ltr" :class="{ hit: !all && globMatch(model, k.name) }" :aria-pressed="model === k.name" @click="model = k.name">{{ k.name }}</button>
      </template>
    </div>
    <p class="hint">ستاره یعنی هر چیزی. نام بدون تاریخ، نسخهٔ تاریخ‌دار همان مدل را هم می‌گیرد.</p>
  </div>
</template>
<style scoped>
.covers { display: grid; gap: 8px; font-size: 14px; } .none { color: var(--warn); }
.use { border: 1px solid var(--accent); background: var(--accent-soft); color: var(--accent-ink); border-radius: 7px; padding: 1px 8px; font-weight: 600; }
.chips { display: flex; flex-wrap: wrap; gap: 6px; max-height: 208px; overflow-y: auto; padding: 2px; }
.cap { flex-basis: 100%; font-size: 12.8px; color: var(--ink-3); } .cap:not(:first-child) { margin-top: 4px; }
.chips button { border: 1px solid var(--line); background: var(--sunken); border-radius: 7px; padding: 3px 9px; font-size: 12.5px; min-height: 28px; color: var(--ink-2); }
.chips button:hover { border-color: var(--line-strong); }
.chips .hit { border-color: var(--accent); }
.chips button[aria-pressed='true'] { background: var(--accent-soft); color: var(--accent-ink); border-color: var(--accent); }
@media (pointer: coarse) { .chips { max-height: 320px; } .chips button, .use { min-height: 38px; } }
</style>
