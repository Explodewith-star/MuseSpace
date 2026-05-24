<script setup lang="ts">
import { ref, computed, watch, nextTick, onUnmounted } from 'vue'
import { useRouter } from 'vue-router'
import AppButton from '@/components/base/AppButton.vue'
import { useAgentProgress } from '@/composables/useAgentProgress'
import {
  startCreativeSession,
  sendCreativeMessage,
  confirmCreativeSession,
  cancelCreativeSession,
} from '@/api/creativeSessions'
import type { CreativeSessionResponse, CreativeMessageResponse } from '@/types/models'
import { renderMarkdown } from '@/utils/markdown'

const router = useRouter()

const props = defineProps<{
  projectId: string
  storyOutlineId?: string
}>()

const emit = defineEmits<{
  (e: 'close'): void
}>()

// ── 状态
const session = ref<CreativeSessionResponse | null>(null)
const messages = ref<CreativeMessageResponse[]>([])
const streamingContent = ref('')
const isStreaming = ref(false)
const isReady = ref(false)
const confirmLoading = ref(false)
const inputText = ref('')
const sendLoading = ref(false)
type DonePhase = 'idle' | 'pending' | 'done'
const donePhase = ref<DonePhase>('idle')
const errorMsg = ref('')
const messagesEl = ref<HTMLElement | null>(null)

// ── 可拖拽宽度
const panelWidth = ref(580)
const isResizing = ref(false)

function startResize(e: MouseEvent) {
  isResizing.value = true
  document.addEventListener('mousemove', doResize)
  document.addEventListener('mouseup', stopResize)
  e.preventDefault()
}
function doResize(e: MouseEvent) {
  if (!isResizing.value) return
  panelWidth.value = Math.min(Math.max(window.innerWidth - e.clientX, 360), 960)
}
function stopResize() {
  isResizing.value = false
  document.removeEventListener('mousemove', doResize)
  document.removeEventListener('mouseup', stopResize)
}
onUnmounted(() => {
  document.removeEventListener('mousemove', doResize)
  document.removeEventListener('mouseup', stopResize)
})

// ── SignalR
const { latestEvent, joinProject, stop: stopSignalR } = useAgentProgress()
watch(latestEvent, (event) => {
  if (
    event?.taskType === 'outline' &&
    event.stage === 'done' &&
    event.projectId === props.projectId &&
    donePhase.value === 'pending'
  ) {
    donePhase.value = 'done'
  }
})

// ── 初始化
async function init() {
  errorMsg.value = ''
  try {
    const s = await startCreativeSession(props.projectId, props.storyOutlineId)
    session.value = s
    messages.value = s.messages ?? []
    await joinProject(props.projectId)
  } catch {
    errorMsg.value = '会话启动失败，请关闭后重试'
  }
}
init()

// ── 发送消息
async function send() {
  const content = inputText.value.trim()
  if (!content || sendLoading.value || isStreaming.value || !session.value) return
  sendLoading.value = true
  isStreaming.value = true
  streamingContent.value = ''
  errorMsg.value = ''
  isReady.value = false
  messages.value.push({ id: crypto.randomUUID(), role: 'user', content, purpose: 'Chat', createdAt: new Date().toISOString() })
  inputText.value = ''
  scrollToBottom()
  try {
    await sendCreativeMessage(
      props.projectId,
      session.value.id,
      content,
      (token) => { streamingContent.value += token; scrollToBottom() },
      (messageId, ready) => {
        const visible = streamingContent.value.replace(/\[\[READY_TO_CONFIRM\]\]/g, '').trimEnd()
        messages.value.push({ id: messageId || crypto.randomUUID(), role: 'assistant', content: visible, purpose: ready ? 'ConfirmationRequest' : 'Chat', createdAt: new Date().toISOString() })
        streamingContent.value = ''
        isStreaming.value = false
        isReady.value = ready
        sendLoading.value = false
        scrollToBottom()
      },
      (msg) => { errorMsg.value = msg; streamingContent.value = ''; isStreaming.value = false; sendLoading.value = false },
    )
  } catch {
    errorMsg.value = '发送失败，请重试'
    streamingContent.value = ''
    isStreaming.value = false
    sendLoading.value = false
  }
}

function handleKeydown(e: KeyboardEvent) {
  if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); send() }
}

// 跳过对话，直接触发 AI 整合方向
function sendDirectGenerate() {
  inputText.value = '请不要再问了，直接基于已有信息整合成一份创作方向摘要并确认。'
  send()
}

// ── 确认生成大纲
async function confirmAndGenerate() {
  if (!session.value || confirmLoading.value) return
  confirmLoading.value = true
  errorMsg.value = ''
  try {
    await confirmCreativeSession(props.projectId, session.value.id)
    donePhase.value = 'pending'
  } catch (e: unknown) {
    errorMsg.value = e instanceof Error ? e.message : '提交失败，请重试'
  } finally {
    confirmLoading.value = false
  }
}

// ── 关闭
async function close() {
  if (session.value && session.value.status === 'Active') {
    try { await cancelCreativeSession(props.projectId, session.value.id) } catch {}
  }
  stopSignalR()
  emit('close')
}

function goToOutline() { router.push(`/projects/${props.projectId}/outline`) }

function scrollToBottom() {
  nextTick(() => { if (messagesEl.value) messagesEl.value.scrollTop = messagesEl.value.scrollHeight })
}

const canSend = computed(() => inputText.value.trim().length > 0 && !sendLoading.value && !isStreaming.value)

// renderMarkdown 已提取到 @/utils/markdown，此处不再重复定义
</script>

<template>
  <!-- 半透明遮罩 -->
  <div class="cg-overlay" @click="close" />

  <!-- 侧边面板 -->
  <div class="cg-panel" :class="{ resizing: isResizing }" :style="{ width: panelWidth + 'px' }">

    <!-- 左侧拖拽调宽手柄 -->
    <div class="cg-resize-handle" title="拖拽调整宽度" @mousedown.prevent="startResize" />

    <!-- ── 头部 ─────────────────────────────────────────────────── -->
    <header class="cg-header">
      <div class="cg-header__left">
        <div class="cg-header__icon">
          <i class="i-lucide-sparkles" />
        </div>
        <div class="cg-header__text">
          <span class="cg-header__title">创作引导</span>
          <span class="cg-header__sub">AI 对话梳理方向，确认后生成大纲</span>
        </div>
      </div>
      <button class="cg-close" aria-label="关闭" @click="close">
        <i class="i-lucide-x" />
      </button>
    </header>

    <!-- ── 错误横幅 ──────────────────────────────────────────────── -->
    <div v-if="errorMsg" class="cg-error">
      <i class="i-lucide-alert-circle" />
      {{ errorMsg }}
    </div>

    <!-- ── 消息列表 ───────────────────────────────────────────────── -->
    <div ref="messagesEl" class="cg-messages">

      <!-- 空状态引导 -->
      <div v-if="!messages.length && !isStreaming" class="cg-empty">
        <div class="cg-empty__icon"><i class="i-lucide-message-circle-more" /></div>
        <p class="cg-empty__tip">和 AI 聊聊你的创作想法<br>逐步明确大纲的方向与结构</p>
      </div>

      <!-- 消息气泡 -->
      <template v-for="msg in messages" :key="msg.id">
        <!-- AI 消息 -->
        <div v-if="msg.role === 'assistant'" class="cg-row cg-row--ai">
          <div class="cg-avatar"><i class="i-lucide-sparkles" /></div>
          <div class="cg-bubble cg-bubble--ai">
            <p class="cg-bubble__text" v-html="renderMarkdown(msg.content)" />
            <div v-if="msg.purpose === 'ConfirmationRequest'" class="cg-ready-hint">
              <i class="i-lucide-check-circle-2" />
              创作方向已明确，可以确认生成大纲了
            </div>
          </div>
        </div>
        <!-- 用户消息 -->
        <div v-else class="cg-row cg-row--user">
          <div class="cg-bubble cg-bubble--user">
            <p class="cg-bubble__text">{{ msg.content }}</p>
          </div>
        </div>
      </template>

      <!-- 流式输出气泡 -->
      <div v-if="isStreaming || streamingContent" class="cg-row cg-row--ai">
        <div class="cg-avatar"><i class="i-lucide-sparkles" /></div>
        <div class="cg-bubble cg-bubble--ai cg-bubble--streaming">
          <template v-if="streamingContent">
            <p class="cg-bubble__text" v-html="renderMarkdown(streamingContent) + '<span class=&quot;cg-cursor&quot;></span>'" />
          </template>
          <template v-else>
            <div class="cg-typing"><span /><span /><span /></div>
          </template>
        </div>
      </div>

      <!-- 大纲生成中 -->
      <div v-if="donePhase === 'pending'" class="cg-status cg-status--pending">
        <i class="i-lucide-loader-2 animate-spin" />
        <span>大纲生成中，请稍候…</span>
      </div>

      <!-- 大纲生成完成 -->
      <div v-if="donePhase === 'done'" class="cg-status cg-status--done">
        <i class="i-lucide-check-circle-2" />
        <span>大纲已生成！</span>
        <button class="cg-view-btn" @click="goToOutline">
          查看大纲建议 <i class="i-lucide-arrow-right" />
        </button>
      </div>
    </div>

    <!-- ── 底部操作区 ─────────────────────────────────────────────── -->
    <footer class="cg-footer">
      <!-- 确认生成按钮 -->
      <div v-if="isReady && donePhase === 'idle'" class="cg-confirm-bar">
        <button class="cg-confirm-btn" :disabled="confirmLoading" @click="confirmAndGenerate">
          <i v-if="confirmLoading" class="i-lucide-loader-2 animate-spin" />
          <i v-else class="i-lucide-check" />
          确认方向，生成大纲
        </button>
      </div>

      <!-- 输入框 -->
      <div v-if="donePhase === 'idle'" class="cg-input-wrap">
        <textarea
          v-model="inputText"
          class="cg-input"
          placeholder="说说你的创作想法…（Enter 发送，Shift+Enter 换行）"
          rows="3"
          :disabled="sendLoading || isStreaming"
          @keydown="handleKeydown"
        />
        <button class="cg-send-btn" :disabled="!canSend" @click="send">
          <i class="i-lucide-send" />
        </button>
      </div>

      <!-- 直接生成快捷键（至少有一条消息后显示） -->
      <div v-if="donePhase === 'idle' && messages.length >= 2 && !isStreaming" class="cg-quick-bar">
        <button class="cg-quick-btn" :disabled="sendLoading" @click="sendDirectGenerate">
          <i class="i-lucide-zap" />
          不要再问了，直接生成
        </button>
      </div>

      <!-- 完成后关闭 -->
      <div v-if="donePhase === 'done'" class="cg-done-actions">
        <AppButton variant="ghost" size="sm" @click="close">关闭面板</AppButton>
      </div>
    </footer>
  </div>
</template>

<style scoped>
/* ─── 遮罩 ──────────────────────────────────────────────────────── */
.cg-overlay {
  position: fixed; inset: 0;
  background: rgba(0,0,0,.22);
  backdrop-filter: blur(2px);
  z-index: 200;
}

/* ─── 面板 ──────────────────────────────────────────────────────── */
.cg-panel {
  position: fixed; top: 0; right: 0; bottom: 0;
  min-width: 360px; max-width: 960px;
  background: var(--color-bg-surface);
  border-left: 1px solid var(--color-border);
  box-shadow: -12px 0 48px rgba(0,0,0,.14);
  display: flex; flex-direction: column;
  z-index: 201;
  animation: cgSlide .22s cubic-bezier(.22,1,.36,1);
}
@keyframes cgSlide {
  from { transform: translateX(40px); opacity: 0; }
  to   { transform: none; opacity: 1; }
}

/* ─── 拖拽手柄 ──────────────────────────────────────────────────── */
.cg-resize-handle {
  position: absolute; left: 0; top: 0; bottom: 0; width: 6px;
  cursor: col-resize; z-index: 10;
}
.cg-resize-handle::before {
  content: ''; position: absolute; inset: 0 2px;
  background: transparent; border-radius: 2px;
  transition: background .15s;
}
.cg-resize-handle:hover::before,
.cg-panel.resizing .cg-resize-handle::before {
  background: var(--color-primary);
}

/* ─── 头部 ──────────────────────────────────────────────────────── */
.cg-header {
  display: flex; align-items: center; justify-content: space-between;
  padding: 16px 16px 14px 22px;
  border-bottom: 1px solid var(--color-border);
  flex-shrink: 0;
}
.cg-header__left { display: flex; align-items: center; gap: 12px; }
.cg-header__icon {
  display: flex; align-items: center; justify-content: center;
  width: 40px; height: 40px; border-radius: 12px; flex-shrink: 0;
  background: color-mix(in srgb, var(--color-primary) 12%, transparent);
  color: var(--color-primary); font-size: 20px;
}
.cg-header__text { display: flex; flex-direction: column; gap: 2px; }
.cg-header__title { font-size: 15px; font-weight: 700; color: var(--color-text); line-height: 1.2; }
.cg-header__sub { font-size: 12px; color: var(--color-text-muted); }
.cg-close {
  display: flex; align-items: center; justify-content: center;
  width: 32px; height: 32px; border: none; border-radius: 8px;
  background: transparent; color: var(--color-text-muted);
  cursor: pointer; transition: background .15s, color .15s;
}
.cg-close:hover { background: var(--color-hover); color: var(--color-text); }

/* ─── 错误横幅 ──────────────────────────────────────────────────── */
.cg-error {
  display: flex; align-items: center; gap: 7px;
  padding: 10px 20px; flex-shrink: 0;
  background: #fef2f2; color: #ef4444; font-size: 13px;
  border-bottom: 1px solid #fee2e2;
}

/* ─── 消息列表 ──────────────────────────────────────────────────── */
.cg-messages {
  flex: 1; overflow-y: auto;
  padding: 20px 16px 8px;
  display: flex; flex-direction: column; gap: 18px;
  scroll-behavior: smooth;
  background: var(--color-bg-elevated);
}

/* ─── 空状态 ────────────────────────────────────────────────────── */
.cg-empty {
  margin: auto; display: flex; flex-direction: column;
  align-items: center; gap: 16px; padding: 40px 24px;
  text-align: center; color: var(--color-text-muted);
}
.cg-empty__icon {
  display: flex; align-items: center; justify-content: center;
  width: 60px; height: 60px; border-radius: 18px; font-size: 28px;
  background: color-mix(in srgb, var(--color-primary) 8%, transparent);
  color: var(--color-primary);
}
.cg-empty__tip { margin: 0; font-size: 14px; line-height: 1.8; max-width: 240px; }

/* ─── 消息行 ────────────────────────────────────────────────────── */
.cg-row { display: flex; gap: 10px; }
.cg-row--ai  { align-items: flex-start; }
.cg-row--user { justify-content: flex-end; }

.cg-avatar {
  display: flex; align-items: center; justify-content: center;
  width: 32px; height: 32px; border-radius: 9px; flex-shrink: 0; margin-top: 1px;
  background: color-mix(in srgb, var(--color-primary) 12%, transparent);
  color: var(--color-primary); font-size: 15px;
}

/* ─── 气泡 ──────────────────────────────────────────────────────── */
.cg-bubble {
  max-width: 80%; padding: 12px 15px; border-radius: 14px;
  font-size: 14px; line-height: 1.75; word-break: break-word;
}
.cg-bubble--ai {
  background: var(--color-bg-surface);
  border: 1px solid var(--color-border);
  color: var(--color-text);
  border-top-left-radius: 4px;
}
.cg-bubble--user {
  background: var(--color-primary);
  color: #fff;
  border-bottom-right-radius: 4px;
}
.cg-bubble--streaming { min-width: 52px; }
.cg-bubble__text { margin: 0; white-space: pre-wrap; }
.cg-bubble__text :deep(strong) { font-weight: 700; }
.cg-bubble__text :deep(em) { font-style: italic; }
.cg-bubble__text :deep(code) {
  font-family: 'Consolas', 'Menlo', monospace; font-size: .88em;
  background: color-mix(in srgb, var(--color-primary) 10%, transparent);
  color: var(--color-primary); padding: 1px 5px; border-radius: 4px;
}
.cg-bubble__text :deep(ul) { margin: 6px 0 4px; padding-left: 18px; }
.cg-bubble__text :deep(li) { margin: 3px 0; list-style: disc; }

/* ─── 打字动效 ──────────────────────────────────────────────────── */
.cg-typing { display: flex; gap: 5px; align-items: center; padding: 3px 0; }
.cg-typing span {
  width: 7px; height: 7px; border-radius: 50%;
  background: var(--color-text-muted);
  animation: cgBounce 1.2s ease-in-out infinite;
}
.cg-typing span:nth-child(2) { animation-delay: .2s; }
.cg-typing span:nth-child(3) { animation-delay: .4s; }
@keyframes cgBounce {
  0%,60%,100% { transform: translateY(0); opacity:.35; }
  30%          { transform: translateY(-6px); opacity:1; }
}

.cg-cursor {
  display: inline-block; width: 2px; height: 15px;
  background: currentColor; margin-left: 1px;
  vertical-align: text-bottom;
  animation: cgBlink .8s step-end infinite;
}
@keyframes cgBlink { 50% { opacity: 0; } }

/* ─── 就绪提示 ──────────────────────────────────────────────────── */
.cg-ready-hint {
  display: flex; align-items: center; gap: 6px;
  margin-top: 10px; padding-top: 10px;
  border-top: 1px solid var(--color-border);
  font-size: 12px; font-weight: 600;
  color: var(--color-success, #16a34a);
}

/* ─── 状态卡片 ──────────────────────────────────────────────────── */
.cg-status {
  display: flex; align-items: center; gap: 9px;
  padding: 13px 16px; border-radius: 10px; border: 1px solid;
  font-size: 13px; font-weight: 500;
}
.cg-status--pending { background: #fffbeb; color: #b45309; border-color: #fde68a; }
.cg-status--done    { background: #f0fdf4; color: #15803d; border-color: #bbf7d0; }
.cg-view-btn {
  margin-left: auto; display: flex; align-items: center; gap: 5px;
  padding: 5px 12px; border: 1px solid currentColor; border-radius: 6px;
  background: transparent; color: inherit; font-size: 12px; font-weight: 600;
  cursor: pointer; transition: background .15s;
}
.cg-view-btn:hover { background: rgba(0,0,0,.06); }

/* ─── 底部 ──────────────────────────────────────────────────────── */
.cg-footer {
  border-top: 1px solid var(--color-border);
  padding: 12px 16px 18px;
  flex-shrink: 0; display: flex; flex-direction: column; gap: 10px;
  background: var(--color-bg-surface);
}

/* ─── 确认按钮 ──────────────────────────────────────────────────── */
.cg-confirm-bar { display: flex; }
.cg-confirm-btn {
  flex: 1; display: flex; align-items: center; justify-content: center; gap: 8px;
  padding: 12px 20px; border: none; border-radius: 10px;
  background: var(--color-primary); color: #fff;
  font-size: 14px; font-weight: 700; cursor: pointer;
  transition: opacity .15s, transform .1s;
}
.cg-confirm-btn:hover:not(:disabled) { opacity: .9; transform: translateY(-1px); }
.cg-confirm-btn:disabled { opacity: .5; cursor: not-allowed; }

/* ─── 输入区 ────────────────────────────────────────────────────── */
.cg-input-wrap { position: relative; }
.cg-input {
  width: 100%; box-sizing: border-box;
  resize: none; border: 1.5px solid var(--color-border);
  border-radius: 12px; padding: 11px 52px 11px 14px;
  font-size: 14px; line-height: 1.6;
  color: var(--color-text); background: var(--color-bg-surface);
  outline: none; font-family: inherit; min-height: 76px;
  transition: border-color .15s, box-shadow .15s;
}
.cg-input:focus {
  border-color: var(--color-primary);
  box-shadow: 0 0 0 3px color-mix(in srgb, var(--color-primary) 14%, transparent);
}
.cg-input:disabled { opacity: .6; cursor: not-allowed; }
.cg-send-btn {
  position: absolute; right: 10px; bottom: 10px;
  display: flex; align-items: center; justify-content: center;
  width: 36px; height: 36px; border: none; border-radius: 9px;
  background: var(--color-primary); color: #fff; font-size: 16px;
  cursor: pointer; transition: opacity .15s;
}
.cg-send-btn:hover:not(:disabled) { opacity: .85; }
.cg-send-btn:disabled { opacity: .35; cursor: not-allowed; }

/* ─── 完成动作 ──────────────────────────────────────────────────── */
.cg-done-actions { display: flex; justify-content: flex-end; }

/* ─── 直接生成快捷键 ────────────────────────────────────────────── */
.cg-quick-bar { display: flex; }
.cg-quick-btn {
  flex: 1; display: flex; align-items: center; justify-content: center; gap: 6px;
  padding: 8px 14px; border-radius: 8px; border: 1.5px dashed var(--color-border);
  background: transparent; color: var(--color-text-muted);
  font-size: 13px; cursor: pointer; transition: all .15s;
}
.cg-quick-btn:hover:not(:disabled) {
  border-color: var(--color-primary);
  color: var(--color-primary);
  background: color-mix(in srgb, var(--color-primary) 6%, transparent);
}
.cg-quick-btn:disabled { opacity: .4; cursor: not-allowed; }
</style>
