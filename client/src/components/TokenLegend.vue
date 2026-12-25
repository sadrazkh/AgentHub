<script setup>
import { TOKEN_KINDS } from '../lib/labels'
import TokenNum from './TokenNum.vue'
defineProps({ row: Object })
</script>
<template>
  <ul class="legend">
    <li v-for="k in TOKEN_KINDS" :key="k.key"><i :style="{ background: k.color }"></i>{{ k.label }} <TokenNum v-if="row" :n="row[k.key]" /></li>
  </ul>
</template>
<style scoped>
.legend { display: flex; flex-wrap: wrap; gap: 2px 14px; font-size: 12.8px; color: var(--ink-2); }
li { display: inline-flex; align-items: center; gap: 6px; }
i { width: 9px; height: 9px; border-radius: 3px; }
</style>
