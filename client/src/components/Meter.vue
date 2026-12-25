<script setup>
import { computed } from 'vue'
import { faPercent } from '../lib/format'
const props = defineProps({ value: Number, max: Number, label: String, thin: Boolean })
const ratio = computed(() => (props.max > 0 ? props.value / props.max : 1))
const tone = computed(() => (ratio.value >= 1 ? 'bad' : ratio.value >= 0.8 ? 'warn' : ''))
</script>
<template>
  <div class="meter" :class="[tone, { thin }]" role="meter" :aria-label="label" aria-valuemin="0" aria-valuemax="100" :aria-valuenow="Math.min(100, Math.round(ratio * 100))" :aria-valuetext="faPercent(ratio)">
    <i v-if="value > 0 || ratio >= 1" :style="{ width: Math.min(100, ratio * 100) + '%' }"></i>
  </div>
</template>
<style scoped>
.meter { height: 8px; border-radius: 4px; background: var(--accent-soft); overflow: hidden; min-width: 60px; }
.meter.thin { height: 5px; }
.meter i { display: block; height: 100%; border-radius: 4px; background: var(--accent); min-width: 3px; }
.warn { background: var(--warn-soft); } .warn i { background: var(--warn-fill); }
.bad { background: var(--bad-soft); } .bad i { background: var(--bad-fill); }
</style>
