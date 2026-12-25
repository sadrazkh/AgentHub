<script setup>
// Create and edit in one form. Username is fixed once made: it names the container and folder.
import { ref } from 'vue'
import { api } from '../../lib/api'
import { ROLE } from '../../lib/labels'
import { toast, useAction } from '../../lib/ui'
import Modal from '../../components/Modal.vue'
import NumInput from '../../components/NumInput.vue'
import Spinner from '../../components/Spinner.vue'
const props = defineProps({ user: Object, groups: Array })
const emit = defineEmits(['close', 'saved'])
const u = props.user
const f = ref({ username: u?.username ?? '', displayName: u?.displayName ?? '', password: '', role: u?.role ?? 0, groupId: u?.groupId ?? null, maxConcurrentRequests: u?.maxConcurrentRequests ?? 4, isActive: u?.isActive ?? true })
const hasWs = ref(u ? !!u.workspace?.enabled : true)
const ws = ref({ cpuLimit: u?.workspace?.cpuLimit ?? 1.5, memoryMb: u?.workspace?.memoryMb ?? 3072 })
const errors = ref({})
const { busy, run } = useAction()
function randomPassword() {
  const abc = 'abcdefghjkmnpqrstuvwxyzABCDEFGHJKMNPQRSTUVWXYZ23456789'
  const out = []
  // Reject the uneven tail so every character is equally likely.
  while (out.length < 14) for (const b of crypto.getRandomValues(new Uint8Array(32))) if (b < 256 - (256 % abc.length) && out.length < 14) out.push(abc[b % abc.length])
  f.value.password = out.join('')
}
function check() {
  const e = {}
  const v = f.value
  if (!u && !/^[a-z][a-z0-9-]{1,30}$/.test(v.username)) e.username = 'با حرف کوچک لاتین شروع شود؛ فقط حروف کوچک، عدد و خط تیره، ۲ تا ۳۱ نویسه.'
  if (!v.displayName.trim()) e.displayName = 'نام را بنویسید.'
  if (!u && v.password.length < 10) e.password = 'دست‌کم ۱۰ نویسه.'
  if (!(v.maxConcurrentRequests >= 1)) e.maxConcurrentRequests = 'دست‌کم ۱.'
  if (hasWs.value && !(ws.value.cpuLimit >= 0.1)) e.cpuLimit = 'دست‌کم ۰٫۱ هسته.'
  if (hasWs.value && !(ws.value.memoryMb >= 512)) e.memoryMb = 'دست‌کم ۵۱۲ مگابایت.'
  errors.value = e
  const first = Object.keys(e)[0]
  if (first) document.getElementById('uf-' + first)?.focus()
  return !first
}
async function save() {
  if (!check()) return
  const { username, password, isActive, ...common } = f.value
  common.displayName = common.displayName.trim()
  await run('save', async () => {
    let id = u?.id
    if (!u) {
      id = (await api.post('users', { username, password, ...common, workspace: hasWs.value ? { enabled: true, ...ws.value } : null })).id
    } else {
      await api.put(`users/${u.id}`, { ...common, isActive })
      const had = u.workspace
      if ((had || hasWs.value) && (!had || had.enabled !== hasWs.value || had.cpuLimit !== ws.value.cpuLimit || had.memoryMb !== ws.value.memoryMb)) await api.put(`users/${u.id}/workspace`, { enabled: hasWs.value, ...ws.value })
    }
    toast(u ? 'تغییرها ذخیره شد.' : 'کاربر ساخته شد. در اولین ورود باید رمزش را عوض کند.')
    emit('saved', id)
  })
}
</script>
<template>
  <Modal :title="u ? `ویرایش ${u.displayName}` : 'کاربر تازه'" @close="emit('close')">
    <form id="user-form" class="stack" novalidate @submit.prevent="save">
      <div class="form-grid">
        <div class="field"><label for="uf-username">نام کاربری</label><input id="uf-username" v-model.trim="f.username" class="input mono ltr" :disabled="!!u" autocomplete="off" autocapitalize="off" spellcheck="false" :aria-invalid="!!errors.username" /><p v-if="errors.username" class="err">{{ errors.username }}</p><p v-else class="hint">{{ u ? 'نام کاربری عوض نمی‌شود.' : 'بعداً قابل تغییر نیست.' }}</p></div>
        <div class="field"><label for="uf-displayName">نام نمایشی</label><input id="uf-displayName" v-model="f.displayName" class="input" autocomplete="off" :aria-invalid="!!errors.displayName" /><p v-if="errors.displayName" class="err">{{ errors.displayName }}</p></div>
        <div class="field"><label for="uf-role">نقش</label><select id="uf-role" v-model="f.role" class="select"><option v-for="(t, id) in ROLE" :key="id" :value="+id">{{ t }}</option></select><p v-if="f.role === 1" class="hint">مدیر همهٔ بخش‌های این پنل را می‌بیند و تغییر می‌دهد.</p></div>
        <div class="field"><label for="uf-groupId">گروه</label><select id="uf-groupId" v-model="f.groupId" class="select"><option :value="null">بدون گروه</option><option v-for="g in groups" :key="g.id" :value="g.id">{{ g.name }}</option></select></div>
      </div>
      <div v-if="!u" class="field"><label for="uf-password">رمز موقت</label><div class="with-unit"><input id="uf-password" v-model="f.password" class="input mono ltr" autocomplete="off" spellcheck="false" :aria-invalid="!!errors.password" /><button class="btn" type="button" @click="randomPassword">بساز</button></div><p v-if="errors.password" class="err">{{ errors.password }}</p><p v-else class="hint">این را به خودش بدهید؛ در اولین ورود باید آن را عوض کند.</p></div>
      <div class="field"><label for="uf-maxConcurrentRequests">درخواست هم‌زمان</label><NumInput id="uf-maxConcurrentRequests" v-model="f.maxConcurrentRequests" int class="narrow" /><p v-if="errors.maxConcurrentRequests" class="err">{{ errors.maxConcurrentRequests }}</p><p v-else class="hint">چند درخواست این کاربر می‌تواند با هم جلو برود. بقیه در صف می‌مانند.</p></div>
      <fieldset class="stack-sm box"><label class="check"><input v-model="hasWs" type="checkbox" /><span><strong>فضای کاری داشته باشد</strong><span class="hint"><br />محیط شخصی او روی همین سرور. با برداشتن تیک، بسته می‌شود ولی فایل‌ها می‌ماند.</span></span></label>
        <p v-if="u?.workspace && hasWs" class="hint">اندازهٔ تازه از روشن شدن بعدی اعمال می‌شود.</p>
        <div v-if="hasWs" class="form-grid">
          <div class="field"><label for="uf-cpuLimit">سقف پردازنده (هسته)</label><NumInput id="uf-cpuLimit" v-model="ws.cpuLimit" /><p v-if="errors.cpuLimit" class="err">{{ errors.cpuLimit }}</p></div>
          <div class="field"><label for="uf-memoryMb">سقف حافظه (مگابایت)</label><NumInput id="uf-memoryMb" v-model="ws.memoryMb" int /><p v-if="errors.memoryMb" class="err">{{ errors.memoryMb }}</p></div>
        </div>
      </fieldset>
      <label v-if="u" class="check"><input v-model="f.isActive" type="checkbox" /><span><strong>فعال</strong><span class="hint"><br />کاربر غیرفعال نه وارد پنل می‌شود و نه کلیدهایش کار می‌کند. سابقهٔ مصرفش می‌ماند.</span></span></label>
    </form>
    <template #actions><button class="btn primary" type="submit" form="user-form" :disabled="!!busy"><Spinner v-if="busy" />{{ u ? 'ذخیره' : 'ساختن کاربر' }}</button><button class="btn quiet" type="button" @click="emit('close')">انصراف</button></template>
  </Modal>
</template>
<style scoped>.box { border: 1px solid var(--line); border-radius: 10px; padding: 14px; } .narrow { max-width: 120px; }</style>
