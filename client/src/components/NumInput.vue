<script setup>
// Accepts Persian digits and thousands separators; the model is a number or null.
import { ref, watch } from 'vue'
import { toEn } from '../lib/format'
const model = defineModel({ type: [Number, null] })
const props = defineProps({ int: Boolean })
const text = ref(model.value == null ? '' : String(model.value))
const parse = (s) => {
  const t = toEn(s).replace(/[,\s$]/g, '')
  if (!t || !/^\d*\.?\d*$/.test(t) || t === '.') return null
  return props.int ? Math.round(+t) : +t
}
watch(model, (v) => { if (v !== parse(text.value)) text.value = v == null ? '' : String(v) })
function input(e) {
  text.value = e.target.value
  model.value = parse(text.value)
}
</script>
<template>
  <input class="input ltr num" type="text" :inputmode="int ? 'numeric' : 'decimal'" autocomplete="off" :value="text" :aria-invalid="text !== '' && model == null" @input="input" @blur="model != null && (text = String(model))" />
</template>
