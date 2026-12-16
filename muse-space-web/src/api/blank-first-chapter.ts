import request from './http'
import type { ChapterDraftTask } from './chapters'

export interface BlankFirstChapterSubmissionV2 {
  contractVersion: 2
  continuitySourcePolicy: 'BlankFirstChapter'
  workerVerified: false
  task: ChapterDraftTask
}

const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
const zero = '00000000-0000-0000-0000-000000000000'
function normalizedId(value: unknown) {
  return typeof value === 'string' && guid.test(value) && value !== zero
    ? value.toLowerCase()
    : null
}

/** Explicit call for an approved blank first chapter; ordinary UI does not call this. */
export async function submitBlankFirstChapterV2(
  projectId: string,
  chapterId: string,
  requestId: string,
): Promise<BlankFirstChapterSubmissionV2> {
  const project = normalizedId(projectId)
  const chapter = normalizedId(chapterId)
  const submission = normalizedId(requestId)
  if (!project || !chapter || !submission) throw new Error('空白首章需要明确的项目、章节及全新请求 UUID。')

  // Never retry or fall back to ordinary generation on 404, 409, failure or an unknown receipt.
  const reply = await request.post<BlankFirstChapterSubmissionV2>(
    `/projects/${project}/chapters/${chapter}/generate-blank-first-chapter-v2`,
    { requestId: submission },
  )
  if (reply?.contractVersion !== 2 || reply?.continuitySourcePolicy !== 'BlankFirstChapter'
    || reply?.workerVerified !== false || !normalizedId(reply?.task?.id)
    || normalizedId(reply?.task?.chapterId) !== chapter
    || normalizedId(reply?.task?.requestId) !== submission)
    throw new Error('未取得匹配的空白首章入队回执。停止并核查原任务，不要改走普通生成。')

  return reply
}
