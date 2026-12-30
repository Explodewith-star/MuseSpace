import { defineStore } from 'pinia'
import { ref } from 'vue'
import type { StoryProjectResponse } from '@/types/models'
import { getProject } from '@/api/projects'

export const useProjectStore = defineStore('project', () => {
  const current = ref<StoryProjectResponse | null>(null)
  const loading = ref(false)

  /** 当前创作大纲 ID：跨页面共享 + 按项目持久化，Canon/伏笔/人物/章节/大纲页默认跟随，
   * 避免落到内置空大纲录错资料。 */
  const activeOutlineId = ref('')
  const outlineKey = (projectId: string) => `musespace_active_outline_${projectId}`
  function setActiveOutline(id: string) {
    activeOutlineId.value = id
    if (current.value?.id && id) localStorage.setItem(outlineKey(current.value.id), id)
  }
  /** 恢复该项目上次的创作大纲（刷新/重进后仍跟随）。 */
  function restoreActiveOutline(projectId: string): string {
    if (!activeOutlineId.value)
      activeOutlineId.value = localStorage.getItem(outlineKey(projectId)) ?? ''
    return activeOutlineId.value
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

  return { current, loading, load, clear, activeOutlineId, setActiveOutline, restoreActiveOutline }
})
