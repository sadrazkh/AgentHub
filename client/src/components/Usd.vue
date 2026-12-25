<script setup>
import { usd, usdExact } from '../lib/format'
defineProps({ v: Number, dash: Boolean })
</script>
<template><span v-if="dash && !v" class="muted">–</span><span v-else class="num" :title="usdExact(v)">{{ usd(v) }}</span></template>
