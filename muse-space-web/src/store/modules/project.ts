import { defineStore } from 'pinia'
import { ref } from 'vue'
import type { StoryProjectResponse } from '@/types/models'
import { getProject } from '@/api/projects'

export const useProjectStore = defineStore('project', () => {
  const current = ref<StoryProjectResponse | null>(null)
  const loading = ref(false)

  /** 当前项目最后激活的大纲 ID，跨页面共享，避免页面切换后大纲被重置 */
  const activeOutlineId = ref('')
  function setActiveOutline(id: string) {
    activeOutlineId.value = id
  }

  async function load(id: string): Promise<void> {
    if (current.value?.id === id) return
    loading.value = true
    try {
      current.value = await getProject(id)
    } catch {
      // error toast shown by http layer
    } finally {
      loading.value = false
    }
  }

  function clear(): void {
    current.value = null
    activeOutlineId.value = ''
  }

  return { current, loading, load, clear, activeOutlineId, setActiveOutline }
})
