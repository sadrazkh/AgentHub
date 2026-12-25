<script setup>
// What a row's tokens are made of. The numbers sit beside it, so it is decoration for a screen reader.
import { computed } from 'vue'
import { TOKEN_KINDS } from '../lib/labels'
import { exact } from '../lib/format'
const props = defineProps({ row: Object, tall: Boolean })
const parts = computed(() => TOKEN_KINDS.map((k) => ({ ...k, v: props.row[k.key] || 0 })).filter((k) => k.v > 0))
const title = computed(() => parts.value.map((p) => `${p.label}: ${exact(p.v)}`).join('\n'))
</script>
<template>
  <div class="tb" :class="{ tall }" :title="title" aria-hidden="true"><i v-for="p in parts" :key="p.key" :style="{ flexGrow: p.v, background: p.color }"></i></div>
</template>
<style scoped>
.tb { display: flex; gap: 2px; height: 5px; border-radius: 3px; overflow: hidden; background: var(--hover); min-width: 60px; direction: rtl; }
.tb.tall { height: 8px; border-radius: 4px; }
.tb i { flex: 0 1 0; min-width: 1.5px; }
</style>
