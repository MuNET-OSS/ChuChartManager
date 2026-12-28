import { apiClient, getBaseUrl } from './index'

export interface TargetFileInfo {
  path: string
  name: string
  sizeBytes: number
}

export interface InspectTargetResult {
  isDirectory: boolean
  files: TargetFileInfo[]
  totalSizeBytes: number
}

export interface ExtractResult {
  sourceFile: string
  ddsCount: number
  outputDir: string
  files: string[]
  error?: string | null
}

export async function openAfbFileDialog(): Promise<string> {
  const { data } = await apiClient.post('/api/DdsExtractor/OpenFileDialog')
  return data
}

export async function openAfbFolderDialog(): Promise<string> {
  const { data } = await apiClient.post('/api/DdsExtractor/OpenFolderDialog')
  return data
}

export async function inspectDdsTarget(path: string): Promise<InspectTargetResult> {
  const { data } = await apiClient.get('/api/DdsExtractor/InspectTarget', { params: { path } })
  return data
}

export async function extractDds(path: string, outputDir?: string): Promise<ExtractResult[]> {
  const { data } = await apiClient.post('/api/DdsExtractor/ExtractDds', { path, outputDir })
  return data
}

export function getExtractedDdsPreviewUrl(filePath: string): string {
  return `${getBaseUrl()}/api/DdsExtractor/PreviewDds?path=${encodeURIComponent(filePath)}`
}

export async function openDdsOutputDir(dir: string): Promise<void> {
  await apiClient.post('/api/DdsExtractor/OpenOutputDir', JSON.stringify(dir), {
    headers: { 'Content-Type': 'application/json' },
  })
}
