<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { getChapters } from '@/api/chapters'
import type { ChapterResponse } from '@/types/models'
import {
  addKnowledge,
  addReview,
  brainstormProject,
  createVersion,
  decideKnowledge,
  diffVersions,
  evaluateRewrite,
  getContextPreview,
  getIteration2Overview,
  listVersions,
  rewriteParagraph,
  rollbackVersion,
  setCausality,
  writebackChapter,
  type ContextPreview,
  type Iteration2Overview,
  type VersionDiff,
  type VersionItem,
} from '@/api/iteration2'

const props = defineProps<{ projectId: string }>()
const loading = ref(true)
const error = ref('')
const expanded = ref(true)
const data = ref<Iteration2Overview | null>(null)
const chapters = ref<ChapterResponse[]>([])
const selectedChapterId = ref('')
const busy = ref('')
const notice = ref('')

const pending = computed(() => data.value?.knowledge.filter((k) => k.status === 'Pending') ?? [])
const structuralWarnings = computed(
  () => data.value?.causalityWarnings.filter((w) => w.level === 'structural') ?? [],
)
const unregisteredWarnings = computed(
  () => data.value?.causalityWarnings.filter((w) => w.level !== 'structural') ?? [],
)
const selectedChapter = computed(
  () => chapters.value.find((c) => c.id === selectedChapterId.value) ?? null,
)
const draftParagraphs = computed(() =>
  (selectedChapter.value?.draftText ?? '')
    .split(/\n\s*\n|\n/)
    .map((p) => p.trim())
    .filter(Boolean),
)
const summary = computed(() =>
  data.value
    ? `台账 ${data.value.knowledge.length} 条（待确认 ${pending.value.length}）· ` +
      `因果结构问题 ${structuralWarnings.value.length} · 待登记起因 ${unregisteredWarnings.value.length} · ` +
      `伏笔预警 ${data.value.foreshadowWarnings.length} · 盲读评审 ${data.value.reviews.length} 条 · ` +
      `版本快照 ${data.value.versionCount}`
    : '',
)

async function load() {
  loading.value = true
  try {
    const [overview, chapterList] = await Promise.all([
      getIteration2Overview(props.projectId),
      getChapters(props.projectId).catch(() => [] as ChapterResponse[]),
    ])
    data.value = overview
    chapters.value = [...chapterList].sort((a, b) => a.number - b.number)
    if (!chapters.value.some((c) => c.id === selectedChapterId.value)) {
      selectedChapterId.value = chapters.value[0]?.id ?? ''
    }
    error.value = ''
  } catch {
    error.value = '迭代面板加载失败（不影响正文）'
  } finally {
    loading.value = false
  }
}
onMounted(load)

async function run(key: string, fn: () => Promise<void>) {
  busy.value = key
  try {
    await fn()
  } catch (e) {
    notice.value = e instanceof Error ? e.message : '操作失败，请稍后重试'
  } finally {
    busy.value = ''
  }
}
function needChapter(): boolean {
  if (selectedChapterId.value) return true
  notice.value = '请先选择章节（本项目暂无章节时请先建章）'
  return false
}

// ① 知识台账手工登记 + 确认/驳回
const knowledgeForm = reactive({
  characterName: '',
  factKey: '',
  fact: '',
  keywords: '',
  validFromChapter: 1,
  writerVisible: true,
})
async function submitKnowledge() {
  if (!knowledgeForm.factKey.trim() || !knowledgeForm.fact.trim()) {
    notice.value = '知识登记：事实键与事实内容必填'
    return
  }
  await run('knowledge', async () => {
    await addKnowledge(props.projectId, { ...knowledgeForm })
    notice.value = `已登记台账「${knowledgeForm.factKey}」（已确认，关键词命中时触发注入）`
    knowledgeForm.factKey = ''
    knowledgeForm.fact = ''
    knowledgeForm.keywords = ''
    await load()
  })
}
async function decide(id: string, confirm: boolean) {
  await run(`decide-${id}`, async () => {
    await decideKnowledge(props.projectId, id, confirm)
    notice.value = confirm ? '台账条目已确认，将参与触发注入' : '台账条目已驳回，不会注入'
    await load()
  })
}

// ② 因果登记（每条预警一个小表单）
const causalityForms = reactive<Record<string, { causeEventId: string; causeText: string; effectText: string }>>({})
function causalityForm(eventId: string) {
  if (!causalityForms[eventId]) {
    const ev = data.value?.events.find((e) => e.id === eventId)
    causalityForms[eventId] = {
      causeEventId: ev?.causeEventId ?? '',
      causeText: ev?.causeText ?? '',
      effectText: ev?.effectText ?? '',
    }
  }
  return causalityForms[eventId]
}
async function submitCausality(eventId: string) {
  const form = causalityForm(eventId)
  if (!form.causeEventId && !form.causeText.trim()) {
    notice.value = '因果登记：请选择起因事件，或填写起因说明'
    return
  }
  await run(`causality-${eventId}`, async () => {
    await setCausality(props.projectId, eventId, {
      causeEventId: form.causeEventId || null,
      causeText: form.causeText.trim() || undefined,
      effectText: form.effectText.trim() || undefined,
    })
    notice.value = '因果已登记，该预警已消除'
    await load()
  })
}

// ③ 盲读评审录入 + 重写门槛
const reviewForm = reactive({ reviewer: '', score: 8.5, issues: '' })
const oldScore = ref(8.5)
const newScore = ref(8.8)
const gateResult = ref('')
async function submitReview() {
  if (!needChapter()) return
  if (!reviewForm.reviewer.trim()) {
    notice.value = '评审录入：评审者必填'
    return
  }
  await run('review', async () => {
    const r = await addReview(props.projectId, {
      chapterId: selectedChapterId.value,
      reviewer: reviewForm.reviewer.trim(),
      score: reviewForm.score,
      issues: reviewForm.issues.trim() || undefined,
      threshold: 9,
    })
    notice.value = `已录入第${r.chapter}章盲读评审 ${r.score.toFixed(1)} 分（${r.passed ? '达 9 分门槛' : '未达 9 分门槛'}）`
    reviewForm.issues = ''
    await load()
  })
}
async function runGate() {
  await run('gate', async () => {
    const r = await evaluateRewrite(props.projectId, oldScore.value, newScore.value)
    gateResult.value = `${r.adopt ? '采纳' : '不采纳'}：${r.reason}`
  })
}

// ④ 定稿回写（无命中也有明确提示）
const writebackResult = ref('')
async function runWriteback() {
  if (!needChapter()) return
  await run('writeback', async () => {
    const r = await writebackChapter(props.projectId, selectedChapterId.value)
    writebackResult.value = r.message
    notice.value = r.message
    await load()
  })
}

// ⑤ 脑暴启动
const braindump = ref('')
const brainstormResult = ref('')
async function runBrainstorm() {
  if (braindump.value.trim().length < 10) {
    brainstormResult.value = '脑暴至少写一句话（≥10字）'
    return
  }
  await run('brainstorm', async () => {
    const r = await brainstormProject(braindump.value)
    brainstormResult.value = `已建项目《${r.title}》（${r.genre}，主角 ${r.protagonist || '待定'}，章种子 ${r.chapterSeeds.length}）`
    notice.value = brainstormResult.value
  })
}

// ⑥ 上下文预览 + 段落局部重写
const contextExtra = ref('')
const contextPreview = ref<ContextPreview | null>(null)
async function runContextPreview() {
  if (!needChapter()) return
  await run('context', async () => {
    contextPreview.value = await getContextPreview(
      props.projectId,
      selectedChapterId.value,
      contextExtra.value.trim() || undefined,
    )
    notice.value = `上下文预览完成：触发台账 ${contextPreview.value.triggeredKnowledge.length} 条，写手可见规则 ${contextPreview.value.writerVisibleRules.length} 条`
  })
}
const paragraphIndex = ref(0)
const replacement = ref('')
const rewriteResult = ref('')
watch(selectedChapterId, () => {
  paragraphIndex.value = 0
  contextPreview.value = null
  // 切章清掉上一章的版本对比选择与结果，避免 diff 串章
  diffA.value = ''
  diffB.value = ''
  diffResult.value = null
  versionResult.value = ''
  confirmFinalRollback.value = false
  versions.value = []
  void loadVersions()
})
async function runParagraphRewrite() {
  if (!needChapter()) return
  if (!replacement.value.trim()) {
    notice.value = '段落重写：替换文本必填'
    return
  }
  await run('rewrite', async () => {
    const r = await rewriteParagraph(
      props.projectId,
      selectedChapterId.value,
      paragraphIndex.value,
      replacement.value,
    )
    rewriteResult.value = `第${r.paragraphIndex + 1}段已重写（原草稿已自动快照，定稿未动）：${r.newParagraph}`
    notice.value = rewriteResult.value
    replacement.value = ''
    await load()
    await loadVersions()
  })
}

// ⑦ 版本库：快照 / 列表 / diff / 回滚
const versions = ref<VersionItem[]>([])
const versionsLoading = ref(false)
let versionsLoadSeq = 0
const versionSource = ref<'Draft' | 'Final'>('Draft')
const versionLabel = ref('')
const diffA = ref('')
const diffB = ref('')
const diffResult = ref<VersionDiff | null>(null)
const rollbackTarget = ref<'Draft' | 'Final'>('Draft')
const confirmFinalRollback = ref(false)
const versionResult = ref('')
async function loadVersions() {
  const seq = ++versionsLoadSeq
  const chapterId = selectedChapterId.value
  if (!chapterId) {
    versions.value = []
    versionsLoading.value = false
    return
  }
  versionsLoading.value = true
  try {
    const list = await listVersions(props.projectId, chapterId)
    // 竞态守卫：切章后旧请求晚到不得覆盖新章版本列表
    if (seq === versionsLoadSeq && selectedChapterId.value === chapterId) {
      versions.value = list
    }
  } catch {
    if (seq === versionsLoadSeq && selectedChapterId.value === chapterId) {
      versions.value = []
    }
  } finally {
    if (seq === versionsLoadSeq) versionsLoading.value = false
  }
}
async function runCreateVersion() {
  if (!needChapter()) return
  await run('snapshot', async () => {
    const v = await createVersion(
      props.projectId,
      selectedChapterId.value,
      versionSource.value,
      versionLabel.value.trim() || '手工快照',
    )
    versionResult.value = `已创建${v.source === 'Final' ? '定稿' : '草稿'}快照「${v.label}」（${v.length} 字）`
    notice.value = versionResult.value
    versionLabel.value = ''
    await load()
    await loadVersions()
  })
}
async function runDiff() {
  if (!diffA.value || !diffB.value || diffA.value === diffB.value) {
    notice.value = '版本对比：请选择两个不同版本（A 与 B）'
    return
  }
  await run('diff', async () => {
    diffResult.value = await diffVersions(props.projectId, diffA.value, diffB.value)
    notice.value = `版本对比完成：新增 ${diffResult.value.added} 段，删除 ${diffResult.value.removed} 段`
  })
}
async function runRollback(version: VersionItem) {
  if (rollbackTarget.value === 'Final' && !confirmFinalRollback.value) {
    notice.value = '回滚到定稿需先勾选「确认覆盖定稿」'
    return
  }
  await run(`rollback-${version.id}`, async () => {
    const r = await rollbackVersion(
      props.projectId,
      version.id,
      rollbackTarget.value,
      confirmFinalRollback.value,
    )
    versionResult.value = `已回滚第${r.chapter}章${r.target === 'Final' ? '定稿' : '草稿'}到「${version.label}」（回滚前已自动快照，可再回滚回来）`
    notice.value = versionResult.value
    await load()
    await loadVersions()
  })
}
</script>

<template>
  <section class="iteration2" data-testid="iteration2-panel">
    <button type="button" class="iteration2__head" @click="expanded = !expanded">
      <span class="iteration2__title">创作台账 · 知识/因果/评审/伏笔/脑暴/上下文/版本（round2）</span>
      <span class="iteration2__summary">{{ loading ? '加载中…' : error || summary }}</span>
      <span>{{ expanded ? '收起' : '展开' }}</span>
    </button>
    <div v-if="expanded && loading && !data" class="iteration2__body iteration2__empty" role="status" data-testid="iteration2-loading">
      创作台账加载中…
    </div>
    <div v-else-if="expanded && error && !data" class="iteration2__body iteration2__empty" role="alert" data-testid="iteration2-error">
      {{ error }}
      <button type="button" @click="load">重试</button>
    </div>
    <div v-else-if="expanded && data" class="iteration2__body">
      <p class="iteration2__toolbar">
        <label>
          操作章节
          <select v-model="selectedChapterId" data-testid="iteration2-chapter-select">
            <option v-for="c in chapters" :key="c.id" :value="c.id">
              第{{ c.number }}章{{ c.title ? `《${c.title}》` : '' }}
            </option>
          </select>
        </label>
        <span v-if="chapters.length === 0" class="iteration2__empty">本项目暂无章节</span>
        <span v-if="notice" class="iteration2__notice" data-testid="iteration2-notice">{{ notice }}</span>
      </p>

      <div class="iteration2__grid">
        <div class="iteration2__col">
          <h4>① 知识台账与设定演变（确认后才触发注入）</h4>
          <form class="iteration2__form" @submit.prevent="submitKnowledge">
            <input v-model="knowledgeForm.characterName" placeholder="角色名（如 沈默）" data-testid="knowledge-character" />
            <input v-model="knowledgeForm.factKey" placeholder="事实键（如 体温代价）*" data-testid="knowledge-fact-key" />
            <textarea v-model="knowledgeForm.fact" rows="2" placeholder="事实内容（如 点引魂烛会降体温）*" data-testid="knowledge-fact" />
            <input v-model="knowledgeForm.keywords" placeholder="触发词，逗号分隔（如 引魂烛,体温）" data-testid="knowledge-keywords" />
            <label>生效章 <input v-model.number="knowledgeForm.validFromChapter" type="number" min="1" class="iteration2__num" /></label>
            <label><input v-model="knowledgeForm.writerVisible" type="checkbox" /> 写手可见</label>
            <button type="submit" :disabled="busy === 'knowledge'" data-testid="knowledge-submit">登记台账</button>
          </form>
          <p v-if="data.knowledge.length === 0" class="iteration2__empty">
            暂无台账。用上方表单手工登记，或在④定稿回写后在此确认。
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
          <p class="iteration2__empty">
            结构问题 {{ structuralWarnings.length }} 条；存量待登记起因 {{ unregisteredWarnings.length }} 条（分组展示，不逐条报警，登记后消除）。
          </p>
          <p v-if="data.causalityWarnings.length === 0" class="iteration2__empty">无断链预警</p>
          <article v-for="w in structuralWarnings" :key="w.eventId" class="iteration2__item">
            <strong class="bad">第{{ w.chapter }}章 · {{ w.reason }}</strong>
            <p>{{ w.eventText }}</p>
            <form class="iteration2__form" @submit.prevent="submitCausality(w.eventId)">
              <select v-model="causalityForm(w.eventId).causeEventId" data-testid="causality-cause-event">
                <option value="">起因事件（可选）</option>
                <option v-for="e in data.events.filter((x) => x.id !== w.eventId)" :key="e.id" :value="e.id">
                  第{{ e.chapter }}章：{{ e.eventText.slice(0, 30) }}
                </option>
              </select>
              <input v-model="causalityForm(w.eventId).causeText" placeholder="起因说明" data-testid="causality-cause-text" />
              <input v-model="causalityForm(w.eventId).effectText" placeholder="后果说明（可选）" />
              <button type="submit" data-testid="causality-submit">登记因果</button>
            </form>
          </article>
          <details v-if="unregisteredWarnings.length" data-testid="causality-unregistered">
            <summary>存量待登记起因 {{ unregisteredWarnings.length }} 条（点击展开逐条登记）</summary>
            <article v-for="w in unregisteredWarnings.slice(0, 20)" :key="w.eventId" class="iteration2__item">
              <strong class="warn">第{{ w.chapter }}章 · {{ w.reason }}</strong>
              <p>{{ w.eventText }}</p>
              <form class="iteration2__form" @submit.prevent="submitCausality(w.eventId)">
                <select v-model="causalityForm(w.eventId).causeEventId" data-testid="causality-cause-event">
                  <option value="">起因事件（可选）</option>
                  <option v-for="e in data.events.filter((x) => x.id !== w.eventId)" :key="e.id" :value="e.id">
                    第{{ e.chapter }}章：{{ e.eventText.slice(0, 30) }}
                  </option>
                </select>
                <input v-model="causalityForm(w.eventId).causeText" placeholder="起因说明" data-testid="causality-cause-text" />
                <input v-model="causalityForm(w.eventId).effectText" placeholder="后果说明（可选）" />
                <button type="submit" data-testid="causality-submit">登记因果</button>
              </form>
            </article>
          </details>
        </div>

        <div class="iteration2__col">
          <h4>③ 盲读评审（门槛 9 分）与重写采纳判定</h4>
          <form class="iteration2__form" @submit.prevent="submitReview">
            <input v-model="reviewForm.reviewer" placeholder="评审者（如 独立读者A）*" data-testid="review-reviewer" />
            <label>分数 <input v-model.number="reviewForm.score" type="number" min="0" max="10" step="0.1" class="iteration2__num" data-testid="review-score" /></label>
            <textarea v-model="reviewForm.issues" rows="2" placeholder="问题清单（如 压迫感不足）" data-testid="review-issues" />
            <button type="submit" :disabled="busy === 'review'" data-testid="review-submit">录入评审（所选章节）</button>
          </form>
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
          <p v-if="gateResult" data-testid="rewrite-gate-result">{{ gateResult }}</p>
        </div>

        <div class="iteration2__col">
          <h4>④ 定稿回写与伏笔临期预警（定稿至第{{ data.latestFinalChapter }}章）</h4>
          <p>
            <button type="button" :disabled="busy === 'writeback'" data-testid="writeback-submit" @click="runWriteback">
              回写所选章节定稿
            </button>
          </p>
          <p v-if="writebackResult" data-testid="writeback-result">{{ writebackResult }}</p>
          <p v-if="data.foreshadowWarnings.length === 0" class="iteration2__empty">无临期/逾期伏笔</p>
          <article v-for="w in data.foreshadowWarnings.slice(0, 8)" :key="w.threadId" class="iteration2__item">
            <strong :class="w.level === 'overdue' ? 'bad' : 'warn'">{{ w.title }}</strong>
            <p>{{ w.detail }}</p>
          </article>
        </div>

        <div class="iteration2__col">
          <h4>⑤ 脑暴启动新书（一段话）</h4>
          <textarea
            v-model="braindump"
            rows="3"
            class="iteration2__brain"
            placeholder="例：《末班车》主角是沈默，冬至夜坐上末班公交，车上有鬼，规则是报站必须应答……"
            data-testid="brainstorm-input"
          />
          <button type="button" :disabled="busy === 'brainstorm'" data-testid="brainstorm-submit" @click="runBrainstorm">脑暴建项目</button>
          <p v-if="brainstormResult" data-testid="brainstorm-result">{{ brainstormResult }}</p>
        </div>

        <div class="iteration2__col">
          <h4>⑥ 上下文预览与段落局部重写</h4>
          <form class="iteration2__form" @submit.prevent="runContextPreview">
            <input v-model="contextExtra" placeholder="额外触发文本（可选，如 引魂烛）" data-testid="context-extra" />
            <button type="submit" :disabled="busy === 'context'" data-testid="context-submit">预览所选章节上下文</button>
          </form>
          <div v-if="contextPreview" data-testid="context-result">
            <p>第{{ contextPreview.chapter }}章触发台账 {{ contextPreview.triggeredKnowledge.length }} 条：</p>
            <p v-for="h in contextPreview.triggeredKnowledge" :key="h.entry.id">
              [{{ h.matchedKeyword }}] {{ h.entry.factKey }}：{{ h.entry.fact }}
            </p>
            <p>写手可见规则 {{ contextPreview.writerVisibleRules.length }} 条：{{ contextPreview.writerVisibleRules.map((r) => r.title).join('、') || '无' }}</p>
            <p class="iteration2__empty">{{ contextPreview.note }}</p>
          </div>
          <form class="iteration2__form" @submit.prevent="runParagraphRewrite">
            <label>
              草稿段落
              <select v-model.number="paragraphIndex" data-testid="paragraph-select">
                <option v-for="(p, i) in draftParagraphs" :key="i" :value="i">
                  第{{ i + 1 }}段：{{ p.slice(0, 30) }}
                </option>
              </select>
            </label>
            <p v-if="draftParagraphs.length === 0" class="iteration2__empty">所选章节暂无草稿，段落重写只作用于草稿</p>
            <textarea v-model="replacement" rows="3" placeholder="替换文本（只改草稿，先自动快照，定稿不动）" data-testid="paragraph-replacement" />
            <button type="submit" :disabled="busy === 'rewrite' || draftParagraphs.length === 0" data-testid="paragraph-submit">重写该段</button>
          </form>
          <p v-if="rewriteResult" data-testid="paragraph-result">{{ rewriteResult }}</p>
        </div>

        <div class="iteration2__col">
          <h4>⑦ 版本库（快照 / 对比 / 回滚）</h4>
          <form class="iteration2__form" @submit.prevent="runCreateVersion">
            <select v-model="versionSource" data-testid="version-source">
              <option value="Draft">草稿</option>
              <option value="Final">定稿</option>
            </select>
            <input v-model="versionLabel" placeholder="快照标签（如 微调前）" data-testid="version-label" />
            <button type="submit" :disabled="busy === 'snapshot'" data-testid="version-create">创建快照（所选章节）</button>
          </form>
          <p v-if="versionsLoading" class="iteration2__empty" role="status" data-testid="version-loading">版本列表加载中…</p>
          <p v-else-if="versions.length === 0" class="iteration2__empty">所选章节暂无版本快照</p>
          <article v-for="v in versions" :key="v.id" class="iteration2__item" data-testid="version-item">
            <strong>{{ v.label || '未命名快照' }}</strong>
            <p>
              {{ v.source === 'Final' ? '定稿' : '草稿' }} · {{ v.length }} 字 · {{ v.hash }} ·
              {{ new Date(v.createdAt).toLocaleString() }}
            </p>
            <p>
              <label><input v-model="diffA" type="radio" :value="v.id" data-testid="version-diff-a" /> 对比 A</label>
              <label><input v-model="diffB" type="radio" :value="v.id" data-testid="version-diff-b" /> 对比 B</label>
              <button type="button" data-testid="version-rollback" @click="runRollback(v)">回滚到此版</button>
            </p>
          </article>
          <p>
            <button type="button" :disabled="busy === 'diff'" data-testid="version-diff-submit" @click="runDiff">对比 A/B 版本</button>
            回滚目标
            <select v-model="rollbackTarget" data-testid="rollback-target">
              <option value="Draft">草稿</option>
              <option value="Final">定稿</option>
            </select>
            <label v-if="rollbackTarget === 'Final'">
              <input v-model="confirmFinalRollback" type="checkbox" data-testid="rollback-confirm-final" /> 确认覆盖定稿
            </label>
          </p>
          <div v-if="diffResult" data-testid="version-diff-result">
            <p>新增 {{ diffResult.added }} 段，删除 {{ diffResult.removed }} 段</p>
            <p v-for="(l, i) in diffResult.lines" :key="i" :class="l.kind === 'added' ? 'ok' : 'bad'">
              {{ l.kind === 'added' ? '+' : '-' }} {{ l.text }}
            </p>
          </div>
          <p v-if="versionResult" data-testid="version-result">{{ versionResult }}</p>
        </div>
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
.iteration2__body { padding: 4px 14px 14px; }
.iteration2__toolbar { display: flex; flex-wrap: wrap; gap: 12px; align-items: center; font-size: 13px; }
.iteration2__notice { color: #15803d; }
.iteration2__grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(300px, 1fr));
  gap: 16px;
}
.iteration2__col h4 { margin: 6px 0 8px; font-size: 14px; }
.iteration2__item { margin-bottom: 10px; font-size: 13px; }
.iteration2__item p { margin: 3px 0; }
.iteration2__empty { opacity: 0.65; font-size: 13px; }
.iteration2__num { width: 64px; }
.iteration2__brain { width: 100%; box-sizing: border-box; }
.iteration2__form { display: grid; gap: 6px; margin-bottom: 10px; font-size: 13px; }
.iteration2__form input,
.iteration2__form textarea,
.iteration2__form select { box-sizing: border-box; max-width: 100%; }
.ok { color: #15803d; }
.warn { color: #b45309; }
.bad { color: #b91c1c; }
</style>
