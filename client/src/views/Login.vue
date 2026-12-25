<script setup>
import { ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api } from '../lib/api'
import { session, setMe } from '../lib/session'
import { landing } from '../router'
import Icon from '../components/Icon.vue'
import Spinner from '../components/Spinner.vue'
const route = useRoute()
const router = useRouter()
const username = ref('')
const password = ref('')
const shown = ref(false)
const busy = ref(false)
const error = ref('')
const pass = ref()
async function submit() {
  if (!username.value.trim() || !password.value) { error.value = 'نام کاربری و رمز را بنویسید.'; return }
  busy.value = true
  error.value = ''
  try {
    setMe(await api.post('auth/login', { username: username.value.trim().toLowerCase(), password: password.value }))
    session.checked = true
    const next = route.query.next
    // Same-site paths only: "//host" and "/\host" would leave the panel.
    router.replace(typeof next === 'string' && /^\/(?![/\\])/.test(next) ? next : landing())
  } catch (e) {
    error.value = e.code === 'http_401' ? 'نام کاربری یا رمز درست نیست.' : e.message
    pass.value?.select()
  } finally {
    busy.value = false
  }
}
</script>
<template>
  <div class="login">
    <form class="panel" @submit.prevent="submit">
      <div class="head"><img src="/favicon.svg" alt="" width="40" height="40" /><div><h1 class="ltr">AgentHub</h1><p class="muted">ورود به فضای کاری</p></div></div>
      <p v-if="route.query.ended && !error" class="note"><Icon name="info" />نشست شما تمام شده بود. دوباره وارد شوید.</p>
      <p v-if="error" class="note bad" role="alert"><Icon name="warn" />{{ error }}</p>
      <div class="field"><label for="u">نام کاربری</label><input id="u" v-model="username" class="input mono ltr" autocomplete="username" autocapitalize="off" spellcheck="false" autofocus /></div>
      <div class="field"><label for="p">رمز عبور</label>
        <div class="pw"><input id="p" ref="pass" v-model="password" class="input ltr" :type="shown ? 'text' : 'password'" autocomplete="current-password" /><button type="button" class="btn quiet icon" :aria-label="shown ? 'پنهان کردن رمز' : 'نشان دادن رمز'" :aria-pressed="shown" @click="shown = !shown"><Icon name="eye" /></button></div>
      </div>
      <button class="btn primary" type="submit" :disabled="busy"><Spinner v-if="busy" />ورود</button>
      <p class="hint">نام کاربری یا رمز ندارید؟ مدیر سیستم آن را برایتان می‌سازد.</p>
    </form>
  </div>
</template>
<style scoped>
.login { min-height: 100dvh; display: grid; place-items: center; padding: 20px 14px; }
form { width: min(400px, 100%); padding: 26px; display: grid; gap: 16px; }
.head { display: flex; align-items: center; gap: 14px; margin-bottom: 4px; }
h1 { text-align: right; }
.pw { display: flex; gap: 4px; }
.primary { min-height: 44px; font-size: 15px; }
</style>
