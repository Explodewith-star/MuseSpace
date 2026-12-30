import { ref, reactive, onMounted } from 'vue'
import { useRoute } from 'vue-router'
import { getWorldRules, createWorldRule, updateWorldRule, deleteWorldRule } from '@/api/worldRules'
import { useToast } from '@/composables/useToast'
import type { WorldRuleResponse } from '@/types/models'
import type { CreateWorldRuleForm } from './types'

const emptyForm = (): CreateWorldRuleForm => ({
  title: '',
  description: '',
  category: '',
  priority: 5,
  isHardConstraint: false,
  writerVisible: true,
  ruleKind: 'World', boundary: '', exceptions: '', isLocked: false, forbiddenPhrases: '',
})

export function initWorldRulesState() {
  const route = useRoute()
  const toast = useToast()
  const projectId = route.params.id as string

  const rules = ref<WorldRuleResponse[]>([])
  const loading = ref(false)

  const drawerOpen = ref(false)
  const createLoading = ref(false)
  const createForm = reactive<CreateWorldRuleForm>(emptyForm())

  const deleteTarget = ref<WorldRuleResponse | null>(null)
  const deleteLoading = ref(false)

  async function loadRules(): Promise<void> {
    loading.value = true
    try {
      rules.value = await getWorldRules(projectId)
    } catch {
      // handled
    } finally {
      loading.value = false
    }
  }

  const createTrigger = ref(0)

  function openCreate(): void {
    if (!drawerOpen.value) {
      Object.assign(createForm, emptyForm())
    }
    drawerOpen.value = true
    createTrigger.value++
  }

  async function submitCreate(): Promise<void> {
    if (!createForm.title.trim()) return
    createLoading.value = true
    try {
      const rule = await createWorldRule(projectId, {
        title: createForm.title,
        description: createForm.description || undefined,
        category: createForm.category || undefined,
        priority: createForm.priority,
        isHardConstraint: createForm.isHardConstraint,
        writerVisible: createForm.writerVisible,
        ruleKind: createForm.ruleKind, boundary: createForm.boundary || undefined,
        exceptions: createForm.exceptions || undefined, isLocked: createForm.isLocked,
        forbiddenPhrases: createForm.forbiddenPhrases || undefined,
      })
      rules.value.push(rule)
      await loadRules()
      drawerOpen.value = false
      toast.success('规则添加成功')
    } catch {
      // handled
    } finally {
      createLoading.value = false
    }
  }

  async function confirmDelete(): Promise<void> {
    if (!deleteTarget.value) return
    deleteLoading.value = true
    try {
      await deleteWorldRule(projectId, deleteTarget.value.id)
      rules.value = rules.value.filter((r) => r.id !== deleteTarget.value!.id)
      deleteTarget.value = null
      toast.success('规则已删除')
    } catch {
      // handled
    } finally {
      deleteLoading.value = false
    }
  }

  onMounted(loadRules)

  return {
    rules,
    loading,
    drawerOpen,
    createTrigger,
    createForm,
    createLoading,
    openCreate,
    submitCreate,
    deleteTarget,
    deleteLoading,
    openDelete: (r: WorldRuleResponse) => { deleteTarget.value = r },
    cancelDelete: () => { deleteTarget.value = null },
    confirmDelete,
    ...useEditRule(rules, projectId, toast),
  }
}

function useEditRule(
  rules: ReturnType<typeof ref<WorldRuleResponse[]>>,
  projectId: string,
  toast: ReturnType<typeof import('@/composables/useToast').useToast>,
) {
  const editTarget = ref<WorldRuleResponse | null>(null)
  const editDrawerOpen = ref(false)
  const editForm = reactive<CreateWorldRuleForm>({
    title: '',
    description: '',
    category: '',
    priority: 5,
    isHardConstraint: false,
  writerVisible: true,
    ruleKind: 'World', boundary: '', exceptions: '', isLocked: false, forbiddenPhrases: '',
  })
  const editTrigger = ref(0)
  const editLoading = ref(false)

  function openEdit(r: WorldRuleResponse): void {
    const isRestoring = editDrawerOpen.value && editTarget.value?.id === r.id
    editTarget.value = r
    if (!isRestoring) {
      Object.assign(editForm, {
        title: r.title,
        description: r.description ?? '',
        category: r.category ?? '',
        priority: r.priority,
        isHardConstraint: r.isHardConstraint,
        writerVisible: r.writerVisible,
        ruleKind: r.ruleKind ?? 'World', boundary: r.boundary ?? '', exceptions: r.exceptions ?? '',
        isLocked: r.isLocked ?? false, forbiddenPhrases: r.forbiddenPhrases ?? '',
      })
    }
    editDrawerOpen.value = true
    editTrigger.value++
  }

  function resetEditForm(): void {
    if (editTarget.value) openEdit(editTarget.value)
  }

  async function submitEdit(): Promise<void> {
    if (!editTarget.value || !editForm.title.trim()) return
    editLoading.value = true
    try {
      const updated = await updateWorldRule(projectId, editTarget.value.id, {
        title: editForm.title,
        description: editForm.description || undefined,
        category: editForm.category || undefined,
        priority: editForm.priority,
        isHardConstraint: editForm.isHardConstraint,
        writerVisible: editForm.writerVisible,
        ruleKind: editForm.ruleKind, boundary: editForm.boundary || undefined,
        exceptions: editForm.exceptions || undefined, isLocked: editForm.isLocked,
        forbiddenPhrases: editForm.forbiddenPhrases || undefined,
      })
      const idx = (rules.value ?? []).findIndex((r) => r.id === updated.id)
      if (idx !== -1) rules.value!.splice(idx, 1, updated)
      editDrawerOpen.value = false
      toast.success('规则已更新')
    } catch {
      // handled
    } finally {
      editLoading.value = false
    }
  }

  return { editDrawerOpen, editForm, editLoading, editTrigger, openEdit, resetEditForm, submitEdit }
}
