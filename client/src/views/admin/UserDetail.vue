<script setup>
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api, useLoad } from '../../lib/api'
import { session } from '../../lib/session'
import { dateTime, faNum, memory, rangeQuery, relative } from '../../lib/format'
import { DEVICE_KIND, ROLE, isUp } from '../../lib/labels'
import { ratioOf } from '../../lib/limits'
import { confirmAsk, useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import Modal from '../../components/Modal.vue'
import Spinner from '../../components/Spinner.vue'
import LoadState from '../../components/LoadState.vue'
import LimitState from '../../components/LimitState.vue'
import Measured from '../../components/Measured.vue'
import StateTag from '../../components/StateTag.vue'
import RangePicker, { makeRange } from '../../components/RangePicker.vue'
import DailyChart from '../../components/DailyChart.vue'
import UsageTable from '../../components/UsageTable.vue'
import UserForm from './UserForm.vue'

const router = useRouter()
const id = +useRoute().params.id
const load = useLoad(async () => {
  const [user, groups, devices] = await Promise.all([api.get(`users/${id}`), api.get('groups'), api.get('devices', { userId: id })])
  return { user, groups, devices }
})
const states = useLoad(() => api.get('limits/states', { userId: id }))
const range = ref(makeRange('month'))
const usage = useLoad(() => api.get('usage', { userId: id, ...rangeQuery(range.value.from, range.value.to) }))
load.reload(); states.reload(); usage.reload()
watch(range, usage.reload)

const u = computed(() => load.data?.user)
const self = computed(() => id === session.me.id)
const group = computed(() => load.data?.groups.find((g) => g.id === u.value.groupId)?.name)
const sorted = computed(() => [...(states.data ?? [])].sort((a, b) => (b.amount > 0) - (a.amount > 0) || ratioOf(b) - ratioOf(a)))
const models = computed(() => (usage.data?.byModel ?? []).map((r) => ({ key: `${r.provider}|${r.model}|${r.mode ?? ''}`, title: r.model, code: true, provider: r.provider, mode: r.mode, row: r })))
const editing = ref(false)
const pw = ref(null)
const { busy, run } = useAction()

async function power(on) {
  if (!on && !(await confirmAsk({ title: 'خاموش کردن فضای کاری', text: 'کاری که همین حالا در حال اجراست قطع می‌شود. فایل‌ها سر جایشان می‌مانند.', action: 'خاموش کن' }))) return
  if (await run('power', () => api.post(`users/${id}/workspace/${on ? 'start' : 'stop'}`, undefined, { timeout: 120000 }), on ? 'فضای کاری روشن شد.' : 'فضای کاری خاموش شد.')) load.reload()
}
async function setActive(on) {
  const { displayName, role, groupId, maxConcurrentRequests } = u.value
  if (!on && !(await confirmAsk({ title: `غیرفعال کردن ${displayName}`, text: 'ورود، فضای کاری و همهٔ کلیدهای این کاربر از کار می‌افتد. هر وقت خواستید می‌توانید دوباره فعالش کنید.', action: 'غیرفعال کن' }))) return
  if (await run('active', () => api.put(`users/${id}`, { displayName, role, groupId, maxConcurrentRequests, isActive: on }), on ? 'کاربر فعال شد.' : 'کاربر غیرفعال شد.')) load.reload()
}
async function setPassword() {
  if (pw.value.length < 10) return
  if (await run('pw', () => api.post(`users/${id}/password`, { password: pw.value }), 'رمز موقت ثبت شد. در ورود بعدی باید آن را عوض کند.')) pw.value = null
}
async function remove() {
  const { username, displayName } = u.value
  const ok = await confirmAsk({ title: `حذف ${displayName}`, text: 'حساب، کلیدها، سقف‌های اختصاصی و کانتینر این کاربر حذف می‌شود و برگشت ندارد. فایل‌هایش روی دیسک سرور و سابقهٔ مصرفش در گزارش‌ها می‌ماند.', action: 'حذف کاربر', typed: username })
  if (ok && (await run('del', () => api.del(`users/${id}?confirm=${encodeURIComponent(username)}`), 'کاربر حذف شد.'))) router.replace('/admin/users')
}
const saved = () => { editing.value = false; load.reload(); states.reload() }
</script>
<template>
  <div class="stack">
    <p class="small"><RouterLink to="/admin/users" class="row back"><Icon name="end" :size="15" />کاربران</RouterLink></p>
    <LoadState :load="load" :rows="4">
      <div class="page-head">
        <div><h1>{{ u.displayName }}</h1><div class="row"><bdi class="mono muted">{{ u.username }}</bdi><span class="tag" :class="{ accent: u.role === 1 }">{{ ROLE[u.role] }}</span><span v-if="group" class="tag">{{ group }}</span><span v-if="!u.isActive" class="tag bad">غیرفعال</span></div></div>
        <div class="row"><button class="btn" type="button" @click="editing = true"><Icon name="edit" :size="16" />ویرایش</button><button class="btn" type="button" @click="pw = ''"><Icon name="key" :size="16" />رمز موقت تازه</button><button v-if="!self" class="btn" type="button" :disabled="!!busy" @click="setActive(!u.isActive)">{{ u.isActive ? 'غیرفعال کن' : 'فعال کن' }}</button></div>
      </div>
      <div class="cols two">
        <section class="panel"><div class="panel-head"><h2>فضای کاری</h2><StateTag v-if="u.workspace?.enabled" :state="u.workspace.state" /></div>
          <div class="panel-body stack-sm">
            <p v-if="!u.workspace" class="muted">این کاربر فضای کاری ندارد. از «ویرایش» می‌توانید برایش بسازید.</p>
            <template v-else>
              <dl class="kv"><dt>سقف پردازنده</dt><dd>{{ faNum(u.workspace.cpuLimit) }} هسته</dd><dt>سقف حافظه</dt><dd><span class="num">{{ memory(u.workspace.memoryMb) }}</span></dd>
                <template v-if="u.workspace.state === 'running'"><dt>مصرف پردازنده</dt><dd><Measured percent :v="u.workspace.cpuPercent" /><span v-if="u.workspace.cpuPercent != null" class="muted"> از سقفش</span></dd><dt>مصرف حافظه</dt><dd><Measured :v="u.workspace.memoryUsedMb" /></dd></template>
                <dt>فضای دیسک</dt><dd><Measured :v="u.workspace.diskUsedMb" /></dd></dl>
              <p v-if="!u.workspace.enabled" class="note"><Icon name="lock" />فضای کاری بسته است؛ فایل‌ها سر جایشان هستند.</p>
              <div v-else><button v-if="isUp(u.workspace.state)" class="btn" type="button" :disabled="!!busy" @click="power(false)"><Spinner v-if="busy === 'power'" /><Icon v-else name="stop" :size="15" />خاموش کن</button><button v-else class="btn" type="button" :disabled="!!busy || !u.isActive" @click="power(true)"><Spinner v-if="busy === 'power'" /><Icon v-else name="play" :size="15" />روشن کن</button></div>
            </template>
          </div></section>
        <section class="panel"><div class="panel-head"><h2>حساب و دستگاه‌ها</h2><RouterLink class="small" :to="{ path: '/admin/devices', query: { userId: id } }">مدیریت کلیدها</RouterLink></div>
          <div class="panel-body stack-sm"><dl class="kv"><dt>ساخته شده</dt><dd>{{ dateTime(u.createdUtc) }}</dd><dt>آخرین ورود</dt><dd>{{ relative(u.lastLoginUtc) }}</dd><dt>درخواست هم‌زمان</dt><dd>حداکثر {{ faNum(u.maxConcurrentRequests) }}</dd></dl>
            <ul class="devs"><li v-for="d in load.data.devices" :key="d.id" class="row between"><span>{{ d.kind === 1 ? DEVICE_KIND[1] : d.name }} <span v-if="!d.isActive" class="tag">غیرفعال</span></span><span class="muted small">آخرین استفاده {{ relative(d.lastSeenUtc) }}</span></li></ul></div></section>
      </div>
    </LoadState>

    <section v-if="load.data" class="panel"><div class="panel-head"><h2>سقف‌ها</h2><RouterLink class="btn sm" :to="{ path: '/admin/limits', query: { new: 'user', id } }"><Icon name="plus" :size="15" />سقف برای این کاربر</RouterLink></div>
      <LoadState :load="states" :rows="3" :empty="!states.data?.length" empty-text="هیچ سقفی روی این کاربر نیست؛ هر چقدر بخواهد می‌تواند مصرف کند."><div class="limits"><LimitState v-for="s in sorted" :key="s.ruleId" :s="s" /></div></LoadState></section>

    <section v-if="load.data" class="panel"><div class="panel-head"><h2>مصرف</h2><RangePicker v-model="range" /></div>
      <LoadState :load="usage" :empty="!usage.data?.totals?.requests" empty-text="در این بازه درخواستی ثبت نشده است.">
        <div :class="{ stale: usage.loading }"><div class="panel-body"><DailyChart :rows="usage.data.daily" :from="range.from" :to="range.to" /></div><UsageTable :groups="models" :totals="usage.data.totals" head="مدل" caption="مصرف به تفکیک مدل" /></div>
      </LoadState></section>

    <section v-if="load.data && !self" class="panel panel-body row between"><div class="grow"><h2>حذف کاربر</h2><p class="muted small">اگر فقط می‌خواهید دسترسی‌اش قطع شود، غیرفعال کردن کافی است.</p></div><button class="btn danger" type="button" :disabled="!!busy" @click="remove"><Icon name="trash" :size="16" />حذف کاربر</button></section>

    <UserForm v-if="editing" :user="u" :groups="load.data.groups" @close="editing = false" @saved="saved" />
    <Modal v-if="pw !== null" title="رمز موقت تازه" @close="pw = null">
      <form id="pw-form" class="field" @submit.prevent="setPassword"><label for="new-pw">رمز موقت برای {{ u.displayName }}</label><input id="new-pw" v-model="pw" class="input mono ltr" autocomplete="off" spellcheck="false" /><p class="hint">دست‌کم ۱۰ نویسه. نشست‌های باز این کاربر بسته می‌شود و در ورود بعدی باید رمز را عوض کند.</p></form>
      <template #actions><button class="btn primary" type="submit" form="pw-form" :disabled="pw.length < 10 || !!busy">ثبت رمز</button><button class="btn quiet" type="button" @click="pw = null">انصراف</button></template>
    </Modal>
  </div>
</template>
<style scoped>
.back { display: inline-flex; gap: 4px; text-decoration: none; } .page-head .row { margin-top: 2px; }
.limits { display: grid; gap: 22px 40px; padding: 18px; grid-template-columns: repeat(auto-fill, minmax(min(100%, 380px), 1fr)); }
.devs { border-top: 1px solid var(--line); padding-top: 8px; display: grid; gap: 4px; }
</style>
