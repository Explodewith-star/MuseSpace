<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import {
  getChapterDraftRuns, getChapterDraftTrace,
  type ChapterDraftRun, type ChapterDraftTask, type ChapterDraftTraceDetails,
} from '@/api/chapters'
import AppButton from '@/components/base/AppButton.vue'

const props = defineProps<{ projectId: string; chapterId: string; latestTask: ChapterDraftTask | null }>()
const expanded = ref(false)
const runs = ref<ChapterDraftRun[]>([])
const pageOffset = ref(0)
const newerOffset = ref<number | null>(null)
const olderOffset = ref<number | null>(null)
const selected = ref('')
const followLatest = ref(true)
const details = ref<ChapterDraftTraceDetails | null>(null)
const loadingRuns = ref(false)
const loadingDetails = ref(false)
const runsError = ref(false)
const detailsError = ref(false)
let runsRequest = 0
let detailsRequest = 0

const statusLabels: Record<string, string> = {
  Pending: '排队中', Running: '进行中', Completed: '完成', Failed: '失败',
  Interrupted: '中断', Passed: '通过', Rejected: '未通过', Unavailable: '校验不可用',
}
const stepLabels: Record<string, string> = {
  Prepare: '任务准备', ContractBuild: '章节计划', TokenBudget: '预算分配',
  CharacterContext: '角色取材', TimelineContext: '时间线', WorldRuleContext: '世界规则',
  ContinuityContext: '前文承接', FactContext: '事实与伏笔', NovelContext: '原著取材',
  PromptCompile: '提示词编译', LlmGenerate: '正文生成', StructuralValidate: '结构校验',
  SemanticJudge: '语义评审', TargetedRepair: '定向修复', SummaryGround: '摘要核对', Commit: '草稿保存',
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
  if (task.value.failureCode === 'VALIDATION_UNAVAILABLE') return '评审没有返回可用结论。请查看此次评审的错误说明。'
  if (task.value.failureCode === 'CHAPTER_CHANGED') return '章节或前文在执行期间已变化。请核对下方记录的依据。'
  if (task.value.failureCode !== 'VALIDATION_REJECTED') return ''
  if (missingFields.value.length) return '部分已加载的资料未进入写作模板。请先核对写作输入，再检查候选稿。'
  if (missingPoints.value.length) return '评审有必写要点未通过证据核对。请对照下方原文复核。'
  return '候选稿未通过语义评审。请查看评审分数与拦截项。'
})

async function loadRuns(offset = pageOffset.value) {
  const requestId = ++runsRequest
  loadingRuns.value = true
  runsError.value = false
  try {
    const result = await getChapterDraftRuns(props.projectId, props.chapterId, offset)
    if (requestId !== runsRequest) return
    pageOffset.value = offset
    newerOffset.value = result.newerOffset
    olderOffset.value = result.olderOffset
    runs.value = result.runs
    if ((followLatest.value && offset === 0) || !result.runs.some(run => run.id === selected.value)) {
      selected.value = result.runs[0]?.id ?? ''
    }
  } catch {
    if (requestId === runsRequest) runsError.value = true
  } finally {
    if (requestId === runsRequest) loadingRuns.value = false
  }
}

async function loadDetails() {
  if (!selected.value) return
  const requestId = ++detailsRequest
  loadingDetails.value = true
  detailsError.value = false
  try {
    const result = await getChapterDraftTrace(props.projectId, props.chapterId, selected.value)
    if (requestId === detailsRequest) details.value = result
  } catch {
    if (requestId === detailsRequest) detailsError.value = true
  } finally {
    if (requestId === detailsRequest) loadingDetails.value = false
  }
}

function toggle(event: Event) {
  expanded.value = (event.currentTarget as HTMLDetailsElement).open
  if (expanded.value) {
    void loadRuns()
    void loadDetails()
  }
}

watch(selected, () => {
  detailsRequest++
  details.value = null
  detailsError.value = false
  loadingDetails.value = false
  if (expanded.value) void loadDetails()
})

watch([
  () => props.latestTask?.id,
  () => props.latestTask?.status,
  () => props.latestTask?.postProcessingPending,
], () => {
  if (!expanded.value || pageOffset.value > 0) return
  void loadRuns()
  if (selected.value === props.latestTask?.id) void loadDetails()
})
</script>

<template>
  <details class="draft-trace" @toggle="toggle">
    <summary>本次依据</summary>
    <div class="trace-content">
      <div v-if="runs.length || newerOffset != null" class="trace-toolbar">
        <label v-if="runs.length" for="draft-trace-run">生成记录</label>
        <select v-if="runs.length" id="draft-trace-run" v-model="selected" @change="followLatest = false">
          <option v-for="run in runs" :key="run.id" :value="run.id">
            {{ new Date(run.createdAt).toLocaleString() }} · {{ statusLabels[run.status] ?? run.status }}
          </option>
        </select>
        <AppButton v-if="newerOffset != null" variant="ghost" size="sm" @click="loadRuns(newerOffset)">较新记录</AppButton>
        <AppButton v-if="olderOffset != null" variant="ghost" size="sm" @click="loadRuns(olderOffset)">更早记录</AppButton>
        <AppButton variant="ghost" size="sm" @click="loadRuns(); loadDetails()">刷新</AppButton>
      </div>
      <p v-if="runsError" role="alert">读取生成记录失败。<button type="button" @click="loadRuns()">重试</button></p>
      <p v-else-if="loadingRuns && !runs.length" role="status">正在读取生成记录…</p>
      <p v-else-if="!runs.length">{{ pageOffset ? '这一页没有记录。' : '本章还没有生成记录。' }}</p>
      <p v-if="detailsError" role="alert">读取本次依据失败。<button type="button" @click="loadDetails">重试</button></p>
      <p v-else-if="loadingDetails && !details" role="status">正在读取本次依据…</p>

      <template v-if="task">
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
        <pre v-if="!trace && details?.candidateText">{{ details.candidateText }}</pre>
      </template>

      <template v-if="trace">
        <details>
          <summary>章计划与前文</summary>
          <p>运行版本 <code>{{ trace.buildVersion }}</code></p>
          <p v-if="trace.chapterVersion != null">章节版本 {{ trace.chapterVersion }}</p>
          <p v-if="trace.contract?.sceneGoal">{{ trace.contract.sceneGoal }}</p>
          <p v-if="trace.contract?.planSummary">{{ trace.contract.planSummary }}</p>
          <p v-if="trace.contract?.conflict">冲突 · {{ trace.contract.conflict }}</p>
          <p v-if="trace.contract?.emotionCurve">情绪曲线 · {{ trace.contract.emotionCurve }}</p>
          <p v-if="trace.contract?.boundaryInstruction" class="trace-lines">{{ trace.contract.boundaryInstruction }}</p>
          <ol v-if="trace.contract?.mustIncludePoints.length">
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

        <details v-if="trace.originalDraft || trace.repairs.length">
          <summary>正文候选</summary>
          <p v-if="trace.originalDraft">初稿</p>
          <pre v-if="trace.originalDraft">{{ trace.originalDraft }}</pre>
          <template v-for="repair in trace.repairs" :key="repair.round">
            <p>第 {{ repair.round }} 轮修复</p>
            <p v-if="repair.instruction" class="trace-lines">{{ repair.instruction }}</p>
            <pre v-if="repair.output">{{ repair.output }}</pre>
            <p v-else>未取得修复后的正文。</p>
          </template>
        </details>

        <details v-if="trace.reviews.length || trace.structuralIssues.length" open>
          <summary>评审证据</summary>
          <ul v-if="trace.structuralIssues.length">
            <li v-for="issue in trace.structuralIssues" :key="issue">{{ issue }}</li>
          </ul>
          <section v-for="review in trace.reviews" :key="`${review.round}-${review.attempt ?? 1}`">
            <p><strong>{{ review.round === 0 ? '初稿评审' : `第 ${review.round} 轮复审` }}</strong>
              · {{ statusLabels[review.status] ?? review.status }}
              <span v-if="(review.attempt ?? 1) > 1"> · 同稿重审</span>
              <span v-if="review.overallScore != null"> · 综合分 {{ review.overallScore.toFixed(2) }}</span>
            </p>
            <p v-if="review.evidence" class="trace-lines">{{ review.evidence }}</p>
            <ul v-if="review.scores.length">
              <li v-for="score in review.scores" :key="score.dimension">
                {{ dimensions[score.dimension] ?? score.dimension }} {{ score.score.toFixed(2) }}
                <strong v-if="score.blocking"> · 拦截</strong>
                <span v-if="score.evidence"> · {{ score.evidence }}</span>
              </li>
            </ul>
            <ol v-if="review.mustInclude.length">
              <li v-for="point in review.mustInclude" :key="point.index">
                {{ trace.contract?.mustIncludePoints[point.index - 1] ?? `要点 ${point.index}` }}
                · {{ point.met == null ? '评审未返回结论' : !point.met ? '评审判定未落实' : point.evidenceFound ? '评审通过，原文可定位' : '评审判定已落实，原文证据无法定位' }}
                <blockquote v-for="(excerpt, index) in point.evidenceExcerpts?.length ? point.evidenceExcerpts : point.evidence ? [point.evidence] : []" :key="index">{{ excerpt }}</blockquote>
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
.trace-toolbar select { max-width: 100%; }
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
