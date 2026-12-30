<script setup lang="ts">
/**
 * D4-C 伏笔追踪：四列状态看板。
 * 列：Introduced（已埋伏）/ Active（推进中）/ PaidOff（已回收）/ Abandoned（已放弃）。
 * 大纲隔离：通过模式 Tab + 大纲二级选择，保证不同创作批次的伏笔严格隔离。
 * 逻辑层：见 hooks.ts；大纲选择器公共逻辑：useOutlineSelector composable。
 */
import { ref } from 'vue'
import AppCard from '@/components/base/AppCard.vue'
import AppButton from '@/components/base/AppButton.vue'
import AppCheckbox from '@/components/base/AppCheckbox.vue'
import AppInput from '@/components/base/AppInput.vue'
import AppTextarea from '@/components/base/AppTextarea.vue'
import AppModal from '@/components/base/AppModal.vue'
import AppSelect from '@/components/base/AppSelect.vue'
import AppEmpty from '@/components/base/AppEmpty.vue'
import AgentLauncher from '@/components/base/AgentLauncher.vue'
import { ALL_GEN_MODES, MODE_LABELS, MODE_ICONS } from '@/composables/useOutlineSelector'
import type { PlotThreadStatus, PlotThreadVisibility } from '@/api/plotThreads'
import { initPlotThreadsState } from './hooks'

const {
  projectId,
  outlines,
  selectedMode,
  currentOutlineId,
  currentOutline,
  modeOutlines,
  modeOutlineCounts,
  switchOutline,
  selectMode,
  loading,
  maxChapterNumber,
  filteredThreads,
  staleThreads,
  isStale,
  refresh,
  selectedIds,
  batchDeleting,
  allSelected,
  toggleSelect,
  toggleSelectAll,
  batchDelete,
  searchQuery,
  modalOpen,
  editing,
  form,
  openCreate,
  openEdit,
  save,
  changeStatus,
  removeOne,
} = initPlotThreadsState()

// ── 视图切换 ──
const viewMode = ref<'kanban' | 'table'>('kanban')

const VISIBILITY_OPTIONS: {
  value: PlotThreadVisibility
  label: string
  icon: string
  tip: string
}[] = [
  { value: 'ThisOutline', label: '番外局部', icon: 'i-lucide-box', tip: '仅在埋设它的批次内可见' },
  {
    value: 'Chain',
    label: '同链追踪',
    icon: 'i-lucide-link',
    tip: '在同一故事链的所有批次内可见（默认）',
  },
  { value: 'Project', label: '全书谜题', icon: 'i-lucide-globe', tip: '在整个项目内跨故事线可见' },
]

const STATUS_COLUMNS: { key: PlotThreadStatus; title: string; icon: string }[] = [
  { key: 'Introduced', title: '已埋伏', icon: 'i-lucide-sprout' },
  { key: 'Active', title: '推进中', icon: 'i-lucide-flame' },
  { key: 'PaidOff', title: '已回收', icon: 'i-lucide-check-circle-2' },
  { key: 'Abandoned', title: '已放弃', icon: 'i-lucide-archive' },
]

function listByStatus(s: PlotThreadStatus) {
  return filteredThreads.value.filter((t) => t.status === s)
}
</script>

<template>
  <div class="page">
    <div class="page__header">
      <h2 class="page__title">伏笔追踪</h2>
      <div class="header-actions">
        <div class="search-box">
          <i class="i-lucide-search search-icon" />
          <input v-model="searchQuery" class="search-input" type="text" placeholder="搜索伏笔…" />
        </div>
        <div class="view-toggle">
          <button
            class="view-toggle-btn"
            :class="{ active: viewMode === 'kanban' }"
            title="看板视图"
            @click="viewMode = 'kanban'"
          >
            <i class="i-lucide-kanban" />
          </button>
          <button
            class="view-toggle-btn"
            :class="{ active: viewMode === 'table' }"
            title="表格视图"
            @click="viewMode = 'table'"
          >
            <i class="i-lucide-table-2" />
          </button>
        </div>
        <AppButton :disabled="!currentOutlineId" @click="openCreate">
          <i class="i-lucide-plus" />
          新增线索
        </AppButton>
      </div>
    </div>

    <!-- ── 模式 Tab ── -->
    <div class="mode-tabs">
      <button
        v-for="mode in ALL_GEN_MODES"
        :key="mode"
        type="button"
        :class="['mode-tab', { 'mode-tab--active': selectedMode === mode }]"
        @click="selectMode(mode)"
      >
        <i :class="MODE_ICONS[mode]" />
        <span class="mode-tab__label">{{ MODE_LABELS[mode] }}</span>
        <span v-if="modeOutlineCounts[mode]" class="mode-tab__count">{{
          modeOutlineCounts[mode]
        }}</span>
      </button>
    </div>

    <!-- ── 大纲二级选择 ── -->
    <div class="outline-sub-nav">
      <div class="outline-sub-tabs">
        <template v-if="modeOutlines.length > 0">
          <button
            v-for="outline in modeOutlines"
            :key="outline.id"
            type="button"
            :class="['outline-sub-tab', { active: currentOutlineId === outline.id }]"
            @click="switchOutline(outline.id)"
          >
            {{ outline.name }}
          </button>
        </template>
        <span v-else class="outline-sub-empty">该分类暂无大纲</span>
      </div>
    </div>

    <!-- 未选大纲时的引导 -->
    <AppEmpty
      v-if="!currentOutlineId && outlines.length === 0"
      icon="i-lucide-book-open"
      title="暂无大纲"
      description="请先在「创作」页新建大纲，才能管理伏笔线索"
    />
    <div v-else-if="!currentOutlineId" class="outline-placeholder">
      <i class="i-lucide-mouse-pointer-2" />
      请在上方选择一个大纲，查看对应的伏笔线索
    </div>

    <template v-else>
      <AgentLauncher
        class="agent-launcher-block"
        :project-id="projectId"
        title="伏笔扫描 Agent"
        description="扫描已生成草稿，自动发现新埋伏 / 标记已回收的线索。结果直接写入下方看板。"
        :default-agent-type="'plot-thread-scan'"
        placeholder="可选：补充关注点，例如「重点关注主线伏笔」"
        suggestion-category="PlotThread"
        :presets="[
          { label: '扫描全部草稿', agentType: 'plot-thread-scan', icon: 'i-lucide-search' },
        ]"
        @done="refresh()"
      />

      <!-- 当前大纲提示 -->
      <div class="outline-context-bar">
        <i class="i-lucide-map-pin" />
        <span
          >当前大纲：<strong>{{ currentOutline?.name }}</strong></span
        >
        <span class="outline-context-bar__hint">
          · 包含 Visibility=Chain 的同链伏笔 和 Visibility=Project 的全书谜题
        </span>
      </div>

      <!-- D4-1 过期提醒 banner -->
      <div v-if="staleThreads.length > 0" class="stale-banner">
        <i class="i-lucide-alert-triangle" />
        <div class="stale-banner__text">
          <strong>{{ staleThreads.length }}</strong> 条伏笔预期回收章号已超过当前最新章号
          <span class="stale-banner__hint">（当前最新：第 {{ maxChapterNumber }} 章）</span>
        </div>
      </div>

      <div v-if="selectedIds.size > 0" class="batch-bar">
        <span class="batch-info">已选 {{ selectedIds.size }} 条</span>
        <template v-if="batchDeleting">
          <span class="batch-processing">
            <i class="i-lucide-loader-circle batch-spinner" />
            删除中，请稍候…
          </span>
        </template>
        <template v-else>
          <AppButton size="sm" variant="ghost" :disabled="batchDeleting" @click="batchDelete">
            <i class="i-lucide-trash-2" />
            批量删除
          </AppButton>
          <AppButton size="sm" variant="ghost" @click="selectedIds.clear()">取消选择</AppButton>
        </template>
      </div>

      <!-- ═══ 看板视图 ═══ -->
      <div v-if="viewMode === 'kanban'" class="kanban">
        <div v-for="col in STATUS_COLUMNS" :key="col.key" class="kanban-col">
          <div class="kanban-head">
            <i :class="col.icon" />
            <span>{{ col.title }}</span>
            <span class="count">{{ listByStatus(col.key).length }}</span>
          </div>
          <div class="kanban-body">
            <div v-if="loading" class="loading">加载中...</div>
            <div v-else-if="listByStatus(col.key).length === 0" class="empty">暂无</div>
            <AppCard
              v-for="t in listByStatus(col.key)"
              :key="t.id"
              class="thread-card"
              :class="{
                'thread-card--stale': isStale(t),
                'thread-card--selected': selectedIds.has(t.id),
              }"
            >
              <div class="card-head">
                <AppCheckbox :checked="selectedIds.has(t.id)" @change="toggleSelect(t.id)" />
                <span class="card-title">{{ t.title }}</span>
                <span
                  v-if="t.importance"
                  class="card-importance"
                  :class="`imp-${t.importance.toLowerCase()}`"
                >
                  {{ t.importance }}
                </span>
                <span
                  v-if="t.visibility && t.visibility !== 'Chain'"
                  class="card-visibility"
                  :class="`vis-${t.visibility.toLowerCase()}`"
                  :title="VISIBILITY_OPTIONS.find((v) => v.value === t.visibility)?.tip"
                >
                  <i :class="VISIBILITY_OPTIONS.find((v) => v.value === t.visibility)?.icon" />
                  {{ VISIBILITY_OPTIONS.find((v) => v.value === t.visibility)?.label }}
                </span>
                <span v-if="isStale(t)" class="card-stale" title="预期回收章号已超过当前最新章号">
                  <i class="i-lucide-alert-triangle" /> 过期
                </span>
              </div>
              <p v-if="t.description" class="card-desc">{{ t.description }}</p>
              <div class="card-lifecycle">
                <span>{{ t.plantedChapterNumber ? `第 ${t.plantedChapterNumber} 章埋设` : t.plantedInChapterId ? '已埋设' : '埋设章未记' }}</span>
                <span class="lifecycle-arrow">→</span>
                <span>{{ t.status === 'PaidOff' ? '已回收' : t.expectedResolveByChapterNumber ? `预期第 ${t.expectedResolveByChapterNumber} 章回收` : '回收章未定' }}</span>
                <span v-if="maxChapterNumber" class="lifecycle-now">当前最新第 {{ maxChapterNumber }} 章</span>
              </div>
              <div v-if="t.expectedResolveByChapterNumber && maxChapterNumber" class="lifecycle-bar">
                <div
                  class="lifecycle-fill"
                  :class="{ 'is-overdue': isStale(t), 'is-done': t.status === 'PaidOff' }"
                  :style="{ width: Math.min(100, Math.round((maxChapterNumber / t.expectedResolveByChapterNumber) * 100)) + '%' }"
                />
              </div>
              <div class="card-actions">
                <AppSelect
                  :model-value="t.status"
                  :options="STATUS_COLUMNS.map((c) => ({ value: c.key, label: c.title }))"
                  :searchable="false"
                  class="inline-status-select"
                  @update:model-value="changeStatus(t, $event as PlotThreadStatus)"
                />
                <AppButton variant="ghost" size="sm" @click="openEdit(t)">编辑</AppButton>
                <AppButton variant="ghost" size="sm" @click="removeOne(t)">
                  <i class="i-lucide-trash-2" />
                </AppButton>
              </div>
            </AppCard>
          </div>
        </div>
      </div>

      <!-- ═══ 表格视图 ═══ -->
      <AppCard v-else class="table-card">
        <div v-if="loading" class="loading">加载中...</div>
        <div v-else-if="filteredThreads.length === 0" class="empty">
          {{ searchQuery.trim() ? '无匹配结果' : '暂无伏笔线索' }}
        </div>
        <table v-else class="thread-table">
          <thead>
            <tr>
              <th class="col-check">
                <AppCheckbox :checked="allSelected" @change="toggleSelectAll" />
              </th>
              <th>标题</th>
              <th>描述</th>
              <th>重要度</th>
              <th>状态</th>
              <th>可见性</th>
              <th>预期回收章</th>
              <th>标签</th>
              <th class="col-actions">操作</th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="t in filteredThreads"
              :key="t.id"
              :class="{ 'row-stale': isStale(t), 'row-selected': selectedIds.has(t.id) }"
            >
              <td class="col-check" @click.stop>
                <AppCheckbox :checked="selectedIds.has(t.id)" @change="toggleSelect(t.id)" />
              </td>
              <td class="cell-title">{{ t.title }}</td>
              <td class="cell-desc">{{ t.description ?? '—' }}</td>
              <td>
                <span
                  v-if="t.importance"
                  class="card-importance"
                  :class="`imp-${t.importance.toLowerCase()}`"
                >
                  {{ t.importance }}
                </span>
              </td>
              <td>
                <AppSelect
                  :model-value="t.status"
                  :options="STATUS_COLUMNS.map((c) => ({ value: c.key, label: c.title }))"
                  :searchable="false"
                  class="inline-status-select"
                  @update:model-value="changeStatus(t, $event as PlotThreadStatus)"
                />
              </td>
              <td>
                <span
                  v-if="t.visibility"
                  class="card-visibility"
                  :class="`vis-${t.visibility.toLowerCase()}`"
                  :title="VISIBILITY_OPTIONS.find((v) => v.value === t.visibility)?.tip"
                >
                  {{ VISIBILITY_OPTIONS.find((v) => v.value === t.visibility)?.label }}
                </span>
              </td>
              <td>{{ t.expectedResolveByChapterNumber ?? '—' }}</td>
              <td class="cell-tags">{{ t.tags ?? '—' }}</td>
              <td class="col-actions">
                <AppButton variant="ghost" size="sm" @click="openEdit(t)">编辑</AppButton>
                <AppButton variant="ghost" size="sm" @click="removeOne(t)">
                  <i class="i-lucide-trash-2" />
                </AppButton>
              </td>
            </tr>
          </tbody>
        </table>
      </AppCard>

      <AppModal v-model="modalOpen" :title="editing ? '编辑线索' : '新增线索'">
        <div class="form-fields">
          <AppInput v-model="form.title" label="标题 *" />
          <AppTextarea v-model="form.description" label="描述" :rows="4" />
          <div class="form-row">
            <AppSelect
              v-model="form.importance"
              label="重要度"
              :searchable="false"
              :options="[
                { value: 'High', label: 'High' },
                { value: 'Medium', label: 'Medium' },
                { value: 'Low', label: 'Low' },
              ]"
            />
            <AppSelect
              v-model="form.status"
              label="状态"
              :searchable="false"
              :options="STATUS_COLUMNS.map((c) => ({ value: c.key, label: c.title }))"
            />
          </div>
          <AppSelect
            v-model="form.visibility"
            label="可见性范围"
            :searchable="false"
            :options="
              VISIBILITY_OPTIONS.map((v) => ({ value: v.value, label: v.label + ' — ' + v.tip }))
            "
          />
          <AppInput v-model="form.tags" label="标签（逗号分隔）" />
          <label class="field">
            <span class="field-label">预期回收章号（可选）</span>
            <input
              v-model.number="form.expectedResolveByChapterNumber"
              type="number"
              min="1"
              class="field-select"
              placeholder="例如 80，超过则提示过期"
            />
          </label>
        </div>
        <template #footer>
          <AppButton variant="ghost" @click="modalOpen = false">取消</AppButton>
          <AppButton @click="save">保存</AppButton>
        </template>
      </AppModal> </template
    ><!-- end v-else (outline selected) -->
  </div>
</template>

<style scoped>
.page {
  padding: 24px;
  display: flex;
  flex-direction: column;
  gap: 16px;
}

.page__header {
  display: flex;
  justify-content: space-between;
  align-items: center;
}

.page__title {
  font-size: 22px;
  font-weight: 600;
  margin: 0;
}

.header-actions {
  display: flex;
  align-items: center;
  gap: 10px;
}

.search-box {
  position: relative;
  display: flex;
  align-items: center;
}

.search-icon {
  position: absolute;
  left: 8px;
  font-size: 14px;
  color: var(--color-text-muted, #999);
  pointer-events: none;
}

.search-input {
  padding: 5px 10px 5px 28px;
  border: 1px solid var(--color-border, #ddd);
  border-radius: 6px;
  font-size: 13px;
  width: 200px;
  outline: none;
  transition: border-color 0.15s;
  background: var(--color-bg, #fff);
}

.search-input:focus {
  border-color: var(--color-primary, #7c3aed);
}

.view-toggle {
  display: flex;
  border: 1px solid var(--color-border, #ddd);
  border-radius: 6px;
  overflow: hidden;
}

.view-toggle-btn {
  display: flex;
  align-items: center;
  justify-content: center;
  width: 32px;
  height: 30px;
  border: none;
  background: var(--color-bg, #fff);
  cursor: pointer;
  color: var(--color-text-muted, #999);
  font-size: 15px;
  transition:
    background-color 0.15s,
    color 0.15s;
}

.view-toggle-btn + .view-toggle-btn {
  border-left: 1px solid var(--color-border, #ddd);
}

.view-toggle-btn.active {
  background: var(--color-primary, #7c3aed);
  color: #fff;
}

.view-toggle-btn:not(.active):hover {
  background: var(--color-bg-muted, #f5f5f5);
}

.kanban {
  display: grid;
  grid-template-columns: repeat(4, 1fr);
  gap: 16px;
}

.kanban-col {
  background: var(--color-bg-elevated);
  border: 1px solid var(--color-border);
  border-radius: 10px;
  display: flex;
  flex-direction: column;
  min-height: 320px;
}

.kanban-head {
  padding: 10px 14px;
  border-bottom: 1px solid var(--color-border);
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 600;
  font-size: 14px;
}

.count {
  margin-left: auto;
  font-size: 12px;
  color: var(--color-text-secondary);
  background: var(--color-bg-muted);
  border-radius: 999px;
  padding: 2px 8px;
}

.kanban-body {
  padding: 10px;
  display: flex;
  flex-direction: column;
  gap: 10px;
  flex: 1;
}

.loading,
.empty {
  text-align: center;
  color: var(--color-text-secondary);
  padding: 16px;
  font-size: 13px;
}

.thread-card {
  padding: 10px 12px;
}

.thread-card--stale {
  border-color: #f59e0b;
  background: #fffbeb;
}

.card-stale {
  font-size: 11px;
  color: #b45309;
  background: #fef3c7;
  border-radius: 4px;
  padding: 1px 6px;
  display: inline-flex;
  align-items: center;
  gap: 2px;
}

.card-meta {
  font-size: 12px;
  color: var(--color-text-secondary);
  margin-top: 4px;
}

.stale-banner {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 10px 14px;
  border: 1px solid #f59e0b;
  background: #fffbeb;
  color: #92400e;
  border-radius: 8px;
  font-size: 13px;
}

.stale-banner__hint {
  color: #b45309;
  margin-left: 4px;
}

.card-head {
  display: flex;
  align-items: center;
  gap: 6px;
}

.card-title {
  font-weight: 600;
  flex: 1;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.card-importance {
  font-size: 11px;
  padding: 1px 6px;
  border-radius: 4px;
}

.card-visibility {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  font-size: 11px;
  padding: 1px 6px;
  border-radius: 4px;
}

.vis-thisoutline {
  background: rgba(99, 102, 241, 0.12);
  color: rgb(67, 56, 202);
}

.vis-project {
  background: rgba(16, 185, 129, 0.12);
  color: rgb(4, 120, 87);
}

.imp-high {
  background: rgba(220, 38, 38, 0.15);
  color: rgb(185, 28, 28);
}

.imp-medium {
  background: rgba(245, 158, 11, 0.15);
  color: rgb(180, 83, 9);
}

.imp-low {
  background: var(--color-bg-muted);
  color: var(--color-text-secondary);
}

.card-desc {
  font-size: 12px;
  color: var(--color-text-secondary);
  margin: 6px 0;
  display: -webkit-box;
  -webkit-line-clamp: 3;
  -webkit-box-orient: vertical;
  overflow: hidden;
}

.card-actions {
  display: flex;
  gap: 6px;
  align-items: center;
}

.inline-status-select {
  min-width: 100px;
  max-width: 140px;
}

.form-fields {
  display: flex;
  flex-direction: column;
  gap: 12px;
  min-width: 480px;
}

.form-row {
  display: grid;
  grid-template-columns: 1fr 1fr;
  gap: 12px;
}

.field {
  display: flex;
  flex-direction: column;
  gap: 4px;
}

.field-label {
  font-size: 12px;
  color: var(--color-text-secondary);
}

/* ── 表格视图 ── */
.table-card {
  overflow: auto;
}

.thread-table {
  width: 100%;
  border-collapse: collapse;
}

.thread-table th,
.thread-table td {
  padding: 8px 10px;
  border-bottom: 1px solid var(--color-border, #eee);
  text-align: left;
  font-size: 13px;
}

.thread-table th {
  background: var(--surface-2, #f9f9fb);
  font-weight: 600;
  white-space: nowrap;
}

.cell-title {
  font-weight: 500;
  max-width: 200px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.cell-desc {
  max-width: 280px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  color: var(--color-text-secondary, #888);
}

.cell-tags {
  max-width: 160px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  color: var(--color-text-secondary, #888);
}

.col-actions {
  display: flex;
  gap: 4px;
  justify-content: flex-end;
}

.row-stale {
  background: #fffbeb;
}

.row-selected {
  background: color-mix(in srgb, var(--color-primary) 5%, transparent);
}

.col-check {
  width: 32px;
  text-align: center;
  padding: 0 4px;
}

.batch-bar {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 9px 12px;
  background: color-mix(in srgb, var(--color-primary) 8%, transparent);
  border: 1px solid color-mix(in srgb, var(--color-primary) 20%, transparent);
  border-radius: 8px;
}

.batch-info {
  font-size: 13px;
  color: var(--color-primary);
  margin-right: 4px;
}

.batch-processing {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 13px;
  color: var(--color-text-muted);
}

@keyframes spin {
  to {
    transform: rotate(360deg);
  }
}

.batch-spinner {
  animation: spin 1s linear infinite;
}

.thread-card--selected {
  border-color: var(--color-primary);
  background: color-mix(in srgb, var(--color-primary) 5%, transparent);
}

/* ── 模式 Tab ── */
.mode-tabs {
  display: flex;
  gap: 4px;
  border-bottom: 1px solid var(--color-border);
  padding-bottom: 2px;
}

.mode-tab {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 7px 14px;
  border: none;
  background: none;
  border-radius: 8px 8px 0 0;
  cursor: pointer;
  font-size: 13px;
  color: var(--color-text-muted);
  transition: all 0.15s;
}

.mode-tab:hover:not(.mode-tab--active) {
  background: var(--color-bg-muted);
  color: var(--color-text-primary);
}

.mode-tab--active {
  background: var(--color-primary);
  color: #fff;
}

.mode-tab__label {
  font-weight: 500;
}

.mode-tab__count {
  font-size: 11px;
  background: rgba(255, 255, 255, 0.25);
  border-radius: 999px;
  padding: 1px 6px;
}

/* ── 大纲二级选择 ── */
.outline-sub-nav {
  background: var(--color-bg-elevated);
  border: 1px solid var(--color-border);
  border-radius: 8px;
  padding: 8px 12px;
}

.outline-sub-tabs {
  display: flex;
  gap: 6px;
  flex-wrap: wrap;
}

.outline-sub-tab {
  padding: 4px 12px;
  border-radius: 6px;
  border: 1px solid var(--color-border);
  background: var(--color-bg-surface);
  font-size: 13px;
  cursor: pointer;
  color: var(--color-text-primary);
  transition: all 0.15s;
}

.outline-sub-tab:hover:not(.active) {
  border-color: var(--color-primary);
  color: var(--color-primary);
}

.outline-sub-tab.active {
  background: var(--color-primary);
  color: #fff;
  border-color: var(--color-primary);
}

.outline-sub-empty {
  font-size: 13px;
  color: var(--color-text-muted);
  padding: 4px 0;
}

/* ── 大纲上下文提示栏 ── */
.outline-context-bar {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 13px;
  color: var(--color-text-muted);
  padding: 8px 12px;
  background: var(--color-bg-elevated);
  border-radius: 8px;
}

.outline-context-bar__hint {
  font-size: 12px;
}

/* ── 无大纲占位 ── */
.outline-placeholder {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 32px;
  justify-content: center;
  color: var(--color-text-muted);
  font-size: 14px;
}
.card-lifecycle { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; font-size: 11px; color: var(--color-text-muted); margin-top: 6px; }
.lifecycle-arrow { opacity: 0.6; }
.lifecycle-now { margin-left: auto; }
.lifecycle-bar { height: 5px; border-radius: 3px; background: var(--color-bg-elevated); margin-top: 4px; overflow: hidden; }
.lifecycle-fill { height: 100%; background: var(--color-primary); }
.lifecycle-fill.is-overdue { background: var(--color-danger, #dc2626); }
.lifecycle-fill.is-done { background: var(--color-success, #16a34a); }
</style>
