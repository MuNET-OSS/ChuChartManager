import { apiClient, isWebView } from '@/api'

export interface ModStatus {
  targetBinDir: string
  installed: boolean
  version: string
  buildId: string
  amdaemonInstalled: boolean
  amdaemonVersion: string
  amdaemonBuildId: string
  guiInstalled: boolean
  guiPath: string
  guiVersion: string
  guiBuildId: string
  dllConsistent: boolean
  guiConsistent: boolean
  isLegacyVersion: boolean
}

export interface VersionInfo {
  latest: string
  installed: string
  downloadUrl: string
}

export interface LatestVersions {
  applechu: VersionInfo
  amdaemon: VersionInfo
  gui: VersionInfo
  updateRecommended: boolean
  ci?: {
    version: string
    commit: string
    createdAt: string
    publishedAt?: number
  }
}

export interface InstallResponse {
  postUpdateDlls: boolean
  useInstallerSelectDir: boolean
  status: ModStatus
}

export type AppleChuChannel = 'release' | 'ci'

export interface GuiBounds {
  x: number
  y: number
  width: number
  height: number
}

export type AppleChuGuiState = 'idle' | 'starting' | 'running' | 'reloaded' | 'exited' | 'detached' | 'missing' | 'error'

export interface AppleChuGuiStateEvent {
  state: AppleChuGuiState
  message?: string | null
}

export async function getModStatus(): Promise<ModStatus> {
  const { data } = await apiClient.get<ModStatus>('/api/mod/status')
  return data
}

export async function getLatestVersions(): Promise<LatestVersions | null> {
  try {
    const { data } = await apiClient.get<LatestVersions>('/api/mod/latest-versions')
    return data
  }
  catch {
    return null
  }
}

export async function ensureAppleChuGui(channel: AppleChuChannel = 'release'): Promise<ModStatus> {
  const { data } = await apiClient.post<ModStatus>('/api/mod/ensure-gui', { channel })
  return data
}

export async function installAppleChu(channel: AppleChuChannel): Promise<InstallResponse> {
  const { data } = await apiClient.post<InstallResponse>('/api/mod/install-applechu', { channel })
  return data
}

export function postAppleChuGuiMessage(payload: Record<string, unknown>): void {
  if (!isWebView) return
  const host = (window as unknown as { chrome?: { webview?: { postMessage?: (msg: unknown) => void } } }).chrome?.webview
  host?.postMessage?.({ type: 'applechuGui', ...payload })
}

export function subscribeAppleChuGuiState(handler: (event: AppleChuGuiStateEvent) => void): () => void {
  if (!isWebView) return () => {}
  const webview = (window as unknown as {
    chrome?: {
      webview?: {
        addEventListener?: (type: string, fn: (e: { data: unknown }) => void) => void
        removeEventListener?: (type: string, fn: (e: { data: unknown }) => void) => void
      }
    }
  }).chrome?.webview

  if (!webview?.addEventListener) return () => {}

  const listener = (e: { data: unknown }) => {
    const data = e.data
    if (!data || typeof data !== 'object') return
    const record = data as Record<string, unknown>
    if (record.type !== 'applechuGuiState') return
    handler({
      state: String(record.state || 'idle') as AppleChuGuiState,
      message: typeof record.message === 'string' ? record.message : null,
    })
  }

  webview.addEventListener('message', listener)
  return () => webview.removeEventListener?.('message', listener)
}
