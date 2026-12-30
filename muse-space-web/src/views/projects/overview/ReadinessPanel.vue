<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import AppCard from '@/components/base/AppCard.vue'
import AppBadge from '@/components/base/AppBadge.vue'
import { getStoryOutlines } from '@/api/outlines'
import { getChapters } from '@/api/chapters'
import { getCharacters } from '@/api/characters'
import { getWorldRules } from '@/api/worldRules'
import { getPlotThreads } from '@/api/plotThreads'
import { getCanonFacts } from '@/api/canonFacts'

const props = defineProps<{ projectId: string }>()

interface Row {
  label: string
  icon: string
  to: string
  total: number
  locked: number
  writerVisible: number
  reviewOnly: number
  note: string
  ready: boolean
}

const rows = ref<Row[]>([])
const loading = ref(true)
const error = ref('')

const readyCount = computed(() => rows.value.filter(r => r.ready).length)

onMounted(async () => {
  try {
    const [outlines, rules, threads, facts] = await Promise.all([
      getStoryOutlines(props.projectId).catch(() => []),
      getWorldRules(props.projectId).catch(() => []),
      getPlotThreads(props.projectId).catch(() => []),
      getCanonFacts(props.projectId).catch(() => []),
    ])
    const outline = outlines.find(o => o.isDefault) ?? outlines[0]
    const [chapters, characters] = outline
      ? await Promise.all([
          getChapters(props.projectId, outline.id).catch(() => []),
          getCharacters(props.projectId, outline.id).catch(() => []),
        ])
      : [[], []]
    const planned = chapters.filter(c => c.goal || c.summary).length
    const finalized = chapters.filter(c => c.finalText).length
    rows.value = [
      {
        label: '大纲', icon: 'i-lucide-list-tree', to: 'outline',
        total: outlines.length, locked: outline ? 1 : 0,
        writerVisible: chapters.length, reviewOnly: 0,
        note: outline ? `默认大纲「${outline.name}」· 章节 ${chapters.length}（已规划 ${planned} / 已定稿 ${finalized}）` : '尚无大纲',
        ready: !!outline && chapters.length > 0,
      },
      {
        label: '身份表', icon: 'i-lucide-users', to: 'characters',
        total: characters.length,
        locked: characters.filter(c => c.identityLocked).length,
        writerVisible: characters.filter(c => c.writerVisible !== false).length,
        reviewOnly: characters.filter(c => c.writerVisible === false).length,
        note: `存活 ${characters.filter(c => c.lifeStatus === 'Alive').length} · 死亡 ${characters.filter(c => c.lifeStatus === 'Dead').length}`,
        ready: characters.length > 0 && characters.every(c => c.identityLocked),
      },
      {
        label: '世界规则', icon: 'i-lucide-globe', to: 'world-rules',
        total: rules.length,
        locked: rules.filter(r => r.isLocked).length,
        writerVisible: rules.filter(r => r.writerVisible).length,
        reviewOnly: rules.filter(r => !r.writerVisible).length,
        note: `硬约束 ${rules.filter(r => r.isHardConstraint).length} 条`,
        ready: rules.length > 0 && rules.filter(r => r.isHardConstraint).every(r => r.isLocked),
      },
      {
        label: '伏笔', icon: 'i-lucide-sprout', to: 'plot-threads',
        total: threads.length,
        locked: threads.filter(t => t.status === 'PaidOff').length,
        writerVisible: threads.filter(t => t.status === 'Introduced' || t.status === 'Active').length,
        reviewOnly: threads.filter(t => t.status === 'Abandoned').length,
        note: `已埋伏 ${threads.filter(t => t.status === 'Introduced').length} · 推进中 ${threads.filter(t => t.status === 'Active').length} · 已回收 ${threads.filter(t => t.status === 'PaidOff').length}`,
        ready: threads.length > 0,
      },
      {
        label: 'Canon 事实', icon: 'i-lucide-bookmark', to: 'canon-facts',
        total: facts.length,
        locked: facts.filter(f => f.isLocked).length,
        writerVisible: facts.filter(f => f.writerVisible).length,
        reviewOnly: facts.filter(f => !f.writerVisible).length,
        note: 'writer-visible 写手可见 / review-only 仅评审可见',
        ready: facts.length === 0 || facts.filter(f => f.isLocked).length > 0,
      },
    ]
  } catch {
    error.value = '就绪度数据加载失败，可刷新重试'
  } finally {
    loading.value = false
  }
})
</script>

<template>
  <AppCard class="readiness-card">
    <div class="readiness-head">
      <i class="i-lucide-clipboard-check readiness-icon" />
      <div>
        <p class="readiness-title">生产就绪度</p>
        <p class="readiness-sub">
          {{ loading ? '正在汇总锁定状态…' : error || `${readyCount}/${rows.length} 项就绪 · 锁定与可见性一览，点击进入对应页` }}
        </p>
      </div>
    </div>
    <div v-if="!loading && !error" class="readiness-grid">
      <button
        v-for="r in rows"
        :key="r.label"
        type="button"
        class="readiness-item"
        @click="$router.push(`/projects/${projectId}/${r.to}`)"
      >
        <span class="readiness-item__head">
          <i :class="r.icon" /> {{ r.label }}
          <AppBadge size="sm" :variant="r.ready ? 'success' : 'danger'">
            {{ r.ready ? '就绪' : '待完善' }}
          </AppBadge>
        </span>
        <span class="readiness-item__nums">
          共 {{ r.total }} · 已锁定 {{ r.locked }} · 写手可见 {{ r.writerVisible }} · 仅评审 {{ r.reviewOnly }}
        </span>
        <span class="readiness-item__note">{{ r.note }}</span>
      </button>
    </div>
  </AppCard>
</template>

<style scoped>
.readiness-card { border-left: 3px solid var(--color-success, #16a34a); }
.readiness-head { display: flex; align-items: center; gap: 12px; margin-bottom: 14px; }
.readiness-icon { font-size: 22px; color: var(--color-success, #16a34a); }
.readiness-title { font-size: 14px; font-weight: 600; color: var(--color-text-primary); margin: 0 0 2px; }
.readiness-sub { font-size: 12px; color: var(--color-text-muted); margin: 0; }
.readiness-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 8px; }
.readiness-item { text-align: left; display: flex; flex-direction: column; gap: 4px; padding: 10px 12px; border: 1px solid var(--color-border); border-radius: 8px; background: var(--color-bg-surface); cursor: pointer; }
.readiness-item:hover { border-color: var(--color-primary); }
.readiness-item__head { display: flex; align-items: center; gap: 6px; font-size: 13px; font-weight: 600; color: var(--color-text-primary); }
.readiness-item__nums { font-size: 12px; color: var(--color-text-primary); }
.readiness-item__note { font-size: 11px; color: var(--color-text-muted); line-height: 1.4; }
</style>
