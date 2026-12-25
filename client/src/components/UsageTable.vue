<script setup>
// The usage ledger. `groups`: [{ key, title, sub, to, row, items: [{ key, title, provider, mode, row }] }]
import { computed, reactive, ref, watch } from 'vue'
import { MODE, PROVIDER } from '../lib/labels'
import { exact, faNum } from '../lib/format'
import Icon from './Icon.vue'
import TokenNum from './TokenNum.vue'
import TokenBar from './TokenBar.vue'
import Usd from './Usd.vue'

const props = defineProps({ groups: Array, totals: Object, head: String, caption: String, openAll: Boolean })
// The table scrolls sideways on a narrow screen, so what people look for comes first.
const cols = [
  { k: 'costUsd', t: 'هزینهٔ API' },
  { k: 'subscriptionEquivalentUsd', t: 'معادل اشتراک', note: 'برآورد، پرداخت نشده' },
  { k: 'totalTokens', t: 'جمع توکن' },
  { k: 'requests', t: 'درخواست' },
  { k: 'inputTokens', t: 'ورودی' },
  { k: 'outputTokens', t: 'خروجی' },
  { k: 'cacheReadTokens', t: 'خواندن کش' },
  { k: 'cacheWriteTokens', t: 'نوشتن کش' },
]
const sort = reactive({ k: 'totalTokens', desc: true })
function by(k) {
  if (sort.k === k) sort.desc = !sort.desc
  else Object.assign(sort, { k, desc: k !== 'title' })
}
const order = (list) =>
  [...list].sort((a, b) => {
    const d = sort.k === 'title' ? a.title.localeCompare(b.title, 'fa') : (a.row[sort.k] || 0) - (b.row[sort.k] || 0)
    return sort.desc ? -d : d
  })
const sorted = computed(() => order(props.groups).map((g) => ({ ...g, items: g.items && order(g.items) })))
const expandable = computed(() => props.groups.some((g) => g.items?.length))
const open = ref(new Set())
const allOpen = computed(() => props.groups.length > 0 && props.groups.every((g) => open.value.has(g.key)))
const flip = (key) => { const s = new Set(open.value); if (!s.delete(key)) s.add(key); open.value = s }
const flipAll = () => { open.value = allOpen.value ? new Set() : new Set(props.groups.map((g) => g.key)) }
watch(() => props.openAll, (v) => { if (v) open.value = new Set(props.groups.map((g) => g.key)) }, { immediate: true })
const ariaSort = (k) => (sort.k === k ? (sort.desc ? 'descending' : 'ascending') : 'none')
const lines = computed(() => sorted.value.flatMap((g) => [{ ...g, top: true }, ...(open.value.has(g.key) ? g.items ?? [] : [])]))
</script>
<template>
  <div class="table-box" tabindex="0" role="region" :aria-label="caption">
    <table class="usage">
      <caption class="sr">{{ caption }}</caption>
      <thead>
        <tr>
          <th scope="col" class="first" :aria-sort="ariaSort('title')">
            <span class="row flat">
              <button v-if="expandable" type="button" class="btn quiet sm icon" :aria-label="allOpen ? 'بستن همه' : 'باز کردن همه'" :title="allOpen ? 'بستن همه' : 'باز کردن همه'" @click="flipAll"><Icon :name="allOpen ? 'up' : 'down'" :size="15" /></button>
              <button type="button" class="sort" :class="{ on: sort.k === 'title' }" @click="by('title')">{{ head }}</button>
            </span>
          </th>
          <th v-for="c in cols" :key="c.k" scope="col" class="n" :aria-sort="ariaSort(c.k)">
            <button type="button" class="sort" :class="{ on: sort.k === c.k }" @click="by(c.k)">
              <Icon v-if="sort.k === c.k" :name="sort.desc ? 'down' : 'up'" :size="13" /><span>{{ c.t }}<small v-if="c.note">{{ c.note }}</small></span>
            </button>
          </th>
          <th scope="col">توجه</th>
        </tr>
      </thead>
      <tbody>
        <tr v-for="l in lines" :key="(l.top ? 'g' : 'i') + l.key" :class="{ child: !l.top }">
          <th scope="row" class="first">
            <div class="name">
              <button v-if="l.top && l.items?.length" type="button" class="btn quiet sm icon" :aria-expanded="open.has(l.key)" :aria-label="`مدل‌های ${l.title}`" @click="flip(l.key)"><Icon :name="open.has(l.key) ? 'down' : 'start'" :size="15" /></button>
              <div class="id">
                <RouterLink v-if="l.to" :to="l.to">{{ l.title }}</RouterLink>
                <bdi v-else :class="{ mono: l.code }">{{ l.title }}</bdi>
                <span v-if="l.sub" class="mono muted sub">{{ l.sub }}</span>
                <span v-if="l.provider || l.mode" class="muted sub"><bdi v-if="l.provider">{{ PROVIDER[l.provider] }}</bdi><template v-if="l.provider && l.mode">، </template><template v-if="l.mode">{{ MODE[l.mode] }}</template></span>
              </div>
            </div>
          </th>
          <td class="n money"><Usd dash :v="l.row.costUsd" /></td>
          <td class="n est"><Usd dash :v="l.row.subscriptionEquivalentUsd" /></td>
          <td class="n total"><TokenNum :n="l.row.totalTokens" /><TokenBar :row="l.row" /></td>
          <td class="n num">{{ exact(l.row.requests) }}</td>
          <td class="n"><TokenNum :n="l.row.inputTokens" /></td>
          <td class="n"><TokenNum :n="l.row.outputTokens" /></td>
          <td class="n"><TokenNum :n="l.row.cacheReadTokens" /></td>
          <td class="n"><TokenNum :n="l.row.cacheWriteTokens" /></td>
          <td class="flags">
            <span v-if="l.row.unpricedRequests" class="tag warn" title="قیمت این مدل ثبت نشده؛ هزینهٔ این درخواست‌ها در جمع نیست">{{ faNum(l.row.unpricedRequests) }} بی‌قیمت</span>
            <span v-if="l.row.estimatedRequests" class="tag" title="پاسخ نیمه‌کاره ماند و سرویس مصرف نهایی را اعلام نکرد؛ عدد این درخواست‌ها تخمین است">{{ faNum(l.row.estimatedRequests) }} تخمینی</span>
          </td>
        </tr>
      </tbody>
      <tfoot v-if="totals">
        <tr>
          <th scope="row" class="first">جمع کل</th>
          <td class="n money"><Usd :v="totals.costUsd" /></td>
          <td class="n est"><Usd :v="totals.subscriptionEquivalentUsd" /></td>
          <td class="n total"><TokenNum :n="totals.totalTokens" /><TokenBar :row="totals" /></td>
          <td class="n num">{{ exact(totals.requests) }}</td>
          <td class="n"><TokenNum :n="totals.inputTokens" /></td>
          <td class="n"><TokenNum :n="totals.outputTokens" /></td>
          <td class="n"><TokenNum :n="totals.cacheReadTokens" /></td>
          <td class="n"><TokenNum :n="totals.cacheWriteTokens" /></td>
          <td class="flags"><span v-if="totals.unpricedRequests" class="tag warn">{{ faNum(totals.unpricedRequests) }} بی‌قیمت</span> <span v-if="totals.estimatedRequests" class="tag">{{ faNum(totals.estimatedRequests) }} تخمینی</span></td>
        </tr>
      </tfoot>
    </table>
  </div>
</template>
<style scoped>
.usage { min-width: 1040px; }
.first { position: sticky; inset-inline-start: 0; background: var(--surface); z-index: 1; min-width: 190px; max-width: 280px; }
thead .first { background: var(--sunken); }
tbody tr:hover .first { background: var(--hover); }
.flat { flex-wrap: nowrap; gap: 6px; }
.name { display: flex; align-items: center; gap: 6px; }
.id { display: grid; min-width: 0; line-height: 1.5; }
.id a { color: var(--ink); font-weight: 650; text-decoration: none; }
.id a:hover { color: var(--accent-ink); text-decoration: underline; }
.id bdi { overflow-wrap: anywhere; }
.sub { font-size: 12.3px; justify-self: start; }
.child > * { background: var(--sunken); }
.child .first { background: var(--sunken); padding-inline-start: 56px; }
.sort { text-align: start; }
.sort small { display: block; font-weight: 400; font-size: 11.5px; }
.total .tb { margin-top: 4px; min-width: 84px; }
.money { font-weight: 650; }
.est { color: var(--ink-2); font-style: normal; border-inline: 1px solid var(--line); }
thead th:nth-child(3) { border-inline: 1px solid var(--line); }
.flags { white-space: nowrap; }
.flags .tag + .tag { margin-inline-start: 4px; }
tfoot .first, tfoot > tr > * { font-weight: 700; background: var(--sunken); border-top: 2px solid var(--line-strong); }
@media (max-width: 640px) { .first { min-width: 138px; max-width: 158px; } .child .first { padding-inline-start: 22px; } th:first-child { padding-inline-start: 10px; } }
</style>
