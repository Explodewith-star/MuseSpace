<script setup lang="ts">
import { ref } from 'vue'
import AppButton from '@/components/base/AppButton.vue'
import AppInput from '@/components/base/AppInput.vue'
import AppModal from '@/components/base/AppModal.vue'
import { prepareFirstCaseProject, type FirstCasePreparationReceipt } from '@/api/first-case-preparation'

const open = ref(false)
const loading = ref(false)
const name = ref('')
const receipt = ref<FirstCasePreparationReceipt>()
const warning = ref('')
// Retain the exact request on an ambiguous result; users must not silently submit a different route.
let pending: { requestId: string, name: string } | undefined

async function submit(): Promise<void> {
  if (loading.value || receipt.value || !name.value.trim()) return
  warning.value = ''
  loading.value = true
  try {
    pending ??= { requestId: crypto.randomUUID(), name: name.value.trim() }
    receipt.value = await prepareFirstCaseProject(pending.requestId, pending.name)
  } catch {
    warning.value = '没有确认本次创建结果。可以按原编号重查，请勿改走普通创建或生成。'
  } finally {
    loading.value = false
  }
}

function reset() {
  if (!receipt.value || loading.value) return
  pending = undefined
  name.value = ''
  warning.value = ''
  receipt.value = undefined
  open.value = false
}
</script>

<template>
  <div>
    <AppButton variant="secondary" @click="open = true">新建首案项目（仅准备）</AppButton>
    <AppModal v-model="open" title="新建首案项目（仅准备）" width="520px">
      <p>创建一个全新的个人原创项目、故事链和空白首案大纲。不导入旧稿，不启动 AI。</p>
      <p role="status">此操作只准备项目结构，不核验作者批准或启动生成。请按正式首案流程核准策划、章纲及可见范围。</p>
      <template v-if="receipt">
        <p v-if="receipt.outcome === 'Created'"><strong>新的原创项目和首案大纲已创建。</strong></p>
        <p v-else><strong>找到本次请求对应的已有项目。</strong> 内容可能已更新，请打开项目核对。</p>
        <RouterLink :to="{ name: 'ProjectChapters', params: { id: receipt.projectId } }">打开首案项目</RouterLink>
      </template>
      <template v-else>
        <AppInput id="new-first-case-name" v-model="name" label="新项目名称" :disabled="loading || !!warning" />
        <p v-if="warning" role="alert">{{ warning }}</p>
      </template>
      <template #footer>
        <AppButton v-if="receipt" @click="reset">关闭</AppButton>
        <AppButton v-else :disabled="loading || !name.trim() || name.trim().length > 500" :loading="loading" @click="submit">
          {{ warning ? '按原编号重查' : '只创建空白首案项目' }}
        </AppButton>
      </template>
    </AppModal>
  </div>
</template>
