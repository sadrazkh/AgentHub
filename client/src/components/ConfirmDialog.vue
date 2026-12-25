<script setup>
import { computed, ref, watch } from 'vue'
import Modal from './Modal.vue'
import { confirmState as c } from '../lib/ui'
const typed = ref('')
watch(() => c.open, () => { typed.value = '' })
const ready = computed(() => !c.typed || typed.value.trim() === c.typed)
function done(v) {
  c.open = false
  c.resolve?.(v)
}
</script>
<template>
  <Modal v-if="c.open" :title="c.title" @close="done(false)">
    <form id="confirm-form" class="stack-sm" @submit.prevent="ready && done(true)">
      <p>{{ c.text }}</p>
      <div v-if="c.typed" class="field">
        <label for="confirm-typed">برای تأیید، <bdi class="mono">{{ c.typed }}</bdi> را بنویسید</label>
        <input id="confirm-typed" v-model="typed" class="input mono ltr" autocomplete="off" autocapitalize="off" spellcheck="false" />
      </div>
    </form>
    <template #actions>
      <button class="btn" :class="c.danger ? 'danger' : 'primary'" form="confirm-form" type="submit" :disabled="!ready">{{ c.action }}</button>
      <button class="btn quiet" type="button" @click="done(false)">انصراف</button>
    </template>
  </Modal>
</template>
