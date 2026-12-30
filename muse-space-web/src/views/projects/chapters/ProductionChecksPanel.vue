<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import {
  getProductionChecks,
  type ExpositoryDialogueItem,
  type MysteryPressureItem,
  type RulePreembeddingItem,
} from '@/api/productionChecks'

const props = defineProps<{ projectId: string }>()

const loading = ref(true)
const error = ref('')
const expanded = ref(false)
const rules = ref<RulePreembeddingItem[]>([])
const dialogues = ref<ExpositoryDialogueItem[]>([])
const pressures = ref<MysteryPressureItem[]>([])

const missingPlants = computed(() => rules.value.filter((r) => !r.planted))
const attentionDialogues = computed(() => dialogues.value.filter((d) => d.needsAttention))
const weakPressures = computed(() =>
  pressures.value.filter((p) => p.passed < p.total).sort((a, b) => a.passed - b.passed),
)
const summary = computed(
  () =>
    `规则预埋缺失 ${missingPlants.value.length}/${rules.value.length} · ` +
    `解释对白需注意 ${attentionDialogues.value.length} 章 · ` +
    `神秘压迫感未满 ${weakPressures.value.length}/${pressures.value.length} 章`,
)

onMounted(async () => {
  try {
    const data = await getProductionChecks(props.projectId)
    rules.value = data.rulePreembedding ?? []
    dialogues.value = data.expositoryDialogue ?? []
    pressures.value = data.mysteryPressure ?? []
  } catch {
    error.value = '生产检查加载失败（只读分析，不影响正文）'
  } finally {
    loading.value = false
  }
})
</script>

<template>
  <section class="production-checks" data-testid="production-checks">
    <button type="button" class="production-checks__head" @click="expanded = !expanded">
      <span class="production-checks__title">生产检查 · 规则预埋 / 解释对白 / 神秘压迫感（建议级）</span>
      <span class="production-checks__summary">
        {{ loading ? '分析定稿中…' : error || summary }}
      </span>
      <span>{{ expanded ? '收起' : '展开' }}</span>
    </button>
    <div v-if="expanded && !loading && !error" class="production-checks__body">
      <div class="production-checks__col">
        <h4>① 规则预埋校验（显形前须有物象埋点）</h4>
        <p v-if="rules.length === 0" class="production-checks__empty">
          无已显形的锁定/硬规则（或规则未登记物象锚点；可在规则描述写「物象：X、Y」）
        </p>
        <article v-for="r in rules" :key="r.ruleTitle" class="production-checks__item">
          <strong :class="r.planted ? 'ok' : 'warn'">
            {{ r.planted ? '已埋点' : '缺埋点' }} · {{ r.ruleTitle }}
          </strong>
          <p>{{ r.detail }}</p>
          <p class="production-checks__evidence">
            显形（第{{ r.revealChapter }}章）：「{{ r.revealSentence }}」
            <template v-if="r.plantedSentence">
              <br />埋点（第{{ r.plantedChapter }}章）：「{{ r.plantedSentence }}」
            </template>
          </p>
        </article>
      </div>
      <div class="production-checks__col">
        <h4>② 解释对白检测（长对白/规则复述/主题句）</h4>
        <p v-if="dialogues.length === 0" class="production-checks__empty">未标记到说明书式对白</p>
        <article
          v-for="d in dialogues.slice(0, 8)"
          :key="d.chapter"
          class="production-checks__item"
        >
          <strong :class="d.needsAttention ? 'warn' : 'ok'">
            第{{ d.chapter }}章 · {{ d.flaggedCount }} 条 · 占对白 {{ Math.round(d.density * 100) }}%
          </strong>
          <p v-for="(f, i) in d.flags.slice(0, 2)" :key="i" class="production-checks__evidence">
            [{{ f.reasons.join('+') }}]「{{ f.snippet }}」
          </p>
        </article>
      </div>
      <div class="production-checks__col">
        <h4>③ 神秘压迫感清单（鬼留白/压迫三源/退路/倒计时/代价）</h4>
        <p v-if="pressures.length === 0" class="production-checks__empty">无恐怖场景章</p>
        <article
          v-for="p in weakPressures.slice(0, 8)"
          :key="p.chapter"
          class="production-checks__item"
        >
          <strong class="warn">第{{ p.chapter }}章 · {{ p.passed }}/{{ p.total }} 通过</strong>
          <p
            v-for="item in p.items.filter((i) => !i.passed)"
            :key="item.key"
            class="production-checks__evidence"
          >
            ✗ {{ item.label }}（{{ item.evidence }}）→ {{ item.advice }}
          </p>
        </article>
        <p v-if="pressures.length > 0 && weakPressures.length === 0" class="production-checks__empty">
          全部恐怖场景章清单满分
        </p>
      </div>
    </div>
  </section>
</template>

<style scoped>
.production-checks {
  margin: 12px 0;
  border: 1px solid var(--border-color, #e5e7eb);
  border-radius: 10px;
  background: var(--card-bg, #fff);
}
.production-checks__head {
  display: flex;
  gap: 12px;
  align-items: center;
  width: 100%;
  padding: 10px 14px;
  background: none;
  border: none;
  cursor: pointer;
  text-align: left;
  font: inherit;
  color: inherit;
}
.production-checks__title { font-weight: 600; }
.production-checks__summary { flex: 1; opacity: 0.75; font-size: 13px; }
.production-checks__body {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(280px, 1fr));
  gap: 16px;
  padding: 4px 14px 14px;
}
.production-checks__col h4 { margin: 6px 0 8px; font-size: 14px; }
.production-checks__item { margin-bottom: 10px; font-size: 13px; }
.production-checks__item p { margin: 3px 0; }
.production-checks__evidence { opacity: 0.78; }
.production-checks__empty { opacity: 0.65; font-size: 13px; }
.ok { color: #15803d; }
.warn { color: #b45309; }
</style>
