<script setup>
import { ref } from 'vue'
import Icon from './Icon.vue'
import { copyText, toast } from '../lib/ui'
const props = defineProps({ code: String, file: String, label: { type: String, default: 'کپی' }, wrap: Boolean })
const done = ref(false)
async function copy() {
  if (!(await copyText(props.code))) return toast('مرورگر اجازهٔ کپی نداد؛ متن را دستی انتخاب کنید.', 'bad')
  done.value = true
  setTimeout(() => { done.value = false }, 2000)
}
</script>
<template>
  <div class="copy" :class="{ wrap }">
    <div class="bar">
      <span class="mono file">{{ file }}</span>
      <button class="btn sm quiet" type="button" @click="copy"><Icon :name="done ? 'check' : 'copy'" :size="15" /><span aria-live="polite">{{ done ? 'کپی شد' : label }}</span></button>
    </div>
    <pre dir="ltr" tabindex="0"><code>{{ code }}</code></pre>
  </div>
</template>
<style scoped>
.copy { border: 1px solid var(--line); border-radius: 10px; background: var(--sunken); overflow: hidden; direction: ltr; }
.bar { display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 3px 4px 3px 12px; border-bottom: 1px solid var(--line); min-height: 38px; }
.file { color: var(--ink-3); font-size: 12.5px; overflow-wrap: anywhere; }
.bar .btn { direction: rtl; }
pre { margin: 0; padding: 12px; overflow-x: auto; font: 13px/1.65 var(--mono); }
pre:focus-visible { outline-offset: -2px; }
.wrap pre { white-space: pre-wrap; overflow-wrap: anywhere; font-size: 14.5px; }
</style>
