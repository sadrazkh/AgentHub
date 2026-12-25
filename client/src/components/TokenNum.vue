<script setup>
import { compact, exact } from '../lib/format'
defineProps({ n: Number })
</script>
<template><span class="num" :class="{ muted: !n }" :title="exact(n) + ' توکن'">{{ n ? compact(n) : '0' }}</span></template>
