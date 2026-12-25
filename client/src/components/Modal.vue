<script setup>
// Native <dialog>: focus trap, Escape and focus return come from the browser.
import { onMounted, onBeforeUnmount, ref, useId } from 'vue'
import Icon from './Icon.vue'
const props = defineProps({ title: String, wide: Boolean, locked: Boolean })
const emit = defineEmits(['close'])
const el = ref()
const id = useId()
onMounted(() => {
  el.value.showModal()
  // Start in the first field with a real keyboard; on touch that would only pop up the keypad.
  const field = matchMedia('(pointer: fine)').matches && el.value.querySelector('.body :is(select, textarea, input:not([type=checkbox])):not(:disabled)')
  ;(field || el.value).focus()
})
onBeforeUnmount(() => el.value?.close())
function cancel(e) {
  e.preventDefault()
  if (!props.locked) emit('close')
}
// Browsers let a second Escape through even when cancel was prevented.
function closed() {
  if (!el.value?.isConnected) return
  if (props.locked) el.value.showModal()
  else emit('close')
}
</script>
<template>
  <Teleport to="body">
    <dialog ref="el" tabindex="-1" :class="{ wide }" :aria-labelledby="id" @cancel="cancel" @close="closed">
      <header>
        <h2 :id="id">{{ title }}</h2>
        <button v-if="!locked" class="btn quiet icon sm" type="button" aria-label="بستن" @click="emit('close')"><Icon name="x" /></button>
      </header>
      <div class="body"><slot /></div>
      <footer v-if="$slots.actions"><slot name="actions" /></footer>
    </dialog>
  </Teleport>
</template>
<style scoped>
dialog { border: 1px solid var(--line); border-radius: 14px; padding: 0; background: var(--surface); color: var(--ink); width: min(560px, calc(100vw - 24px)); max-height: min(88dvh, 900px); box-shadow: var(--shadow); }
dialog[open] { display: flex; flex-direction: column; animation: in .18s ease-out; }
dialog.wide { width: min(800px, calc(100vw - 24px)); }
dialog:focus-visible { outline: none; }
.body:focus-visible { outline-offset: -3px; }
dialog::backdrop { background: var(--scrim); }
header { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 13px 20px; border-bottom: 1px solid var(--line); }
.body { padding: 20px; overflow-y: auto; min-height: 0; }
footer { display: flex; flex-wrap: wrap; gap: 10px; padding: 13px 20px; border-top: 1px solid var(--line); }
@media (max-width: 640px) { header, footer { padding: 12px 14px; } .body { padding: 14px; } }
@keyframes in { from { opacity: 0; transform: translateY(8px); } }
</style>
