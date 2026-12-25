<script setup>
// One place for loading, failure and emptiness. Old data stays visible while it reloads.
import Icon from './Icon.vue'
defineProps({ load: Object, empty: Boolean, emptyText: String, rows: { type: Number, default: 4 } })
</script>
<template>
  <div v-if="load.error && !load.data" class="state" role="alert">
    <Icon name="warn" :size="24" />
    <p>{{ load.error.message }}</p>
    <button class="btn" type="button" @click="load.reload()"><Icon name="refresh" :size="16" />دوباره امتحان کن</button>
  </div>
  <div v-else-if="!load.data" class="skel" role="status">
    <span class="sr">در حال بارگذاری</span>
    <i v-for="i in rows" :key="i" :style="{ width: 96 - ((i * 17) % 40) + '%' }"></i>
  </div>
  <template v-else>
    <div v-if="load.error" class="note bad inset" role="alert">
      <Icon name="warn" /><span>تازه‌سازی نشد: {{ load.error.message }} آنچه می‌بینید آخرین دادهٔ موجود است.</span>
    </div>
    <div v-if="empty" class="state"><p>{{ emptyText }}</p><slot name="empty" /></div>
    <slot v-else />
  </template>
</template>
<style scoped>
.state { display: grid; justify-items: center; gap: 12px; padding: 36px 18px; text-align: center; color: var(--ink-2); }
.state p { max-width: 52ch; }
.skel { display: grid; gap: 14px; padding: 22px 18px; }
.skel i { height: 13px; border-radius: 6px; background: var(--hover); animation: p 1.4s ease-in-out infinite; }
.inset { margin: 12px; }
@keyframes p { 50% { opacity: .45; } }
</style>
