<script setup>
import { onMounted, onBeforeUnmount, ref, watch } from 'vue'
import Icon from './Icon.vue'
import { dismiss, toasts } from '../lib/ui'
// A popover sits in the top layer, so messages stay readable above an open dialog.
const el = ref()
const show = () => {
  try { el.value.hidePopover() } catch { /* not open */ }
  if (toasts.length) el.value.showPopover?.()
}
onMounted(show)
watch(() => toasts.length, show, { flush: 'post' })
onBeforeUnmount(() => el.value?.hidePopover?.())
</script>
<template>
  <div ref="el" class="toasts" popover="manual" role="status" aria-live="polite">
    <div v-for="t in toasts" :key="t.id" class="toast" :class="t.tone">
      <Icon :name="t.tone === 'bad' ? 'warn' : 'check'" /><span class="grow">{{ t.text }}</span>
      <button type="button" class="btn quiet sm icon" aria-label="بستن پیام" @click="dismiss(t.id)"><Icon name="x" :size="16" /></button>
    </div>
  </div>
</template>
<style scoped>
.toasts { position: fixed; inset: auto 0 18px 0; margin: 0 auto; width: min(460px, calc(100vw - 24px)); border: 0; padding: 0; background: none; color: inherit; overflow: visible; }
.toasts:popover-open { display: grid; gap: 8px; }
.toast { display: flex; align-items: center; gap: 10px; padding: 9px 14px; background: var(--ink); color: var(--bg); border-radius: 10px; box-shadow: var(--shadow); font-size: 14px; }
.toast .btn { color: inherit; } .toast .btn:hover { background: rgb(128 128 128 / 30%); }
.toast.bad { background: var(--bad-soft); color: var(--bad); outline: 1px solid var(--bad); }
</style>
