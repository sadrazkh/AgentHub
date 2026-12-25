<script setup>
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { api, statesByUser, useLoad } from '../../lib/api'
import { addDays, exact, faNum, faPercent, memory, monthStart, rangeQuery, relative, ymdOf } from '../../lib/format'
import { isUp } from '../../lib/labels'
import { nearLimit, ratioOf } from '../../lib/limits'
import { confirmAsk, useAction } from '../../lib/ui'
import { EMPTY_REPORT, joinReports } from '../../lib/usage'
import Icon from '../../components/Icon.vue'
import LoadState from '../../components/LoadState.vue'
import Meter from '../../components/Meter.vue'
import LimitState from '../../components/LimitState.vue'
import Measured from '../../components/Measured.vue'
import DailyChart from '../../components/DailyChart.vue'
import StateTag from '../../components/StateTag.vue'
import TokenBar from '../../components/TokenBar.vue'
import TokenLegend from '../../components/TokenLegend.vue'
import TokenNum from '../../components/TokenNum.vue'
import Usd from '../../components/Usd.vue'

const today = ref(ymdOf())
const from = computed(() => monthStart(today.value))
const host = useLoad(() => api.get('host'))
const users = useLoad(() => api.get('users'))
const day = useLoad(() => api.get('usage', rangeQuery(today.value, today.value)))
// Days that are over do not change. They are read once, and the month is that plus today,
// because adding up a month of a busy hub on every poll would cost the server far more than everything else here.
const past = useLoad(async () => (from.value < today.value ? api.get('usage', rangeQuery(from.value, addDays(today.value, -1))) : EMPTY_REPORT))
const month = computed(() => ({
  data: past.data && day.data && joinReports(past.data, day.data),
  error: past.error ?? day.error,
  reload: () => { past.reload(); day.reload() },
}))
const conns = useLoad(() => api.get('connections'))
const settings = useLoad(() => api.get('settings'))
const near = useLoad(async () => {
  const list = await statesByUser((users.data ?? []).filter((u) => u.isActive))
  return list.flatMap(({ user, states }) => states.filter((s) => nearLimit(s)).map((s) => ({ user, s }))).sort((a, b) => ratioOf(b.s) - ratioOf(a.s))
})

// Every 15 s: the live numbers. Every minute: the ones that move slowly.
let timer, tick = 0, waiting = 0, pastAt = 0
async function refresh(all) {
  waiting++
  try { await load(all) } finally { waiting-- }
}
async function load(all) {
  const newDay = today.value !== ymdOf()
  today.value = ymdOf()
  const jobs = [host.reload(), users.reload(), day.reload()]
  if (all) jobs.push(conns.reload())
  // Once an hour as well, for a request that began before midnight and ended after it.
  if (newDay || past.error || Date.now() - pastAt > 36e5) { pastAt = Date.now(); jobs.push(past.reload()) }
  await Promise.all(jobs)
  if (all && users.data) await near.reload()
  if (!users.data && users.error) near.error = users.error
}
function poll() {
  // A server that is slow to answer does not get the next round on top.
  if (document.visibilityState !== 'visible' || waiting) return
  refresh(++tick % 4 === 0)
}
const wake = () => { if (document.visibilityState === 'visible') refresh(true) }
onMounted(() => {
  refresh(true)
  settings.reload()
  timer = setInterval(poll, 15000)
  document.addEventListener('visibilitychange', wake)
})
onBeforeUnmount(() => { clearInterval(timer); document.removeEventListener('visibilitychange', wake) })

const running = computed(() => (users.data ?? []).filter((u) => isUp(u.workspace?.state)))
const unmeasured = (w) => w.cpuPercent == null && w.memoryUsedMb == null && w.diskUsedMb == null
const todayOf = (id) => day.data?.byUser.find((r) => r.userId === id)
const badConns = computed(() => {
  const now = Date.now()
  return (conns.data ?? []).filter((c) => c.enabled && ((c.cooldownUntilUtc && new Date(c.cooldownUntilUtc) > now) || (c.lastErrorUtc && now - new Date(c.lastErrorUtc) < 864e5)))
})
const cooling = (c) => c.cooldownUntilUtc && new Date(c.cooldownUntilUtc) > Date.now()
const memUsed = computed(() => host.data.memoryTotalMb - host.data.memoryAvailableMb)
const diskUsed = computed(() => host.data.diskTotalGb - host.data.diskFreeGb)
// The hub says "unknown" when the workspace runner does not answer; that must not read as "nobody".
const blind = computed(() => (users.data ?? []).some((u) => u.workspace?.state === 'unknown'))
const runningCount = computed(() => (Array.isArray(host.data?.running) ? host.data.running.length : host.data?.running ?? running.value.length))
const periods = computed(() => [{ t: 'امروز', load: day, preset: 'today' }, { t: 'این ماه', load: month.value, preset: 'month' }])

const { busy, run } = useAction()
async function stop(u) {
  if (!(await confirmAsk({ title: `خاموش کردن فضای ${u.displayName}`, text: 'کاری که همین حالا در حال اجراست قطع می‌شود. فایل‌ها سر جایشان می‌مانند.', action: 'خاموش کن' }))) return
  if (await run('stop' + u.id, () => api.post(`users/${u.id}/workspace/stop`), 'فضای کاری خاموش شد.')) refresh(false)
}
</script>
<template>
  <div class="stack">
    <div class="page-head"><h1>نمای کلی</h1><span class="muted small">هر ۱۵ ثانیه تازه می‌شود</span></div>

    <section class="panel" aria-label="مصرف امروز و این ماه">
      <div class="ledger">
        <article v-for="p in periods" :key="p.preset">
          <h2><RouterLink :to="{ path: '/admin/usage', query: { range: p.preset } }">{{ p.t }}</RouterLink></h2>
          <LoadState :load="p.load" :rows="2">
            <div class="figures">
              <div><span class="muted small">هزینهٔ API</span><strong class="big"><Usd :v="p.load.data.totals.costUsd" /></strong></div>
              <div><span class="muted small">توکن</span><strong class="big"><TokenNum :n="p.load.data.totals.totalTokens" /></strong></div>
              <div><span class="muted small">درخواست</span><strong class="big"><span class="num">{{ exact(p.load.data.totals.requests) }}</span></strong></div>
              <div class="est"><span class="muted small">معادل اشتراک</span><strong><Usd :v="p.load.data.totals.subscriptionEquivalentUsd" /></strong><small class="muted">برآورد، پرداخت نشده</small></div>
            </div>
            <TokenBar tall :row="p.load.data.totals" /><TokenLegend :row="p.load.data.totals" />
            <p v-if="p.load.data.totals.unpricedRequests" class="small warnline"><Icon name="warn" :size="15" />{{ faNum(p.load.data.totals.unpricedRequests) }} درخواست قیمت ندارد و در هزینه نیامده. <RouterLink to="/admin/prices">ثبت قیمت</RouterLink></p>
          </LoadState>
        </article>
      </div>
    </section>

    <div class="cols wide-side">
      <section class="panel">
        <div class="panel-head"><h2>روزهای این ماه</h2></div>
        <LoadState :load="month" :rows="6"><div class="panel-body"><DailyChart :rows="month.data.daily" :from="from" :to="today" /></div></LoadState>
      </section>
      <section class="panel">
        <div class="panel-head"><h2>سرور</h2></div>
        <LoadState :load="host" :rows="5">
          <div class="panel-body host">
            <div><div class="row between small"><span>پردازنده</span><span>{{ faPercent(host.data.cpuPercent / 100) }} از {{ faNum(host.data.cpuCount) }} هسته</span></div><Meter label="پردازنده" :value="host.data.cpuPercent" :max="100" /></div>
            <div><div class="row between small"><span>حافظه</span><span><span class="num">{{ memory(memUsed) }}</span> از <span class="num">{{ memory(host.data.memoryTotalMb) }}</span></span></div><Meter label="حافظه" :value="memUsed" :max="host.data.memoryTotalMb" /></div>
            <div><div class="row between small"><span>دیسک</span><span><span class="num">{{ Math.round(diskUsed) }} GB</span> از <span class="num">{{ Math.round(host.data.diskTotalGb) }} GB</span></span></div><Meter label="دیسک" :value="diskUsed" :max="host.data.diskTotalGb" /></div>
            <dl class="kv live">
              <dt>درخواست در حال اجرا</dt><dd><b>{{ faNum(host.data.inFlight) }}</b><span v-if="settings.data?.globalMaxConcurrentRequests" class="muted"> از {{ faNum(settings.data.globalMaxConcurrentRequests) }}</span></dd>
              <dt>در صف</dt><dd><b>{{ faNum(host.data.queueLength) }}</b> <span v-if="host.data.queueLength" class="tag warn">منتظر نوبت</span></dd>
              <dt>فضای کاری روشن</dt><dd><b>{{ faNum(runningCount) }}</b></dd>
            </dl>
          </div>
        </LoadState>
      </section>
    </div>

    <div class="cols two">
      <section class="panel">
        <div class="panel-head"><h2>چه کسی روشن است</h2><RouterLink to="/admin/users" class="small">همهٔ کاربران</RouterLink></div>
        <LoadState :load="users" :empty="!running.length" :empty-text="blind ? 'وضعیت فضاهای کاری معلوم نیست؛ سرویس اجرا پاسخ نمی‌دهد.' : 'الان فضای کاری کسی روشن نیست.'">
          <ul class="lines">
            <li v-for="u in running" :key="u.id" class="row between">
              <div class="grow">
                <RouterLink class="person" :to="`/admin/users/${u.id}`"><b>{{ u.displayName }}</b> <bdi class="mono muted">{{ u.username }}</bdi></RouterLink>
                <p v-if="unmeasured(u.workspace)" class="small use">مصرفش هنوز اندازه‌گیری نشده</p>
                <p v-else class="row small use">
                  <span>پردازنده <Measured percent :v="u.workspace.cpuPercent" /></span>
                  <span>حافظه <Measured :v="u.workspace.memoryUsedMb" /><template v-if="u.workspace.memoryUsedMb != null"> از <span class="num">{{ memory(u.workspace.memoryMb) }}</span></template></span>
                  <span>دیسک <Measured :v="u.workspace.diskUsedMb" /></span>
                </p>
              </div>
              <span class="row">
                <span v-if="todayOf(u.id)" class="small muted">امروز <TokenNum :n="todayOf(u.id).totalTokens" /> توکن</span>
                <StateTag :state="u.workspace.state" />
                <button class="btn quiet sm icon danger" type="button" :disabled="!!busy" :aria-label="`خاموش کردن فضای ${u.displayName}`" title="خاموش کن" @click="stop(u)"><Icon name="stop" :size="15" /></button>
              </span>
            </li>
          </ul>
        </LoadState>
      </section>
      <section class="panel">
        <div class="panel-head"><h2>نزدیک سقف یا رسیده به سقف</h2><RouterLink to="/admin/limits" class="small">همهٔ سقف‌ها</RouterLink></div>
        <LoadState :load="near" :empty="!near.data?.length" empty-text="کسی به ۸۰٪ سقفش نرسیده است.">
          <ul class="lines"><li v-for="n in near.data.slice(0, 6)" :key="n.user.id + '-' + n.s.ruleId" class="stack-sm"><RouterLink class="person" :to="`/admin/users/${n.user.id}`"><b>{{ n.user.displayName }}</b> <bdi class="mono muted">{{ n.user.username }}</bdi></RouterLink><LimitState :s="n.s" /></li>
            <li v-if="near.data.length > 6"><RouterLink to="/admin/limits">{{ faNum(near.data.length - 6) }} مورد دیگر</RouterLink></li></ul>
        </LoadState>
      </section>
    </div>

    <section class="panel">
      <div class="panel-head"><h2>اتصال‌های مشکل‌دار</h2><RouterLink to="/admin/connections" class="small">همهٔ اتصال‌ها</RouterLink></div>
      <LoadState :load="conns" :empty="!badConns.length" :empty-text="conns.data?.length ? 'در ۲۴ ساعت گذشته هیچ اتصالی خطا نداده است.' : 'هنوز اتصال API ندارید؛ تا یکی نسازید، حالت API سازمان کار نمی‌کند.'">
        <ul class="lines"><li v-for="c in badConns" :key="c.id" class="stack-sm">
          <div class="row"><b>{{ c.name }}</b><span v-if="cooling(c)" class="tag warn">کنار گذاشته شده، برگشت {{ relative(c.cooldownUntilUtc) }}</span><span class="muted small">آخرین خطا {{ relative(c.lastErrorUtc) }}</span></div>
          <p v-if="c.lastError" class="small"><bdi dir="auto">{{ c.lastError }}</bdi></p>
        </li></ul>
      </LoadState>
    </section>
  </div>
</template>
<style scoped>
.ledger { display: grid; grid-template-columns: minmax(0, 1fr); }
article { padding: 18px; display: grid; gap: 10px; align-content: start; min-width: 0; }
article + article { border-top: 1px solid var(--line); }
@media (min-width: 1080px) { .ledger { grid-template-columns: repeat(2, minmax(0, 1fr)); } article + article { border-top: 0; border-inline-start: 1px solid var(--line); } }
article h2 a { color: inherit; text-decoration: none; } article h2 a:hover { text-decoration: underline; }
.figures { display: flex; flex-wrap: wrap; gap: 8px 30px; padding-bottom: 4px; }
.figures > div { display: grid; align-content: start; justify-items: start; }
.big { font-size: 25px; font-weight: 700; line-height: 1.45; } .big :deep(.num) { font-variant-numeric: normal; }
.est strong { font-size: 17px; font-weight: 600; line-height: 2.1; color: var(--ink-2); }
.est small { font-size: 12px; margin-top: -4px; }
.warnline { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; color: var(--warn); } .warnline a { color: inherit; }
.host { display: grid; gap: 14px; } .host > div { display: grid; gap: 5px; }
.live { border-top: 1px solid var(--line); padding-top: 14px; grid-template-columns: 1fr auto; } .live b { font-size: 16px; }
.use { color: var(--ink-2); gap: 2px 14px; } .person { color: var(--ink); text-decoration: none; } .person:hover { text-decoration: underline; }
</style>
