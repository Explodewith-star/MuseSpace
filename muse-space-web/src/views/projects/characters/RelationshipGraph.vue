<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import type { CharacterResponse } from '@/types/models'

// 设计模式调研（GitHub 同类产品，只学模式不抄代码）：
// - Novalist Character Map：Cytoscape 力导向、按 group 家族聚类、互惠关系折叠 hub、
//   边带角色标签、同对多关系合并一条边、平移/缩放/拖拽
// - obsidian-storyline：力导向关系图、六类关系着色
// - AI-Reader-V2 / writeGOD：力导向知识图谱、关系分类着色、分类过滤
// - dsh-character-graph：每对人物只画一条线、边上标关系类型、节点随人数缩放、
//   标签避让、密集时边透明降噪
// 本组件据此重做：阵营分区聚类 + 确定性力导向防重叠 + 卡片节点 + 边标签合并 +
// 悬停高亮邻居 + 阵营筛选 + 缩放平移拖拽。

const props = defineProps<{ characters: CharacterResponse[] }>()

const W = 980
const H = 560
const CARD_W = 104
const CARD_H = 46

type Faction = 'entrant' | 'villager' | 'other'
function factionOf(c: CharacterResponse): Faction {
  const t = `${c.identityType ?? ''} ${c.role ?? ''}`
  if (t.includes('村民') || t.includes('亡魂')) return 'villager'
  if (t.includes('入梦') || c.role === '主角') return 'entrant'
  return 'other'
}
const FACTION_META: Record<Faction, { label: string; cx: number; color: string }> = {
  entrant: { label: '入梦者', cx: W * 0.26, color: '#2563eb' },
  villager: { label: '村民 · 亡魂', cx: W * 0.74, color: '#b45309' },
  other: { label: '其他', cx: W * 0.5, color: '#6b7280' },
}

const filter = ref<'all' | Faction>('all')
const hoverId = ref<string | null>(null)
const selectedId = ref<string | null>(null)
const view = reactive({ x: 0, y: 0, k: 1 })
const dragOverride = reactive<Record<string, { x: number; y: number }>>({})

interface Edge { a: string; b: string; label: string; kind: 'conflict' | 'team' | 'broker' | 'bond' }
function kindOf(label: string): Edge['kind'] {
  if (/对峙|冒领|扣|受害|敌/.test(label)) return 'conflict'
  if (/同队|搭档|同伴/.test(label)) return 'team'
  if (/经手|主使/.test(label)) return 'broker'
  return 'bond'
}
const KIND_COLOR = { conflict: '#dc2626', team: '#2563eb', broker: '#d97706', bond: '#64748b' }

const visible = computed(() =>
  props.characters.filter(c => filter.value === 'all' || factionOf(c) === filter.value).slice(0, 40))

const edges = computed<Edge[]>(() => {
  const byName = new Map(visible.value.map(c => [c.name, c]))
  const seen = new Map<string, Edge>()
  for (const c of visible.value) {
    for (const part of (c.relationships ?? '').split(/[；;]/)) {
      const m = part.trim().match(/^(.+?)[：:](.+)$/)
      const targetName = m ? m[1].trim() : [...byName.keys()].find(n => n !== c.name && part.includes(n))
      if (!targetName || targetName === c.name) continue
      const target = byName.get(targetName)
      if (!target) continue
      const label = m ? m[2].trim() : '关联'
      const key = [c.id, target.id].sort().join('|')
      const prev = seen.get(key)
      if (!prev || (prev.label === '关联' && label !== '关联')) {
        seen.set(key, { a: c.id, b: target.id, label, kind: kindOf(label) })
      }
    }
  }
  return [...seen.values()]
})

interface Node { c: CharacterResponse; x: number; y: number; faction: Faction; degree: number }
const nodes = computed<Node[]>(() => {
  const list = visible.value
  const degree = new Map<string, number>()
  for (const e of edges.value) {
    degree.set(e.a, (degree.get(e.a) ?? 0) + 1)
    degree.set(e.b, (degree.get(e.b) ?? 0) + 1)
  }
  // 确定性初始布局：阵营分区内按度数排序网格播种
  const sim = list.map((c, i) => {
    const f = factionOf(c)
    const peers = list.filter(x => factionOf(x) === f)
    const idx = peers.indexOf(c)
    const cols = f === 'other' ? 3 : 2
    const col = idx % cols
    const row = Math.floor(idx / cols)
    const rows = Math.ceil(peers.length / cols)
    return {
      c, faction: f, degree: degree.get(c.id) ?? 0,
      x: FACTION_META[f].cx + (col - (cols - 1) / 2) * 190 + ((i * 37) % 23) - 11,
      y: H / 2 + (row - (rows - 1) / 2) * 96,
      vx: 0, vy: 0,
    }
  })
  const byId = new Map(sim.map(n => [n.c.id, n]))
  // 力导向迭代：斥力 + 边弹簧 + 阵营重力 + 卡片碰撞
  for (let iter = 0; iter < 320; iter++) {
    const alpha = 1 - iter / 340
    for (const n of sim) {
      n.vx += (FACTION_META[n.faction].cx - n.x) * 0.012 * alpha
      n.vy += (H / 2 - n.y) * 0.006 * alpha
      for (const m of sim) {
        if (m === n) continue
        let dx = n.x - m.x
        let dy = n.y - m.y
        if (Math.abs(dx) < 1) dx = dx < 0 ? -1 : 1
        if (Math.abs(dy) < 1) dy = dy < 0 ? -1 : 1
        const dist2 = dx * dx + dy * dy
        const force = Math.min(9000 / dist2, 2.4) * alpha
        const dist = Math.sqrt(dist2)
        n.vx += (dx / dist) * force
        n.vy += (dy / dist) * force
        // 卡片矩形碰撞分离
        const overlapX = CARD_W + 26 - Math.abs(dx)
        const overlapY = CARD_H + 30 - Math.abs(dy)
        if (overlapX > 0 && overlapY > 0) {
          if (overlapX < overlapY) n.vx += Math.sign(dx) * overlapX * 0.06
          else n.vy += Math.sign(dy) * overlapY * 0.06
        }
      }
    }
    for (const e of edges.value) {
      const a = byId.get(e.a)
      const b = byId.get(e.b)
      if (!a || !b) continue
      const dx = b.x - a.x
      const dy = b.y - a.y
      const dist = Math.max(Math.hypot(dx, dy), 1)
      const rest = a.faction === b.faction ? 185 : 300
      const f = ((dist - rest) / dist) * 0.018 * alpha
      a.vx += dx * f; a.vy += dy * f
      b.vx -= dx * f; b.vy -= dy * f
    }
    for (const n of sim) {
      n.x += Math.max(-14, Math.min(14, n.vx))
      n.y += Math.max(-14, Math.min(14, n.vy))
      n.vx *= 0.72; n.vy *= 0.72
      n.x = Math.max(CARD_W / 2 + 14, Math.min(W - CARD_W / 2 - 14, n.x))
      if (n.faction === 'entrant') n.x = Math.min(n.x, W / 2 - CARD_W / 2 - 18)
      if (n.faction === 'villager') n.x = Math.max(n.x, W / 2 + CARD_W / 2 + 18)
      n.y = Math.max(CARD_H / 2 + 34, Math.min(H - CARD_H / 2 - 16, n.y))
    }
  }
  return sim.map(n => ({
    c: n.c, faction: n.faction, degree: n.degree,
    x: dragOverride[n.c.id]?.x ?? n.x,
    y: dragOverride[n.c.id]?.y ?? n.y,
  }))
})

const nodeById = computed(() => new Map(nodes.value.map(n => [n.c.id, n])))
const focusId = computed(() => hoverId.value ?? selectedId.value)
const neighborIds = computed(() => {
  if (!focusId.value) return null
  const s = new Set<string>([focusId.value])
  for (const e of edges.value) {
    if (e.a === focusId.value) s.add(e.b)
    if (e.b === focusId.value) s.add(e.a)
  }
  return s
})
function dimmed(id: string): boolean {
  return !!neighborIds.value && !neighborIds.value.has(id)
}
function edgePath(e: Edge): string {
  const a = nodeById.value.get(e.a)!
  const b = nodeById.value.get(e.b)!
  const mx = (a.x + b.x) / 2
  const my = (a.y + b.y) / 2
  const dx = b.x - a.x
  const dy = b.y - a.y
  const bend = Math.min(Math.hypot(dx, dy) * 0.12, 42)
  const dist = Math.max(Math.hypot(dx, dy), 1)
  const cx = mx + (-dy / dist) * bend
  const cy = my + (dx / dist) * bend
  return `M ${a.x} ${a.y} Q ${cx} ${cy} ${b.x} ${b.y}`
}
function edgeMid(e: Edge): { x: number; y: number } {
  const a = nodeById.value.get(e.a)!
  const b = nodeById.value.get(e.b)!
  const dx = b.x - a.x
  const dy = b.y - a.y
  const dist = Math.max(Math.hypot(dx, dy), 1)
  const bend = Math.min(dist * 0.12, 42) / 2
  return { x: (a.x + b.x) / 2 + (-dy / dist) * bend, y: (a.y + b.y) / 2 + (dx / dist) * bend }
}
function accent(n: Node): string {
  if (n.c.role === '主角') return '#2563eb'
  if (n.c.role === '反派') return '#dc2626'
  return FACTION_META[n.faction].color
}
function subLabel(c: CharacterResponse): string {
  const life = c.lifeStatus === 'Dead' ? '已死亡' : c.lifeStatus === 'Alive' ? '存活' : ''
  return [c.role, life].filter(Boolean).join(' · ')
}
const selected = computed(() => props.characters.find(c => c.id === selectedId.value) ?? null)

// 平移 / 缩放 / 拖拽节点
const svgRef = ref<SVGSVGElement | null>(null)
let pan: { sx: number; sy: number; vx: number; vy: number } | null = null
let dragNode: { id: string; dx: number; dy: number } | null = null
function toSvg(ev: PointerEvent): { x: number; y: number } {
  const rect = svgRef.value!.getBoundingClientRect()
  return { x: (ev.clientX - rect.left) / rect.width * W, y: (ev.clientY - rect.top) / rect.height * H }
}
function onBgDown(ev: PointerEvent): void {
  pan = { sx: ev.clientX, sy: ev.clientY, vx: view.x, vy: view.y }
}
function onNodeDown(ev: PointerEvent, n: Node): void {
  ev.stopPropagation()
  const p = toSvg(ev)
  dragNode = { id: n.c.id, dx: (p.x - view.x) / view.k - n.x, dy: (p.y - view.y) / view.k - n.y }
  selectedId.value = n.c.id
}
function onMove(ev: PointerEvent): void {
  if (dragNode) {
    const p = toSvg(ev)
    dragOverride[dragNode.id] = { x: (p.x - view.x) / view.k - dragNode.dx, y: (p.y - view.y) / view.k - dragNode.dy }
  } else if (pan && svgRef.value) {
    const rect = svgRef.value.getBoundingClientRect()
    view.x = pan.vx + (ev.clientX - pan.sx) / rect.width * W
    view.y = pan.vy + (ev.clientY - pan.sy) / rect.height * H
  }
}
function onUp(): void { pan = null; dragNode = null }
function onWheel(ev: WheelEvent): void {
  ev.preventDefault()
  view.k = Math.max(0.5, Math.min(2.4, view.k * (ev.deltaY < 0 ? 1.1 : 0.9)))
}
function resetView(): void {
  view.x = 0; view.y = 0; view.k = 1
  for (const k of Object.keys(dragOverride)) delete dragOverride[k]
  selectedId.value = null
}
</script>

<template>
  <div class="rel-graph">
    <div class="rel-graph__head">
      <strong>人物关系图</strong>
      <div class="rel-graph__filters">
        <button :class="{ active: filter === 'all' }" @click="filter = 'all'">全部</button>
        <button :class="{ active: filter === 'entrant' }" @click="filter = 'entrant'">入梦者</button>
        <button :class="{ active: filter === 'villager' }" @click="filter = 'villager'">村民 · 亡魂</button>
        <button @click="view.k = Math.min(2.4, view.k * 1.2)">＋</button>
        <button @click="view.k = Math.max(0.5, view.k * 0.85)">－</button>
        <button @click="resetView">重置</button>
      </div>
    </div>
    <div class="rel-graph__legend">
      <span><i style="background:#2563eb" />同队 / 搭档</span>
      <span><i style="background:#dc2626" />对峙 / 冒领</span>
      <span><i style="background:#d97706" />经手 / 主使</span>
      <span><i style="background:#64748b" />其他羁绊</span>
      <span class="rel-graph__hint">悬停高亮邻居 · 拖拽节点/画布 · 滚轮缩放 · 虚线卡片=已死亡</span>
    </div>
    <svg
      v-if="nodes.length" ref="svgRef" :viewBox="`0 0 ${W} ${H}`" class="rel-graph__svg"
      role="img" aria-label="人物关系图"
      @pointerdown="onBgDown" @pointermove="onMove" @pointerup="onUp" @pointerleave="onUp" @wheel="onWheel"
    >
      <g :transform="`translate(${view.x} ${view.y}) scale(${view.k})`">
        <!-- 阵营分区 -->
        <g v-for="(meta, key) in FACTION_META" :key="key">
          <rect
            v-if="nodes.some(n => n.faction === key)"
            :x="key === 'entrant' ? 18 : key === 'villager' ? W / 2 + 10 : W * 0.36"
            y="14" :width="key === 'other' ? W * 0.28 : W / 2 - 28" :height="H - 28" rx="18"
            :fill="meta.color" style="fill-opacity:0.055;stroke-opacity:0.22" :stroke="meta.color" stroke-dasharray="5 5"
          />
          <text
            v-if="nodes.some(n => n.faction === key)"
            :x="meta.cx" y="40" text-anchor="middle" style="font-size:13px;font-weight:600" :fill="meta.color"
          >{{ meta.label }}</text>
        </g>
        <!-- 边 -->
        <g v-for="e in edges" :key="`${e.a}|${e.b}`" :style="{ opacity: dimmed(e.a) || dimmed(e.b) ? 0.07 : 1 }">
          <path :d="edgePath(e)" fill="none" :stroke="KIND_COLOR[e.kind]"
            :stroke-width="focusId && (e.a === focusId || e.b === focusId) ? 2.6 : 1.6"
            :style="{ strokeOpacity: focusId ? 0.9 : 0.45 }" />
          <g v-if="!/同队生还|入梦同伴/.test(e.label)" :transform="`translate(${edgeMid(e).x} ${edgeMid(e).y})`">
            <rect :x="-(e.label.length * 5.4 + 7)" y="-9" :width="e.label.length * 10.8 + 14" height="18" rx="9"
              class="rel-graph__edge-label-bg" :stroke="KIND_COLOR[e.kind]" style="stroke-opacity:0.35" />
            <text text-anchor="middle" y="3.5" style="font-size:10px" :fill="KIND_COLOR[e.kind]">{{ e.label }}</text>
          </g>
        </g>
        <!-- 节点卡片 -->
        <g
          v-for="n in nodes" :key="n.c.id" class="rel-graph__node"
          :transform="`translate(${n.x} ${n.y})`" :style="{ opacity: dimmed(n.c.id) ? 0.18 : 1 }"
          @pointerdown="onNodeDown($event, n)"
          @mouseenter="hoverId = n.c.id" @mouseleave="hoverId = null"
        >
          <title>{{ n.c.name }}｜{{ subLabel(n.c) }}{{ n.c.relationships ? `｜${n.c.relationships}` : '' }}</title>
          <rect :x="-CARD_W / 2" :y="-CARD_H / 2" :width="CARD_W" :height="CARD_H" rx="12"
            class="rel-graph__card"
            :stroke="accent(n)" :stroke-width="focusId === n.c.id ? 2.4 : 1.3"
            :stroke-dasharray="n.c.lifeStatus === 'Dead' ? '4 3' : undefined" />
          <circle :cx="-CARD_W / 2 + 21" cy="0" r="14" :fill="accent(n)"
            :style="{ fillOpacity: n.c.lifeStatus === 'Dead' ? 0.45 : 0.92 }" />
          <text :x="-CARD_W / 2 + 21" y="4" text-anchor="middle" fill="#fff" style="font-size:11px;font-weight:600">
            {{ n.c.name.slice(0, 1) }}
          </text>
          <text :x="-CARD_W / 2 + 42" y="-2" style="font-size:13.5px;font-weight:600" class="rel-graph__name">
            {{ n.c.name }}{{ n.c.identityLocked ? ' 🔒' : '' }}
          </text>
          <text :x="-CARD_W / 2 + 42" y="14" style="font-size:10px" class="rel-graph__sub">{{ subLabel(n.c) }}</text>
        </g>
      </g>
    </svg>
    <p v-else class="rel-graph__empty">暂无角色，添加后这里显示关系图。</p>
    <p v-if="nodes.length && !edges.length" class="rel-graph__empty">
      暂无连线：在角色「关系」字段按「对方姓名：关系标签；」填写后自动连线。
    </p>
    <p v-if="selected" class="rel-graph__detail">
      <strong>{{ selected.name }}</strong>（{{ subLabel(selected) }}）
      <span v-if="selected.relationships">— {{ selected.relationships }}</span>
    </p>
  </div>
</template>

<style scoped>
.rel-graph { border: 1px solid var(--color-border); border-radius: 12px; padding: 14px 16px; margin-bottom: 16px; background: var(--color-bg-surface); color: var(--color-text-primary); }
.rel-graph__head { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 10px; font-size: 14px; }
.rel-graph__filters { display: flex; gap: 6px; flex-wrap: wrap; }
.rel-graph__filters button { border: 1px solid var(--color-border); background: transparent; color: inherit; border-radius: 999px; padding: 3px 12px; font-size: 12px; cursor: pointer; }
.rel-graph__filters button.active { background: #2563eb; border-color: #2563eb; color: #fff; }
.rel-graph__legend { display: flex; gap: 16px; flex-wrap: wrap; align-items: center; font-size: 11.5px; color: var(--color-text-muted); margin: 8px 0 4px; }
.rel-graph__legend i { display: inline-block; width: 16px; height: 3px; border-radius: 2px; vertical-align: middle; margin-right: 5px; }
.rel-graph__hint { margin-left: auto; }
.rel-graph__svg { width: 100%; height: auto; cursor: grab; touch-action: none; user-select: none; }
.rel-graph__svg:active { cursor: grabbing; }
.rel-graph__node { cursor: pointer; transition: opacity 0.15s; }
.rel-graph__card { fill: var(--color-bg-surface); filter: drop-shadow(0 1px 3px rgb(0 0 0 / 0.14)); }
.rel-graph__name { fill: var(--color-text-primary); }
.rel-graph__sub { fill: var(--color-text-muted); }
.rel-graph__edge-label-bg { fill: var(--color-bg-surface); fill-opacity: 0.92; }
.rel-graph__empty, .rel-graph__detail { font-size: 12px; color: var(--color-text-muted); margin: 6px 0 0; }
</style>
