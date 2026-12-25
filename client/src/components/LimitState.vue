<script setup>
// One rule for one person: what is left, and when it starts over.
import { computed } from 'vue'
import Meter from './Meter.vue'
import { dateTimeFull, faPercent, relative } from '../lib/format'
import { MODE, WINDOW } from '../lib/labels'
import { amountText, modelText, ratioOf } from '../lib/limits'
const props = defineProps({ s: Object })
const blocked = computed(() => props.s.amount === 0)
const left = computed(() => Math.max(0, props.s.amount - props.s.used))
</script>
<template>
  <div class="ls">
    <div class="row between top">
      <strong>{{ modelText(s) }}</strong>
      <span v-if="blocked" class="tag">بسته</span>
      <span v-else-if="ratioOf(s) >= 1" class="tag bad">تمام شد</span>
      <span v-else-if="ratioOf(s) >= 0.8" class="tag warn">نزدیک سقف</span>
      <span v-else class="muted small">{{ faPercent(ratioOf(s)) }} مصرف شده</span>
    </div>
    <p v-if="blocked" class="muted small">مدیر استفاده از این مدل را بسته است.</p>
    <template v-else>
      <Meter :value="s.used" :max="s.amount" :label="modelText(s)" />
      <div class="row between small">
        <span><b>{{ amountText(s.metric, left) }}</b> مانده از {{ amountText(s.metric, s.amount) }} در {{ WINDOW[s.window] }}</span>
        <span class="muted" :title="dateTimeFull(s.resetsAtUtc)">شروع دوباره {{ relative(s.resetsAtUtc) }}</span>
      </div>
      <p v-if="s.mode" class="muted small">فقط برای {{ MODE[s.mode] }}<template v-if="s.mode === 2 && s.metric === 1">؛ دلار اینجا معادل قیمت فهرستی است، نه پول پرداختی</template></p>
    </template>
  </div>
</template>
<style scoped>
.ls { display: grid; gap: 6px; align-content: start; }
.top { flex-wrap: nowrap; align-items: flex-start; }
.top strong { font-weight: 650; overflow-wrap: anywhere; }
b { font-weight: 700; }
</style>
