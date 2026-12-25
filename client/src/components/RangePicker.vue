<script setup>
import { addDays, dayLabel, monthStart, ymdOf } from '../lib/format'
import JalaliDate from './JalaliDate.vue'
/** { preset, from, to } with inclusive yyyy-MM-dd days in the hub zone. */
const model = defineModel({ type: Object })
</script>
<script>
export const PRESETS = [
  { id: 'today', label: 'امروز' },
  { id: '7d', label: '۷ روز' },
  { id: 'month', label: 'این ماه' },
  { id: 'custom', label: 'دلخواه' },
]
export function makeRange(preset, from, to) {
  const today = ymdOf()
  if (preset === 'today') return { preset, from: today, to: today }
  if (preset === '7d') return { preset, from: addDays(today, -6), to: today }
  if (preset === 'custom' && from && to) return { preset, from: from <= to ? from : to, to: from <= to ? to : from }
  return { preset: 'month', from: monthStart(today), to: today }
}
</script>
<template>
  <div class="row">
    <div class="seg" role="group" aria-label="بازهٔ زمانی">
      <button v-for="p in PRESETS" :key="p.id" type="button" :aria-pressed="p.id === model.preset" @click="model = makeRange(p.id, model.from, model.to)">{{ p.label }}</button>
    </div>
    <template v-if="model.preset === 'custom'">
      <JalaliDate label="از" :model-value="model.from" @update:model-value="model = makeRange('custom', $event, model.to)" />
      <JalaliDate label="تا" :model-value="model.to" @update:model-value="model = makeRange('custom', model.from, $event)" />
    </template>
    <span v-else-if="model.from !== model.to" class="muted small">{{ dayLabel(model.from) }} تا {{ dayLabel(model.to) }}</span>
    <span v-else class="muted small">{{ dayLabel(model.from) }}</span>
  </div>
</template>
