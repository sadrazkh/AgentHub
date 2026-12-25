<script setup>
import { ref } from 'vue'
import { api, useLoad } from '../../lib/api'
import { faNum } from '../../lib/format'
import { confirmAsk, useAction } from '../../lib/ui'
import Icon from '../../components/Icon.vue'
import LoadState from '../../components/LoadState.vue'
import Modal from '../../components/Modal.vue'
const load = useLoad(() => api.get('groups'))
load.reload()
const form = ref(null)
const { busy, run } = useAction()
async function save() {
  const { id, name } = form.value
  if (!name.trim()) return
  if (await run('save', () => (id ? api.put(`groups/${id}`, { name: name.trim() }) : api.post('groups', { name: name.trim() })), 'ذخیره شد.')) { form.value = null; load.reload() }
}
async function remove(g) {
  if (!(await confirmAsk({ title: `حذف گروه ${g.name}`, text: `${g.userCount ? `${faNum(g.userCount)} عضو این گروه بی‌گروه می‌شوند. ` : ''}سقف‌هایی که برای این گروه گذاشته‌اید هم حذف می‌شوند.`, action: 'حذف گروه' }))) return
  if (await run('del', () => api.del(`groups/${g.id}`), 'گروه حذف شد.')) load.reload()
}
</script>
<template>
  <div class="stack narrow">
    <div class="page-head"><div><h1>گروه‌ها</h1><p>گروه برای این است که یک سقف یا یک اتصال API را یک‌جا به چند نفر بدهید. سقف گروه برای هر عضو جدا حساب می‌شود.</p></div><button class="btn primary" type="button" @click="form = { name: '' }"><Icon name="plus" :size="17" />گروه تازه</button></div>
    <section class="panel"><LoadState :load="load" :empty="!load.data?.length" empty-text="هنوز گروهی ندارید. مثلاً «برنامه‌نویس‌ها» و «محتوا» بسازید.">
      <ul class="lines"><li v-for="g in load.data" :key="g.id" class="row between"><span><b>{{ g.name }}</b> <span class="muted small">{{ g.userCount ? `${faNum(g.userCount)} نفر` : 'بدون عضو' }}</span></span>
        <span class="row"><RouterLink class="btn quiet sm" :to="{ path: '/admin/usage', query: { groupId: g.id } }">مصرف</RouterLink><RouterLink class="btn quiet sm" :to="{ path: '/admin/limits', query: { new: 'group', id: g.id } }">سقف تازه</RouterLink><button class="btn quiet sm icon" type="button" :aria-label="`تغییر نام ${g.name}`" title="تغییر نام" @click="form = { id: g.id, name: g.name }"><Icon name="edit" :size="16" /></button><button class="btn quiet sm icon danger" type="button" :aria-label="`حذف ${g.name}`" title="حذف" @click="remove(g)"><Icon name="trash" :size="16" /></button></span></li></ul>
    </LoadState></section>
    <Modal v-if="form" :title="form.id ? 'تغییر نام گروه' : 'گروه تازه'" @close="form = null">
      <form id="g-form" class="field" @submit.prevent="save"><label for="g-name">نام گروه</label><input id="g-name" v-model="form.name" class="input" autocomplete="off" /></form>
      <template #actions><button class="btn primary" type="submit" form="g-form" :disabled="!form.name.trim() || !!busy">ذخیره</button><button class="btn quiet" type="button" @click="form = null">انصراف</button></template>
    </Modal>
  </div>
</template>
<style scoped>.narrow { max-width: 860px; }</style>
