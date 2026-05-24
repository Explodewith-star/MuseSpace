/**
 * 轻量 Markdown → HTML 转换（无外部依赖）。
 * 仅处理 AI 常见输出格式：粗体、斜体、无序列表、行内代码、换行。
 * 已对输入做 HTML 转义，可安全用于 v-html。
 */
export function renderMarkdown(text: string): string {
  // 1. 先转义 HTML，避免 XSS
  let s = text
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
  // 2. 无序列表行（- 或 * 开头）
  s = s.replace(/^[ \t]*[-*]\s+(.+)$/gm, '<li>$1</li>')
  s = s.replace(/(<li>.*<\/li>)/s, '<ul>$1</ul>')
  // 3. **粗体**
  s = s.replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
  // 4. *斜体*
  s = s.replace(/\*([^*\n]+)\*/g, '<em>$1</em>')
  // 5. `行内代码`
  s = s.replace(/`([^`\n]+)`/g, '<code>$1</code>')
  // 6. 换行
  s = s.replace(/\n/g, '<br>')
  return s
}
