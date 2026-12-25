<script setup>
// A number the server measures now and then. "Not yet" must never look like zero.
import { faPercent, memory } from '../lib/format'
defineProps({ v: Number, percent: Boolean })
</script>
<template><span v-if="v == null" class="muted">هنوز اندازه‌گیری نشده</span><span v-else-if="percent">{{ faPercent(v / 100) }}</span><span v-else class="num">{{ memory(v) }}</span></template>
