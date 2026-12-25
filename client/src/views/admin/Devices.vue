<script setup>
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api, useLoad } from '../../lib/api'
import { dateTimeFull, relative } from '../../lib/format'
import { DEVICE_KIND } from '../../lib/labels'
import { confirmAsk, useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import LoadState from '../../components/LoadState.vue'
import Modal from '../../components/Modal.vue'
import CopyBlock from '../../components/CopyBlock.vue'
import SetupGuide from '../../components/SetupGuide.vue'
const route = useRoute()
const router = useRouter()
const user = ref(route.query.userId ?? '')
const load = useLoad(async () => {
  const [devices, users] = await Promise.all([api.get('devices'), api.get('users')])
  return { devices, users }
})
load.reload()
const pick = () => router.replace({ query: user.value ? { userId: user.value } : {} })
const list = computed(() => (load.data?.devices ?? []).filter((d) => !user.value || d.userId === +user.value).sort((a, b) => a.userId - b.userId || a.kind - b.kind || a.id - b.id))
const nameOf = (id) => load.data.users.find((u) => u.id === id)?.displayName
const form = ref(null)
const fresh = ref(null) // { device, key }: lives only while the dialog is open
const guide = ref(null)
const saved = ref(false)
const { busy, run } = useAction()
const start = () => { form.value = { userId: user.value ? +user.value : null, name: '', allowApiPool: true, allowOwnSubscription: false } }
const edit = (d) => { form.value = { id: d.id, kind: d.kind, userId: d.userId, name: d.name, allowApiPool: d.allowApiPool, allowOwnSubscription: d.allowOwnSubscription, isActive: d.isActive } }
const errors = ref({})
watch(form, () => { errors.value = {} }, { deep: true })
function check() {
  const e = {}
  const v = form.value
  if (!v.userId) e.user = 'صاحب سیستم را انتخاب کنید.'
  if (!v.name.trim()) e.name = 'یک نام بگذارید تا بعداً بشناسیدش.'
  if (!v.allowApiPool && !v.allowOwnSubscription) e.mode = 'دست‌کم یکی از دو روش را انتخاب کنید.'
  errors.value = e
  const first = Object.keys(e)[0]
  if (first) document.getElementById('d-' + first)?.focus()
  return !first
}
async function save() {
  if (!check()) return
  const { id, userId, allowApiPool, allowOwnSubscription, isActive } = form.value
  const name = form.value.name.trim()
  await run('save', async () => {
    if (id) await api.put(`devices/${id}`, { name, allowApiPool, allowOwnSubscription, isActive })
    else { fresh.value = await api.post('devices', { userId, name, allowApiPool, allowOwnSubscription }); saved.value = false }
    form.value = null
  }, id ? 'ذخیره شد.' : '')
  load.reload()
}
async function rotate(d) {
  if (!(await confirmAsk({ title: 'ساختن کلید تازه', text: `کلید فعلی ${d.kind === 1 ? 'فضای کاری' : `«${d.name}»`} همین حالا از کار می‌افتد.${d.kind === 2 ? ' باید کلید تازه را روی آن سیستم بگذارید.' : ' کلید تازه را هاب خودش داخل فضای کاری می‌گذارد.'}`, action: 'کلید تازه بساز' }))) return
  // The hub puts a workspace key in place itself, so there is nothing for the admin to copy.
  if (d.kind === 1) await run('rot', () => api.post(`devices/${d.id}/rotate`), 'کلید تازه ساخته شد؛ هاب خودش آن را به فضای کاری می‌دهد.')
  else await run('rot', async () => { fresh.value = await api.post(`devices/${d.id}/rotate`); saved.value = false })
  load.reload()
}
async function remove(d) {
  if (await confirmAsk({ title: `حذف ${d.name}`, text: 'کلید این سیستم از کار می‌افتد و برگشت ندارد. سابقهٔ مصرفش می‌ماند.', action: 'حذف کن' }) && (await run('del', () => api.del(`devices/${d.id}`), 'حذف شد.'))) load.reload()
}
</script>
<template>
  <div class="stack">
    <div class="page-head"><div><h1>دستگاه‌ها و کلیدها</h1><p>هر جایی که Claude Code، Codex یا Antigravity اجرا می‌شود یک کلید جدا دارد تا مصرفش جدا شمرده شود و سقف بگیرد. کلید فضای کاری را هاب خودش می‌سازد؛ برای سیستم‌های خودتان اینجا کلید بسازید.</p></div><button class="btn primary" type="button" :disabled="!load.data" @click="start"><Icon name="plus" :size="17" />اضافه کردن سیستم</button></div>
    <section class="panel">
      <div class="panel-head"><label class="row filter"><span class="small muted">کاربر</span><select v-model="user" class="select" @change="pick"><option value="">همه</option><option v-for="u in load.data?.users" :key="u.id" :value="String(u.id)">{{ u.displayName }}</option></select></label></div>
      <LoadState :load="load" :empty="!list.length" empty-text="اینجا هنوز دستگاهی نیست. با «اضافه کردن سیستم» برای کامپیوتر خودتان کلید بسازید.">
        <div class="table-box" tabindex="0" role="region" aria-label="فهرست دستگاه‌ها"><table>
          <thead><tr><th>دستگاه</th><th>کاربر</th><th>کلید</th><th>روش‌های باز</th><th>آخرین استفاده</th><th><span class="sr">کارها</span></th></tr></thead>
          <tbody><tr v-for="d in list" :key="d.id">
            <th scope="row"><b>{{ d.kind === 1 ? DEVICE_KIND[1] : d.name }}</b><div class="row tight"><span v-if="d.kind === 2" class="muted small">{{ DEVICE_KIND[2] }}</span><span v-if="!d.isActive" class="tag bad">غیرفعال</span></div></th>
            <td>{{ nameOf(d.userId) }}<br /><bdi class="mono muted">{{ d.username }}</bdi></td>
            <td><span class="mono">{{ d.keyPrefix }}…</span></td>
            <td><span class="row tight nowrap"><span v-if="d.allowApiPool" class="tag">API سازمان</span><span v-if="d.allowOwnSubscription" class="tag accent">اشتراک شخصی</span></span></td>
            <td class="nowrap" :title="dateTimeFull(d.lastSeenUtc)">{{ relative(d.lastSeenUtc) }}</td>
            <td><div class="row acts"><button v-if="d.kind === 2" class="btn quiet sm" type="button" @click="guide = d"><Icon name="book" :size="15" />راهنمای اتصال</button><button class="btn quiet sm" type="button" :disabled="!!busy" @click="rotate(d)"><Icon name="key" :size="15" />کلید تازه</button><button class="btn quiet sm icon" type="button" title="ویرایش" :aria-label="`ویرایش ${d.name}`" @click="edit(d)"><Icon name="edit" :size="15" /></button><button v-if="d.kind === 2" class="btn quiet sm icon danger" type="button" title="حذف" :aria-label="`حذف ${d.name}`" :disabled="!!busy" @click="remove(d)"><Icon name="trash" :size="15" /></button></div></td>
          </tr></tbody></table></div>
      </LoadState>
    </section>

    <Modal v-if="form" :title="form.id ? 'ویرایش دستگاه' : 'اضافه کردن سیستم'" @close="form = null">
      <form id="d-form" class="stack" novalidate @submit.prevent="save">
        <div class="form-grid">
          <div v-if="!form.id" class="field"><label for="d-user">مال چه کسی است</label><select id="d-user" v-model="form.userId" class="select" :aria-invalid="!!errors.user"><option :value="null" disabled>انتخاب کنید</option><option v-for="u in load.data.users.filter((x) => x.isActive)" :key="u.id" :value="u.id">{{ u.displayName }}</option></select><p v-if="errors.user" class="err">{{ errors.user }}</p></div>
          <div class="field"><label for="d-name">نام سیستم</label><input id="d-name" v-model="form.name" class="input" autocomplete="off" placeholder="مثلاً لپ‌تاپ خانه" :aria-invalid="!!errors.name" /><p v-if="errors.name" class="err">{{ errors.name }}</p></div>
        </div>
        <fieldset class="stack-sm"><legend>با چه روشی کار کند</legend>
          <label class="check"><input id="d-mode" v-model="form.allowApiPool" type="checkbox" /><span><strong>API سازمان</strong><span class="hint"><br />با کلیدهای API که در «اتصال‌های API» گذاشته‌اید. هزینه پای سازمان است.</span></span></label>
          <label class="check"><input v-model="form.allowOwnSubscription" type="checkbox" /><span><strong>اشتراک خود شخص</strong><span class="hint"><br />صاحب حساب روی همان سیستم وارد حساب Claude یا ChatGPT خودش می‌شود؛ هاب ورود را ذخیره نمی‌کند و فقط مصرف را می‌شمارد و محدود می‌کند.</span></span></label>
          <p v-if="form.allowOwnSubscription" class="note"><Icon name="info" /><span>فقط خود صاحب حساب وارد شود. مشترک کردن یک حساب بین چند نفر خلاف شرایط سرویس‌دهنده است.</span></p>
          <p v-if="errors.mode" class="err">{{ errors.mode }}</p>
        </fieldset>
        <label v-if="form.id" class="check"><input v-model="form.isActive" type="checkbox" /><span><strong>کلید فعال باشد</strong></span></label>
      </form>
      <template #actions><button class="btn primary" type="submit" form="d-form" :disabled="!!busy">{{ form.id ? 'ذخیره' : 'ساختن کلید' }}</button><button class="btn quiet" type="button" @click="form = null">انصراف</button></template>
    </Modal>

    <Modal v-if="fresh" wide locked :title="`کلید ${fresh.device.name}`">
      <div class="stack">
        <div class="stack-sm"><p class="note warn"><Icon name="key" /><span>این کلید فقط همین یک بار نشان داده می‌شود. الان کپی‌اش کنید؛ اگر گم شد باید کلید تازه بسازید.</span></p><CopyBlock wrap :code="fresh.key" file="AgentHub key" label="کپی کلید" /></div>
        <h3>روی آن سیستم این‌طور تنظیمش کنید</h3><SetupGuide :device="fresh.device" :secret="fresh.key" />
      </div>
      <template #actions><label class="check grow"><input v-model="saved" type="checkbox" /><span>کلید را جای امنی گذاشته‌ام</span></label><button class="btn primary" type="button" :disabled="!saved" @click="fresh = null">بستن</button></template>
    </Modal>
    <Modal v-if="guide" wide :title="`راهنمای اتصال ${guide.name}`" @close="guide = null"><SetupGuide :device="guide" /></Modal>
  </div>
</template>
<style scoped>
table { min-width: 720px; } .tight { gap: 5px; } .filter .select { width: 200px; } .acts { gap: 0; justify-content: flex-end; }
</style>
