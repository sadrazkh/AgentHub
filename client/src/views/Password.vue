<script setup>
import { ref } from 'vue'
import { useRouter } from 'vue-router'
import { api } from '../lib/api'
import { session } from '../lib/session'
import { toast } from '../lib/ui'
import { landing } from '../router'
import Icon from '../components/Icon.vue'
import Spinner from '../components/Spinner.vue'
const router = useRouter()
const forced = session.me.mustChangePassword
const f = ref({ current: '', next: '', again: '' })
const errors = ref({})
const failed = ref('')
const busy = ref(false)
async function submit() {
  const e = {}
  if (!f.value.current) e.current = 'رمز فعلی را بنویسید.'
  if (f.value.next.length < 10) e.next = 'رمز تازه باید دست‌کم ۱۰ نویسه باشد.'
  else if (f.value.next === f.value.current) e.next = 'رمز تازه باید با رمز فعلی فرق داشته باشد.'
  if (f.value.again !== f.value.next) e.again = 'با رمز تازه یکی نیست.'
  errors.value = e
  failed.value = ''
  const first = Object.keys(e)[0]
  if (first) return document.getElementById('pw-' + first)?.focus()
  busy.value = true
  try {
    await api.post('auth/password', { current: f.value.current, next: f.value.next })
    session.me.mustChangePassword = false
    toast('رمز عوض شد.')
    router.replace(landing())
  } catch (err) {
    failed.value = err.message
  } finally {
    busy.value = false
  }
}
</script>
<template>
  <form class="panel box" novalidate @submit.prevent="submit">
    <div><h1>{{ forced ? 'اول رمز خودتان را بسازید' : 'تغییر رمز' }}</h1>
      <p class="muted">{{ forced ? 'رمزی که گرفته‌اید موقت است. تا رمز تازه نسازید بقیهٔ پنل باز نمی‌شود.' : 'بعد از تغییر، نشست‌های دیگر شما بسته می‌شوند.' }}</p></div>
    <p v-if="failed" class="note bad" role="alert"><Icon name="warn" />{{ failed }}</p>
    <input class="sr" type="text" autocomplete="username" :value="session.me.username" tabindex="-1" aria-hidden="true" readonly />
    <div v-for="x in [{ k: 'current', t: 'رمز فعلی' }, { k: 'next', t: 'رمز تازه', h: 'دست‌کم ۱۰ نویسه. یک جملهٔ کوتاه که یادتان بماند بهتر از رمز پیچیده است.' }, { k: 'again', t: 'تکرار رمز تازه' }]" :key="x.k" class="field">
      <label :for="'pw-' + x.k">{{ x.t }}</label>
      <input :id="'pw-' + x.k" v-model="f[x.k]" class="input ltr" type="password" :autocomplete="x.k === 'current' ? 'current-password' : 'new-password'" :aria-invalid="!!errors[x.k]" :aria-describedby="'pwh-' + x.k" />
      <p :id="'pwh-' + x.k" :class="errors[x.k] ? 'err' : 'hint'">{{ errors[x.k] || x.h }}</p>
    </div>
    <div class="row"><button class="btn primary" type="submit" :disabled="busy"><Spinner v-if="busy" />ثبت رمز تازه</button><button v-if="!forced" class="btn quiet" type="button" @click="router.back()">انصراف</button></div>
  </form>
</template>
<style scoped>.box { width: min(460px, 100%); margin: 12px auto; padding: 24px; display: grid; gap: 16px; } p:empty { display: none; }</style>
