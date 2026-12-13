/** Turn a plain JSON string body into its unquoted message; leave objects/HTML untouched. */
export function normalizeBridgeErrorMessage(raw: string): string {
  const text = raw.trim()
  if (!text) return ''
  if ((text.startsWith('"') && text.endsWith('"')) || (text.startsWith("'") && text.endsWith("'"))) {
    try {
      const parsed: unknown = JSON.parse(text)
      if (typeof parsed === 'string') return parsed.trim()
    } catch { /* not valid JSON; keep the original body */ }
  }
  return text
}

export async function readSuccessfulJson<T>(response: Response): Promise<T> {
  const body = await response.text()
  if (!body.trim()) return undefined as T
  const contentType = response.headers.get('content-type') || ''
  if (!contentType.toLowerCase().includes('application/json')) {
    throw new Error('服务返回了网页而不是数据，可能本地服务尚未就绪。请稍后重试。')
  }
  return JSON.parse(body) as T
}
