<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import {
  brainstormProject,
  decideKnowledge,
  evaluateRewrite,
  getIteration2Overview,
  type Iteration2Overview,
} from '@/api/iteration2'

const props = defineProps<{ projectId: string }>()
const loading = ref(true)
const error = ref('')
const expanded = ref(false)
const data = ref<Iteration2Overview | null>(null)
const braindump = ref('')
const brainstormResult = ref('')
const oldScore = ref(8.5)
const newScore = ref(8.8)
const gateResult = ref('')

const pending = computed(() => data.value?.knowledge.filter((k) => k.status === 'Pending') ?? [])
const summary = computed(() =>
  data.value
    ? `台账 ${data.value.knowledge.length} 条（待确认 ${pending.value.length}）· ` +
      `因果断链 ${data.value.causalityWarnings.length} · 伏笔预警 ${data.value.foreshadowWarnings.length} · ` +
      `盲读评审 ${data.value.reviews.length} 条 · 版本快照 ${data.value.versionCount}`
    : '',
)

async function load() {
  try {
    data.value = await getIteration2Overview(props.projectId)
  } catch {
    error.value = '迭代面板加载失败（不影响正文）'
  } finally {
    loading.value = false
  }
}
onMounted(load)

async function decide(id: string, confirm: boolean) {
  await decideKnowledge(props.projectId, id, confirm)
  await load()
}
async function runBrainstorm() {
  if (braindump.value.trim().length < 10) {
    brainstormResult.value = '脑暴至少写一句话（≥10字）'
    return
  }
  const r = await brainstormProject(braindump.value)
  brainstormResult.value = `已建项目《${r.title}》（${r.genre}，主角 ${r.protagonist || '待定'}，章种子 ${r.chapterSeeds.length}）`
}
async function runGate() {
  const r = await evaluateRewrite(props.projectId, oldScore.value, newScore.value)
  gateResult.value = `${r.adopt ? '采纳' : '不采纳'}：${r.reason}`
}
</script>

<template>
  <section class="iteration2" data-testid="iteration2-panel">
    <button type="button" class="iteration2__head" @click="expanded = !expanded">
      <span class="iteration2__title">创作台账 · 知识/因果/评审/伏笔/版本（round2）</span>
      <span class="iteration2__summary">{{ loading ? '加载中…' : error || summary }}</span>
      <span>{{ expanded ? '收起' : '展开' }}</span>
    </button>
    <div v-if="expanded && data" class="iteration2__body">
      <div class="iteration2__col">
        <h4>① 知识台账与设定演变（确认后才触发注入）</h4>
        <p v-if="data.knowledge.length === 0" class="iteration2__empty">
          暂无台账。定稿回写或手工登记后出现于此。
        </p>
        <article v-for="g in data.evolution.slice(0, 8)" :key="g.factKey" class="iteration2__item">
          <strong>{{ g.factKey }}</strong>
          <p v-for="v in g.versions" :key="v.id">
            第{{ v.validFromChapter }}章起 · {{ v.characterName }}：{{ v.fact }}
            <em>[{{ v.status }}]</em>
            <template v-if="v.status === 'Pending'">
              <button type="button" @click="decide(v.id, true)">确认</button>
              <button type="button" @click="decide(v.id, false)">驳回</button>
            </template>
          </p>
        </article>
      </div>
      <div class="iteration2__col">
        <h4>② 因果断链预警（事件 {{ data.eventCount }}）</h4>
        <p v-if="data.causalityWarnings.length === 0" class="iteration2__empty">无断链预警</p>
        <article
          v-for="w in data.causalityWarnings.slice(0, 8)"
          :key="w.eventId"
          class="iteration2__item"
        >
          <strong class="warn">第{{ w.chapter }}章 · {{ w.reason }}</strong>
          <p>{{ w.eventText }}</p>
        </article>
        <h4>④ 伏笔临期预警（定稿至第{{ data.latestFinalChapter }}章）</h4>
        <p v-if="data.foreshadowWarnings.length === 0" class="iteration2__empty">无临期/逾期伏笔</p>
        <article
          v-for="w in data.foreshadowWarnings.slice(0, 8)"
          :key="w.threadId"
          class="iteration2__item"
        >
          <strong :class="w.level === 'overdue' ? 'bad' : 'warn'">{{ w.title }}</strong>
          <p>{{ w.detail }}</p>
        </article>
      </div>
      <div class="iteration2__col">
        <h4>③ 盲读评审（门槛 9 分）与重写采纳判定</h4>
        <p v-if="data.reviews.length === 0" class="iteration2__empty">暂无评审记录</p>
        <article v-for="r in data.reviews.slice(-8)" :key="r.id" class="iteration2__item">
          <strong :class="r.passed ? 'ok' : 'warn'">
            第{{ r.chapter }}章 {{ r.score.toFixed(1) }} 分 · {{ r.reviewer }}
          </strong>
          <p v-if="r.issues">{{ r.issues }}</p>
        </article>
        <p>
          旧分 <input v-model.number="oldScore" type="number" step="0.1" class="iteration2__num" />
          新分 <input v-model.number="newScore" type="number" step="0.1" class="iteration2__num" />
          <button type="button" @click="runGate">判定是否采纳重写</button>
        </p>
        <p v-if="gateResult">{{ gateResult }}</p>
        <h4>⑤ 脑暴启动新书（一段话）</h4>
        <textarea
          v-model="braindump"
          rows="3"
          class="iteration2__brain"
          placeholder="例：《末班车》主角是沈默，冬至夜坐上末班公交，车上有鬼，规则是报站必须应答……"
        />
        <button type="button" @click="runBrainstorm">脑暴建项目</button>
        <p v-if="brainstormResult">{{ brainstormResult }}</p>
      </div>
    </div>
  </section>
</template>

<style scoped>
.iteration2 {
  margin: 12px 0;
  border: 1px solid var(--border-color, #e5e7eb);
  border-radius: 10px;
  background: var(--card-bg, #fff);
}
.iteration2__head {
  display: flex;
  gap: 12px;
  align-items: center;
  width: 100%;
  padding: 10px 14px;
  background: none;
  border: none;
  cursor: pointer;
  text-align: left;
  font: inherit;
  color: inherit;
}
.iteration2__title { font-weight: 600; }
.iteration2__summary { flex: 1; opacity: 0.75; font-size: 13px; }
.iteration2__body {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(280px, 1fr));
  gap: 16px;
  padding: 4px 14px 14px;
}
.iteration2__col h4 { margin: 6px 0 8px; font-size: 14px; }
.iteration2__item { margin-bottom: 10px; font-size: 13px; }
.iteration2__item p { margin: 3px 0; }
.iteration2__empty { opacity: 0.65; font-size: 13px; }
.iteration2__num { width: 64px; }
.iteration2__brain { width: 100%; box-sizing: border-box; }
.ok { color: #15803d; }
.warn { color: #b45309; }
.bad { color: #b91c1c; }
</style>
