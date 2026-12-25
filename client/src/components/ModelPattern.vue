<script setup>
// Free glob plus the models the hub already knows.
import { computed } from 'vue'
import { globMatch } from '../lib/labels'
const model = defineModel({ type: String })
const props = defineProps({ known: Array, provider: [Number, null], id: String })
const list = computed(() => props.known.filter((k) => !props.provider || k.provider === props.provider))
const hits = computed(() => list.value.filter((k) => !k.name.includes('*') && globMatch(model.value || '*', k.name)))
</script>
<template>
  <div class="stack-sm">
    <input :id="id" v-model.trim="model" class="input mono ltr" autocomplete="off" autocapitalize="off" spellcheck="false" placeholder="*" />
    <div class="chips" role="group" aria-label="مدل‌های شناخته‌شده">
      <button type="button" :aria-pressed="model === '*'" @click="model = '*'">همهٔ مدل‌ها</button>
      <button v-for="k in list" :key="k.provider + k.name" type="button" class="mono" dir="ltr" :aria-pressed="model === k.name" @click="model = k.name">{{ k.name }}</button>
    </div>
    <p class="hint">ستاره یعنی هر چیزی: <bdi class="mono">claude-opus-*</bdi> همهٔ مدل‌های Opus را می‌گیرد.<template v-if="model && model !== '*' && model.includes('*')"> این الگو الان {{ hits.length ? 'شامل ' : 'با هیچ مدل شناخته‌شده‌ای جور نیست.' }}<bdi v-if="hits.length" class="mono">{{ hits.map((h) => h.name).join(', ') }}</bdi><template v-if="hits.length"> می‌شود.</template></template></p>
  </div>
</template>
<style scoped>
.chips { display: flex; flex-wrap: wrap; gap: 6px; max-height: 132px; overflow-y: auto; padding: 2px; }
.chips button { border: 1px solid var(--line); background: var(--sunken); border-radius: 7px; padding: 3px 9px; font-size: 12.5px; min-height: 28px; color: var(--ink-2); }
.chips button:hover { border-color: var(--line-strong); }
.chips button[aria-pressed='true'] { background: var(--accent-soft); color: var(--accent-ink); border-color: var(--accent); }
@media (pointer: coarse) { .chips button { min-height: 38px; } }
</style>
