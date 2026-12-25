<script setup>
import { wsState } from '../lib/labels'
defineProps({ state: String })
</script>
<template><span class="tag dot" :class="wsState(state).tone">{{ wsState(state).text }}</span></template>
