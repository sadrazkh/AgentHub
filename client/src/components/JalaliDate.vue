<script setup>
// Day, month, year lists: quick on a phone and with a keyboard, and always a valid Jalali date.
import { computed } from 'vue'
import { fromJalali, JALALI_MONTHS, toFa, toJalali, ymdOf } from '../lib/format'
const model = defineModel({ type: String })
defineProps({ label: String })
const j = computed(() => toJalali(model.value))
const years = computed(() => { const y = toJalali(ymdOf()).y; return [...new Set([y - 2, y - 1, y, j.value.y])].sort() })
const days = computed(() => (j.value.m <= 6 ? 31 : j.value.m < 12 || fromJalali(j.value.y, 12, 30) ? 30 : 29))
function set(part, v) {
  const n = { ...j.value, [part]: +v }
  let out = null
  while (!(out = fromJalali(n.y, n.m, n.d))) n.d--
  model.value = out
}
</script>
<template>
  <fieldset class="jd">
    <legend>{{ label }}</legend>
    <select class="select" aria-label="روز" :value="j.d" @change="set('d', $event.target.value)"><option v-for="d in days" :key="d" :value="d">{{ toFa(d) }}</option></select>
    <select class="select" aria-label="ماه" :value="j.m" @change="set('m', $event.target.value)"><option v-for="(n, i) in JALALI_MONTHS" :key="n" :value="i + 1">{{ n }}</option></select>
    <select class="select" aria-label="سال" :value="j.y" @change="set('y', $event.target.value)"><option v-for="y in years" :key="y" :value="y">{{ toFa(y) }}</option></select>
  </fieldset>
</template>
<style scoped>
.jd { display: flex; align-items: center; gap: 6px; }
legend { float: inline-start; margin: 0 0 0 4px; font-weight: 500; font-size: 13.5px; }
.select { width: auto; }
</style>
