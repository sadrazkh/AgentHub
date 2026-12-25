<script setup>
import { onMounted, ref } from 'vue'
import { useRoute } from 'vue-router'
import { api } from '../lib/api'
import Icon from '../components/Icon.vue'
import Spinner from '../components/Spinner.vue'
// The work host sends the browser here with a value it also keeps in a cookie, so the ticket works in this browser only.
const route = useRoute()
const problem = ref('')
onMounted(async () => {
  try {
    const { url } = await api.post(`workspace/open?state=${encodeURIComponent(route.query.state ?? '')}`)
    if (!/^https?:\/\//i.test(url)) throw new Error('نشانی فضای کاری درست نیست. به مدیر خبر دهید.')
    location.replace(url)
  } catch (e) { problem.value = e.message }
})
</script>
<template>
  <div class="open">
    <template v-if="problem"><p class="note bad" role="alert"><Icon name="warn" />{{ problem }}</p><RouterLink class="btn" to="/">بازگشت به فضای من</RouterLink></template>
    <p v-else class="muted" role="status"><Spinner />فضای کاری در حال باز شدن است…</p>
  </div>
</template>
<style scoped>
.open { min-height: 100dvh; display: grid; place-content: center; justify-items: center; gap: 14px; padding: 20px 14px; }
p { display: flex; align-items: center; gap: 8px; }
</style>
