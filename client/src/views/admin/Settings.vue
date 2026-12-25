<script setup>
import { computed, ref, watch } from 'vue'
import { api, useLoad } from '../../lib/api'
import { applyZone } from '../../lib/session'
import { useAction } from '../../lib/ui'
import LoadState from '../../components/LoadState.vue'
import NumInput from '../../components/NumInput.vue'
import Spinner from '../../components/Spinner.vue'
const load = useLoad(() => api.get('settings'))
load.reload()
const f = ref(null)
watch(() => load.data, (d) => { f.value = d && { ...d } })
const DAYS = [[6, 'شنبه'], [0, 'یکشنبه'], [1, 'دوشنبه'], [2, 'سه‌شنبه'], [3, 'چهارشنبه'], [4, 'پنجشنبه'], [5, 'جمعه']]
const zones = Intl.supportedValuesOf?.('timeZone') ?? []
const zoneList = computed(() => [...new Set([f.value?.timeZone, 'Asia/Tehran', 'UTC', ...zones])].filter(Boolean))
const NUM = [
  { k: 'idleStopMinutes', t: 'خاموش شدن فضای کاری بی‌کار (دقیقه)', h: 'حافظه را برای بقیه آزاد می‌کند. اگر زبانهٔ فضای کاری باز مانده باشد، پس از ۴ ساعت بی‌کاری. ۰ یعنی هیچ‌وقت خودکار خاموش نشود.', min: 0 },
  { k: 'maxRunningWorkspaces', t: 'حداکثر فضای کاری روشن با هم', h: '۰ یعنی تا جایی که حافظهٔ سرور جا دارد.', min: 0 },
  { k: 'globalMaxConcurrentRequests', t: 'حداکثر درخواست هم‌زمان در کل هاب', h: 'بیشتر از این در صف می‌ماند تا سرور زیر فشار نرود. ۰ یعنی بدون سقف.', min: 0 },
  { k: 'queueWaitSeconds', t: 'حداکثر انتظار در صف (ثانیه)', h: 'بعد از این مدت درخواست رد می‌شود و ابزار پیام «شلوغ است» می‌گیرد.', min: 0 },
]
const bad = computed(() => f.value && NUM.some((n) => f.value[n.k] == null || f.value[n.k] < n.min))
const dirty = computed(() => f.value && JSON.stringify(f.value) !== JSON.stringify(load.data))
const { busy, run } = useAction()
async function save() {
  if (bad.value) return
  if (await run('save', async () => { const s = (await api.put('settings', f.value)) ?? f.value; applyZone(s) }, 'تنظیمات ذخیره شد.')) load.reload()
}
</script>
<template>
  <div class="stack narrow"><div class="page-head"><h1>تنظیمات</h1></div>
    <section class="panel"><LoadState :load="load" :rows="7"><form v-if="f" @submit.prevent="save">
      <fieldset class="panel-body stack"><legend class="sr">تقویم سقف‌ها</legend><div><h2>تقویم سقف‌ها و گزارش‌ها</h2><p class="hint">سقف‌های روزانه، هفتگی و ماهانه بر این اساس از نو شروع می‌شوند.</p></div>
        <div class="form-grid"><div class="field"><label for="s-tz">منطقهٔ زمانی</label><select id="s-tz" v-model="f.timeZone" class="select ltr"><option v-for="z in zoneList" :key="z" :value="z">{{ z }}</option></select></div><div class="field"><label for="s-week">شروع هفته</label><select id="s-week" v-model="f.weekStart" class="select"><option v-for="[v, t] in DAYS" :key="v" :value="v">{{ t }}</option></select></div>
          <div class="field"><label for="s-cal">ماه بر اساس</label><select id="s-cal" v-model="f.monthCalendar" class="select"><option value="gregorian">ماه میلادی</option><option value="jalali">ماه شمسی</option></select><p class="hint">صورت‌حساب سرویس‌دهنده‌ها معمولاً میلادی است.</p></div></div></fieldset>
      <fieldset class="panel-body stack line"><legend class="sr">فشار روی سرور</legend><h2>فشار روی سرور</h2><div class="form-grid wide"><div v-for="n in NUM" :key="n.k" class="field"><label :for="'s-' + n.k">{{ n.t }}</label><NumInput :id="'s-' + n.k" v-model="f[n.k]" int class="short" /><p :class="f[n.k] == null || f[n.k] < n.min ? 'err' : 'hint'">{{ f[n.k] == null || f[n.k] < n.min ? 'یک عدد درست بنویسید. ' : '' }}{{ n.h }}</p></div></div></fieldset>
      <div class="panel-foot row"><button class="btn primary" type="submit" :disabled="!dirty || bad || !!busy"><Spinner v-if="busy" />ذخیرهٔ تنظیمات</button><button v-if="dirty" class="btn quiet" type="button" @click="f = { ...load.data }">برگرداندن</button></div>
    </form></LoadState></section></div>
</template>
<style scoped>.narrow { max-width: 900px; } .line { border-top: 1px solid var(--line); } .short { max-width: 130px; } .wide { grid-template-columns: repeat(auto-fit, minmax(min(100%, 300px), 1fr)); }</style>
