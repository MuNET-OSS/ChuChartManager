import { apiClient, getBaseUrl } from './index'

export interface ConvertImgToDdsRequest {
  sourcePath: string
  format?: 'bc1' | 'bc3' | 'bc7'
  width?: number
  height?: number
  generateMipMaps?: boolean
}

export interface ImageInfoResult {
  width: number
  height: number
  fileSizeBytes: number
  format: string
}

export interface ConvertImgToDdsResult {
  fileName: string
  sizeBytes: number
  elapsedMs: number
}

export async function openToolsImageFileDialog(): Promise<string> {
  const { data } = await apiClient.post('/api/Tools/OpenImageFileDialog')
  return data
}

export function getToolsImagePreviewUrl(path: string): string {
  return `${getBaseUrl()}/api/Tools/PreviewImage?path=${encodeURIComponent(path)}`
}

export async function getImageInfo(path: string): Promise<ImageInfoResult> {
  const { data } = await apiClient.get('/api/Tools/GetImageInfo', { params: { path } })
  return data
}

export async function convertImgToDds(params: ConvertImgToDdsRequest): Promise<ConvertImgToDdsResult> {
  const startedAt = performance.now()
  const response = await apiClient.post('/api/Tools/ConvertImageToDds', params, {
    responseType: 'blob',
  })

  const contentDisposition = response.headers['content-disposition']
  let fileName = 'output.dds'
  if (contentDisposition) {
    const match = contentDisposition.match(/filename\*?=(?:UTF-8'')?([^;\s]+)/i)
    if (match) fileName = decodeURIComponent(match[1])
  }

  const blob = new Blob([response.data], { type: 'application/octet-stream' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = fileName
  document.body.appendChild(a)
  a.click()
  document.body.removeChild(a)
  URL.revokeObjectURL(url)

  return {
    fileName,
    sizeBytes: blob.size,
    elapsedMs: Math.max(1, Math.round(performance.now() - startedAt)),
  }
}
