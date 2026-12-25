<script setup lang="ts">
import { computed, ref, watch, nextTick } from 'vue'
import {
  getChapterDraftRuns, getChapterDraftTrace,
  type ChapterDraftRun, type ChapterDraftTask, type ChapterDraftTraceDetails,
} from '@/api/chapters'
import AppButton from '@/components/base/AppButton.vue'

const props = defineProps<{ projectId: string; chapterId: string; latestTask: ChapterDraftTask | null
  currentId?: string; currentHash?: string; requestedId?: string
}>()
const expanded = ref(false)
const runs = ref<ChapterDraftRun[]>([])
const pageOffset = ref(0)
const newerOffset = ref<number | null>(null)
const olderOffset = ref<number | null>(null)
const selected = ref('')
const filter = ref('')
const webRevision: string = import.meta.env.VITE_BUILD_REVISION || 'local'
const apiRevision = ref('')
const panel = ref<HTMLDetailsElement>()
const targetOffset = ref(0)
const hashes = ref<Record<number, string>>({})
const details = ref<ChapterDraftTraceDetails | null>(null)
const loadingRuns = ref(false)
const loadingDetails = ref(false)
const runsError = ref('')
const detailsError = ref('')
let runsRequest = 0
let detailsRequest = 0

const statusLabels: Record<string, string> = {
  Pending: '排队中', Running: '进行中', Completed: '完成', Failed: '失败',
  Interrupted: '中断', Passed: '通过', Rejected: '未通过', Unavailable: '校验不可用',
}
const findingLabels: Record<string, string> = {
  supported: '已落实', missing: '未落实', contradicted: '原文矛盾', uncertain: '证据有歧义',
}
const selectedEvidenceReasons: Record<string, string> = {
  SCOPE_OR_COVERAGE_MISSING: '候选段落覆盖不完整',
  SOURCE_ANCHOR_OR_CLASSIFICATION_INVALID: '旧事与本章新事的归类或出处不清',
  SOURCE_NOT_SUPPORTED: '这项承接说法未获前章支持',
  SOURCE_NOT_FOUND: '短引无法定位到前章定稿',
  COMPLETE_QUOTE_MISMATCH: '声称的完整引文与前章不同',
  RECEIPT_UNCONFIRMED: '没有收到可核对的审读回执',
}
const stepLabels: Record<string, string> = {
  Prepare: '任务准备', ContractBuild: '章节计划', TokenBudget: '预算分配',
  CharacterContext: '角色取材', TimelineContext: '时间线', WorldRuleContext: '世界规则',
  ContinuityContext: '前文承接', FactContext: '事实与伏笔', NovelContext: '原著取材',
  PromptCompile: '提示词编译', ScenePlan: '场景规划', ParagraphReview: '分段审读', LlmGenerate: '正文生成', StructuralValidate: '结构校验',
  SemanticJudge: '语义评审', TargetedRepair: '定向修复', SummaryGround: '摘要核对', SelectedSourceEvidence: '前章出处核对', Commit: '草稿保存',
}
const fieldLabels: Record<string, string> = {
  scene_goal: '章节目标', plan_summary: '章纲', must_include_points: '必写要点', conflict: '冲突',
  emotion_curve: '情绪曲线', chapter_boundary: '章节边界', character_cards: '角色卡',
  world_rules: '世界规则', previous_chapter_tail: '前文', character_states: '角色与世界状态',
  immutable_facts: '不可变事实', recent_soft_states: '近期软状态', active_plot_threads: '活跃伏笔',
  style_requirement: '文风', timeline_events: '时间线',
}
const dimensions: Record<string, string> = {
  goal_adherence: '目标完成度', character_fidelity: '角色一致性', temporal_boundary: '时间边界',
  continuity: '前文承接', reveal_compliance: '揭示边界', must_include_points: '必写要点',
}

const trace = computed(() => details.value?.trace)
const task = computed(() => details.value?.task)
const lastStep = computed(() => trace.value?.steps.at(-1))
const lastReview = computed(() => trace.value?.reviews.at(-1))
const missingFields = computed(() => trace.value?.writerInput?.fields.filter(field =>
  field.hasValue && !field.inTemplate && field.key in fieldLabels,
) ?? [])
const missingPoints = computed(() => lastReview.value?.mustInclude.filter(point =>
  point.met !== true || !point.evidenceFound,
) ?? [])
const diagnosis = computed(() => {
  if (task.value?.postProcessingWarning) return task.value.postProcessingWarning
  if (task.value?.status !== 'Failed') return ''
  if (task.value.failureCode === 'VALIDATION_UNAVAILABLE') {
    const reviews = trace.value?.reviews ?? []
    const last = reviews[reviews.length - 1]
    const sameDraft = last?.textHash
      ? reviews.filter(r => r.textHash === last.textHash && r.round === last.round) : []
    if (sameDraft.some(r => r.mustInclude.some(p => p.met === false || p.literalMatched === false)))
      return '评审未完成，但已有要点被判为未落实或矛盾。请逐项核对下方同稿评审记录，未核验项暂不改写。'
    if (sameDraft.some(r => r.mustInclude.some(p => p.met == null || (p.met && !p.evidenceFound))))
      return '部分要点的正文证据未核实，请先核对引文。系统未据此改写原稿。'
    return '评审未返回可用结果，请查看错误说明。'
  }
  if (task.value.failureCode === 'CHAPTER_CHANGED') return '章节或前文在执行期间已变化。请核对下方记录的依据。'
  if (task.value.failureCode !== 'VALIDATION_REJECTED') return ''
  if (missingFields.value.length) return '部分已加载的资料未进入写作模板。请先核对写作输入，再检查候选稿。'
  if (missingPoints.value.length) return '评审有必写要点未通过证据核对。请对照下方原文复核。'
  return '候选稿未通过语义评审。请查看评审分数与拦截项。'
})

const stepNames: Record<string, string> = {
  events: '章节事件', characters: '角色一致性', style: '文风一致性', facts: '剧情事实', threads: '伏笔追踪',
}
const textFor = (round: number) => round === 0 ? trace.value?.originalDraft
  : trace.value?.repairs.find(item => item.round === round)?.output
// Recompute only from the two snapshots of this task. A rewritten quote
// calls for a new reading, it does not imply that an event was omitted.
const repairChanges = computed(() => (trace.value?.repairs ?? []).flatMap(repair => {
  const before = textFor(repair.round - 1)
  const after = repair.output
  if (!before || !after) return []
  const review = trace.value?.reviews.filter(r => r.round === repair.round - 1).at(-1)
  const changed = (review?.mustInclude ?? []).filter(point => {
    if (!point.met || !point.evidenceFound) return false
    const excerpts = point.evidenceExcerpts?.length ? point.evidenceExcerpts : point.evidence ? [point.evidence] : []
    return excerpts.some(s => !!s && before.includes(s) && !after.includes(s))
  }).map(point => point.index)
  const sentences = before.replace(/\s/g, '').split(/[。？！!?]+/).filter(s => Array.from(s).length >= 10)
  const updated = after.replace(/\s/g, '')
  return [{ round: repair.round, retained: sentences.filter(s => updated.includes(s)).length,
    total: sentences.length, changed }]
}))
const selectedText = computed(() => details.value?.candidateText ||
  trace.value?.repairs.filter(item => item.output).at(-1)?.output || trace.value?.originalDraft)
const selectedHash = computed(() => hashes.value[trace.value?.repairs.filter(item => item.output).at(-1)?.round ?? 0])
const foreignWords = computed(() => {
  const find = (text: string | undefined, source: string) =>
    Array.from((text ?? '').matchAll(/[A-Za-z]{3,}/g), match => source + ' 第 ' + ((match.index ?? 0) + 1) + ' 字符 · ' + match[0])
  return [...find(selectedText.value, '正文'), ...find(trace.value?.savedSummary, '摘要')]
})
const failure = (e: unknown) => {
  const error = e as { message?: string; response?: { status?: number; data?: { errorMessage?: string } } }
  return [error.response?.status, error.response?.data?.errorMessage || error.message || '请求失败'].filter(Boolean).join(' · ')
}

async function loadRuns(offset = pageOffset.value, preferred = selected.value) {
  const requestId = ++runsRequest
  targetOffset.value = offset
  loadingRuns.value = true
  runsError.value = ''
  try {
    const result = await getChapterDraftRuns(props.projectId, props.chapterId, offset, filter.value)
    if (requestId !== runsRequest) return
    apiRevision.value = result.apiRevision ?? ''
    pageOffset.value = offset
    newerOffset.value = result.newerOffset
    olderOffset.value = result.olderOffset
    runs.value = result.runs
    if (!preferred && !selected.value) selected.value = result.runs[0]?.id ?? ''
  } catch (error) {
    if (requestId === runsRequest) runsError.value = failure(error)
  } finally {
    if (requestId === runsRequest) loadingRuns.value = false
  }
}

async function loadDetails() {
  const id = selected.value
  const requestId = ++detailsRequest
  details.value = null
  hashes.value = {}
  detailsError.value = ''
  loadingDetails.value = !!id
  if (!id) return
  try {
    const result = await getChapterDraftTrace(props.projectId, props.chapterId, id)
    if (requestId !== detailsRequest || id !== selected.value) return
    if (result.task.id !== id) throw new Error('任务编号不匹配，请刷新重试')
    details.value = result
    loadingDetails.value = false
    if (result.trace && globalThis.crypto?.subtle) {
      const texts = [{ round: 0, output: result.trace.originalDraft }, ...result.trace.repairs]
      const values: Record<number, string> = {}
      for (const { round, output } of texts) {
        if (!output) continue
        const bytes = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(output))
        values[round] = Array.from(new Uint8Array(bytes), b => b.toString(16).padStart(2, '0')).join('').toUpperCase()
      }
      if (requestId === detailsRequest) hashes.value = values
    }
  } catch (error) {
    if (requestId === detailsRequest) detailsError.value = failure(error)
  } finally {
    if (requestId === detailsRequest) loadingDetails.value = false
  }
}

function choose(id: string) {
  if (selected.value === id) void loadDetails()
  else selected.value = id
}
function changePage(offset: number) {
  selected.value = ''
  runs.value = []
  void loadRuns(offset, '')
}
function focusTask(id?: string) {
  filter.value = ''
  const target = id || props.currentId || props.latestTask?.id || ''
  choose(target)
  void loadRuns(0, target)
}
function toggle(event: Event) {
  expanded.value = (event.currentTarget as HTMLDetailsElement).open
  if (expanded.value) {
    if (!selected.value) focusTask(props.requestedId)
    else { void loadRuns(); void loadDetails() }
  }
}
watch(selected, () => { void loadDetails() }, { flush: 'sync' })
watch(() => props.requestedId, async id => {
  if (!id) return
  await nextTick()
  if (panel.value?.open) focusTask(id)
  else if (panel.value) { selected.value = ''; panel.value.open = true }
  panel.value?.scrollIntoView({ block: 'nearest' })
}, { immediate: true })
watch([() => props.latestTask?.id, () => props.latestTask?.status, () => props.latestTask?.postProcessingPending,
  () => props.currentId], (values, old) => {
  // Follow the default task across retries, including while the panel is closed.
  const wasDefault = selected.value === (old[3] || old[0])
  if (wasDefault && !props.requestedId && !filter.value && !pageOffset.value &&
    (values[3] || values[0]) !== (old[3] || old[0])) {
    if (expanded.value) return focusTask()
    selected.value = ''
    return
  }
  if (!expanded.value) return
  if (!pageOffset.value) void loadRuns()
  if (selected.value === props.latestTask?.id) void loadDetails()
})
</script>

<template>
  <details ref="panel" class="draft-trace" @toggle="toggle">
    <summary>本次依据与生成历史 · {{ currentId ? '当前草稿 ' + currentId.slice(0, 8) : '当前草稿无生成来源' }}</summary>
    <div class="trace-content">
      <p>网页版本 <code>{{ webRevision.slice(0, 12) }}</code> · 接口版本 <code>{{ apiRevision.slice(0, 12) || '未记录' }}</code>
        <strong v-if="webRevision !== 'local' && apiRevision && webRevision !== apiRevision"> · 版本不同，请先核对部署</strong>
      </p>
      <div class="trace-toolbar">
        <AppButton v-if="currentId" size="sm" variant="secondary" @click="focusTask(currentId)">当前稿</AppButton>
        <AppButton v-if="latestTask && latestTask.id !== currentId" size="sm" variant="ghost" @click="focusTask(latestTask.id)">最近任务 {{ latestTask.id.slice(0, 8) }}</AppButton>
        <select v-model="filter" aria-label="按任务状态筛选" @change="changePage(0)">
          <option value="">所有状态</option>
          <option v-for="state in ['Completed', 'Failed', 'Running', 'Pending']" :key="state" :value="state">{{ statusLabels[state] }}</option>
        </select>
        <label for="draft-trace-run">生成记录</label>
        <select id="draft-trace-run" v-model="selected" :disabled="loadingRuns">
          <option v-if="selected && !runs.some(r => r.id === selected)" disabled :value="selected">{{ selected.slice(0, 8) }} · 列表外的指定任务</option>
          <option v-for="run in runs" :key="run.id" :value="run.id">
            {{ run.id.slice(0, 8) }} · {{ new Date(run.createdAt).toLocaleString() }} · {{ statusLabels[run.status] ?? run.status }}
          </option>
        </select>
        <AppButton v-if="newerOffset != null" :disabled="loadingRuns" variant="ghost" size="sm" @click="changePage(newerOffset)">较新记录</AppButton>
        <AppButton v-if="olderOffset != null" :disabled="loadingRuns" variant="ghost" size="sm" @click="changePage(olderOffset)">更早记录</AppButton>
        <AppButton variant="ghost" size="sm" @click="loadRuns(); loadDetails()">刷新</AppButton>
      </div>
      <p v-if="runsError" role="alert">读取生成记录失败 · {{ runsError }} <button type="button" @click="loadRuns(targetOffset)">重试</button></p>
      <p v-else-if="loadingRuns" role="status">正在读取生成记录…</p>
      <p v-else-if="!runs.length">没有符合条件的记录。</p>
      <p v-if="detailsError" role="alert">读取 {{ selected.slice(0, 8) }} 失败 · {{ detailsError }} <button type="button" @click="loadDetails">重试</button></p>
      <p v-else-if="loadingDetails" role="status">正在读取任务 {{ selected.slice(0, 8) }}…</p>
      <template v-if="task">
        <p><strong>{{ task.id === currentId ? '当前草稿来源' : '历史任务' }} · {{ task.id }}</strong>
          · {{ new Date(task.createdAt).toLocaleString() }}</p>
        <p v-if="task.id === currentId && currentHash && selectedHash && currentHash !== selectedHash" role="alert">
          当前正文和该任务的候选稿不同，以下仅展示该任务的记录。
        </p>
        <p v-if="lastReview">{{ lastReview.recheckedIndexes?.length ? '首轮模型均分' : '末次模型均分' }} {{ lastReview.overallScore?.toFixed(2) ?? '未记录' }} · 程序结论 {{ statusLabels[lastReview.status] ?? lastReview.status }}</p>
        <details v-if="repairChanges.length">
          <summary>修复改动范围</summary>
          <p v-for="change in repairChanges" :key="change.round">
            第 {{ change.round }} 轮 · 修复前较长句段保留 {{ change.retained }}/{{ change.total }}
            <span v-if="change.changed.length"> · 旧引文有变化的要点 {{ change.changed.join('、') }}，请核对新证据</span>
          </p>
          <p>去空白后按句末标点分隔，统计至少 10 字的句段能否在修复后逐字找到。改写比例不能代替情节核对。</p>
        </details>
        <p v-if="!selectedText">此任务未留存正文。</p>
        <p v-if="!trace?.reviews.length">未记录逐轮评分、评审输入和引文。</p>
        <p v-if="selectedText" class="trace-lines">实际结尾 · {{ selectedText.trimEnd().slice(-90) }}</p>
        <details v-if="foreignWords.length"><summary>英文片段提示（{{ foreignWords.length }}）</summary>
          <p v-for="word in foreignWords" :key="word">{{ word }}</p>
        </details>
        <p><strong>{{ statusLabels[task.status] ?? task.status }}</strong>
          <span v-if="lastStep"> · {{ stepLabels[lastStep.step] ?? lastStep.step }}</span>
          <span v-else-if="task.stage"> · {{ task.stage }}</span>
          <span v-if="task.failureCode"> · {{ task.failureCode }}</span>
        </p>
        <p v-if="diagnosis"><strong>{{ diagnosis }}</strong></p>
        <p v-if="task.errorMessage">{{ task.errorMessage }}</p>
        <p v-if="task.traceWarning" role="status">{{ task.traceWarning }}</p>
        <p v-if="task.postProcessingPending">正文已保存，正在提取剧情记忆。</p>
        <p v-if="task.provider || task.model">模型 {{ task.provider }} {{ task.model }}</p>
        <p v-if="!trace">这次任务没有可用的输入快照。任务可能发生于记录功能上线前，或未进入写作流程。</p>
        <details v-if="details?.candidateText && trace && details.candidateText !== (trace.repairs.filter(r => r.output).at(-1)?.output || trace.originalDraft)" open>
          <summary>该任务另存的候选正文 · 与最后一个快照不同</summary>
          <pre>{{ details.candidateText }}</pre>
        </details>
        <pre v-if="!trace && details?.candidateText">{{ details.candidateText }}</pre>
      </template>

      <template v-if="trace">
        <details v-if="trace.selectedSourceEvidence" :open="trace.selectedSourceEvidence.state === 'HOLD'">
          <summary>前章出处核对 · {{ trace.selectedSourceEvidence.state === 'PASS' ? '通过' : '待人工核查' }}</summary>
          <p v-if="trace.selectedSourceEvidence.state === 'HOLD'">未将这个候选保存为活稿。请查看原任务，不要重复提交。</p>
          <p v-if="trace.selectedSourceEvidence.state === 'HOLD'">核对结果：{{ selectedEvidenceReasons[trace.selectedSourceEvidence.reason] ?? '不能确认前章依据' }}</p>
          <p v-if="trace.selectedSourceEvidence.pin">来源为第 {{ trace.selectedSourceEvidence.pin.sourceNumber }} 章已采用定稿。</p>
          <p v-if="trace.selectedSourceEvidence.coverage">已检查 {{ trace.selectedSourceEvidence.coverage.length }} 段。出处通过不等于已经采用。</p>
          <ul v-if="trace.selectedSourceEvidence.coverage?.some(row => row.claims.length)">
            <li v-for="row in trace.selectedSourceEvidence.coverage.filter(r => r.claims.length)" :key="row.index">
              候选第 {{ row.index + 1 }} 段；对应前章位置
              {{ row.claims.map(c => (c.sourceStart + 1) + '–' + (c.sourceStart + c.sourceLength)).join('、') }}
            </li>
          </ul>
        </details>
        <details>
          <summary>章计划与前文</summary>
          <p>运行版本 <code>{{ trace.buildVersion }}</code></p>
          <p v-if="trace.chapterVersion != null">章节版本 {{ trace.chapterVersion }}</p>
          <p v-if="trace.contract?.sceneGoal">{{ trace.contract.sceneGoal }}</p>
          <p v-if="trace.contract?.planSummary">{{ trace.contract.planSummary }}</p>
          <p v-if="trace.contract?.conflict">冲突 · {{ trace.contract.conflict }}</p>
          <p v-if="trace.contract?.emotionCurve">情绪曲线 · {{ trace.contract.emotionCurve }}</p>
          <p v-if="trace.contract?.boundaryInstruction" class="trace-lines">{{ trace.contract.boundaryInstruction }}</p>
          <ol v-if="trace.contract?.mustIncludePoints?.length">
            <li v-for="(point, index) in trace.contract.mustIncludePoints" :key="index">{{ point }}</li>
          </ol>
          <template v-if="trace.contract?.continuationSource">
            <p>前文 · 第 {{ trace.contract.continuationSource.number }} 章 {{ trace.contract.continuationSource.title }}
              · {{ trace.contract.continuationSource.isFinal ? '定稿' : '草稿' }}</p>
            <p>正文校验值 <code>{{ trace.contract.continuationSource.textHash }}</code></p>
          </template>
          <p v-else>本次任务未记录前文章节依据。</p>
        </details>

        <details>
          <summary>写作输入与取材</summary>
          <template v-if="trace.writerInput">
            <p>{{ trace.writerInput.template }} · {{ trace.writerInput.templateVersion }}
              · 预计 {{ trace.writerInput.estimatedTokens }} tokens
              <span v-if="trace.writerInput.tokenBudget != null"> / 预算 {{ trace.writerInput.tokenBudget }}</span>
            </p>
            <p>模板校验值 <code>{{ trace.writerInput.templateHash }}</code></p>
            <p v-if="!trace.writerRequested">已编译提示词，尚未调用写手。</p>
            <p v-else-if="!trace.writerResponded">已记录写作请求，未收到模型响应。</p>
            <p v-else>模型用量 · 输入 {{ trace.writerInputTokens || '未报告' }} · 输出 {{ trace.writerOutputTokens || '未报告' }}</p>
            <ul v-if="missingFields.length">
              <li v-for="field in missingFields" :key="field.key">模板未引用{{ fieldLabels[field.key] }}</li>
            </ul>
            <details>
              <summary>查看输入字段</summary>
              <ul>
                <li v-for="field in trace.writerInput.fields.filter(field => field.inTemplate || field.hasValue)" :key="field.key">
                  {{ fieldLabels[field.key] ?? field.key }}
                  · {{ !field.inTemplate ? '已有资料，模板未引用' : field.hasValue ? '有值' : '空' }}
                </li>
              </ul>
            </details>
            <details>
              <summary>查看完整提示词</summary>
              <p>系统提示词</p><pre>{{ trace.writerInput.systemPrompt }}</pre>
              <p>用户提示词</p><pre>{{ trace.writerInput.userPrompt }}</pre>
            </details>
          </template>
          <p v-else>流程未留下已编译的写作输入。</p>
          <p v-for="note in trace.materialNotes" :key="note">{{ note }}</p>
          <ul v-if="trace.materials.length">
            <li v-for="material in trace.materials" :key="material.kind + material.id">
              {{ material.label }} · {{ material.kind === 'PlotThread' ? '伏笔' : material.kind }} · {{ material.reason }}
              <span v-if="material.promptField"> · {{ fieldLabels[material.promptField] ?? material.promptField }}</span>
            </li>
          </ul>
        </details>

        <details v-for="audit in trace.paragraphAudits" :key="audit.round" :open="audit.issues.length > 0 || !audit.complete">
          <summary>分段审读 · {{ audit.round ? '修订稿 ' + audit.round : '初稿' }} · {{ audit.reviewed }}/{{ audit.total }} 段</summary>
          <p v-if="!audit.complete">段落或引文未核实，已停止自动修改。</p>
          <p v-else-if="!audit.issues.length">本次未标出段落问题。整章结论见语义评审。</p>
          <section v-for="(issue, i) in audit.issues" :key="i">
            <strong>第 {{ issue.paragraph }} 段 · {{ issue.kind === 'style' ? '文学建议' : issue.kind === 'conflict' ? '要点冲突' : '待核实' }}</strong>
            <span v-if="issue.point"> · 要点 {{ issue.point }}</span>
            <blockquote v-if="hashes[audit.round] === audit.textHash">{{ issue.quote }}</blockquote>
            <p v-else>版本指纹尚未匹配，暂不展示引文。</p>
            <p>{{ issue.reason }}</p>
          </section>
        </details>

        <details v-if="trace.originalDraft || trace.repairs.length">
          <summary>本任务正文与修复</summary>
          <p v-if="trace.savedTextHash">保存版本 SHA-256 · <code>{{ trace.savedTextHash }}</code></p>
          <p v-if="trace.savedSummary">摘要 · {{ trace.savedSummary }}</p>
          <p v-if="trace.originalDraft">初稿</p>
          <pre v-if="trace.originalDraft">{{ trace.originalDraft }}</pre>
          <template v-for="repair in trace.repairs" :key="repair.round">
            <p>第 {{ repair.round }} 轮修复</p>
            <p v-if="repair.instruction" class="trace-lines">{{ repair.instruction }}</p>
            <details v-if="repair.userPrompt"><summary>修复提示词</summary><pre>{{ repair.systemPrompt }}</pre><pre>{{ repair.userPrompt }}</pre></details>
            <p v-else>修复提示词未记录。</p>
            <pre v-if="repair.output">{{ repair.output }}</pre>
            <p v-if="repair.output && repair.error">{{ repair.error }}</p>
            <p v-if="!repair.output">{{ repair.error || '未取得修复后的正文。' }}</p>
            <p v-if="repair.sourceTextHash">修复前正文指纹 · <code>{{ repair.sourceTextHash }}</code></p>
          </template>
        </details>

        <details v-if="trace.postProcessing?.length">
          <summary>本稿后处理 · 事件与一致性建议</summary>
          <section v-for="row in trace.postProcessing" :key="row.step">
            <strong>{{ stepNames[row.step] }} · {{ row.archived ? '迟到结果，仅归档' : '已处理' }}</strong>
            <p>任务 {{ row.taskId.slice(0, 8) }} · 正文 {{ row.textHash.slice(0, 12) }}</p>
            <p v-for="(item, n) in row.items" :key="n">{{ item.title }} · {{ item.detail }}
              <span v-if="item.excerpt">{{ selectedText?.includes(item.excerpt) ? '原文可定位' : '模型摘录未核实' }} · {{ item.excerpt }}</span>
            </p>
          </section>
        </details>
        <p v-else-if="!task?.postProcessingPending">未记录可归属到本任务的后处理明细。</p>
        <details v-if="trace.reviews.length || trace.structuralIssues.length" open>
          <summary>评审证据</summary>
          <p>引文定位只确认原句存在。请另核对谁实施了动作、位置、前因和结果。</p>
          <ul v-if="trace.structuralIssues.length">
            <li v-for="issue in trace.structuralIssues" :key="issue">{{ issue }}</li>
          </ul>
          <section v-for="review in trace.reviews" :key="`${review.round}-${review.attempt ?? 1}`">
            <p><strong>{{ review.round === 0 ? '初稿评审' : `第 ${review.round} 轮复审` }}</strong>
              · {{ statusLabels[review.status] ?? review.status }}
              <span v-if="(review.attempt ?? 1) > 1"> · {{ review.recheckedIndexes?.length ? '同稿复核合并结果' : '同稿重审' }}</span>
              <span v-if="review.overallScore != null"> · 综合分 {{ Number(review.overallScore.toFixed(6)) }}</span>
            </p>
            <p>第 {{ review.attempt ?? 1 }} 次评审 · {{ review.reviewModel || '评审模型未记录' }} · {{ review.ruleVersion || '规则版本未记录' }}</p>
            <p>正文 SHA-256 · <code>{{ review.textHash || hashes[review.round] || '未记录' }}</code>
              <span v-if="!review.textHash && hashes[review.round]">（由本轮历史正文重算）</span>
            </p>
            <strong v-if="review.textHash && hashes[review.round] && review.textHash !== hashes[review.round]" role="alert">正文指纹不匹配，请勿采信本轮引文。</strong>
            <details v-if="textFor(review.round)"><summary>本轮实际评审正文</summary><pre>{{ textFor(review.round) }}</pre></details>
            <p v-else>本轮正文缺失，无法复核引文。</p>
            <p v-if="review.modelEvidence" class="trace-lines">模型自述 · {{ review.modelEvidence }}</p>
            <p v-if="!review.programChecks && review.evidence" class="trace-lines">历史记录（未拆分模型与程序判断） · {{ review.evidence }}</p>
            <p v-for="reason in review.programChecks" :key="reason">程序核验 · {{ reason }}</p>
            <ul v-if="review.scores.length">
              <li v-for="score in review.scores" :key="score.dimension">
                {{ dimensions[score.dimension] ?? score.dimension }} {{ score.score }}
                <strong v-if="score.blocking"> · 拦截</strong>
                <span v-if="score.evidence"> · {{ score.evidence }}</span>
              </li>
            </ul>
            <ol v-if="review.mustInclude.length">
              <li v-for="point in review.mustInclude" :key="point.index">
                {{ trace.contract?.mustIncludePoints?.[point.index - 1] ?? `要点 ${point.index}` }}
                · {{ point.met == null ? (point.finding === 'uncertain' ? '证据有歧义' : '缺少可核验结论') : !point.met ? (point.finding === 'contradicted' ? '评审判定原文矛盾' : '评审判定未落实') : point.evidenceFound ? '模型判定已落实，记录显示引文通过' : '评审判定已落实，原文证据无法定位' }}
                <strong v-if="review.recheckedIndexes?.length"> · {{ review.recheckedIndexes.includes(point.index) ? '本次复核' : '沿用首轮' }}</strong>
                <p v-if="point.modelFinding && (point.modelFinding !== point.finding || point.modelReason !== point.reason)">
                  模型原判 · {{ findingLabels[point.modelFinding] ?? point.modelFinding }}<span v-if="point.modelReason"> · {{ point.modelReason }}</span>
                </p>
                <p v-if="point.reason">{{ point.modelFinding && point.modelFinding !== point.finding ? '程序核验' : '评审依据' }} · {{ point.reason }}</p>
                <p v-if="point.quotesRestored">评审摘录使用了直引号，下方按唯一匹配位置显示正文原句。</p>
                <strong v-if="point.requirement"> · {{ point.requirement }}{{ point.literalMatched ? '符合' : '不符合' }}</strong>
                <template v-for="(excerpt, index) in point.evidenceExcerpts?.length ? point.evidenceExcerpts : point.evidence ? [point.evidence] : []" :key="index">
                  <blockquote v-if="textFor(review.round)?.includes(excerpt) && (!review.textHash || review.textHash === hashes[review.round])">
                    第 {{ (textFor(review.round)?.indexOf(excerpt) ?? -1) + 1 }} 字符 · {{ excerpt }}
                  </blockquote>
                  <p v-else>模型摘录未核实 · {{ excerpt }}</p>
                </template>
              </li>
            </ol>
            <p v-if="review.repairInstruction" class="trace-lines">{{ review.repairInstruction }}</p>
            <details>
              <summary>查看评审提示词</summary>
              <pre>{{ review.systemPrompt }}</pre>
              <pre>{{ review.userPrompt }}</pre>
            </details>
          </section>
        </details>

        <details v-if="trace.steps.length">
          <summary>执行步骤</summary>
          <ol>
            <li v-for="(step, index) in trace.steps" :key="index">
              {{ stepLabels[step.step] ?? step.step }} · {{ statusLabels[step.status] ?? step.status }}
              <span v-if="step.durationMs != null"> · {{ step.durationMs }} 毫秒</span>
            </li>
          </ol>
        </details>
      </template>
    </div>
  </details>
</template>

<style scoped>
.draft-trace {
  border: 1px solid var(--color-border, #d8dce3);
  border-radius: 8px;
  padding: 12px 14px;
  overflow-wrap: anywhere;
}
summary { cursor: pointer; font-weight: 600; }
.trace-content { margin-top: 12px; }
.trace-content > details { margin-top: 12px; }
.trace-toolbar { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.trace-toolbar select { max-width: 100%; padding: 6px; color: inherit; background: var(--color-bg, Canvas); border: 1px solid var(--color-border, #aaa); border-radius: 6px; }
.draft-trace { margin-bottom: 14px; }
.trace-content section { margin-block: 12px; border-top: 1px solid var(--color-border, #ddd); }
.trace-content p { margin: 8px 0; line-height: 1.6; }
pre {
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  max-height: 24rem;
  overflow: auto;
  background: var(--color-bg-soft, #f4f5f7);
  color: var(--color-text, #30343b);
  border-radius: 6px;
  padding: 10px;
}
.trace-lines { white-space: pre-wrap; }
blockquote { margin: 4px 0 8px; padding-left: 10px; border-left: 2px solid currentColor; }
</style>
