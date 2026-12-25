<script setup>
// role=tablist with arrow keys. In RTL the left arrow moves forward.
const model = defineModel()
const props = defineProps({ items: Array, label: String, seg: Boolean })
function key(e) {
  const step = { ArrowLeft: 1, ArrowRight: -1 }[e.key]
  if (!step) return
  e.preventDefault()
  const ids = props.items.map((i) => i.id)
  model.value = ids[(ids.indexOf(model.value) + step + ids.length) % ids.length]
  const list = e.currentTarget
  requestAnimationFrame(() => list.querySelector('[aria-selected=true]')?.focus())
}
</script>
<template>
  <div :class="seg ? 'seg' : 'tabs'" role="tablist" :aria-label="label" @keydown="key">
    <button v-for="i in items" :key="i.id" type="button" role="tab" :aria-selected="i.id === model" :tabindex="i.id === model ? 0 : -1" @click="model = i.id">{{ i.label }}</button>
  </div>
</template>
