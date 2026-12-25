<script setup>
// How to connect one machine. `secret` is the key when it was just made, otherwise a placeholder is shown.
import { computed, ref, watch } from 'vue'
import { session } from '../lib/session'
import { setup, TOOLS } from '../lib/snippets'
import Tabs from './Tabs.vue'
import Icon from './Icon.vue'
import CopyBlock from './CopyBlock.vue'
const props = defineProps({ device: Object, secret: String })
const tool = ref('claude')
const os = ref(/Windows/.test(navigator.userAgent) ? 'win' : 'unix')
const mode = ref(props.device.allowApiPool ? 1 : 2)
const modes = [{ id: 1, label: 'API سازمان' }, { id: 2, label: 'اشتراک خود شخص' }]
const allowed = computed(() => (mode.value === 1 ? props.device.allowApiPool : props.device.allowOwnSubscription))
const base = (session.me?.portalUrl || location.origin).replace(/\/+$/, '') + '/gw'
const guide = computed(() => setup({ tool: tool.value, mode: mode.value, win: os.value === 'win', base, key: props.secret || 'YOUR_AGENTHUB_KEY' }))
watch(() => props.device.id, () => { mode.value = props.device.allowApiPool ? 1 : 2 })
</script>
<template>
  <div class="stack-sm">
    <Tabs v-model="tool" :items="TOOLS" label="ابزار" />
    <div class="row">
      <Tabs v-model="mode" seg :items="modes" label="روش استفاده" />
      <Tabs v-model="os" seg :items="[{ id: 'unix', label: 'Linux / macOS' }, { id: 'win', label: 'Windows' }]" label="سیستم‌عامل" />
    </div>
    <p>{{ guide.about }} <span v-if="guide.experimental" class="tag warn">آزمایشی</span></p>
    <p v-if="guide.unsupported" class="note warn"><Icon name="warn" /><span>این حالت از هاب عبور نمی‌کند و چیزی برای تنظیم ندارد.</span></p>
    <p v-else-if="!allowed" class="note warn"><Icon name="warn" /><span>این روش برای این کلید باز نیست و هاب درخواستش را رد می‌کند. اول از «ویرایش» آن را باز کنید.</span></p>
    <p v-if="mode === 2 && !guide.unsupported" class="note"><Icon name="info" /><span>فقط خود صاحب حساب وارد شود. مشترک کردن یک حساب بین چند نفر خلاف شرایط سرویس‌دهنده است.</span></p>
    <ol class="steps">
      <li v-for="(s, i) in guide.steps" :key="tool + mode + i" class="stack-sm"><p class="small">{{ s.title }}:</p><CopyBlock :code="s.code" :file="s.file || (os === 'win' ? 'PowerShell' : 'Terminal')" /></li>
    </ol>
    <p v-if="!secret && guide.steps.length" class="hint">به‌جای <bdi class="mono">YOUR_AGENTHUB_KEY</bdi> کلید همین سیستم را بگذارید. اگر کلید را ندارید، کلید تازه بسازید.</p>
  </div>
</template>
<style scoped>.steps { display: grid; gap: 14px; grid-template-columns: minmax(0, 1fr); }</style>
