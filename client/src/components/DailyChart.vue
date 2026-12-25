<script setup>
// Daily columns. One measure at a time, so API money and the subscription estimate never share a bar or an axis.
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { TOKEN_KINDS } from '../lib/labels'
import { addDays, compact, dayFull, dayLabel, dayShort, daysBetween, exact, usd } from '../lib/format'
import Tabs from './Tabs.vue'
import TokenLegend from './TokenLegend.vue'

const props = defineProps({ rows: Array, from: String, to: String, start: { type: String, default: 'cost' } })
const measures = [
  { id: 'cost', label: 'هزینهٔ API', keys: ['costUsd'], fmt: usd },
  { id: 'sub', label: 'معادل اشتراک', keys: ['subscriptionEquivalentUsd'], fmt: usd },
  { id: 'tokens', label: 'توکن', keys: TOKEN_KINDS.map((k) => k.key), fmt: exact },
  { id: 'requests', label: 'درخواست', keys: ['requests'], fmt: exact },
]
const which = ref(props.start)
const m = computed(() => measures.find((x) => x.id === which.value))
const asTable = ref(false)

const box = ref()
const width = ref(600)
let ro
onMounted(() => {
  ro = new ResizeObserver(([e]) => { width.value = Math.max(260, e.contentRect.width) })
  ro.observe(box.value)
})
onBeforeUnmount(() => ro?.disconnect())

// Every day of the range gets a slot, empty ones too. Long ranges fold into 7-day buckets.
const step = computed(() => (daysBetween(props.from, props.to) > 92 ? 7 : 1))
const points = computed(() => {
  const count = Math.floor(daysBetween(props.from, props.to) / step.value) + 1
  const list = Array.from({ length: count }, (_, i) => {
    const day = addDays(props.from, i * step.value)
    return { day, label: step.value === 7 ? `۷ روز از ${dayLabel(day)}` : dayFull(day), v: {} }
  })
  for (const r of props.rows ?? []) {
    const p = list[Math.floor(daysBetween(props.from, r.day) / step.value)]
    if (p) for (const k of measures.flatMap((x) => x.keys)) p.v[k] = (p.v[k] || 0) + (r[k] || 0)
  }
  return list
})
const total = (p) => m.value.keys.reduce((s, k) => s + (p.v[k] || 0), 0)
const empty = computed(() => points.value.every((p) => !total(p)))

const H = 210, TOP = 12, BASE = 182, LEFT = 50
const scale = computed(() => {
  const max = Math.max(...points.value.map(total), m.value.id === 'requests' ? 4 : 0.0001)
  const raw = max / 4
  const mag = 10 ** Math.floor(Math.log10(raw))
  let s = [1, 2, 2.5, 5, 10].map((x) => x * mag).find((x) => x >= raw)
  if (m.value.id === 'requests') s = Math.max(1, Math.ceil(s))
  const n = Math.ceil(max / s)
  return { top: s * n, ticks: Array.from({ length: n + 1 }, (_, i) => i * s) }
})
const tick = (v) => {
  if (m.value.keys.length > 1 || m.value.id === 'requests') return compact(v)
  return '$' + (v >= 1000 ? compact(v) : +v.toPrecision(3))
}
const y = (v) => BASE - (v / scale.value.top) * (BASE - TOP)
const slot = computed(() => (width.value - LEFT - 6) / points.value.length)
const barW = computed(() => Math.max(1.5, Math.min(24, slot.value * 0.68)))
const cx = (i) => LEFT + slot.value * (i + 0.5)
function column(x, yTop, h, round) {
  const w = barW.value, r = round ? Math.min(4, w / 2, h) : 0
  return `M${x} ${yTop + h}v${-(h - r)}q0 ${-r} ${r} ${-r}h${w - 2 * r}q${r} 0 ${r} ${r}v${h - r}z`
}
const bars = computed(() => points.value.map((p, i) => {
  const x = cx(i) - barW.value / 2
  const parts = []
  let base = BASE
  const used = m.value.keys.filter((k) => p.v[k] > 0)
  used.forEach((k, j) => {
    const full = (p.v[k] / scale.value.top) * (BASE - TOP)
    const h = Math.max(j === 0 ? 1.5 : 0.5, full - (j < used.length - 1 ? 2 : 0))
    parts.push({ k, d: column(x, base - h, h, j === used.length - 1), fill: TOKEN_KINDS.find((t) => t.key === k)?.color ?? 'var(--accent)' })
    base -= Math.max(full, h)
  })
  return parts
}))
const labels = computed(() => {
  const every = Math.max(1, Math.ceil(46 / slot.value))
  return points.value.map((p, i) => ({ i, t: dayShort(p.day) })).filter((l) => (points.value.length - 1 - l.i) % every === 0)
})

const at = ref(-1)
function move(e) {
  const r = box.value.getBoundingClientRect()
  const i = Math.floor((e.clientX - r.left - LEFT) / slot.value)
  at.value = i >= 0 && i < points.value.length ? i : -1
}
function key(e) {
  const d = { ArrowRight: 1, ArrowLeft: -1 }[e.key]
  if (e.key === 'Escape') at.value = -1
  if (!d) return
  e.preventDefault()
  at.value = at.value < 0 ? points.value.length - 1 : Math.max(0, Math.min(points.value.length - 1, at.value + d))
}
const tip = computed(() => {
  const p = points.value[at.value]
  if (!p) return null
  const x = cx(at.value)
  return { p, left: Math.max(4, Math.min(width.value - 204, x > width.value / 2 ? x - 214 : x + 14)) }
})
</script>
<template>
  <div class="chart">
    <div class="row between">
      <Tabs v-model="which" seg :items="measures" label="چه چیزی در نمودار باشد" />
      <button class="btn quiet sm" type="button" :aria-pressed="asTable" @click="asTable = !asTable">{{ asTable ? 'نمایش نمودار' : 'نمایش جدول' }}</button>
    </div>
    <p v-if="which === 'sub'" class="hint">برآورد است: اگر همین مصرف اشتراک با قیمت فهرستی API حساب می‌شد. پولی بابتش پرداخت نشده.</p>
    <TokenLegend v-if="which === 'tokens'" />
    <div v-show="!asTable" ref="box" class="plot" tabindex="0" role="group" :aria-label="`نمودار روزانهٔ ${m.label}. با کلیدهای چپ و راست روزها را مرور کنید.`" @pointermove="move" @pointerdown="move" @pointerleave="at = -1" @keydown="key" @blur="at = -1">
      <svg :width="width" :height="H" aria-hidden="true">
        <g class="grid">
          <template v-for="t in scale.ticks" :key="t">
            <line :x1="LEFT" :x2="width" :y1="y(t)" :y2="y(t)" />
            <text v-if="!empty || t === 0" :x="LEFT - 8" :y="y(t) + 4" text-anchor="end">{{ tick(t) }}</text>
          </template>
        </g>
        <rect v-if="at >= 0" class="hl" :x="cx(at) - slot / 2" :y="TOP" :width="slot" :height="BASE - TOP" />
        <template v-for="(parts, i) in bars" :key="i"><path v-for="b in parts" :key="b.k" :d="b.d" :style="{ fill: b.fill }" /></template>
        <text v-for="l in labels" :key="l.i" class="day" :x="Math.min(cx(l.i), width - 17)" :y="H - 8" text-anchor="middle">{{ l.t }}</text>
      </svg>
      <p v-if="empty" class="none">در این بازه چیزی ثبت نشده است.</p>
      <div v-if="tip" class="tip" :style="{ left: tip.left + 'px' }">
        <b class="num">{{ m.fmt(total(tip.p)) }}</b>
        <span class="muted">{{ tip.p.label }}</span>
        <template v-if="which === 'tokens'">
          <span v-for="k in TOKEN_KINDS" :key="k.key" class="r"><i :style="{ background: k.color }"></i><b class="num">{{ exact(tip.p.v[k.key]) }}</b> {{ k.label }}</span>
        </template>
      </div>
    </div>
    <span class="sr" aria-live="polite">{{ tip ? `${tip.p.label}: ${m.fmt(total(tip.p))}` : '' }}</span>
    <div v-if="asTable" class="table-box tall" tabindex="0" role="region" aria-label="جدول روزانه">
      <table>
        <thead><tr><th>روز</th><th class="n">هزینهٔ API</th><th class="n">معادل اشتراک (برآورد)</th><th class="n">توکن</th><th class="n">درخواست</th></tr></thead>
        <tbody><tr v-for="p in [...points].reverse()" :key="p.day"><th scope="row" class="nowrap">{{ p.label }}</th><td class="n num">{{ usd(p.v.costUsd) }}</td><td class="n num">{{ usd(p.v.subscriptionEquivalentUsd) }}</td><td class="n num">{{ exact(TOKEN_KINDS.reduce((s, k) => s + (p.v[k.key] || 0), 0)) }}</td><td class="n num">{{ exact(p.v.requests) }}</td></tr></tbody>
      </table>
    </div>
  </div>
</template>
<style scoped>
.chart { display: grid; gap: 10px; grid-template-columns: minmax(0, 1fr); }
.plot { position: relative; direction: ltr; min-height: 210px; touch-action: pan-y; }
svg { display: block; }
.grid line { stroke: var(--line); }
text { fill: var(--ink-3); font-size: 11.5px; font-variant-numeric: tabular-nums; }
.hl { fill: var(--hover); }
.tip { position: absolute; top: 6px; width: 200px; display: grid; gap: 2px; padding: 9px 12px; background: var(--surface); border: 1px solid var(--line); border-radius: 9px; box-shadow: var(--shadow); font-size: 12.8px; pointer-events: none; direction: rtl; }
.tip > b { font-size: 15px; }
.tip .r { display: flex; align-items: center; gap: 6px; color: var(--ink-2); }
.tip .r b { color: var(--ink); }
.tip i { width: 12px; height: 3px; border-radius: 2px; }
.none { position: absolute; inset: 70px 0 auto; text-align: center; color: var(--ink-3); direction: rtl; }
.tall { max-height: 340px; overflow-y: auto; border: 1px solid var(--line); border-radius: 10px; }
.tall thead th { position: sticky; top: 0; }
</style>
