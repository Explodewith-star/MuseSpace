// 对齐后端 MuseSpace.Contracts 层所有 DTO

// ---------- StoryProject ----------
export interface StoryProjectResponse {
  /** Explicit server-owned formal Native first-case project. */
  firstCaseNativeDraft?: boolean
  id: string
  userId?: string | null
  name: string
  description?: string
  genre?: string
  narrativePerspective?: string
  /** 项目大类：原创主线 / 原著续写 / 支线番外 / 扩写改写 */
  outlineType?: string
  createdAt: string
}

export interface CreateStoryProjectRequest {
  name: string
  description?: string
  genre?: string
  narrativePerspective?: string
  /** 项目大类：原创主线 / 原著续写 / 支线番外 / 扩写改写 */
  outlineType?: string
}

// ---------- Chapter ----------
export interface ChapterIdentityCharacter {
  name: string
  aliases: string[]
  forbiddenNames: string[]
  required: boolean
}

export interface ChapterIdentityRoleAction {
  id: string
  actorId: string
  description: string
  required: boolean
}

interface ChapterIdentityPolicyCommon {
  requiredActions: string[]
  deferredOrOptionalActions: string[]
}

export type ChapterIdentityPolicy = ChapterIdentityPolicyCommon & (
  | { version: 1; characters: (ChapterIdentityCharacter & { id?: never })[]; roleActions?: never }
  | { version: 2; characters: (ChapterIdentityCharacter & { id: string })[]; roleActions: ChapterIdentityRoleAction[] }
)

export interface ChapterResponse {
  /** Server-owned discriminator for the explicit first-case Native lane. */
  firstCaseNativeDraft?: boolean
  /** Explicit server-owned native role/summary-evidence protocol capability; not a writer approval. */
  firstCaseNativeRoleEvidence?: boolean
  lastDraftTaskId?: string
  draftTextHash?: string
  privateSingleSubmit?: boolean
  privateRecoveryParentTaskId?: string
  privateRecoveryChapterVersion?: number
  managedPublication?: boolean
  managedPublicationCanAdopt?: boolean
  managedPublicationState?: "pending" | "ready" | "held" | "published" | "savedUnpublished"
  protectedDraftWithheld?: boolean
  adoptionVersion?: number
  identityPolicy?: ChapterIdentityPolicy | null
  identityPolicySha256?: string | null
  identityPolicyStale?: boolean
  /** Server-scoped, default-off author configuration allowance for the isolated role-ID prototype. */
  rolePrototypeConfigurable?: boolean
  /** Explicit default-off scope for the role-ID adoption/continuation extension. */
  roleContinuationEnabled?: boolean
  roleContinuationCanPlaceNext?: boolean
  roleSelectionId?: string | null
  /** Authoritative successor belonging to the current selected predecessor (not an arbitrary number match). */
  roleContinuationNextChapterId?: string | null
  id: string
  storyProjectId: string
  storyOutlineId: string
  number: number
  title?: string
  summary?: string
  goal?: string
  status: number
  allowedRevealLevel?: number
  draftText?: string
  draftSummary?: string
  draftContinuation?: {
    chapterId: string
    number: number
    title?: string | null
    isFinal: boolean
    hasChanged: boolean
  } | null
  finalText?: string
  conflict?: string
  emotionCurve?: string
  keyCharacterIds: string[]
  keyCharacterNames?: Record<string, string>
  mustIncludePoints: string[]
  planEventTags?: string | null
  eventMechanism?: string | null
  targetWordCountMin?: number | null
  targetWordCountMax?: number | null
  sourceSuggestionId?: string
}

export interface CreateChapterRequest {
  number: number
  storyOutlineId?: string
  title?: string
  summary?: string
  goal?: string
  conflict?: string
  emotionCurve?: string
  keyCharacterIds?: string[]
  mustIncludePoints?: string[]
  planEventTags?: string
  eventMechanism?: string
  targetWordCountMin?: number
  targetWordCountMax?: number
  allowedRevealLevel?: number
}

export interface UpdateChapterRequest {
  identityPolicy?: ChapterIdentityPolicy | null
  identityPolicyExpectedChapterVersion?: number
  title?: string
  summary?: string
  goal?: string
  draftText?: string
  finalText?: string
  status?: number
  allowedRevealLevel?: number
  conflict?: string
  emotionCurve?: string
  keyCharacterIds?: string[]
  mustIncludePoints?: string[]
  planEventTags?: string
  eventMechanism?: string
  targetWordCountMin?: number
  targetWordCountMax?: number
}

// ---------- Character ----------
export interface CharacterResponse {
  id: string
  storyProjectId: string
  /** null = 角色池，有值 = 已归属到某大纲 */
  storyOutlineId: string | null
  /** null = 原创角色，有值 = 从该原著提取 */
  sourceNovelId?: string | null
  /** 来源角色池原始 ID，null = 直接新建 */
  sourcePoolCharacterId?: string | null
  name: string
  age?: number
  /** 身份定位：主角/配角/反派/龙套/其他 */
  role?: string
  personalitySummary?: string
  motivation?: string
  speakingStyle?: string
  forbiddenBehaviors?: string
  writerVisible?: boolean
  identityType?: string
  lifeStatus?: string
  currentLocation?: string
  identityLocked?: boolean
  relationships?: string
  injuryState?: string
  bodyTemperature?: string
  stance?: string
  arcStage?: string
  lastAppearanceChapter?: number
  signatureActions?: string
  valuesAnchor?: string
  currentState?: string
  tags?: string
}

export interface CreateCharacterRequest {
  name: string
  age?: number
  role?: string
  personalitySummary?: string
  motivation?: string
  speakingStyle?: string
  forbiddenBehaviors?: string
  writerVisible?: boolean
  identityType?: string
  lifeStatus?: string
  currentLocation?: string
  identityLocked?: boolean
  relationships?: string
  injuryState?: string
  bodyTemperature?: string
  stance?: string
  arcStage?: string
  lastAppearanceChapter?: number
  signatureActions?: string
  valuesAnchor?: string
  publicSecrets?: string
  privateSecrets?: string
  currentState?: string
  tags?: string
}

export interface UpdateCharacterRequest {
  name?: string
  age?: number
  role?: string
  personalitySummary?: string
  motivation?: string
  speakingStyle?: string
  forbiddenBehaviors?: string
  writerVisible?: boolean
  identityType?: string
  lifeStatus?: string
  currentLocation?: string
  identityLocked?: boolean
  relationships?: string
  injuryState?: string
  bodyTemperature?: string
  stance?: string
  arcStage?: string
  lastAppearanceChapter?: number
  signatureActions?: string
  valuesAnchor?: string
  publicSecrets?: string
  privateSecrets?: string
  currentState?: string
  tags?: string
}

export interface ExtractCharacterResponse {
  name: string
  age?: number
  /** 身份定位：主角/配角/反派/龙套/其他 */
  role?: string
  personalitySummary?: string
  motivation?: string
  speakingStyle?: string
  forbiddenBehaviors?: string
  currentState?: string
  sourceChunkCount: number
}

// ---------- WorldRule ----------
export interface WorldRuleResponse {
  id: string
  storyProjectId: string
  title: string
  description?: string
  category?: string
  priority: number
  isHardConstraint: boolean
  writerVisible: boolean
  ruleKind?: string
  boundary?: string
  exceptions?: string
  isLocked?: boolean
  forbiddenPhrases?: string
}

export interface CreateWorldRuleRequest {
  title: string
  description?: string
  category?: string
  priority?: number
  isHardConstraint?: boolean
  writerVisible?: boolean
  ruleKind?: string
  boundary?: string
  exceptions?: string
  isLocked?: boolean
  forbiddenPhrases?: string
}

export interface UpdateWorldRuleRequest {
  title?: string
  description?: string
  category?: string
  priority?: number
  isHardConstraint?: boolean
  writerVisible?: boolean
  ruleKind?: string
  boundary?: string
  exceptions?: string
  isLocked?: boolean
  forbiddenPhrases?: string
}

// ---------- StyleProfile ----------
export interface StyleProfileResponse {
  id: string
  storyProjectId: string
  name: string
  tone?: string
  sentenceLengthPreference?: string
  dialogueRatio?: string
  descriptionDensity?: string
  forbiddenExpressions?: string
  sampleReferenceText?: string
}

export interface UpsertStyleProfileRequest {
  name: string
  tone?: string
  sentenceLengthPreference?: string
  dialogueRatio?: string
  descriptionDensity?: string
  forbiddenExpressions?: string
  sampleReferenceText?: string
}

// ---------- Draft ----------
export interface GenerateSceneDraftRequest {
  storyProjectId: string
  sceneGoal: string
  conflict?: string
  emotionCurve?: string
  referenceText?: string
  referenceFocus?: string
  referenceStrength?: string
}

export interface GenerateSceneDraftResponse {
  requestId: string
  generatedText: string
  skillName?: string
  promptVersion?: string
  durationMs: number
}

// ---------- Chat ----------
export interface ChatRequest {
  question: string
  systemPrompt?: string
}

export interface ChatResponse {
  answer: string
  durationMs: number
}

// ---------- LLM Provider ----------
export type LlmProviderType = 'OpenRouter' | 'DeepSeek' | 'Venice' | 'DotCloud'

export interface LlmModelOption {
  id: string
  label: string
}

export interface LlmProviderStatus {
  active: LlmProviderType
  currentModel: string
  availableModels: LlmModelOption[]
}

// ---------- Novel ----------
export interface NovelResponse {
  id: string
  storyProjectId: string
  title: string
  fileName: string
  fileSize: number
  status: 'Pending' | 'Chunking' | 'Embedding' | 'Indexed' | 'Failed'
  totalChunks: number
  progressDone: number
  progressTotal: number
  lastError?: string | null
  startedAt?: string | null
  finishedAt?: string | null
  createdAt: string
  // Module E+
  endingSummary?: string | null
  styleSummary?: string | null
  summaryGeneratedAt?: string | null
}

// ---------- AgentSuggestion ----------
export type SuggestionStatus = 'Pending' | 'Accepted' | 'Applied' | 'Ignored'

export interface AgentSuggestionResponse {
  sourceChapterId?: string
  sourceDraftTaskId?: string
  sourceTextHash?: string
  id: string
  agentRunId: string
  storyProjectId: string
  category: string
  title: string
  contentJson: string
  status: SuggestionStatus
  targetEntityId?: string
  sourceNovelId?: string
  createdAt: string
  resolvedAt?: string
}

/** ConsistencyCheckJob 写入的 ContentJson 结构 */
export interface ConsistencyContentJson {
  ruleName?: string
  severity?: 'high' | 'medium' | 'low'
  conflictSnippet?: string
  explanation?: string
  suggestion?: string
}

/** CharacterConsistencyCheckJob 写入的 ContentJson 结构 */
export interface CharacterConflictContentJson {
  characterName?: string
  conflictType?: string
  severity?: 'high' | 'medium' | 'low'
  conflictSnippet?: string
  explanation?: string
  suggestion?: string
}

export interface ConsistencyCheckRequest {
  draftText: string
}

export interface BatchResolveSuggestionsRequest {
  ids: string[]
  action: 'Accept' | 'Ignore' | 'QuickApply' | 'ReApply' | 'Delete'
}

// ---------- Outline Plan ----------
export interface OutlinePlanRequest {
  storyOutlineId?: string
  goal: string
  chapterCount: number
  mode: 'new' | 'continue' | 'extra'
}

/** 大纲建议 ContentJson 中的单章结构 */
export interface OutlineChapterItem {
  number: number
  title: string
  goal: string
  summary: string
}

/** 大纲建议 ContentJson 中的卷结构 */
export interface OutlineVolumeItem {
  number: number
  title: string
  theme: string
  chapters: OutlineChapterItem[]
}

/** 大纲建议 ContentJson 的顶层结构（分卷结构） */
export interface OutlinePayload {
  volumes: OutlineVolumeItem[]
}

/** 单卷重做请求 */
export interface RegenerateOutlineVolumeRequest {
  extraInstruction?: string
}

export interface ImportOutlineRequest {
  storyOutlineId?: string
  chapters: ImportOutlineChapter[]
}

export interface ImportOutlineChapter {
  number: number
  title: string
  goal?: string
  summary?: string
}

// ---------- StoryOutline ----------
export type GenerationMode =
  | 'Original'
  | 'ContinueFromOriginal'
  | 'SideStoryFromOriginal'
  | 'ExpandOrRewrite'

export type DivergencePolicy = 'StrictCanon' | 'SoftCanon' | 'AlternateTimeline'

export interface StoryOutlineResponse {
  id: string
  storyProjectId: string
  name: string
  mode: GenerationMode
  chainId?: string | null
  chainIndex: number
  previousOutlineId?: string | null
  sourceNovelId?: string | null
  sourceRangeStart?: number | null
  sourceRangeEnd?: number | null
  branchTopic?: string | null
  continuationAnchor?: string | null
  divergencePolicy: DivergencePolicy
  targetChapterCount?: number | null
  outlineSummary?: string | null
  writerVisible?: boolean
  isDefault: boolean
  createdAt: string
  updatedAt: string
  chapterCount: number
  volumes?: OutlineVolumeDto[]
}

export interface OutlineCaseDto {
  number: number
  title: string
  theme: string
  chapterStart?: number | null
  chapterEnd?: number | null
}

export interface OutlineVolumeDto {
  number: number
  title: string
  theme: string
  chapterStart?: number | null
  chapterEnd?: number | null
  cases?: OutlineCaseDto[]
}

export interface CreateStoryOutlineRequest {
  name: string
  mode: GenerationMode
  chainId?: string
  previousOutlineId?: string
  sourceNovelId?: string
  sourceRangeStart?: number
  sourceRangeEnd?: number
  branchTopic?: string
  continuationAnchor?: string
  divergencePolicy?: DivergencePolicy
  targetChapterCount?: number
  outlineSummary?: string
  writerVisible?: boolean
}

// ---------- OutlineChain ----------
export interface OutlineChainResponse {
  id: string
  storyProjectId: string
  name: string
  mode: GenerationMode
  displayOrder: number
  createdAt: string
  outlineCount: number
}

export interface CreateOutlineChainRequest {
  name: string
  mode: GenerationMode
}

export interface UpdateStoryOutlineRequest {
  name?: string
  mode?: GenerationMode
  sourceNovelId?: string
  sourceRangeStart?: number
  sourceRangeEnd?: number
  branchTopic?: string
  continuationAnchor?: string
  divergencePolicy?: DivergencePolicy
  targetChapterCount?: number
  outlineSummary?: string
  writerVisible?: boolean
  volumes?: OutlineVolumeDto[]
}

export interface ImportFromPoolRequest {
  /** 要引入到大纲的角色 ID 列表（来自原著角色池） */
  characterIds: string[]
}

export interface CopyCharactersRequest {
  characterIds: string[]
  targetOutlineId: string
}

// ---------- CreativeSession ----------
export type CreativeSessionStatus = 'Active' | 'Confirmed' | 'Cancelled'
export type CreativeMessagePurpose = 'Chat' | 'ConfirmationRequest'

export interface CreativeMessageResponse {
  id: string
  role: 'user' | 'assistant'
  content: string
  purpose: CreativeMessagePurpose
  createdAt: string
}

export interface CreativeSessionResponse {
  id: string
  storyProjectId: string
  storyOutlineId?: string
  status: CreativeSessionStatus
  type: string
  resultSuggestionId?: string
  createdAt: string
  updatedAt?: string
  messages: CreativeMessageResponse[]
}
