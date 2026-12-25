<script setup>
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { api, useLoad } from '../lib/api'
import { session } from '../lib/session'
import { memory, rangeQuery } from '../lib/format'
import { toast, useAction } from '../lib/ui'
import Icon from '../components/Icon.vue'
import Spinner from '../components/Spinner.vue'
import StateTag from '../components/StateTag.vue'
import LoadState from '../components/LoadState.vue'
import LimitState from '../components/LimitState.vue'
import Measured from '../components/Measured.vue'
import RangePicker, { makeRange } from '../components/RangePicker.vue'
import DailyChart from '../components/DailyChart.vue'
import UsageTable from '../components/UsageTable.vue'
import { ratioOf } from '../lib/limits'

const has = session.me.hasWorkspace
const ws = useLoad(() => api.get('workspace'))
const limits = useLoad(() => api.get('my/limits'))
const range = ref(makeRange('month'))
const usage = useLoad(() => api.get('my/usage', rangeQuery(range.value.from, range.value.to)))
const { busy, run } = useAction()
const opening = ref(false)
const problem = ref(null)
const link = ref('')

if (has) ws.reload()
limits.reload()
usage.reload()
watch(range, usage.reload)

// Coming back from the workspace tab is when these numbers have changed.
const back = () => { if (document.visibilityState === 'visible') { if (has) ws.reload(); limits.reload() } }
onMounted(() => document.addEventListener('visibilitychange', back))
onBeforeUnmount(() => document.removeEventListener('visibilitychange', back))

const running = computed(() => ws.data?.state === 'running')
const sortedLimits = computed(() => [...(limits.data ?? [])].sort((a, b) => (b.amount > 0) - (a.amount > 0) || ratioOf(b) - ratioOf(a)))
const models = computed(() => (usage.data?.byModel ?? []).map((r) => ({ key: `${r.provider}|${r.model}|${r.mode ?? ''}`, title: r.model, code: true, provider: r.provider, mode: r.mode, row: r })))

async function open() {
  if (opening.value) return
  problem.value = null
  link.value = ''
  opening.value = true
  // The tab must be opened inside the click, before the answer arrives, or the browser blocks it.
  const tab = window.open('', '_blank')
  try {
    if (tab) {
      tab.opener = null
      tab.document.title = 'AgentHub'
      tab.document.body.textContent = 'فضای کاری در حال باز شدن است…'
      tab.document.body.style.cssText = 'font:16px Tahoma,sans-serif;direction:rtl;text-align:center;padding:20vh 16px;color-scheme:light dark'
    }
    // Start first: a full server is then explained here, and the one-minute entry ticket is not spent on waiting.
    if (!running.value) await api.post('workspace/start', undefined, { timeout: 120000 })
    const { url } = await api.post('workspace/open')
    if (!/^https?:\/\//i.test(url)) throw new Error('نشانی فضای کاری درست نیست. به مدیر خبر دهید.')
    if (tab && !tab.closed) tab.location.replace(url)
    else link.value = url
    ws.reload()
  } catch (e) {
    tab?.close()
    problem.value = e
    ws.reload()
  } finally {
    opening.value = false
  }
}
async function stop() {
  if (await run('stop', () => api.post('workspace/stop'), 'فضای کاری خاموش شد. فایل‌ها سر جایشان هستند.')) ws.reload()
}
async function start() {
  if (await run('start', () => api.post('workspace/start', undefined, { timeout: 120000 }))) { await ws.reload(); if (running.value) toast('فضای کاری روشن است.') }
}
</script>
<template>
  <div class="stack">
    <section class="panel hero">
      <div class="lead">
        <h1>سلام {{ session.me.displayName || session.me.username }}</h1>
        <template v-if="!has"><p>برای شما هنوز فضای کاری ساخته نشده است. اگر لازم دارید، به مدیر بگویید آن را فعال کند.</p></template>
        <template v-else>
          <p>Claude Code، Codex و Antigravity در فضای شخصی خودتان آماده‌اند. فایل‌ها و گفت‌وگوهای شما از بقیه جداست و با خاموش شدن از بین نمی‌رود.</p>
          <p v-if="ws.data && !ws.data.enabled" class="note warn"><Icon name="lock" />مدیر فضای کاری شما را موقتاً بسته است.</p>
        </template>
      </div>
      <div v-if="has" class="go">
        <button class="btn primary open" type="button" :disabled="opening || (ws.data && !ws.data.enabled)" @click="open">
          <Spinner v-if="opening" /><Icon v-else name="open" :size="21" />{{ opening ? (running ? 'در حال باز کردن' : 'در حال روشن کردن') : 'باز کردن فضای کاری' }}
        </button>
        <p v-if="opening && !running" class="hint" role="status">بار اول ممکن است تا یک دقیقه طول بکشد. صفحه را نبندید.</p>
        <div v-if="ws.data" class="row state">
          <StateTag :state="ws.data.state" />
          <button v-if="running" class="btn quiet sm" type="button" :disabled="busy" @click="stop"><Icon name="stop" :size="14" />خاموش کن</button>
          <button v-else-if="ws.data.enabled && !opening" class="btn quiet sm" type="button" :disabled="busy" @click="start"><Spinner v-if="busy === 'start'" />فقط روشن کن</button>
        </div>
        <p v-if="ws.data?.enabled && (running || ws.data.diskUsedMb != null)" class="row state small muted">
          <template v-if="running"><span>پردازنده <Measured percent :v="ws.data.cpuPercent" /></span><span>حافظه <Measured :v="ws.data.memoryUsedMb" /><template v-if="ws.data.memoryUsedMb != null"> از <span class="num">{{ memory(ws.data.memoryMb) }}</span></template></span></template>
          <span>دیسک <Measured :v="ws.data.diskUsedMb" /></span>
        </p>
        <p v-if="!ws.data && ws.error" class="small err" role="alert">وضعیت خوانده نشد: {{ ws.error.message }}</p>
      </div>
      <div v-if="problem" class="note full" :class="['host_full', 'too_many_running'].includes(problem.code) ? 'warn' : 'bad'" role="alert">
        <Icon name="warn" />
        <span v-if="problem.code === 'host_full'">ظرفیت سرور الان پر است و جا برای روشن کردن فضای شما نیست. چند دقیقه دیگر دوباره امتحان کنید؛ اگر عجله دارید به مدیر خبر دهید.</span>
        <span v-else>{{ problem.message }}</span>
      </div>
      <p v-if="link" class="note warn full" role="alert"><Icon name="open" /><span>مرورگر جلوی باز شدن پنجره را گرفت. <a :href="link" target="_blank" rel="noopener" @click="link = ''">فضای کاری را از اینجا باز کنید</a>. این لینک یک دقیقه اعتبار دارد.</span></p>
    </section>

    <section class="panel">
      <div class="panel-head"><h2>سقف‌های من</h2></div>
      <LoadState :load="limits" :rows="3" :empty="!limits.data?.length" empty-text="برای شما سقفی گذاشته نشده است.">
        <div class="limits"><LimitState v-for="s in sortedLimits" :key="s.ruleId" :s="s" /></div>
      </LoadState>
    </section>

    <section class="panel">
      <div class="panel-head"><h2>مصرف من</h2><RangePicker v-model="range" /></div>
      <LoadState :load="usage" :empty="!usage.data?.totals?.requests" empty-text="در این بازه درخواستی ثبت نشده است. بعد از اولین کارتان در فضای کاری، مصرف اینجا دیده می‌شود.">
        <div :class="{ stale: usage.loading }">
          <div class="panel-body"><DailyChart :rows="usage.data.daily" :from="range.from" :to="range.to" start="tokens" /></div>
          <UsageTable :groups="models" :totals="usage.data.totals" head="مدل" caption="مصرف من به تفکیک مدل" />
        </div>
      </LoadState>
    </section>
  </div>
</template>
<style scoped>
.hero { display: grid; gap: 18px 40px; padding: clamp(16px, 3vw, 30px); grid-template-columns: minmax(0, 1fr); align-items: center; }
.lead { display: grid; gap: 8px; }
.lead p { max-width: 62ch; color: var(--ink-2); }
.go { display: grid; gap: 10px; }
.open { min-height: 60px; font-size: 17.5px; font-weight: 700; padding-inline: 30px; border-radius: 12px; }
.state { justify-content: center; }
@media (min-width: 900px) { .hero { grid-template-columns: minmax(0, 1fr) minmax(320px, auto); } .full { grid-column: 1 / -1; } }
.limits { display: grid; gap: 22px 40px; padding: 18px; grid-template-columns: repeat(auto-fill, minmax(min(100%, 380px), 1fr)); }
</style>
