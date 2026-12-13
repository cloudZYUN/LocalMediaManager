const statusLabels: Record<string, string> = {
  completed: '已完成',
  complete: '已完成',
  partial: '部分完成',
  failed: '失败',
  blocked: '已阻止',
  cancelled: '已取消',
  paused: '已暂停',
}

const fieldLabels: Record<string, string> = {
  OriginalTitle: '原始标题',
  ReleaseDate: '发行日期',
  Description: '简介',
  Overview: '简介',
  Duration: '时长',
  Runtime: '时长',
  Director: '导演',
  Publisher: '发行商',
  Studio: '片商',
  Series: '系列',
  Rating: '评分',
  Actors: '演员',
  Genres: '标签',
  Tags: '标签',
  Poster: '封面',
  Cover: '封面',
  Fanart: '背景图',
  Preview: '预览图',
  Thumbnail: '缩略图',
  Screenshot: '截图',
  Number: '番号',
  Title: '标题',
}

const statusPattern = new RegExp(`\\b(${Object.keys(statusLabels).join('|')})\\b`, 'gi')
const fieldPattern = new RegExp(`\\b(${Object.keys(fieldLabels).join('|')})\\b`, 'g')

/** Converts legacy English task summaries into user-facing Chinese without
 * touching external service names such as Amane, MetaTube or Javinizer. */
export function localizeMetadataText(value: string): string {
  if (!value) return value
  return value
    .replace(statusPattern, match => statusLabels[match.toLowerCase()] ?? match)
    .replace(fieldPattern, match => fieldLabels[match] ?? match)
}
