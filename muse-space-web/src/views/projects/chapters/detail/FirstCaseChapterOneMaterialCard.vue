<script setup lang="ts">
defineProps<{
  status?: {
    contractVersion: 1 | 2
    materials: 'AwaitingMaterials' | 'NeedsVerification' | 'MaterialsMatch'
    chapterVersion: number
    taskEvidence: 'NoVerifiedSameRunTask'
  }
}>()
</script>

<template>
  <section v-if="status && (status.contractVersion === 1 || status.contractVersion === 2) && status.taskEvidence === 'NoVerifiedSameRunTask'"
    aria-label="首案第 1 章资料（只读）">
    <h2>首案第 1 章资料（只读）</h2>
    <p v-if="status.materials === 'MaterialsMatch'" role="status">已核对：固定资料与本章当前版本匹配。</p>
    <p v-else-if="status.materials === 'AwaitingMaterials'" role="status">尚无适用于本章当前范围的固定资料。</p>
    <p v-else role="status">资料或版本需要重新核验。</p>
    <p>未核实本轮生成任务。这里只查询，不会提交生成。</p>
  </section>
</template>
